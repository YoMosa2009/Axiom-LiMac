using System.Text;
using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>The window's side of the Canvas, as far as a chat turn needs it.</summary>
public interface ICanvasPane
{
    /// <summary>The artifact open in the Canvas, or one of kind None.</summary>
    ArtifactRenderInfo Artifact { get; }
    /// <summary>The room a page has, now and with the Canvas expanded.</summary>
    (double Width, double Height, double ExpandedWidth) PageSize { get; }
    /// <summary>Opens the artifact. Called on the UI thread.</summary>
    void Show(ArtifactRenderInfo artifact);
    /// <summary>The line under the Canvas's title. Called on the UI thread.</summary>
    void SetStatus(string text);
}

/// <summary>
/// The Canvas half of a turn. Follows MainWindow.ProjectCanvas.cs in the Windows app; the rules themselves are in the
/// shared ProjectCanvasRules.
/// </summary>
public sealed partial class CloudChatEngine
{
    public ICanvasPane? Canvas { get; set; }

    /// <summary>A short message for the user that goes away by itself. Not raised on the UI thread.</summary>
    public event Action<string>? Status;

    private CanvasRepair? _canvasRepair;

    private sealed class CanvasRepair
    {
        public required string UserRequest { get; init; }
        public required string RawSource { get; set; }
        public required ChatMessage Message { get; init; }
        public bool Attempted { get; set; }
    }

    private bool IsCanvasFollowUpTurn(string userText) =>
        Canvas?.Artifact is { SupportsPreview: true } artifact
        && !string.IsNullOrWhiteSpace(artifact.RawSource)
        && NormalChatToolHarness.LooksLikeCanvasFollowUp(userText);

    private bool IsGenericCanvasTurn(string userText) => ProjectCanvasRules.IsRequested(userText) || IsCanvasFollowUpTurn(userText);

    /// <summary>Whether this message's answer belongs in the Canvas.</summary>
    internal bool ShouldRouteToCanvas(string userText) =>
        Canvas != null && (IsGenericCanvasTurn(userText) || Skills?.ResolveCanvasDirective(userText) != null);

    private string? BuildCanvasInstruction(string userText)
    {
        if (Canvas is not { } canvas || !ShouldRouteToCanvas(userText))
            return null;
        var context = new StringBuilder();
        (double width, double height, double expanded) = canvas.PageSize;
        string size = NormalChatToolHarness.BuildCanvasSizeHint(width, height, expanded);
        if (size.Length > 0)
            context.AppendLine(size);
        ProjectCanvasRules.AppendCurrentArtifact(context, IsCanvasFollowUpTurn(userText) ? canvas.Artifact.RawSource : null);
        return ProjectCanvasRules.BuildInstruction(Skills?.ResolveCanvasDirective(userText), IsGenericCanvasTurn(userText), context.ToString().Trim());
    }

    /// <summary>
    /// Checks a canvas reply's page or SVG before it is shown, and asks the same model once to fix what the check found.
    /// Returns the reply to show: the original when it was fine, or when the fix was not better.
    /// </summary>
    private async Task<string> PreflightCanvasAsync(string userText, string responseText, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(responseText) || !ShouldRouteToCanvas(userText))
            return responseText;
        ArtifactRenderInfo artifact = ArtifactRenderService.DetectForNormalChat(responseText);
        if (!ProjectCanvasRules.IsCheckableArtifact(artifact))
            return responseText;
        bool isSvg = artifact.Kind == ArtifactKind.Svg;
        List<string> problems = ArtifactPreflight.Check(artifact.RawSource, isSvg);
        if (problems.Count == 0)
            return responseText;

