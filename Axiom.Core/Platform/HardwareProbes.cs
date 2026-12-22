using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Malx_AI;

namespace Axiom.Core.Platform;

/// <summary>One graphics card as Linux shows it.</summary>
public sealed record GpuInfo(int Vendor, string Name, long TotalBytes, long FreeBytes)
{
    public const int Nvidia = 0x10de, Amd = 0x1002, Intel = 0x8086;
}

/// <summary>
/// What the computer is made of, without root and without ever failing: a missing file or tool only means less is known.
/// Linux reads /proc and /sys and asks nvidia-smi and lspci when they are there; macOS asks sysctl.
/// </summary>
public static class HardwareProbes
{
    /// <summary>A card with less memory than this holds no useful part of a model.</summary>
    private const long MinimumUsefulVramBytes = 2L * 1024 * 1024 * 1024;

    private static readonly Lazy<string> ProcessorNameValue = new(ReadProcessorName);
    public static string ProcessorName => ProcessorNameValue.Value;

    public static int PhysicalCores()
    {
        int cores = OperatingSystem.IsMacOS()
            ? (int)Number(Run("/usr/sbin/sysctl", "-n hw.perflevel0.physicalcpu") is { Length: > 0 } fast ? fast : Run("/usr/sbin/sysctl", "-n hw.physicalcpu"))
            : ParsePhysicalCores(Read("/proc/cpuinfo"));
        int logical = Environment.ProcessorCount;
        // A container or taskset may allow fewer threads than the processor has cores.
        return cores > 0 ? Math.Min(cores, logical) : logical >= 8 ? logical / 2 : Math.Max(1, logical - 1);
    }

    internal static int ParsePhysicalCores(string cpuinfo)
    {
        var cores = new HashSet<(string, string)>();
        string package = "0";
        foreach (string line in cpuinfo.Split('\n'))
        {
            string[] parts = line.Split(':', 2);
            if (parts.Length != 2)
                continue;
            if (parts[0].Trim() == "physical id")
                package = parts[1].Trim();
            else if (parts[0].Trim() == "core id")
                cores.Add((package, parts[1].Trim()));
        }
        return cores.Count;
    }

    internal static string ParseProcessorName(string cpuinfo)
    {
        foreach (string key in new[] { "model name", "Model", "Hardware" })
            foreach (string line in cpuinfo.Split('\n'))
                if (line.Split(':', 2) is [var name, var value] && name.Trim() == key && value.Trim().Length > 0)
                    return value.Trim();
        return string.Empty;
    }

    private static string ReadProcessorName()
    {
        string name = OperatingSystem.IsMacOS()
            ? Run("/usr/sbin/sysctl", "-n machdep.cpu.brand_string").Trim()
            : ParseProcessorName(Read("/proc/cpuinfo"));
        return name.Length > 0 ? name : RuntimeInformation.ProcessArchitecture + " processor";
    }

    // ── Graphics ───────────────────────────────────────────────────────────

    public static IReadOnlyList<GpuInfo> LinuxGpus(string drm = "/sys/class/drm", Func<string, string, string>? run = null)
    {
        run ??= Run;
        var gpus = new List<GpuInfo>();
        foreach (string line in run("nvidia-smi", "--query-gpu=name,memory.total,memory.free --format=csv,noheader,nounits").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (ParseNvidiaSmi(line) is { } card)
                gpus.Add(card);
        bool nvidiaListed = gpus.Count > 0;

        string[] cards;
        try
        {
            cards = Directory.GetDirectories(drm, "card*").Where(path => Path.GetFileName(path)[4..].All(char.IsDigit)).Order().ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return gpus;
        }
        foreach (string card in cards)
        {
            string device = Path.Combine(card, "device");
            if (!TryHex(Read(Path.Combine(device, "vendor")), out int vendor) || (vendor == GpuInfo.Nvidia && nvidiaListed))
                continue;
            long total = Number(Read(Path.Combine(device, "mem_info_vram_total")));
            long used = Number(Read(Path.Combine(device, "mem_info_vram_used")));
            string slot = Read(Path.Combine(device, "uevent")).Split('\n').FirstOrDefault(line => line.StartsWith("PCI_SLOT_NAME=", StringComparison.Ordinal))?[14..].Trim() ?? string.Empty;
            string name = slot.Length > 0 ? ParseLspci(run("lspci", "-mm -s " + slot)) : string.Empty;
            if (name.Length == 0)
                name = vendor switch { GpuInfo.Nvidia => "NVIDIA graphics card", GpuInfo.Amd => "AMD graphics card", GpuInfo.Intel => "Intel graphics", _ => "Graphics card" };
            else
                name = vendor switch { GpuInfo.Nvidia => "NVIDIA ", GpuInfo.Amd => "AMD ", GpuInfo.Intel => "Intel ", _ => "" } + name;
            gpus.Add(new GpuInfo(vendor, name, total, Math.Max(0, total - used)));
        }
        return gpus;
    }

    internal static GpuInfo? ParseNvidiaSmi(string line)
    {
        string[] parts = line.Split(',');
        if (parts.Length < 3 || !long.TryParse(parts[^2].Trim(), out long total) || !long.TryParse(parts[^1].Trim(), out long free))
            return null;
        string name = string.Join(',', parts[..^2]).Trim();
        return new GpuInfo(GpuInfo.Nvidia, name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase) ? name : "NVIDIA " + name, total * 1024 * 1024, free * 1024 * 1024);
    }

