using System.Runtime.InteropServices;
using Axiom.Core.Speech;

namespace Axiom.Core.Platform;

/// <summary>This computer's microphone and its speaker for the two button sounds.</summary>
public static class Audio
{
    public static IMicrophone Microphone() => OperatingSystem.IsMacOS() ? new MacMicrophone() : new LinuxMicrophone();

    /// <summary>Plays one of the button's sounds without waiting. A computer that cannot stays quiet.</summary>
    public static void Play(byte[] wav) => _ = Task.Run(() =>
    {
        try
        {
            if (OperatingSystem.IsMacOS())
                MacMicrophone.Play(wav);
            else if (OperatingSystem.IsLinux())
                LinuxMicrophone.Play(wav);
        }
        catch (Exception ex)
        {
            _ = Malx_AI.BackendLogService.LogErrorAsync("Dictation.Sound", ex);
        }
    });

    internal static float[] ToFloats(ReadOnlySpan<byte> pcm)
    {
        ReadOnlySpan<short> values = MemoryMarshal.Cast<byte, short>(pcm);
        var samples = new float[values.Length];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = values[i] / 32768f;
        return samples;
    }
}

/// <summary>PulseAudio's simple API, which PipeWire serves too; ALSA where there is neither.</summary>
internal sealed class LinuxMicrophone(string? alsaDevice = null) : IMicrophone
{
    private const int Rate = 16000, ChunkBytes = Rate * 60 / 1000 * 2;
    private const string NotFound = "No microphone found. Plug one in and try again.";
    private Thread? _reader;
    private volatile bool _stop;

    public string SilenceMessage => "Axiom hears only silence from the microphone. It may be muted or the wrong input may be chosen: check the input device in the system's sound settings.";

    public void Start(Action<float[]> onSamples, Action<string> onStopped)
    {
        // A named ALSA device is for tests; otherwise Pulse comes first.
        Func<byte[], string?>? read = null;
        Action close = () => { };
        if (alsaDevice == null && OpenPulse(2, out nint pulse))
        {
            read = buffer => Pulse.pa_simple_read(pulse, buffer, (nuint)buffer.Length, out int error) < 0 ? Pulse.Error(error) : null;
            close = () => Pulse.pa_simple_free(pulse);
        }
        else
        {
            nint pcm = OpenAlsa(alsaDevice ?? "default", capture: true);
            read = buffer =>
            {
                for (int done = 0, frames = buffer.Length / 2; done < frames && !_stop;)
                {
                    nint got = Alsa.snd_pcm_readi(pcm, ref buffer[done * 2], (nuint)(frames - done));
                    if (got > 0)
                        done += (int)got;
                    else if (got < 0 && Alsa.snd_pcm_recover(pcm, (int)got, 1) is var error && error < 0)
                        return Alsa.Error(error);
                    else if (got == 0)
                        Thread.Sleep(5);
                }
                return null;
            };
            close = () => Alsa.snd_pcm_close(pcm);
        }

        _reader = new Thread(() =>
        {
            var buffer = new byte[ChunkBytes];
            try
            {
                while (!_stop)
                {
                    if (read(buffer) is { } problem)
                    {
                        onStopped(problem);
                        break;
                    }
                    if (!_stop)
                        onSamples(Audio.ToFloats(buffer));
                }
            }
            finally
            {
                close(); // Only the reading thread closes, so never under a read.
            }
        }) { IsBackground = true, Name = "microphone" };
        _reader.Start();
    }

    public void Stop()
    {
        _stop = true;
        _reader?.Join(500);
    }