        await BackendLogService.LogEventAsync("CanvasPreflight.Problems", string.Join("\n", problems));
        Status?.Invoke(problems.Count == 1 ? "Checking the result: fixing one problem before showing it" : $"Checking the result: fixing {problems.Count} problems before showing it");
        string? repaired = await RequestCanvasRepairAsync(userText, artifact.RawSource, problems, isSvg, token);
        if (!ArtifactPreflight.IsImprovement(problems, artifact.RawSource, repaired, isSvg, out List<string> remaining))
        {
            await BackendLogService.LogEventAsync("CanvasPreflight.RepairRejected", $"Before:{problems.Count}\nAfter:{remaining.Count}\nReturned:{repaired?.Length ?? 0} chars");
            return responseText;
        }
        await BackendLogService.LogEventAsync("CanvasPreflight.Repaired", $"Before:{problems.Count}\nAfter:{remaining.Count}");
        return ProjectCanvasRules.ReplaceArtifactSource(responseText, artifact, repaired!);
    }

    private async Task<string?> RequestCanvasRepairAsync(string userRequest, string source, IReadOnlyList<string> problems, bool isSvg, CancellationToken token)
    {
        try
        {
            OpenRouterChatResponse response = await service.SendConversationAsync(
                [new OpenRouterMessage("user", ArtifactPreflight.BuildRepairPrompt(userRequest, source, problems, isSvg))],
                ArtifactPreflight.RepairSystemPrompt, false, ModelId, null, token).ConfigureAwait(false);
            return ProjectCanvasRules.RepairedSource(response.Text, isSvg);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await BackendLogService.LogErrorAsync("CanvasPreflight.Repair", ex);
            return null;
        }
    }

    /// <summary>
    /// Puts a finished reply's artifact into the Canvas and leaves the conversational part in the chat. Also lets the
    /// page be repaired once if it breaks when it runs.
    /// </summary>
    private void RouteToCanvas(ChatMessage reply, string userText, string responseText) => UiThread.Invoke(() =>
    {
        _canvasRepair = null;
        if (Canvas is not { } canvas)
            return;
        ArtifactRenderInfo checkable = ArtifactRenderService.DetectForNormalChat(responseText);
        bool routed = ShouldRouteToCanvas(userText);
        if (routed && ProjectCanvasRules.IsCheckableArtifact(checkable))
            _canvasRepair = new CanvasRepair { UserRequest = userText, RawSource = checkable.RawSource, Message = reply };

        ShowReplyArtifact(canvas, reply, responseText, routed, Skills?.ResolveCanvasDirective(userText), Status);
    });

    /// <summary>Opens a finished reply's artifact and, for a canvas turn, leaves a short reply in the chat. UI thread.</summary>
    internal static void ShowReplyArtifact(ICanvasPane canvas, ChatMessage reply, string responseText, bool routed,
        SkillCanvasDirective? directive, Action<string>? status)
    {
        if (routed && !string.IsNullOrWhiteSpace(responseText))
        {
            ArtifactRenderInfo artifact = ProjectCanvasRules.DetectArtifact(responseText, directive, out bool composed);
            if (artifact.SupportsPreview)
            {
                if (directive != null)
                    status?.Invoke($"{directive.SkillName} rendered the result in Project Canvas.");
                canvas.Show(artifact);
                // A deck Axiom composed from an outline has no lead-in of its own.
                reply.CanvasReplyText = ArtifactRenderService.BuildCanvasChatReply(composed ? null : responseText, artifact);
                return;
            }
            canvas.SetStatus("The response did not contain a renderable artifact.");
        }
        // No Skill or @ProjectCanvas asked, but the model answered with a whole page anyway.
        ArtifactRenderInfo page = ArtifactRenderService.DetectForNormalChat(responseText);
        if (reply.HasCanvasArtifact && page.SupportsPreview)
            canvas.Show(page);
    }

    /// <summary>
    /// What the page reported after it ran. Problems show in the Canvas's status line; the page of the last canvas turn
    /// gets one repair. Returns true when the message changed and the chat should be saved.
    /// </summary>
    public async Task<bool> HandleCanvasProbeAsync(ArtifactRenderInfo artifact, string json)
    {
        List<string> problems = ArtifactPreflight.ParseProbe(json);
        if (problems.Count == 0 || Canvas is not { } canvas)
            return false;
        await BackendLogService.LogEventAsync("CanvasProbe.Problems", string.Join("\n", problems));
        string title = ArtifactRenderService.ExtractArtifactTitle(artifact);
        CanvasRepair? repair = _canvasRepair;
        if (repair == null || repair.Attempted || !string.Equals(repair.RawSource, artifact.RawSource, StringComparison.Ordinal))
        {
            canvas.SetStatus($"{title} · {problems[0]}");
            return false;
        }

        repair.Attempted = true;
        canvas.SetStatus("Fixing a problem found when the page ran…");
        bool isSvg = artifact.Kind == ArtifactKind.Svg;
        List<string> sourceProblems = ArtifactPreflight.Check(artifact.RawSource, isSvg);
        string? repaired = await RequestCanvasRepairAsync(repair.UserRequest, artifact.RawSource, problems, isSvg, CancellationToken.None);
        // The user may have moved on to another chat or artifact while the model worked.
        bool stillOpen = ReferenceEquals(_canvasRepair, repair) && ReferenceEquals(canvas.Artifact, artifact);
        if (!ProjectCanvasRules.IsUsableRuntimeRepair(artifact.RawSource, repaired, sourceProblems, isSvg))
        {
            await BackendLogService.LogEventAsync("CanvasProbe.RepairRejected", $"Returned:{repaired?.Length ?? 0} chars");
            if (stillOpen)
                canvas.SetStatus($"{title} · {problems[0]}");
            return false;
        }

        bool changed = repair.Message.Content.Contains(artifact.RawSource, StringComparison.Ordinal);
        if (changed)
            repair.Message.Content = repair.Message.Content.Replace(artifact.RawSource, repaired, StringComparison.Ordinal);
        repair.RawSource = repaired!;
        ArtifactRenderInfo fixedArtifact = ArtifactRenderService.DetectForNormalChat("```" + (isSvg ? "svg" : "html") + "\n" + repaired + "\n```");
        await BackendLogService.LogEventAsync("CanvasProbe.Repaired", $"Problems:{problems.Count}");
        if (stillOpen && fixedArtifact.SupportsPreview)
            canvas.Show(fixedArtifact);
        return changed;
    }
}
