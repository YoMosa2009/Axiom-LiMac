using Axiom.Core.Local;
using LLama.Native;

namespace Malx_AI;

/// <summary>
/// The Linux and macOS twin of the Windows class of the same name: chooses the llama.cpp build once, before any other
/// LLamaSharp type is touched. CPU everywhere, Metal on Apple silicon (inside the same build), Vulkan on Linux when
/// there is a card it can use. Native libraries are never unloaded.
/// </summary>
public static class NativeBackendInit
{
    private static bool _initialized;
    private static readonly object _lock = new();

    public static bool GpuConfigured { get; private set; }
    public static string GpuBackendName { get; private set; } = "Vulkan";
    public static string DiagnosticMessage { get; private set; } = "";

    public static void Configure()
    {
        lock (_lock)
        {
            if (_initialized)
                return;
            _initialized = true;

            try
            {
                NativeLibraryConfig config = NativeLibraryConfig.LLama;
                // Pictures are read by a library of its own (mtmd), which is chosen the same way.
                NativeLibraryConfig vision = NativeLibraryConfig.Mtmd;
                foreach (NativeLibraryConfig each in new[] { config, vision })
                {
                    // The natives lie next to the app; on macOS that is Contents/Resources/app, not the start program's folder.
                    each.WithSearchDirectory(AppContext.BaseDirectory);
                    each.WithAutoFallback();
                }
                try
                {
                    if (NativeLlamaLogCapture.TryCreateCallback(AppDataPaths.Logs) is { } log)
                        config.WithLogCallback(log);
                }
                catch (Exception ex)
                {
                    BackendLogService.LogErrorAsync("NativeBackendInit.LogCapture", ex);
                }

                GpuBackend backend = GpuBackend.Detect();
                backend.Apply(config, vision);
                GpuConfigured = backend.Usable;
                GpuBackendName = backend.Name;
                DiagnosticMessage = backend.Message;
            }
            catch (Exception ex)
            {
                GpuConfigured = false;
                DiagnosticMessage = $"Backend init failed: {ex.Message}";
                _ = BackendLogService.LogErrorAsync("NativeBackendInit", ex);
            }
        }
    }
}
