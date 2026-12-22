namespace Malx_AI.ComputerUse;

/// <summary>The Linux and macOS names of what the Windows phrases describe: they add to the shared safety gate.</summary>
internal static partial class ComputerUseSafety
{
    private static readonly string[] UnixHighRiskPhrases =
    [
        "rm -fr", "dd if=", "diskutil erase", "diskutil partition", "shred -", "chmod -r", "chown -r", "poweroff", "reboot", "userdel",
        "security delete-", "secret-tool",
    ];

    private static readonly string[] UnixElevatedPhrases =
    [
        "sudo ", "pkexec", "doas ", "systemctl", "launchctl", "csrutil", "spctl", "gsettings set", "defaults write", "crontab",
        "kill -9", "pkill", "killall", "xkill", "administrator password", "authentication required",
    ];

    static partial void PlatformRisk(string haystack, ref bool highRisk, ref bool elevated)
    {
        highRisk |= UnixHighRiskPhrases.Any(phrase => haystack.Contains(phrase, StringComparison.Ordinal));
        elevated |= UnixElevatedPhrases.Any(phrase => haystack.Contains(phrase, StringComparison.Ordinal));
    }
}