    /// <summary>The device name from one "lspci -mm" line: slot "class" "vendor" "device" ...</summary>
    internal static string ParseLspci(string output)
    {
        string[] quoted = output.Split('"');
        if (quoted.Length < 6)
            return string.Empty;
        string device = quoted[5].Trim();
        // "Navi 31 [Radeon RX 7900 XTX]": the name in brackets is the one people know.
        int open = device.LastIndexOf('['), close = device.LastIndexOf(']');
        return open >= 0 && close > open ? device[(open + 1)..close] : device;
    }

    /// <summary>The Linux card to run on, or null when none can help: only NVIDIA and AMD cards with memory of their own.</summary>
    public static GpuInfo? UsableGpu(IReadOnlyList<GpuInfo> gpus) => gpus
        .Where(gpu => gpu.Vendor is GpuInfo.Nvidia or GpuInfo.Amd && gpu.TotalBytes >= MinimumUsefulVramBytes)
        .OrderByDescending(gpu => gpu.TotalBytes)
        .FirstOrDefault();

    public static bool VulkanInstalled() => NativeLibrary.TryLoad("libvulkan.so.1", out _); // Stays loaded, like every native library here.

    /// <summary>The share of an Apple silicon Mac's memory that Metal lets the graphics part use.</summary>
    internal static long MetalMemoryBytes(long ramBytes) => ramBytes > 36L * 1024 * 1024 * 1024 ? ramBytes / 4 * 3 : ramBytes / 3 * 2;

    /// <summary>The graphics hardware in the form the shared Windows planner reads.</summary>
    public static HardwareProfile GraphicsProfile()
    {
        var profile = new HardwareProfile { PrimaryGpuName = "Unknown", HasUsableGpu = false };
        if (OperatingSystem.IsMacOS())
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
                return profile;
            long ram = Number(Run("/usr/sbin/sysctl", "-n hw.memsize"));
            profile.PrimaryGpuName = ProcessorName + " (Metal)";
            profile.TotalVramBytes = MetalMemoryBytes(ram > 0 ? ram : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
            profile.UnifiedMemory = true;
            profile.HasUsableGpu = true;
            return profile;
        }

        IReadOnlyList<GpuInfo> gpus = LinuxGpus();
        GpuInfo? usable = UsableGpu(gpus);
        GpuInfo? shown = usable ?? gpus.FirstOrDefault();
        profile.HasNvidiaGpu = gpus.Any(gpu => gpu.Vendor == GpuInfo.Nvidia);
        profile.HasAmdGpu = gpus.Any(gpu => gpu.Vendor == GpuInfo.Amd);
        profile.PrimaryGpuName = shown?.Name ?? "Unknown";
        profile.TotalVramBytes = shown?.TotalBytes ?? 0;
        profile.HasUsableGpu = usable != null && VulkanInstalled();
        return profile;
    }

    public static long FreeGraphicsMemoryBytes()
    {
        if (OperatingSystem.IsMacOS())
            return GraphicsProfile().TotalVramBytes;
        return UsableGpu(LinuxGpus())?.FreeBytes ?? 0;
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private static string Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static long Number(string text) => long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : 0;

    private static bool TryHex(string text, out int value)
    {
        text = text.Trim();
        return int.TryParse(text.StartsWith("0x", StringComparison.Ordinal) ? text[2..] : text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>The system's own ID for this computer. Only a one-way hash of it may leave the computer (AxiomTrialDevice).</summary>
    public static string? MachineId()
    {
        if (OperatingSystem.IsMacOS())
            return System.Text.RegularExpressions.Regex.Match(Run("/usr/sbin/ioreg", "-rd1 -c IOPlatformExpertDevice"), "\"IOPlatformUUID\" = \"([^\"]+)\"") is { Success: true } id
                ? id.Groups[1].Value : null;
        foreach (string file in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            try
            {
                if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: 32 } value)
                    return value;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>A tool's output, or nothing when it is missing, fails or takes more than three seconds.</summary>
    internal static string Run(string file, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (process == null)
                return string.Empty;
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000) || !output.Wait(1000))
            {
                process.Kill(entireProcessTree: true);
                return string.Empty;
            }
            return process.ExitCode == 0 ? output.Result : string.Empty;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException)
        {
            return string.Empty;
        }
    }
}
