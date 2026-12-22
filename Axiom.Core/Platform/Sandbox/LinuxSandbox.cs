using System.Runtime.InteropServices;
using Malx_AI.Agent;

namespace Axiom.Core.Platform.Sandbox;

/// <summary>
/// Confines the calling thread, which then execve's the shell. Runs only in the short-lived helper, already inside new
/// user, mount, PID and IPC namespaces made by unshare. Two walls: the mounts (everything read-only, private folders
/// and sockets out of sight; this also stops chmod and chown, which Landlock does not) and Landlock. Every failure
/// throws, and then nothing runs.
/// </summary>
internal static unsafe class LinuxSandbox
{
    private const nint CreateRuleset = 444, AddRule = 445, RestrictSelf = 446, MountSetattr = 442, CloseRange = 436;
    private const ulong NoSuid = 2, NoDev = 4, NoExec = 8, Bind = 4096, Recurse = 16384, Private = 1 << 18;
    private const ulong Execute = 1, WriteFile = 2, ReadFile = 4, ReadDir = 8, Truncate = 1 << 14, IoctlDev = 1 << 15, ResolveUnix = 1 << 16;
    private const ulong ReadOnly = Execute | ReadFile | ReadDir;

    public const int MinimumAbi = 3; // the first that covers truncate

    private static readonly string[] SystemFolders =
        ["/usr", "/bin", "/sbin", "/lib", "/lib32", "/lib64", "/libx32", "/etc", "/opt", "/nix", "/snap", "/proc", "/sys", "/var/lib/dpkg"];

    private static readonly string[] Devices = ["/dev/null", "/dev/zero", "/dev/full", "/dev/random", "/dev/urandom"];

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PathRule { public ulong Access; public int Folder; }

    public static int LandlockAbi() => (int)Libc.Syscall(CreateRuleset, 0, 0, 1);

    /// <param name="app">Folders this helper itself still loads files from. They stay visible but get no read rule.</param>
    public static void Restrict(IReadOnlyList<string> write, IReadOnlyList<string> read, IReadOnlyList<string> app, string home, string data)
    {
        int abi = LandlockAbi();
        if (abi < MinimumAbi)
            throw new InvalidOperationException($"this kernel's Landlock is too old or off (version {Math.Max(abi, 0)}, {MinimumAbi} needed).");
        // Before version 6, sockets without a path cannot be fenced; a command could reach the desktop through them.
        if (abi < 6 && File.ReadLines("/proc/net/unix").Any(l => l.Contains(" @", StringComparison.Ordinal)
            && (l.Contains("dbus", StringComparison.Ordinal) || l.Contains("X11", StringComparison.Ordinal))))
            throw new InvalidOperationException("this kernel cannot keep a command away from the desktop's D-Bus or X11 socket.");

        Mounts(write, read, app, home, data);

        // Nothing left to regain: without this the shell of a root user would get every capability back on exec,
        // enough to make the read-only mounts writable again.
        for (int capability = 0; capability < 64 && Libc.Prctl(24, capability) == 0; capability++) { } // PR_CAPBSET_DROP
        Span<byte> header = stackalloc byte[8], none = stackalloc byte[24];
        none.Clear();
        MemoryMarshal.Write(header, 0x20080522u);
        MemoryMarshal.Write(header[4..], 0);
        fixed (byte* h = header, n = none)
            Libc.Check(Libc.Capset(h, n), "dropping capabilities");
        Libc.Check(Libc.Prctl(47, 4), "clearing ambient capabilities"); // PR_CAP_AMBIENT, CLEAR_ALL
        Libc.Check(Libc.Prctl(38, 1), "no_new_privs");
        Libc.Check((int)Libc.Syscall(CloseRange, 3, -1, 4), "closing inherited files"); // on exec, all but the three streams
        Landlock(abi, write, read);
    }

