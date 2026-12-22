using Axiom.Core.Local;
using Axiom.Core.Platform;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class HardwareTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Fact]
    public void CountsCoresNotThreadsAcrossProcessors()
    {
        string cpuinfo = string.Join("\n\n", new[] { (0, 0), (0, 1), (0, 0), (0, 1), (1, 0), (1, 1) }
            .Select(core => $"processor\t: 0\nmodel name\t: Test CPU 3000\nphysical id\t: {core.Item1}\ncore id\t\t: {core.Item2}"));
        Assert.Equal(4, HardwareProbes.ParsePhysicalCores(cpuinfo));
        Assert.Equal("Test CPU 3000", HardwareProbes.ParseProcessorName(cpuinfo));
        Assert.Equal(0, HardwareProbes.ParsePhysicalCores(string.Empty)); // as on many ARM boards
    }

    [Fact]
    public void ReadsNvidiaSmiAndLspciLines()
    {
        var card = HardwareProbes.ParseNvidiaSmi("GeForce RTX 3060, 12288, 11000")!;
        Assert.Equal(("NVIDIA GeForce RTX 3060", 12 * GiB, 11000L * 1024 * 1024), (card.Name, card.TotalBytes, card.FreeBytes));
        Assert.Null(HardwareProbes.ParseNvidiaSmi("NVIDIA-SMI has failed because it could not communicate with the driver."));
        Assert.Equal("Radeon RX 7900 XTX", HardwareProbes.ParseLspci(
            "03:00.0 \"VGA compatible controller\" \"Advanced Micro Devices, Inc. [AMD/ATI]\" \"Navi 31 [Radeon RX 7900 XTX]\" -r c8"));
        Assert.Equal(string.Empty, HardwareProbes.ParseLspci(string.Empty));
    }

    [Fact]
    public void ReadsCardsFromSysfsAndUsesOnlyOnesThatCanHoldAModel()
    {
        string drm = TestSetup.NewFolder();
        void Card(string name, string vendor, long total, long used)
        {
            string device = Directory.CreateDirectory(Path.Combine(drm, name, "device")).FullName;
            File.WriteAllText(Path.Combine(device, "vendor"), vendor + "\n");
            File.WriteAllText(Path.Combine(device, "mem_info_vram_total"), total + "\n");
            File.WriteAllText(Path.Combine(device, "mem_info_vram_used"), used + "\n");
        }
        Card("card0", "0x8086", 0, 0);
        Card("card1", "0x1002", 16 * GiB, GiB);
        Directory.CreateDirectory(Path.Combine(drm, "card1-DP-1")); // a screen connector, not a card

        var gpus = HardwareProbes.LinuxGpus(drm, (_, _) => string.Empty); // neither tool installed
        Assert.Equal(["Intel graphics", "AMD graphics card"], gpus.Select(gpu => gpu.Name));
        var usable = HardwareProbes.UsableGpu(gpus)!;
        Assert.Equal((GpuInfo.Amd, 15 * GiB), (usable.Vendor, usable.FreeBytes));
        Assert.Null(HardwareProbes.UsableGpu([gpus[0], new GpuInfo(GpuInfo.Nvidia, "old", GiB, GiB)]));
        Assert.Empty(HardwareProbes.LinuxGpus(Path.Combine(drm, "missing"), (_, _) => string.Empty));
    }

    [Fact]
    public void MetalGetsAShareOfUnifiedMemory()
    {
        Assert.Equal(16 * GiB / 3 * 2, HardwareProbes.MetalMemoryBytes(16 * GiB));
        Assert.Equal(64 * GiB / 4 * 3, HardwareProbes.MetalMemoryBytes(64 * GiB));
    }

    [Fact]
    public void AMissingToolGivesNothing() => Assert.Equal(string.Empty, HardwareProbes.Run("axiom-no-such-tool", "--version"));

    [Fact]
    public void TheGraphicsCardIsNeverChosenWithoutOne() =>
        Assert.Equal(InferenceComputeMode.CpuOnly, LocalModelHost.ResolveProcessingMode("gpu", new HardwareProfile { HasUsableGpu = false }));
}
