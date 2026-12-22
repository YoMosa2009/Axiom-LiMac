using System.Runtime.InteropServices;
using Axiom.Core.Platform;
using LLama.Native;

namespace Axiom.Core.Local;

/// <summary>Which graphics backend this computer gets.</summary>
internal sealed record GpuBackend(bool Usable, string Name, string Message, bool Vulkan)
{
    public static GpuBackend Detect()
    {
        if (OperatingSystem.IsMacOS())
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? new(true, "Metal", "Metal backend configured", false)
                : new(false, "Metal", "Metal needs an Apple silicon Mac — using CPU", false);
        if (!OperatingSystem.IsLinux())
            return new(false, "Vulkan", "Using CPU", false);
        string folder = Path.Combine(AppContext.BaseDirectory, "runtimes", "linux-x64", "native", "vulkan");
        if (!File.Exists(Path.Combine(folder, "libggml-vulkan.so")))
            return new(false, "Vulkan", "This build has no Vulkan backend for this processor — using CPU", false);
        if (!HardwareProbes.VulkanInstalled())
            return new(false, "Vulkan", "Vulkan is not installed (libvulkan.so.1) — using CPU", false);
        return HardwareProbes.UsableGpu(HardwareProbes.LinuxGpus()) is { } gpu
            ? new(true, "Vulkan", $"Vulkan backend configured for {gpu.Name}", true)
            : new(false, "Vulkan", "No NVIDIA or AMD graphics card with 2 GB or more was found — using CPU", false);
    }

    public void Apply(NativeLibraryConfig config, NativeLibraryConfig vision)
    {
        // LLamaSharp only looks for its Vulkan build when the "vulkaninfo" tool is installed. The card and the
        // loader are checked above instead, and the libraries are loaded from their folder in VulkanLibraries.
        if (Vulkan)
            VulkanLibraries.Use(config, vision);
        else if (OperatingSystem.IsLinux() && RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal))
        {
            // LLamaSharp only takes its musl build when the system calls itself "alpine"; a packaged app says "linux-musl-x64".
            string native = Path.Combine(AppContext.BaseDirectory, "runtimes", "linux-musl-x64", "native", VulkanLibraries.ProcessorLevel);
            config.WithLibrary(Path.Combine(native, "libllama.so"));
            vision.WithLibrary(Path.Combine(native, "libmtmd.so"));
        }
        else
        {
            config.WithVulkan(false);
            vision.WithVulkan(false);
        }
    }
}