    private static bool OpenPulse(int direction, out nint stream)
    {
        stream = 0;
        try
        {
            var spec = new Pulse.SampleSpec { Format = 3 /* S16LE */, Rate = direction == 2 ? Rate : (uint)Malx_AI.DictationSounds.SampleRate, Channels = 1 };
            // Without a fragment size a recording arrives in pieces of about two seconds.
            var attributes = new Pulse.BufferAttributes { MaxLength = uint.MaxValue, TargetLength = uint.MaxValue, PreBuffer = uint.MaxValue, MinRequest = uint.MaxValue, FragmentSize = ChunkBytes };
            stream = Pulse.pa_simple_new(null, "Axiom", direction, null, direction == 2 ? "Voice typing" : "Sound", ref spec, 0, ref attributes, out _);
            return stream != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static nint OpenAlsa(string device, bool capture)
    {
        try
        {
            int error = Alsa.snd_pcm_open(out nint pcm, device, capture ? 1 : 0, 0);
            if (error >= 0 && (error = Alsa.snd_pcm_set_params(pcm, 2 /* S16_LE */, 3 /* interleaved */, 1, capture ? Rate : (uint)Malx_AI.DictationSounds.SampleRate, 1, 200_000)) < 0)
                Alsa.snd_pcm_close(pcm);
            if (error >= 0)
                return pcm;
            throw new DictationException(error is -2 or -6 or -19 ? NotFound
                : $"The microphone could not be opened ({Alsa.Error(error)}). Check that one is plugged in, not used by another program, and allowed for your user.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new DictationException("The microphone could not be opened: neither PulseAudio or PipeWire (libpulse-simple) nor ALSA (libasound) can be used on this computer.");
        }
    }

    internal static void Play(byte[] wav)
    {
        const int header = 44;
        byte[] pcm = wav[header..];
        if (OpenPulse(1, out nint pulse))
        {
            Pulse.pa_simple_write(pulse, pcm, (nuint)pcm.Length, out _);
            Pulse.pa_simple_drain(pulse, out _);
            Pulse.pa_simple_free(pulse);
            return;
        }
        nint alsa = OpenAlsa("default", capture: false);
        Alsa.snd_pcm_writei(alsa, pcm, (nuint)(pcm.Length / 2));
        Alsa.snd_pcm_drain(alsa);
        Alsa.snd_pcm_close(alsa);
    }

    private static class Pulse
    {
        private const string Simple = "libpulse-simple.so.0";

        [StructLayout(LayoutKind.Sequential)]
        public struct SampleSpec { public int Format; public uint Rate; public byte Channels; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BufferAttributes { public uint MaxLength, TargetLength, PreBuffer, MinRequest, FragmentSize; }

        [DllImport(Simple)]
        public static extern nint pa_simple_new(string? server, string name, int direction, string? device, string stream, ref SampleSpec spec, nint map, ref BufferAttributes attributes, out int error);
        [DllImport(Simple)] public static extern int pa_simple_read(nint stream, byte[] data, nuint bytes, out int error);
        [DllImport(Simple)] public static extern int pa_simple_write(nint stream, byte[] data, nuint bytes, out int error);
        [DllImport(Simple)] public static extern int pa_simple_drain(nint stream, out int error);
        [DllImport(Simple)] public static extern void pa_simple_free(nint stream);
        [DllImport("libpulse.so.0")] private static extern nint pa_strerror(int error);

        public static string Error(int error) => Marshal.PtrToStringUTF8(pa_strerror(error)) ?? $"error {error}";
    }

    private static class Alsa
    {
        private const string Library = "libasound.so.2";

        [DllImport(Library)] public static extern int snd_pcm_open(out nint pcm, string name, int stream, int mode);
        [DllImport(Library)] public static extern int snd_pcm_set_params(nint pcm, int format, int access, uint channels, uint rate, int resample, uint latencyUs);
        [DllImport(Library)] public static extern nint snd_pcm_readi(nint pcm, ref byte buffer, nuint frames);
        [DllImport(Library)] public static extern nint snd_pcm_writei(nint pcm, byte[] buffer, nuint frames);
        [DllImport(Library)] public static extern int snd_pcm_recover(nint pcm, int error, int silent);
        [DllImport(Library)] public static extern int snd_pcm_drain(nint pcm);
        [DllImport(Library)] public static extern int snd_pcm_close(nint pcm);
        [DllImport(Library)] private static extern nint snd_strerror(int error);

        public static string Error(int error) => Marshal.PtrToStringUTF8(snd_strerror(error)) ?? $"error {error}";
    }
}
