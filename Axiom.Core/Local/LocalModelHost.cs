using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Core.Local;

/// <summary>What the app does once at startup before any local model is touched.</summary>
public static class LocalModelHost
{
    public const string ProcessingModeSetting = "processing_mode";

    public static void Initialize()
    {
        // Per-model sampling overrides the user wrote, the same file as on Windows.
        OpenRouterChatService.ModelSettingsUserFilePath = Path.Combine(AppDataPaths.Root, "model_settings.json");
        if (!OperatingSystem.IsWindows())
        {
            HardwareProfiler.GraphicsProbe = HardwareProbes.GraphicsProfile;
            HardwareProfiler.FreeGpuMemoryProbe = HardwareProbes.FreeGraphicsMemoryBytes;
            HardwareProfiler.PhysicalCoreProbe = HardwareProbes.PhysicalCores;
        }
        NativeBackendInit.Configure();
    }

    /// <summary>The saved CPU or GPU choice, or the recommendation when there is none. GPU only where it can work.</summary>
    public static InferenceComputeMode ResolveProcessingMode(string saved, HardwareProfile hardware) =>
        hardware.HasUsableGpu && NativeBackendInit.GpuConfigured && saved != "cpu"
            ? InferenceComputeMode.GpuAccelerated
            : InferenceComputeMode.CpuOnly;
}
