using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Malx_AI.Agent
{
    /// <summary>
    /// How the file tools touch a folder scope on Linux and macOS. Checking a path and then opening it leaves a moment in
    /// which a background command can put a link in the way. So the path is resolved and checked once, and then walked
    /// one folder at a time without following any link: whatever changes meanwhile, the open fails instead of leading
    /// somewhere else. On Windows, and with whole-computer access, every method is the ordinary File call.
    /// </summary>
    internal static class ConfinedFiles
    {
        public static bool Needed(AgentScope scope) => !OperatingSystem.IsWindows() && !scope.EntireComputer;

        public static string ReadAllText(AgentScope scope, string path)
        {
            if (!Needed(scope))
                return File.ReadAllText(path);
            using var reader = new StreamReader(Read(scope, path), Encoding.UTF8);
            return reader.ReadToEnd();
        }

        public static string[] ReadAllLines(AgentScope scope, string path) =>
            Needed(scope) ? new List<string>(Lines(scope, path)).ToArray() : File.ReadAllLines(path);

        public static IEnumerable<string> ReadLines(AgentScope scope, string path) =>
            Needed(scope) ? Lines(scope, path) : File.ReadLines(path);

        public static byte[] ReadAllBytes(AgentScope scope, string path)
        {
            if (!Needed(scope))
                return File.ReadAllBytes(path);
            using FileStream stream = Read(scope, path);
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }

        public static long Length(AgentScope scope, string path)
        {
            if (!Needed(scope))
                return new FileInfo(path).Length;
            using FileStream stream = Read(scope, path);
            return stream.Length;
        }

        public static void WriteAllText(AgentScope scope, string path, string content)
        {
            if (!Needed(scope))
                File.WriteAllText(path, content, new UTF8Encoding(false));
            else
                Put(scope, path, new UTF8Encoding(false).GetBytes(content), append: false);
        }

        public static void AppendAllText(AgentScope scope, string path, string content)
        {
            if (!Needed(scope))
                File.AppendAllText(path, content, new UTF8Encoding(false));
            else
                Put(scope, path, new UTF8Encoding(false).GetBytes(content), append: true);
        }

        public static void WriteAllBytes(AgentScope scope, string path, byte[] bytes)
        {
            if (!Needed(scope))
                File.WriteAllBytes(path, bytes);
            else
                Put(scope, path, bytes, append: false);
        }

        private static void Put(AgentScope scope, string path, byte[] bytes, bool append)
        {
            using FileStream stream = Write(scope, path, append);
            stream.Write(bytes);
        }

        public static void CreateDirectory(AgentScope scope, string path)
        {
            if (!Needed(scope))
                Directory.CreateDirectory(path);
            else
                Native.OpenFolder(Resolve(scope, path, forRead: false), create: true).Dispose();
        }

        /// <summary>An existing regular file, opened for reading.</summary>
        public static FileStream Read(AgentScope scope, string path)
        {
            if (!Needed(scope))
                return File.OpenRead(path);
            var (folder, name) = Parent(Resolve(scope, path, forRead: true), create: false);
            using (folder)
                return Regular(Native.Open(folder, name, Native.ReadOnly), path, FileAccess.Read, sharedRefused: false);
        }

        /// <summary>
        /// A file opened for writing, made with its folders when missing, emptied unless <paramref name="append"/>.
        /// A file with a second name (a hard link) is refused: that name may be outside the project.
        /// </summary>
        public static FileStream Write(AgentScope scope, string path, bool append = false)
        {
            if (!Needed(scope))
                return new FileStream(path, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
            var (folder, name) = Parent(Resolve(scope, path, forRead: false), create: true);
            using (folder)
            {
                FileStream stream = Regular(Native.Open(folder, name, Native.WriteOrCreate), path, FileAccess.Write, sharedRefused: true);
                if (append)
                    stream.Seek(0, SeekOrigin.End);
                else
                    stream.SetLength(0); // only now that it is known to be the file that was meant
                return stream;
            }
        }

        public static void Delete(AgentScope scope, string path)
        {
            if (!Needed(scope))
            {
                File.Delete(path);
                return;
            }
            var (folder, name) = Parent(Resolve(scope, path, forRead: false), create: false);
            using (folder)
                Native.Remove(folder, name, isFolder: false);
        }

        /// <summary>Linux and macOS, folder scope: a folder's entries. A link is listed as a link and never entered.</summary>
        public static List<(string Name, bool IsFolder, bool IsLink)> List(AgentScope scope, string path)
        {
            using SafeFileHandle folder = Native.OpenFolder(Resolve(scope, path, forRead: true), create: false, forListing: true);
            return Native.Entries(folder);
        }

        /// <summary>
        /// Linux and macOS, folder scope: the files below <paramref name="root"/>, as Directory.EnumerateFiles finds them
        /// (hidden ones left out, 12 folders deep), except that no linked folder is entered.
        /// </summary>
        public static IEnumerable<string> Files(AgentScope scope, string root, string pattern, int depth = 12)
        {
            // "src/*.cs" means "*.cs" from src down, as it does for Directory.EnumerateFiles.
            if (pattern.LastIndexOf('/') is >= 0 and var slash)
            {
                root = Path.Combine(root, pattern[..(slash + 1)]);
                pattern = pattern[(slash + 1)..];
            }
            List<(string Name, bool IsFolder, bool IsLink)> entries;
            try { entries = List(scope, root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
            var folders = new List<string>();
            foreach (var (name, isFolder, _) in entries)
            {
                if (name.StartsWith('.'))
                    continue;
                if (isFolder)
                    folders.Add(Path.Combine(root, name));
                else if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, OperatingSystem.IsMacOS()))
                    yield return Path.Combine(root, name);
            }
            if (depth > 0)
                foreach (string folder in folders)
                    foreach (string file in Files(scope, folder, pattern, depth - 1))
                        yield return file;
        }

        /// <summary>Removes <paramref name="path"/> and the folders in it when there is no file anywhere inside.</summary>
        public static void RemoveEmptyFolders(AgentScope scope, string path)
        {
            if (HasFile(scope, path))
                return;
            foreach (var (name, _, _) in List(scope, path))
                RemoveEmptyFolders(scope, Path.Combine(path, name));
            var (folder, leaf) = Parent(Resolve(scope, path, forRead: false), create: false);
            using (folder)
                Native.Remove(folder, leaf, isFolder: true); // fails, as it should, when something is left
        }

        private static bool HasFile(AgentScope scope, string folder) =>
            List(scope, folder).Exists(e => !e.IsFolder || HasFile(scope, Path.Combine(folder, e.Name)));

        private static IEnumerable<string> Lines(AgentScope scope, string path)
        {
            using var reader = new StreamReader(Read(scope, path), Encoding.UTF8);
            while (reader.ReadLine() is { } line)
                yield return line;
        }

        private static string Resolve(AgentScope scope, string path, bool forRead)
        {
            string real = AgentScope.RealPath(path);
            return scope.CoversReal(real, forRead) ? real
                : throw new UnauthorizedAccessException($"'{path}' leads outside the folder this agent is scoped to ({scope.Describe()}).");
        }

        private static (SafeFileHandle Folder, string Name) Parent(string real, bool create)
        {
            string name = Path.GetFileName(real);
            if (name.Length == 0)
                throw new IOException($"'{real}' is not a file.");
            return (Native.OpenFolder(Path.GetDirectoryName(real)!, create), name);
        }

        private static FileStream Regular(SafeFileHandle file, string path, FileAccess access, bool sharedRefused)
        {
            try
            {
                var (mode, links) = Native.Status(file);
                if ((mode & 0xF000) != 0x8000)
                    throw new IOException($"'{path}' is not a regular file.");
                if (sharedRefused && links > 1)
                    throw new IOException($"'{path}' was not changed: the file has {links} names (hard links), and another one may be "
                        + "outside the project folder. Write to a new file name instead, or copy the file first.");
                return new FileStream(file, access);
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        /// <summary>The few system calls .NET does not offer: opening relative to a folder that is already open.</summary>
        private static class Native
        {
            private static readonly bool Mac = OperatingSystem.IsMacOS();
            private static readonly bool Arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;
            // The numbers differ per system, and on Linux also per processor.
            private static readonly int Create = Mac ? 0x200 : 0x40, NonBlocking = Mac ? 0x4 : 0x800, CloseOnExec = Mac ? 0x1000000 : 0x80000;
            private static readonly int NoFollow = Mac ? 0x100 : Arm ? 0x8000 : 0x20000, IsDirectory = Mac ? 0x100000 : Arm ? 0x4000 : 0x10000;
            private static readonly int PathOnly = Mac ? 0 : 0x200000;

            public static int ReadOnly => NoFollow | NonBlocking | CloseOnExec; // O_NONBLOCK: a pipe must not hang the app
            public static int WriteOrCreate => 1 | Create | NoFollow | NonBlocking | CloseOnExec;

            [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
            private delegate int OpenAt(int folder, byte[] name, int flags, int mode);

            // open and openat are variadic; Apple's arm64 puts such arguments on the stack, after five fillers here.
            [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
            private delegate int OpenAtApple(int folder, byte[] name, int flags, nint a, nint b, nint c, nint d, nint e, int mode);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
            private delegate int AtName(int folder, byte[] name, int flags);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
            private delegate nint StatX(nint number, int folder, byte[] name, int flags, uint mask, byte[] buffer);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
            private delegate int FStat(int file, byte[] buffer);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
            private delegate nint FdOpenDir(int folder);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
            private delegate nint ReadDir(nint listing);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int CloseDir(nint listing);

            private static T Get<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), name));

            // Intel Macs keep the current layouts under these names.
            private static string Wide(string name) => Mac && !Arm ? name + "$INODE64" : name;

            private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value + "\0");

            private static int TryOpen(int folder, string name, int flags) => Mac && Arm
                ? Get<OpenAtApple>("openat")(folder, Text(name), flags, 0, 0, 0, 0, 0, 0x1B6) // 0666, less the umask
                : Get<OpenAt>("openat")(folder, Text(name), flags, 0x1B6);

            private static IOException Failed(string name) =>
                new($"'{name}' could not be opened safely: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}. "
                    + "A link or folder may have changed while it was being opened.");

            private static SafeFileHandle Handle(int number) => new(number, ownsHandle: true);

            public static SafeFileHandle Open(SafeFileHandle folder, string name, int flags)
            {
                int file = TryOpen((int)folder.DangerousGetHandle(), name, flags);
                return file >= 0 ? Handle(file) : throw (Marshal.GetLastPInvokeError() == 2
                    ? new FileNotFoundException($"No such file: {name}") : Failed(name));
            }

            /// <summary>Walks from "/" to a resolved path, refusing every link, and creates missing folders on request.</summary>
            public static SafeFileHandle OpenFolder(string real, bool create, bool forListing = false)
            {
                int step = PathOnly | IsDirectory | NoFollow | CloseOnExec;
                SafeFileHandle folder = Handle(TryOpen(-100, "/", step)); // the folder argument is ignored for "/"
                try
                {
                    string[] names = real.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < names.Length; i++)
                    {
                        int here = (int)folder.DangerousGetHandle();
                        int flags = forListing && i == names.Length - 1 ? step & ~PathOnly : step;
                        int next = TryOpen(here, names[i], flags);
                        if (next < 0 && create && Marshal.GetLastPInvokeError() == 2)
                        {
                            Get<AtName>("mkdirat")(here, Text(names[i]), 0x1FF); // another writer may have made it first
                            next = TryOpen(here, names[i], flags);
                        }
                        if (next < 0)
                            throw Marshal.GetLastPInvokeError() == 2 ? new DirectoryNotFoundException($"No such folder: {real}") : Failed(real);
                        folder.Dispose();
                        folder = Handle(next);
                    }
                    return folder;
                }
                catch
                {
                    folder.Dispose();
                    throw;
                }
            }

            public static void Remove(SafeFileHandle folder, string name, bool isFolder)
            {
                if (Get<AtName>("unlinkat")((int)folder.DangerousGetHandle(), Text(name), isFolder ? Mac ? 0x80 : 0x200 : 0) != 0)
                    throw Failed(name);
            }

            /// <summary>Type and permissions, and how many names the file has.</summary>
            public static (int Mode, long Links) Status(SafeFileHandle file)
            {
                var buffer = new byte[256];
                int number = (int)file.DangerousGetHandle();
                // statx by number, as older C libraries lack it; AT_EMPTY_PATH: the open file itself.
                if ((Mac ? Get<FStat>(Wide("fstat"))(number, buffer)
                    : Get<StatX>("syscall")(Arm ? 291 : 332, number, Text(""), 0x1000, 0x7FF, buffer)) != 0)
                    throw Failed("the file");
                return Mac ? (BitConverter.ToUInt16(buffer, 4), BitConverter.ToUInt16(buffer, 6))
                    : (BitConverter.ToUInt16(buffer, 28), BitConverter.ToUInt32(buffer, 16));
            }

            public static List<(string Name, bool IsFolder, bool IsLink)> Entries(SafeFileHandle folder)
            {
                // closedir closes the number it was given, so it gets one of its own.
                int copy = TryOpen((int)folder.DangerousGetHandle(), ".", IsDirectory | CloseOnExec);
                nint listing = copy < 0 ? 0 : Get<FdOpenDir>(Wide("fdopendir"))(copy);
                if (listing == 0)
                    throw Failed("the folder");
                try
                {
                    var entries = new List<(string, bool, bool)>();
                    var read = Get<ReadDir>(Wide("readdir"));
                    for (nint entry = read(listing); entry != 0; entry = read(listing))
                    {
                        // struct dirent: the type and the name sit at different places on the two systems.
                        byte type = Marshal.ReadByte(entry, Mac ? 20 : 18);
                        string name = Marshal.PtrToStringUTF8(entry + (Mac ? 21 : 19))!;
                        if (name is "." or "..")
                            continue;
                        bool isFolder = type == 4;
                        if (type == 0) // a file system that does not say
                        {
                            int probe = TryOpen(copy, name, PathOnly | IsDirectory | NoFollow | CloseOnExec);
                            isFolder = probe >= 0;
                            if (isFolder)
                                Handle(probe).Dispose();
                        }
                        entries.Add((name, isFolder, type == 10));
                    }
                    return entries;
                }
                finally
                {
                    Get<CloseDir>("closedir")(listing);
                }
            }
        }
    }
}