    private static void Mounts(IReadOnlyList<string> write, IReadOnlyList<string> read, IReadOnlyList<string> app, string home, string data)
    {
        string cwd = Environment.CurrentDirectory;
        // Handles taken before anything is covered, to bring the allowed places back afterwards.
        var keep = write.Concat(read).Concat(app).Select(p => p.TrimEnd('/')).Distinct().Where(Path.Exists)
            .OrderBy(p => p.Length).Select(p => (Path: p, Handle: Libc.Open(p), Folder: Directory.Exists(p))).ToList();

        Libc.Mount(null, "/", null, Recurse | Private);
        SetReadOnly("/", true, recursive: true);

        // Emptied: sockets and other programs' files live here (D-Bus, the keyring, ssh-agent, docker, X11, Wayland),
        // and everything private in the home and data folders. Shortest path first, so that what is allowed back
        // inside an emptied folder comes after it, and a private folder inside an allowed one is emptied again.
        var empty = new[] { "/run", "/var/run", "/tmp", "/var/tmp", "/dev/shm", home, data }.Select(AgentScope.RealPath).Distinct().ToList();
        foreach (var (path, item) in empty.Select(p => (Path: p, Item: (int?)null)).Concat(keep.Select((k, n) => (Path: k.Path, Item: (int?)n)))
            .OrderBy(step => step.Path.Length).ThenBy(step => step.Item.HasValue))
        {
            if (item is { } index)
                Restore(keep[index]);
            else if (Directory.Exists(path))
                Libc.Mount("tmpfs", path, "tmpfs", NoSuid | NoDev, "mode=0755");
        }
        CoverSockets();
        foreach (string path in write)
            SetReadOnly(path, false, recursive: false);

        Libc.Mount("proc", "/proc", "proc", NoSuid | NoDev | NoExec); // only this namespace's processes
        Libc.Check(Libc.Chdir(cwd), "entering the working folder");

        void Restore((string Path, int Handle, bool Folder) item)
        {
            string source = item.Path;
            if (empty.Any(e => AgentScope.Within(e, item.Path)))
            {
                if (item.Folder)
                    Directory.CreateDirectory(item.Path);
                else if (!File.Exists(item.Path))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Path)!);
                    File.Create(item.Path).Dispose();
                }
                source = "/proc/self/fd/" + item.Handle;
            }
            else if (!write.Contains(item.Path))
                return;
            Libc.Mount(source, item.Path, null, Bind | Recurse);
        }
    }

    /// <summary>
    /// Puts /dev/null over every socket file some program is listening on, wherever it is. Docker, LXD, a database or an
    /// agent may keep theirs outside the emptied folders, and before Landlock version 9 nothing else stops a connect.
    /// </summary>
    private static void CoverSockets()
    {
        // Columns: Num RefCount Protocol Flags Type St Inode Path. A path may contain spaces.
        foreach (string path in File.ReadLines("/proc/net/unix").Skip(1)
            .Select(line => line.Split(' ', 8, StringSplitOptions.RemoveEmptyEntries))
            .Where(columns => columns.Length == 8 && columns[7].StartsWith('/'))
            .Select(columns => columns[7]).Distinct().Where(File.Exists).ToList())
        {
            try { Libc.Mount("/dev/null", path, null, Bind); }
            catch (InvalidOperationException) when (!File.Exists(path)) { } // gone meanwhile
        }
    }

    private static void SetReadOnly(string path, bool on, bool recursive)
    {
        ulong* attributes = stackalloc ulong[4] { on ? 1ul : 0, on ? 0 : 1ul, 0, 0 }; // set, clear: MOUNT_ATTR_RDONLY
        nint name = Marshal.StringToCoTaskMemUTF8(path);
        Libc.Check((int)Libc.Syscall(MountSetattr, -100, name, recursive ? 0x8000 : 0, (nint)attributes, 32), "making " + path + (on ? " read-only" : " writable"));
    }

    private static void Landlock(int abi, IReadOnlyList<string> write, IReadOnlyList<string> read)
    {
        ulong all = abi >= 9 ? 0x1FFFFul : abi >= 5 ? 0xFFFFul : 0x7FFFul;
        ulong* attributes = stackalloc ulong[3] { all, 0, abi >= 6 ? 3ul : 0 }; // files; no network rules; signals and abstract sockets
        int ruleset = (int)Libc.Syscall(CreateRuleset, (nint)attributes, 24, 0);
        Libc.Check(ruleset, "creating the Landlock rules");

        foreach (string path in SystemFolders.Concat(read))
            Allow(path, ReadOnly);
        Allow("/dev", ReadDir);
        foreach (string path in Devices)
            Allow(path, ReadFile | WriteFile | Truncate | IoctlDev);
        // /tmp and /dev/shm are the empty private ones by now; .NET and others insist on them.
        foreach (string path in write.Append("/tmp").Append("/dev/shm"))
            Allow(path, all);
        Libc.Check((int)Libc.Syscall(RestrictSelf, ruleset, 0), "Landlock");

        void Allow(string path, ulong access)
        {
            if (!Path.Exists(path))
                return;
            if (!Directory.Exists(path))
                access &= Execute | WriteFile | ReadFile | Truncate | IoctlDev | ResolveUnix;
            var rule = new PathRule { Access = access & all, Folder = Libc.Open(path) };
            Libc.Check((int)Libc.Syscall(AddRule, ruleset, 1, (nint)(&rule), 0), "a Landlock rule for " + path);
        }
    }
}
