using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using LLama.Native;

namespace Axiom.Core.Local;

/// <summary>
/// The Vulkan build of llama.cpp has no processor part of its own, so that one comes from the CPU build for this
/// processor. Loading them in dependency order lets the system's loader find each by name. They stay loaded.
/// </summary>
internal static class VulkanLibraries
{
    /// <summary>The folder of the CPU build made for this processor.</summary>
    public static string ProcessorLevel => Avx512F.IsSupported ? "avx512" : Avx2.IsSupported ? "avx2" : Avx.IsSupported ? "avx" : "noavx";

    /// <summary>Every Linux build of llama.cpp that comes with LLamaSharp uses AVX, also the one called "noavx"; without it the app would be killed.</summary>
    public static bool ProcessorCanRunModels =>
        !OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 || Avx.IsSupported;

    public static void Use(NativeLibraryConfig config, NativeLibraryConfig vision)
    {
        string native = Path.Combine(AppContext.BaseDirectory, "runtimes", "linux-x64", "native");
        string vulkan = Path.Combine(native, "vulkan");
        foreach (string library in new[]
        {
            Path.Combine(vulkan, "libggml-base.so"),
            Path.Combine(native, ProcessorLevel, "libggml-cpu.so"),
            Path.Combine(vulkan, "libggml-vulkan.so"),
            Path.Combine(vulkan, "libggml.so"),
        })
            NativeLibrary.Load(library);
        config.WithLibrary(Path.Combine(vulkan, "libllama.so"));
        vision.WithLibrary(Path.Combine(vulkan, "libmtmd.so"));
    }
}
