using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Axiom.Core.Speech;

namespace Axiom.Core.Platform;

/// <summary>An input AudioQueue of AudioToolbox, which converts whatever the microphone delivers to 16 kHz mono.</summary>
internal sealed unsafe class MacMicrophone : IMicrophone
{
    private const string Toolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const int ChunkBytes = 16000 * 60 / 1000 * 2;
    internal const string Refused = "Axiom may not use the microphone. Allow it in System Settings > Privacy & Security > Microphone, then try again.";

    private nint _queue;
    private GCHandle _self;
    private Action<float[]>? _onSamples;
    private volatile bool _stop;

    public bool AwaitingPermission => Permission() == 0;

    public string SilenceMessage => Permission() is 1 or 2 ? Refused
        : "Axiom hears only silence from the microphone. Check that Axiom is allowed in System Settings > Privacy & Security > Microphone, and that the right input is chosen in Sound settings.";

    public void Start(Action<float[]> onSamples, Action<string> onStopped)
    {
        if (Permission() is 1 or 2)
            throw new DictationException(Refused);
        _onSamples = onSamples;
        _self = GCHandle.Alloc(this);
        var format = new StreamFormat
        {
            SampleRate = 16000, FormatId = 0x6C70636D /* lpcm */, Flags = 0x4 | 0x8 /* signed, packed */,
            BytesPerPacket = 2, FramesPerPacket = 1, BytesPerFrame = 2, ChannelsPerFrame = 1, BitsPerChannel = 16
        };
        // No run loop: the queue calls on a thread of its own.
        Check(AudioQueueNewInput(&format, &Received, GCHandle.ToIntPtr(_self), 0, 0, 0, out _queue));
        for (int i = 0; i < 4; i++)
        {
            Check(AudioQueueAllocateBuffer(_queue, ChunkBytes, out Buffer* buffer));
            Check(AudioQueueEnqueueBuffer(_queue, buffer, 0, 0));
        }
        Check(AudioQueueStart(_queue, 0)); // The first time, this makes macOS ask for permission.
    }

    private void Check(int status)
    {
        if (status == 0)
            return;
        Stop();
        // -50 and the like appear when there is no input device at all.
        throw new DictationException(Permission() is 1 or 2 ? Refused
            : $"The microphone could not be opened (error {status}). Check that one is connected and chosen in System Settings > Sound > Input.");
    }

    public void Stop()
    {
        _stop = true;
        if (_queue != 0)
        {
            AudioQueueStop(_queue, 1);
            AudioQueueDispose(_queue, 1); // Returns when no callback runs any more.
            _queue = 0;
        }
        if (_self.IsAllocated)
            _self.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Received(nint user, nint queue, Buffer* buffer, nint startTime, uint packets, nint descriptions)
    {
        try
        {
            if (GCHandle.FromIntPtr(user).Target is not MacMicrophone { _stop: false } microphone)
                return;
            microphone._onSamples!(Audio.ToFloats(new ReadOnlySpan<byte>((void*)buffer->Data, (int)buffer->Size)));
            AudioQueueEnqueueBuffer(queue, buffer, 0, 0);
        }
        catch (Exception ex) // An exception must not reach the system's thread.
        {
            _ = Malx_AI.BackendLogService.LogErrorAsync("Dictation.Microphone", ex);
        }
    }

    /// <summary>AVCaptureDevice's answer for audio: 0 not asked yet, 1 restricted, 2 denied, 3 allowed; -1 unknown.</summary>
    internal static int Permission()
    {
        try
        {
            NativeLibrary.Load("/System/Library/Frameworks/AVFoundation.framework/AVFoundation");
            nint type = CFStringCreateWithCString(0, "soun", 0x08000100 /* UTF-8 */); // AVMediaTypeAudio
            try
            {
                return (int)objc_msgSend(objc_getClass("AVCaptureDevice"), sel_registerName("authorizationStatusForMediaType:"), type);
            }
            finally
            {
                CFRelease(type);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return -1;
        }
    }

    internal static void Play(byte[] wav)
    {
        string file = Path.Combine(Path.GetTempPath(), $"axiom-sound-{Guid.NewGuid():N}.wav");
        try
        {
            File.WriteAllBytes(file, wav);
            using Process? player = Process.Start(new ProcessStartInfo("/usr/bin/afplay") { ArgumentList = { file } });
            player?.WaitForExit(3000);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamFormat
    {
        public double SampleRate;
        public uint FormatId, Flags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
    }

    /// <summary>The start of AudioQueueBuffer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Buffer
    {
        public uint Capacity;
        public nint Data;
        public uint Size;
    }

    [DllImport(Toolbox)] private static extern int AudioQueueNewInput(StreamFormat* format, delegate* unmanaged[Cdecl]<nint, nint, Buffer*, nint, uint, nint, void> callback, nint user, nint runLoop, nint mode, uint flags, out nint queue);
    [DllImport(Toolbox)] private static extern int AudioQueueAllocateBuffer(nint queue, uint bytes, out Buffer* buffer);
    [DllImport(Toolbox)] private static extern int AudioQueueEnqueueBuffer(nint queue, Buffer* buffer, uint descriptions, nint description);
    [DllImport(Toolbox)] private static extern int AudioQueueStart(nint queue, nint startTime);
    [DllImport(Toolbox)] private static extern int AudioQueueStop(nint queue, byte immediate);
    [DllImport(Toolbox)] private static extern int AudioQueueDispose(nint queue, byte immediate);
    [DllImport(Foundation)] private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [DllImport(Foundation)] private static extern void CFRelease(nint value);
    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC)] private static extern nint objc_msgSend(nint receiver, nint selector, nint argument);
}
