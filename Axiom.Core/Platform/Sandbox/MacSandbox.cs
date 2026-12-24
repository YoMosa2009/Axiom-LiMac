using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Malx_AI.Agent;

namespace Axiom.Core.Platform.Sandbox;

/// <summary>The sandbox-exec profile, and finding the processes that carry it.</summary>
internal static unsafe class MacSandbox
{
    public const string Tool = "/usr/bin/sandbox-exec";

    public static string Profile(SandboxPolicy policy)
    {
        static string Under(IEnumerable<string> paths) => string.Join(' ', paths.Select(p => $"(subpath {Quote(p)})"));

        var profile = new StringBuilder("""
            (version 1)
            (deny default)
            (allow process-exec process-fork)
            (allow signal (target same-sandbox))
            (allow process-info* (target same-sandbox))
            (allow sysctl-read ipc-posix-sem ipc-posix-shm* system-socket)
            (deny sysctl-read (sysctl-name-prefix "kern.procargs"))
            (allow file-read-metadata)
            (allow file-read* (literal "/") (subpath "/usr") (subpath "/bin") (subpath "/sbin") (subpath "/System") (subpath "/Library")
              (subpath "/Applications") (subpath "/opt") (subpath "/dev") (subpath "/private/etc") (subpath "/private/var/db") (subpath "/private/var/select"))
            (deny file-read* (subpath "/Library/Keychains"))
            (allow file-write-data file-ioctl (literal "/dev/null") (literal "/dev/zero") (literal "/dev/dtracehelper") (regex #"^/dev/fd/"))
            (allow mach-lookup (global-name "com.apple.system.logger") (global-name "com.apple.system.notification_center")
              (global-name "com.apple.system.opendirectoryd.libinfo") (global-name "com.apple.system.opendirectoryd.membership")
              (global-name "com.apple.SystemConfiguration.configd") (global-name "com.apple.trustd") (global-name "com.apple.trustd.agent"))
            (allow network-outbound (remote ip) (remote unix-socket (path-literal "/private/var/run/mDNSResponder")))
            (allow network-bind network-inbound (local ip))

            """);
        // .NET keeps its named locks in /private/tmp/.dotnet whatever TMPDIR says.
        string[] write = [.. policy.Write, "/private/tmp/.dotnet"];
        profile.AppendLine($"(allow file-read* file-write* {Under(write)})");
        // Unix sockets only inside those folders: Docker, ssh-agent and other services stay out of reach.
        foreach (string path in write)
        {
            profile.AppendLine($"(allow network-outbound (remote unix-socket (subpath {Quote(path)})))");
            profile.AppendLine($"(allow network-bind network-inbound (local unix-socket (subpath {Quote(path)})))");
        }
        if (policy.Read.Count > 0)
            profile.AppendLine($"(allow file-read* {Under(policy.Read)})");
        // The last rule wins: Axiom's keys and chats stay shut, except the files the user handed over.
        profile.AppendLine($"(deny file-read* file-write* (subpath {Quote(policy.Data)}))");
        string[] own = [.. policy.Read.Where(p => AgentScope.Within(policy.Data, p))];
        if (own.Length > 0)
            profile.AppendLine($"(allow file-read* {Under(own)})");
        // No keychain: /usr/bin/security and git's keychain helper have nothing to talk to.
        profile.AppendLine("(deny mach-lookup (global-name \"com.apple.SecurityServer\") (global-name \"com.apple.securityd\") (global-name \"com.apple.securityd.xpc\"))");
        // The folders themselves stay: one swapped for a link would hand its target to the next command.
        profile.AppendLine($"(deny file-write-unlink {string.Join(' ', write.Select(p => $"(literal {Quote(p)})"))})");
        return profile.ToString();
    }

    internal static string Quote(string path) => path.Any(char.IsControl)
        ? throw new InvalidOperationException("The command did not run: a folder name contains a control character.")
        : "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Makes macOS add this name to the user's own temporary and cache folders, which many tools use whatever TMPDIR says.</summary>
    public const string PrivateFoldersVariable = "DIRHELPER_USER_DIR_SUFFIX";

