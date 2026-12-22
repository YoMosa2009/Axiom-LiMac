using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>The pictures of one shared screen.</summary>
internal interface IFrameSource : IDisposable
{
    /// <summary>Counts frames received; 0 until the first one.</summary>
    long Count { get; }
    /// <summary>A copy of the latest frame at its full resolution, or null.</summary>
    Picture? Latest();
}

/// <summary>
/// A PipeWire video stream through libpipewire-0.3, which every desktop with screen sharing has. The library calls back
/// on its own thread; only the latest frame is kept. A compositor sends a frame when the screen changes.
/// </summary>
internal sealed unsafe partial class PipeWireStream : IFrameSource
{
    private const string Library = "libpipewire-0.3.so.0";
    private const uint DirectionInput = 0;
    private const int AutoConnect = 1 << 0, MapBuffers = 1 << 2;

    private static readonly object Init = new();
    private static bool s_initialised;

    private readonly object _gate = new();
    private nint _loop, _context, _core, _stream, _hook, _events;
    private GCHandle _self;
    private (uint Format, int Width, int Height)? _format;
    private byte[] _frame = [];
    private int _width, _height;
    private long _count;

    [StructLayout(LayoutKind.Sequential)]
    private struct Events
    {
        public uint Version;
        public nint Destroy, StateChanged, ControlInfo, IoChanged, ParamChanged, AddBuffer, RemoveBuffer, Process, Drained, Command, TriggerDone;
    }

    // struct pw_buffer begins with this; spa_buffer, spa_data and spa_chunk as in spa/buffer/buffer.h.
    [StructLayout(LayoutKind.Sequential)]
    private struct PwBuffer { public SpaBuffer* Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpaBuffer { public uint Metas, Datas; public nint MetaArray; public SpaData* DataArray; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpaData { public uint Type, Flags; public long Fd; public uint MapOffset, MaxSize; public byte* Data; public SpaChunk* Chunk; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpaChunk { public uint Offset, Size; public int Stride, Flags; }

