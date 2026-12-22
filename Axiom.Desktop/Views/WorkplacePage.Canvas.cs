using Avalonia.Controls;
using Axiom.Core.Workplace;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The Workplace's canvas: shows the files the agent wrote, one at a time.</summary>
public sealed partial class WorkplacePage
{
    private IReadOnlyList<WorkplaceCanvasFile> _canvasFiles = [];
    private WorkplaceCanvasFile? _canvasFile;
    private WorkplaceChatMessage? _lastShownResult;
    private bool _pageRunAsked;

    internal ProjectCanvasPanel WorkplaceCanvas => Canvas;

    private void SetUpCanvas()
    {
        Canvas.Attach(this);
        Canvas.SetEmptyText("No canvas output yet", "Ask in chat for a document, a webpage, or a code file. Generated output opens here so you can preview it or inspect its source.");
        Canvas.SetStatus("Files appear here as the agent writes them.");
        Canvas.Status += text => StatusShown?.Invoke(text);
        Canvas.FileChosen += index => _ = ShowInCanvasAsync(_canvasFiles[index]);
        Canvas.RunRequested += () => RunCanvasFile();
        Canvas.Probed += (artifact, report) =>
        {
            if (!_pageRunAsked)
                return;
            _pageRunAsked = false;
            _workspace.ReportCanvasPage(artifact.DisplayTitle, report);
        };
        Canvas.DiffRequested += () => { if (_canvasFile?.Change is { } change) OpenReview([change]); };
        Canvas.OpenChanged += open =>
        {
            // Two panels and the conversation do not fit beside each other.
            if (open && Side.Tab != WorkplacePanelTab.None)
                Side.Toggle(Side.Tab);
            ShowPanelButtons();
        };
        Side.TabChanged += () =>
        {
            if (Side.Tab != WorkplacePanelTab.None && Canvas.IsOpen)
                Canvas.SetOpen(false);
        };
        CanvasButton.Click += (_, _) => _ = ToggleCanvasAsync();
        _workspace.Changed += () => _ = FollowRunAsync();
    }

    internal void RunCanvasFile()
    {
        if (_canvasFile is not { } file)
            return;
        _pageRunAsked = Canvas.Artifact.Kind == ArtifactKind.Html;
        if (_pageRunAsked)
            Canvas.RunAgain();
        else
            _ = _workspace.RunCanvasCodeAsync(file.Name, Canvas.Artifact.RawSource);
    }

    internal async Task ToggleCanvasAsync()
    {
        if (Canvas.IsOpen)
            Canvas.SetOpen(false);
        else if ((await _workspace.CanvasFilesAsync()).LastOrDefault() is { } latest && _canvasFile == null)
            await ShowInCanvasAsync(latest);
        else
            Canvas.SetOpen(true);
    }

    private async Task OpenChangeAsync(WorkplaceFileChange change)
    {
        if (change.Kind is "Deleted" or "Canvas" || !await ShowInCanvasAsync(new WorkplaceCanvasFile(change.DisplayPath.Replace('\\', '/'), change.Path, change), quiet: true))
            OpenReview([change]);
    }

    /// <param name="name">A path, or a file name that an answer mentions.</param>
    internal async Task OpenInCanvasAsync(string name)
    {
        if (await _workspace.FindCanvasFileAsync(name) is { } file)
            await ShowInCanvasAsync(file);
        else
            StatusShown?.Invoke("That file is not there: " + name);
    }

    /// <summary>When a run ends, the canvas has its last file ready; an open canvas shows it.</summary>
    private async Task FollowRunAsync()
    {
        if (_workspace.IsRunning || _workspace.Cards.LastOrDefault(card => card.HasFileChanges) is not { } result || ReferenceEquals(result, _lastShownResult))
            return;
        bool first = _lastShownResult == null && !Canvas.IsOpen;
        _lastShownResult = result;
        if (!first && Canvas.IsOpen && (await _workspace.CanvasFilesAsync()) is { Count: > 0 } files
            && files.LastOrDefault(file => result.FileChanges.Any(change => change.Path == file.Path)) is { } latest)
            await ShowInCanvasAsync(latest);
    }

    private async Task<bool> ShowInCanvasAsync(WorkplaceCanvasFile file, bool quiet = false)
    {
        (ArtifactRenderInfo? artifact, string? problem) = await Task.Run(() => AgentWorkspace.ReadCanvasFile(file));
        if (artifact == null)
        {
            if (!quiet)
                StatusShown?.Invoke(problem!);
            return false;
        }
        _canvasFiles = await _workspace.CanvasFilesAsync();
        int index = _canvasFiles.ToList().FindIndex(other => other.Path == file.Path);
        _canvasFile = index < 0 ? file : _canvasFiles[index];
        _pageRunAsked = false;
        Canvas.Show(artifact);
        Canvas.SetFiles(_canvasFiles.Select(other => other.Label).ToList(), index, AgentWorkspace.CanRun(file.Name), _canvasFile.Change is { BeforeText: not null, AfterText: not null });
        return true;
    }

    private void CloseCanvasFile()
    {
        _canvasFiles = [];
        _canvasFile = null;
        _lastShownResult = null;
        Canvas.Reset();
        Canvas.SetStatus("Files appear here as the agent writes them.");
    }
}