    /// <summary>One command's own part of those folders, made here; the rest of them belongs to the user's other apps.</summary>
    public static string[] PrivateFolders(string name)
    {
        if (!OperatingSystem.IsMacOS())
            return [];
        var made = new List<string>();
        byte* buffer = stackalloc byte[1024];
        foreach (int which in new[] { 65537, 65538 }) // _CS_DARWIN_USER_TEMP_DIR, _CS_DARWIN_USER_CACHE_DIR
        {
            nuint length = ((delegate* unmanaged<int, byte*, nuint, nuint>)NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "confstr"))(which, buffer, 1024);
            if (length is 0 or > 1024)
                continue;
            string folder = Path.Combine(AgentScope.RealPath(Marshal.PtrToStringUTF8((nint)buffer)!), name);
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            made.Add(folder);
        }
        return [.. made];
    }

    /// <summary>
    /// Kills every process in one command's sandbox, also those that left its process group. Only that sandbox may write
    /// <paramref name="inside"/> and may not write <paramref name="outside"/>. Both must exist. Whatever ran before
    /// <paramref name="since"/>, when the sandbox was made, is never touched.
    /// </summary>
    public static void KillAll(string inside, string outside, DateTime since)
    {
        const int stop = 17, kill = 9;
        for (int round = 0; round < 5; round++)
        {
            // All are halted first. Killed one by one, a shell whose "sleep" ended first would run its next command.
            var halted = new HashSet<int>();
            for (int look = 0; look < 20; look++)
            {
                List<int> more = Carrying(inside, outside, since).Where(process => !halted.Contains(process)).ToList();
                if (more.Count == 0)
                    break;
                foreach (int process in more)
                {
                    _ = Libc.Kill(process, stop);
                    halted.Add(process);
                    if (Ended.Count < 500)
                        Ended.Enqueue($"{DateTime.UtcNow:HH:mm:ss} {process} {Name(process)}");
                }
            }
            if (halted.Count == 0)
                return;
            foreach (int process in halted)
                _ = Libc.Kill(process, kill);
        }
    }

    /// <summary>
    /// The processes in that sandbox. None at all when the system's answers about Axiom itself, which has no sandbox, are
    /// not what they must be: a wrong answer here would otherwise pick every process of the user.
    /// </summary>
    internal static List<int> Carrying(string inside, string outside, DateTime since)
    {
        int self = Environment.ProcessId;
        if (!Path.Exists(inside) || !Path.Exists(outside) || IsConfined(self) || !MayWrite(self, inside) || !MayWrite(self, outside))
            return [];
        var found = new List<int>();
        foreach (Process process in Process.GetProcesses())
            using (process)
                if (process.Id > 1 && process.Id != self && IsConfined(process.Id) && MayWrite(process.Id, inside) && !MayWrite(process.Id, outside))
                {
                    if (StartedSince(process, since))
                        found.Add(process.Id);
                    else
                        Interlocked.Increment(ref Spared);
                }
        return found;
    }

    /// <summary>How often the system named a process that is older than the sandbox. For the tests: it must stay 0.</summary>
    internal static int Spared;

    /// <summary>What was ended, by time, number and name. For the tests.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentQueue<string> Ended = new();

    private static string Name(int id)
    {
        try { using var process = Process.GetProcessById(id); return process.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return "gone"; }
    }

    private static bool StartedSince(Process process, DateTime since)
    {
        // The system counts in its own clock, hence the two seconds. No answer: gone, or not the user's.
        try { return process.StartTime.ToUniversalTime() >= since.AddSeconds(-2); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }

    /// <summary>Whether the process has any sandbox. 1 is yes; 0 is no and -1 an error, such as a process that has gone.</summary>
    internal static bool IsConfined(int process)
    {
        nint check = NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "sandbox_check");
        return 1 == ((delegate* unmanaged<int, nint, int, int>)check)(process, 0, 0);
    }

    internal static bool MayWrite(int process, string path)
    {
        nint check = NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "sandbox_check");
        nint operation = Marshal.StringToCoTaskMemUTF8("file-write-data"), file = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            // sandbox_check(pid, operation, SANDBOX_FILTER_PATH, ...) is variadic. Apple's arm64 puts variadic arguments
            // on the stack, so five fillers use up the registers; on x64 they travel like any other.
            return 0 == (RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? ((delegate* unmanaged<int, nint, int, nint, nint, nint, nint, nint, nint, int>)check)(process, operation, 1, 0, 0, 0, 0, 0, file)
                : ((delegate* unmanaged<int, nint, int, nint, int>)check)(process, operation, 1, file));
        }
        finally
        {
            Marshal.FreeCoTaskMem(operation);
            Marshal.FreeCoTaskMem(file);
        }
    }
}