    /// <summary>Takes the connection the portal opened and reads the node on it.</summary>
    /// <exception cref="DllNotFoundException">No libpipewire.</exception>
    public PipeWireStream(SafeFileHandle remote, uint node)
    {
        lock (Init)
        {
            if (!s_initialised)
            {
                pw_init(0, 0);
                s_initialised = true;
            }
        }
        try
        {
            _loop = Need(pw_thread_loop_new("axiom-screen", 0));
            _context = Need(pw_context_new(pw_thread_loop_get_loop(_loop), 0, 0));
            if (pw_thread_loop_start(_loop) < 0)
                throw new InvalidOperationException("PipeWire could not start a thread.");
            pw_thread_loop_lock(_loop);
            try
            {
                // PipeWire owns the descriptor from here and closes it.
                int fd = (int)remote.DangerousGetHandle();
                remote.SetHandleAsInvalid();
                _core = Need(pw_context_connect_fd(_context, fd, 0, 0));
                _stream = Need(pw_stream_new(_core, "axiom-screen", pw_properties_new_string("media.type=Video media.category=Capture media.role=Screen")));

                _self = GCHandle.Alloc(this);
                _events = Marshal.AllocHGlobal(sizeof(Events));
                *(Events*)_events = new Events
                {
                    Version = 2,
                    ParamChanged = (nint)(delegate* unmanaged<nint, uint, byte*, void>)&OnParam,
                    Process = (nint)(delegate* unmanaged<nint, void>)&OnProcess,
                };
                _hook = Marshal.AllocHGlobal(64); // struct spa_hook is six pointers.
                new Span<byte>((void*)_hook, 64).Clear();
                pw_stream_add_listener(_stream, _hook, _events, GCHandle.ToIntPtr(_self));

                byte[] offer = SpaPod.VideoOffer();
                fixed (byte* pod = offer)
                {
                    byte** parameters = stackalloc byte*[] { pod };
                    if (pw_stream_connect(_stream, DirectionInput, node, AutoConnect | MapBuffers, parameters, 1) < 0)
                        throw new InvalidOperationException("PipeWire could not connect to the shared screen.");
                }
            }
            finally
            {
                pw_thread_loop_unlock(_loop);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static nint Need(nint value) => value != 0 ? value : throw new InvalidOperationException("PipeWire could not open the shared screen.");

    public long Count => Interlocked.Read(ref _count);

    public Picture? Latest()
    {
        lock (_gate)
            return _count == 0 ? null : new Picture(_width, _height, _frame.AsSpan(0, _width * _height * 4).ToArray());
    }

    [UnmanagedCallersOnly]
    private static void OnParam(nint data, uint id, byte* param)
    {
        try
        {
            if (param == null || id != SpaPod.ParamFormat || GCHandle.FromIntPtr(data).Target is not PipeWireStream self)
                return;
            uint size = *(uint*)param;
            if (size > 65536 || SpaPod.ReadFormat(new ReadOnlySpan<byte>(param, (int)size + 8)) is not { } format)
                return;
            self._format = format;
            byte[] buffers = SpaPod.MemoryBuffers();
            fixed (byte* pod = buffers)
            {
                byte** parameters = stackalloc byte*[] { pod };
                pw_stream_update_params(self._stream, parameters, 1);
            }
        }
        catch { } // Nothing may be thrown into the library.
    }

    [UnmanagedCallersOnly]
    private static void OnProcess(nint data)
    {
        try
        {
            if (GCHandle.FromIntPtr(data).Target is not PipeWireStream self)
                return;
            PwBuffer* buffer;
            while ((buffer = pw_stream_dequeue_buffer(self._stream)) != null)
            {
                try { self.Take(buffer->Buffer); }
                finally { pw_stream_queue_buffer(self._stream, buffer); }
            }
        }
        catch { }
    }

    private void Take(SpaBuffer* buffer)
    {
        if (_format is not { } format || buffer == null || buffer->Datas < 1)
            return;
        SpaData* data = buffer->DataArray;
        // An empty or corrupted chunk (flag 1) only carries news about the pointer.
        if (data->Data == null || data->Chunk == null || data->Chunk->Size == 0 || (data->Chunk->Flags & 1) != 0 || data->MaxSize == 0)
            return;
        uint offset = data->Chunk->Offset % data->MaxSize;
        int stride = data->Chunk->Stride > 0 ? data->Chunk->Stride : format.Width * 4;
        var source = new ReadOnlySpan<byte>(data->Data + offset, (int)Math.Min(data->MaxSize - offset, int.MaxValue));
        lock (_gate)
        {
            if (_frame.Length < format.Width * format.Height * 4)
                _frame = new byte[format.Width * format.Height * 4];
            if (!SpaPod.CopyFrame(format.Format, source, stride, format.Width, format.Height, _frame))
                return;
            (_width, _height) = (format.Width, format.Height);
            Interlocked.Increment(ref _count);
        }
    }

    public void Dispose()
    {
        if (_loop != 0)
            pw_thread_loop_stop(_loop); // No callback runs after this.
        if (_stream != 0)
            pw_stream_destroy(_stream);
        if (_core != 0)
            pw_core_disconnect(_core);
        if (_context != 0)
            pw_context_destroy(_context);
        if (_loop != 0)
            pw_thread_loop_destroy(_loop);
        (_stream, _core, _context, _loop) = (0, 0, 0, 0);
        if (_self.IsAllocated)
            _self.Free();
        Marshal.FreeHGlobal(_events);
        Marshal.FreeHGlobal(_hook);
        (_events, _hook) = (0, 0);
    }

    [LibraryImport(Library)] private static partial void pw_init(nint argc, nint argv);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial nint pw_thread_loop_new(string name, nint properties);
    [LibraryImport(Library)] private static partial nint pw_thread_loop_get_loop(nint loop);
    [LibraryImport(Library)] private static partial int pw_thread_loop_start(nint loop);
    [LibraryImport(Library)] private static partial void pw_thread_loop_stop(nint loop);
    [LibraryImport(Library)] private static partial void pw_thread_loop_lock(nint loop);
    [LibraryImport(Library)] private static partial void pw_thread_loop_unlock(nint loop);
    [LibraryImport(Library)] private static partial void pw_thread_loop_destroy(nint loop);
    [LibraryImport(Library)] private static partial nint pw_context_new(nint loop, nint properties, nuint userData);
    [LibraryImport(Library)] private static partial nint pw_context_connect_fd(nint context, int fd, nint properties, nuint userData);
    [LibraryImport(Library)] private static partial void pw_context_destroy(nint context);
    [LibraryImport(Library)] private static partial int pw_core_disconnect(nint core);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial nint pw_properties_new_string(string args);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial nint pw_stream_new(nint core, string name, nint properties);
    [LibraryImport(Library)] private static partial void pw_stream_add_listener(nint stream, nint hook, nint events, nint data);
    [LibraryImport(Library)] private static partial int pw_stream_connect(nint stream, uint direction, uint target, int flags, byte** parameters, uint count);
    [LibraryImport(Library)] private static partial int pw_stream_update_params(nint stream, byte** parameters, uint count);
    [LibraryImport(Library)] private static partial PwBuffer* pw_stream_dequeue_buffer(nint stream);
    [LibraryImport(Library)] private static partial int pw_stream_queue_buffer(nint stream, PwBuffer* buffer);
    [LibraryImport(Library)] private static partial void pw_stream_destroy(nint stream);
}
