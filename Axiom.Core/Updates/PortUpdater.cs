using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using Malx_AI;

namespace Axiom.Core.Updates;

/// <summary>A complete, checked new version that lies beside the installed one, on the same disk.</summary>
internal sealed record StagedUpdate(string Payload, string Folder, Version Version);

/// <summary>What became of the last update, told once by the version that starts after it.</summary>
internal sealed record UpdateOutcome(bool Installed, string Version);

/// <summary>
/// Updates Axiom on Linux and macOS. The new version is built and checked completely beside the installed one; then a small
/// shell script waits until Axiom has closed, swaps the two folders in one step, starts the new version and swaps back
/// when that does not report that its window opened. The user's data is never touched.
/// </summary>
internal static class PortUpdater
{
    private const string StagePrefix = ".axiom-update-";
    private const int MaximumEntries = 75_000;
    private const long MaximumBytes = 12L * 1024 * 1024 * 1024;

    private static string State => Path.Combine(UpdateStoragePaths.Root, "swap");
    private static string Pending => Path.Combine(State, "pending");

    public static Task<StagedUpdate> StageFullAsync(PortInstall install, UpdateCheckResult update, string package, CancellationToken token) =>
        StageAsync(install, update, (stage, payload) =>
        {
            string unpacked = Path.Combine(stage, "package");
            Unpack(package, unpacked, token);
            string[] top = Directory.GetFileSystemEntries(unpacked);
            if (top.Length != 1 || !Directory.Exists(top[0]))
                throw new InvalidDataException("The update package must hold exactly one folder.");
            Directory.Move(top[0], payload);
        }, token);

    /// <summary>The changed files from the delta and the others from this copy, each checked against its hash.</summary>
    public static Task<StagedUpdate> StageDeltaAsync(PortInstall install, UpdateCheckResult update, UpdateDeltaAsset delta, string package, CancellationToken token) =>
        StageAsync(install, update, (stage, payload) =>
        {
            string changes = Path.Combine(stage, "changes");
            Directory.CreateDirectory(changes);
            UpdateApplyService.ExtractArchiveSafely(package, changes, token);
            UpdateDeltaPackage.BuildPayload(changes, install.Root, payload, delta.BaseVersion, update.LatestVersion, token);
            Directory.Delete(changes, recursive: true);
        }, token);

    private static Task<StagedUpdate> StageAsync(PortInstall install, UpdateCheckResult update, Action<string, string> build, CancellationToken token) => Task.Run(() =>
    {
        if (install.Problem() is { } problem)
            throw new InvalidOperationException(problem);
        string stage = Path.Combine(install.Parent, StagePrefix + Guid.NewGuid().ToString("N"));
        string payload = Path.Combine(stage, Path.GetFileName(install.Root));
        try
        {
            Directory.CreateDirectory(stage);
            long needed = UpdateStoragePaths.RequiredFreeBytes(update.PackageSizeBytes), free = new DriveInfo(stage).AvailableFreeSpace;
            if (free < needed)
                throw new IOException($"There is not enough room for the update: {UpdateStoragePaths.FormatBytes(free)} free, about {UpdateStoragePaths.FormatBytes(needed)} needed.");
            build(stage, payload);
            Check(install, payload, update.LatestVersion);
            if (!install.IsMac)
                KeepOwnFiles(install, payload);
            return new StagedUpdate(payload, stage, update.LatestVersion);
        }
        catch
        {
            TryDelete(stage);
            throw;
        }
    }, token);

