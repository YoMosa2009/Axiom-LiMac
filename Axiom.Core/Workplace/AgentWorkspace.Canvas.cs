using Axiom.Core.Chat;
using Malx_AI;

namespace Axiom.Core.Workplace;

/// <summary>A file the Workplace's canvas can show.</summary>
/// <param name="Name">As the project calls it.</param>
/// <param name="Change">What the session did to it; null for a file that was only opened.</param>
internal sealed record WorkplaceCanvasFile(string Name, string Path, WorkplaceFileChange? Change)
{
    public string Label => $"{Name}  ·  {CanvasFileArtifact.GetFileTypeBadge(System.IO.Path.GetExtension(Name))}";
}

/// <summary>The files of the canvas: what the session wrote, and what the user opened.</summary>
internal sealed partial class AgentWorkspace
{
    private readonly List<WorkplaceCanvasFile> _openedFiles = [];

    /// <summary>The text files this session wrote, oldest first, then the ones only opened.</summary>
    public async Task<IReadOnlyList<WorkplaceCanvasFile>> CanvasFilesAsync()
    {
        List<WorkplaceCanvasFile> files = (await SessionChangesAsync())
            .Where(change => change.Kind is not ("Deleted" or "Canvas") && !CanvasFileArtifact.IsBinaryFormat(change.DisplayPath))
            .Select(change => new WorkplaceCanvasFile(change.DisplayPath.Replace('\\', '/'), change.Path, change)).ToList();
        files.AddRange(_openedFiles.Where(opened => files.All(file => file.Path != opened.Path)));
        return files;
    }

    /// <summary>The last file of a run's changes that the canvas can show, or null.</summary>
    public async Task<WorkplaceCanvasFile?> LatestWrittenFileAsync(WorkplaceChatMessage result)
    {
        IReadOnlyList<WorkplaceCanvasFile> files = await CanvasFilesAsync();
        return result.FileChanges.Reverse().Select(change => files.FirstOrDefault(file => file.Path == change.Path)).FirstOrDefault(file => file != null);
    }

    /// <summary>The file a name in an answer means: a path, or the end of the path of a file of this session.</summary>
    public async Task<WorkplaceCanvasFile?> FindCanvasFileAsync(string name)
    {
        name = name.Trim();
        if (name.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(name, UriKind.Absolute, out Uri? address))
            name = address.LocalPath;
        if (name.Length == 0)
            return null;
        IReadOnlyList<WorkplaceCanvasFile> files = await CanvasFilesAsync();
        if (files.LastOrDefault(file => file.Path == name || file.Name == name) is { } exact)
            return exact;
        string full = Path.GetFullPath(Path.Combine(ProjectFolder.Length > 0 ? ProjectFolder : DefaultFolder, name));
        if (File.Exists(full))
        {
            var opened = new WorkplaceCanvasFile(name.Replace('\\', '/'), full, null);
            _openedFiles.RemoveAll(file => file.Path == full);
            _openedFiles.Add(opened);
            return opened;
        }
        return files.LastOrDefault(file => Path.GetFileName(file.Name) == Path.GetFileName(name));
    }

    /// <summary>Whether the canvas has a Run button for a file. A web page runs in the preview.</summary>
    public static bool CanRun(string name) => Path.GetExtension(name).ToLowerInvariant() is ".py" or ".java" or ".html" or ".htm";

    /// <summary>
    /// Runs a file's code because the user pressed Run, and puts what it printed into the conversation. As in Chat and on
    /// Windows it runs in a temporary folder with a time limit, but it is not cut off from the user's files.
    /// </summary>
    public async Task RunCanvasCodeAsync(string name, string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            AddCard("sandbox", "No code in Project Canvas to run.");
            return;
        }
        string language = Path.GetExtension(name).ToLowerInvariant() switch { ".py" => "Python", ".java" => "Java", _ => string.Empty };
        if (language.Length == 0)
            return;
        AddLog("system", $"Ran {name} from the canvas ({language}).");
        string result;
        if (language == "Java")
            result = await JavaExecutionService.ExecuteAsync(code, CancellationToken.None);
        else if (PythonInterpreter.Find() is { } interpreter)
        {
            await using var python = new PythonSession(interpreter);
            PythonExecutionResult run = await python.RunAsync(code);
            result = run.Output;
        }
        else
            result = PythonInterpreter.MissingMessage;
        AddCard("sandbox", $"{name}, {language} output:\n{Fenced(result)}");
    }

    /// <summary>What a page of the canvas reported when the user pressed Run.</summary>
    public void ReportCanvasPage(string name, string report)
    {
        List<string> problems = ArtifactPreflight.ParseProbe(report);
        AddCard("sandbox", problems.Count == 0 ? $"{name} ran in the preview without errors."
            : $"{name} ran in the preview with problems:\n{Fenced(string.Join('\n', problems))}");
    }

    private static string Fenced(string text)
    {
        string fence = "```";
        while (text.Contains(fence, StringComparison.Ordinal))
            fence += "`";
        return $"{fence}text\n{text.Trim()}\n{fence}";
    }

    /// <summary>The file as it is on the disk now, or as the run left it when it has gone since. Null, and why, when it cannot be shown.</summary>
    public static (ArtifactRenderInfo? Artifact, string? Problem) ReadCanvasFile(WorkplaceCanvasFile file)
    {
        string? problem = null;
        if (!File.Exists(file.Path) || !CanvasFileArtifact.TryFromDiskFile(file.Path, file.Name, out CanvasFile? read, out problem))
        {
            if (file.Change?.AfterText is not { } text || CanvasFileArtifact.IsBinaryFormat(file.Name))
                return (null, problem ?? "The file could not be found on disk.");
            read = new CanvasFile(Path.GetFileName(file.Name), Path.GetExtension(file.Name).ToLowerInvariant(), text);
        }
        ArtifactRenderInfo artifact = CanvasFileArtifact.ToArtifact(read!);
        if (read!.Extension is not (".html" or ".htm") || Path.GetDirectoryName(file.Path) is not { } folder)
            return (artifact, null);
        return (new ArtifactRenderInfo
        {
            Kind = ArtifactKind.Html, RawSource = artifact.RawSource, SaveContent = artifact.SaveContent, DisplayTitle = artifact.DisplayTitle,
            SuggestedFileExtension = artifact.SuggestedFileExtension, RenderSource = CanvasProjectFiles.Inline(artifact.RenderSource, folder),
        }, null);
    }
}
