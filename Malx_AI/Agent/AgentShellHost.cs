using System;
using System.Diagnostics;

namespace Malx_AI.Agent
{
    /// <summary>The seam between the shared agent and the Linux and macOS shell in Axiom.Core. Windows never uses it.</summary>
    internal static class AgentShellHost
    {
        /// <summary>THE SWITCH. While it is false no agent command runs on Linux or macOS. Only tests set it.</summary>
        internal static bool PosixCommandsEnabled { get; set; }

        internal static IPosixShell? Posix { get; set; }

        internal static bool CanRunPosix => PosixCommandsEnabled && Posix != null;

        internal const string OffReason = "Commands are turned off on this system: Axiom cannot yet check that they stay inside the project folder.";

        internal static string ShellName => Posix?.ShellName ?? "bash";

        internal static string SystemName => OperatingSystem.IsMacOS() ? "macOS" : "Linux";

        internal static string ForSystem(string windows, string posix) => OperatingSystem.IsWindows() ? windows : posix;
    }

    internal interface IPosixShell
    {
        string ShellName { get; }

        /// <summary>A variable as commands will see it, for the text check.</summary>
        string? Variable(string name);

        /// <summary>Prepares one command. Throws, with a message for the model, when it cannot be confined.</summary>
        PosixRun Prepare(string command, AgentScope scope, string workingDirectory);
    }

    /// <summary>One prepared command. Dispose after it has ended.</summary>
    internal abstract class PosixRun(ProcessStartInfo startInfo) : IDisposable
    {
        public ProcessStartInfo StartInfo { get; } = startInfo;

        /// <summary>Ends the command and everything it started.</summary>
        public abstract void Kill(Process process);

        public abstract void Dispose();
    }
}
