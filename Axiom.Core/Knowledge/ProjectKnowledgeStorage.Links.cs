namespace Malx_AI
{
    public static partial class ProjectKnowledgeStorage
    {
        static partial void ListFiles(string folder, ref IEnumerable<string>? files) => files = FilesUnder(folder);

        /// <summary>
        /// The files of a chosen folder. Linked folders are not entered (what they hold inside the chosen folder is found under
        /// its own name, and links in a circle would never end), and a linked file counts only when it really lies inside.
        /// </summary>
        private static IEnumerable<string> FilesUnder(string folder)
        {
            string inside = Path.TrimEndingDirectorySeparator(RealPath(folder)) + Path.DirectorySeparatorChar;
            var pending = new Stack<string>([folder]);
            var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
            while (pending.TryPop(out string? current))
            {
                foreach (FileSystemInfo entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", all))
                {
                    bool link = entry.LinkTarget != null;
                    if (entry is DirectoryInfo)
                    {
                        if (!link)
                            pending.Push(entry.FullName);
                    }
                    else if (!link || (RealPath(entry.FullName) is var target && target.StartsWith(inside, PathComparison) && File.Exists(target)))
                        yield return entry.FullName;
                }
            }
        }

        /// <summary>Where a path leads once every link in it is followed, as the system would. Empty when the links go in a circle.</summary>
        internal static string RealPath(string path)
        {
            string full = Path.GetFullPath(path);
            string current = Path.GetPathRoot(full)!;
            var parts = new LinkedList<string>(Split(full[current.Length..]));
            int links = 0;
            while (parts.First is { } part)
            {
                parts.RemoveFirst();
                if (part.Value == ".")
                    continue;
                if (part.Value == "..")
                {
                    current = Path.GetDirectoryName(current) ?? current;
                    continue;
                }
                string next = Path.Combine(current, part.Value);
                if (new FileInfo(next).LinkTarget is not { } target)
                {
                    current = next;
                    continue;
                }
                if (++links > 40)
                    return string.Empty;
                if (Path.IsPathRooted(target))
                {
                    current = Path.GetPathRoot(target)!;
                    target = target[current.Length..];
                }
                foreach (string piece in Split(target).Reverse())
                    parts.AddFirst(piece);
            }
            return current;
        }

        private static string[] Split(string path) => path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }
}
