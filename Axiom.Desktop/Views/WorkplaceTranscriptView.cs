using System.Text.Json;
using Axiom.Core.Chat;
using Axiom.Core.Workplace;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The Workplace's cards.</summary>
internal sealed class WorkplaceTranscriptView : TranscriptView<WorkplaceChatMessage>
{
    public event Action<WorkplaceChatMessage>? UndoRequested;
    public event Action<WorkplaceChatMessage>? ReviewRequested;
    /// <summary>One file in the list of changes was clicked.</summary>
    public event Action<WorkplaceFileChange>? FileRequested;
    public event Action<WorkplaceChatMessage, RewindScope>? RewindRequested;
    /// <summary>A screenshot was clicked: its file or data: address.</summary>
    public event Action<string>? PictureRequested;

    protected override string TextOf(WorkplaceChatMessage message) => message.Content;

    protected override TranscriptPage.View Describe(int id, WorkplaceChatMessage message) =>
        WorkplaceTranscript.Describe(id, message, Thumbnails(message.AttachedImagePaths), Thumbnails(message.ViewedImagePaths));

    private static List<string> Thumbnails(IReadOnlyList<string> sources) => sources.Select(Pictures.PageSource).Where(source => source.Length > 0).ToList();

    protected override void OnAction(string action, WorkplaceChatMessage message, JsonElement request)
    {
        switch (action)
        {
            case "undo" when message.CanUndoFileChanges:
                UndoRequested?.Invoke(message);
                break;
            case "review" when message.HasFileChanges:
                ReviewRequested?.Invoke(message);
                break;
            case "file" when message.FileChanges.ElementAtOrDefault(request.GetProperty("index").GetInt32()) is { } change:
                FileRequested?.Invoke(change);
                break;
            case "rewind" when message.CanRewind && Enum.TryParse(request.GetProperty("scope").GetString(), out RewindScope scope):
                RewindRequested?.Invoke(message, scope);
                break;
            case "viewed" when message.ViewedImagePaths.Where(source => Pictures.PageSource(source).Length > 0).ElementAtOrDefault(request.GetProperty("index").GetInt32()) is { } viewed:
                PictureRequested?.Invoke(viewed);
                break;
            case "picture" when request.GetProperty("source").GetString() is { } source && WorkplaceTranscript.OpenablePictures(message).Contains(source):
                PictureRequested?.Invoke(source);
                break;
        }
    }
}