    private static void Unpack(string package, string folder, CancellationToken token)
    {
        Directory.CreateDirectory(folder);
        using var reader = new TarReader(new GZipStream(File.OpenRead(package), CompressionMode.Decompress));
        long bytes = 0;
        for (int entries = 0; reader.GetNextEntry() is { } entry; entries++)
        {
            token.ThrowIfCancellationRequested();
            if (entries > MaximumEntries || (bytes += entry.Length) > MaximumBytes)
                throw new InvalidDataException("The update package is larger than Axiom's safety limit.");
            if (!UpdatePackageSafety.TryResolvePathUnderRoot(folder, entry.Name.TrimEnd('/'), out _, out string target))
                throw new InvalidDataException($"The update package contains an unsafe path: {entry.Name}");
            if (entry.EntryType == TarEntryType.Directory)
                Directory.CreateDirectory(target);
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var file = new FileStream(target, FileMode.CreateNew);
                entry.DataStream?.CopyTo(file);
            }
            else // Links could point outside the folder.
                throw new InvalidDataException($"The update package contains something other than files and folders: {entry.Name}");
        }
    }

    /// <summary>The new version must be complete, for this system, of the promised version and hold nothing else.</summary>
    internal static void Check(PortInstall install, string payload, Version version)
    {
        string manifestFile = Path.Combine(payload, install.Manifest);
        if (!File.Exists(manifestFile) || !File.Exists(Path.Combine(payload, install.Executable)))
            throw new InvalidDataException("The update package is incomplete.");
        string text = File.ReadAllText(manifestFile);
        string[] lines = text.Split('\n', StringSplitOptions.TrimEntries);
        if (!lines.Contains("# version " + PortRelease.Text(version)) || !lines.Contains("# runtime " + install.Runtime))
            throw new InvalidDataException("The update package is for another version or another system.");

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FileSystemInfo item in new DirectoryInfo(payload).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if (item.LinkTarget != null)
                throw new InvalidDataException($"The update package contains a link: {item.Name}");
            if (item is not FileInfo)
                continue;
            string name = Path.GetRelativePath(payload, item.FullName).Replace('\\', '/');
            files.Add(name);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(item.FullName, IsProgram(name) ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100);
        }
        IReadOnlySet<string> manifest = UpdatePackageSafety.ParseManifest(text);
        if (!files.SetEquals(manifest) || manifest.Any(UpdatePackageSafety.IsProtectedUserDataPath))
            throw new InvalidDataException("The files of the update do not match its list.");
        if (install.IsMac && OperatingSystem.IsMacOS())
            CheckSignature(payload);
    }

    /// <summary>The same rule as in scripts/limac/package.py.</summary>
    private static bool IsProgram(string name) =>
        Path.GetFileName(name) is "Axiom" or "createdump" || Path.GetExtension(name) is ".so" or ".dylib" or ".sh";

    private static void CheckSignature(string app)
    {
        using Process check = Process.Start(new ProcessStartInfo("/usr/bin/codesign", ["--verify", "--deep", "--strict", app]) { RedirectStandardError = true })!;
        string message = check.StandardError.ReadToEnd();
        check.WaitForExit();
        if (check.ExitCode != 0)
            throw new InvalidDataException("The signature of the update is not valid: " + message.Trim());
    }

    /// <summary>Files the user put into the program folder move along, as on Windows. A Mac bundle is sealed and cannot hold any.</summary>
    private static void KeepOwnFiles(PortInstall install, string payload)
    {
        IReadOnlySet<string> shipped = UpdatePackageSafety.ParseManifest(File.ReadAllText(Path.Combine(install.Root, install.Manifest)));
        foreach (string file in Directory.EnumerateFiles(install.Root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            string name = Path.GetRelativePath(install.Root, file), target = Path.Combine(payload, name);
            if (shipped.Contains(name.Replace('\\', '/')) || File.Exists(target))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (new FileInfo(file).LinkTarget is { } link)
                File.CreateSymbolicLink(target, link);
            else
                File.Copy(file, target);
        }
    }

    /// <summary>Starts the script that swaps the folders. Axiom must close right after this.</summary>
    public static void Launch(PortInstall install, StagedUpdate update)
    {
        TryDelete(State);
        Directory.CreateDirectory(State);
        string script = Path.Combine(State, "apply-update.sh");
        File.WriteAllText(script, Script.Replace("\r", string.Empty));
        File.WriteAllLines(Pending, [PortRelease.Text(update.Version), update.Folder]);
        Process.Start(new ProcessStartInfo("/bin/sh",
            [script, Environment.ProcessId.ToString(), install.Root, update.Payload, install.Executable, State, install.IsMac ? "mac" : "linux"]) { WorkingDirectory = "/" });
        Log($"Swapping to {PortRelease.Text(update.Version)}.");
    }

    // The programs it starts are always the ones known to work: the old version does both swaps.
    private const string Script = """
        trap '' HUP
        pid=$1 target=$2 staged=$3 program=$4 state=$5 system=$6
        exec < /dev/null >> "$state/log" 2>&1
        say() { echo "$(date +%T) $1"; }
        # "open -W" ends when the app it opened ends, so a new version that crashes is noticed on a Mac too.
        start() {
          if [ "$system" = mac ]; then
            if [ -n "$AXIOM_DATA_DIR" ]; then /usr/bin/open -n $1 --env "AXIOM_DATA_DIR=$AXIOM_DATA_DIR" "$target" &
            else /usr/bin/open -n $1 "$target" & fi
          else
            "$target/$program" > "$state/output" 2>&1 &
          fi
          started=$!
        }
        works() { [ -e "$state/started" ] && { say "the new version works"; [ "$system" = mac ] && kill "$started" 2> /dev/null; exit 0; }; }
        n=0
        while kill -0 "$pid" 2> /dev/null; do
          n=$((n + 1))
          [ $n = 20 ] && kill "$pid"
          [ $n = 25 ] && kill -9 "$pid"
          [ $n = 35 ] && { say "Axiom did not close"; echo failed > "$state/result"; exit 1; }
          sleep 1
        done
        if ! "$target/$program" --axiom-exchange "$target" "$staged"; then
          say "the folders could not be swapped"; echo failed > "$state/result"; start; exit 1
        fi
        say "swapped"
        start -W
        # A slow disk can need a minute to load the new files, so a program that has begun gets longer.
        n=0
        while [ $n -lt 240 ]; do
          works
          kill -0 "$started" 2> /dev/null || break
          [ $n -ge 90 ] && [ ! -s "$state/starting" ] && break
          n=$((n + 1)); sleep 1
        done
        works
        say "the new version did not start, going back"
        [ -s "$state/starting" ] && kill -9 "$(cat "$state/starting")" 2> /dev/null
        [ -n "$started" ] && kill -9 "$started" 2> /dev/null
        "$staged/$program" --axiom-exchange "$target" "$staged" && echo failed > "$state/result"
        start
        """;

    /// <summary>Called first thing in a normal start, so that the script knows which process to stop if it hangs.</summary>
    public static void ReportStarting()
    {
        if (File.Exists(Pending))
            File.WriteAllText(Path.Combine(State, "starting"), Environment.ProcessId.ToString());
    }

    /// <summary>
    /// Called once the window is open. Tells the script that this version works, says what became of the update and
    /// removes what it left behind.
    /// </summary>
    public static UpdateOutcome? ReportStarted(PortInstall install)
    {
        try
        {
            if (!File.Exists(Pending))
                return null;
            string[] pending = File.ReadAllLines(Pending);
            bool installed = pending[0] == PortRelease.Text(install.Version);
            if (!installed && !File.Exists(Path.Combine(State, "result")) && File.GetLastWriteTimeUtc(Pending) > DateTime.UtcNow.AddMinutes(-10))
                return null; // The script is still at work.
            File.WriteAllText(Path.Combine(State, "started"), string.Empty);
            File.Delete(Pending);
            Log(installed ? $"Updated to {pending[0]}." : $"The update to {pending[0]} was not installed.");
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(15));
                // Only a folder that this class made, beside this copy.
                if (Path.GetDirectoryName(pending[1]) == install.Parent && Path.GetFileName(pending[1]).StartsWith(StagePrefix, StringComparison.Ordinal))
                    TryDelete(pending[1]);
                UpdateApplyService.CleanupCompletedUpdateArtifacts();
            });
            return new(installed, pending[0]);
        }
        catch (Exception ex)
        {
            Log("Could not finish the update: " + ex.Message);
            return null;
        }
    }

    private static void Log(string text) => _ = BackendLogService.LogEventAsync("Update", text);

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not remove {folder}: {ex.Message}");
        }
    }
}
