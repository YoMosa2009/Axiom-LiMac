using System.Text.Json;
using Axiom.Core.Local;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.ComputerUse;
using Malx_AI.Mcp;

namespace Axiom.Core.ComputerUse;

/// <summary>What one @ComputerUse message needs from the Workplace that received it.</summary>
internal sealed class ComputerUseRequestContext
{
    public required OpenRouterChatService Cloud { get; init; }
    public required WorkplaceBackend Backend { get; init; }
    /// <summary>The selected model: the cloud model, or <see cref="OpenRouterChatService.CustomEndpointModelId"/> for Hybrid Local.</summary>
    public required string ModelId { get; init; }
    public required string ModelLabel { get; init; }
    /// <summary>Approval mode Auto starts the session in Autopilot.</summary>
    public required bool Autopilot { get; init; }
    /// <summary>The chat so far, oldest first; the last six messages go to the model.</summary>
    public IReadOnlyList<(string Role, string Content)> Chat { get; init; } = [];
    /// <summary>The folder of this session's evidence, the same key an agent run uses.</summary>
    public required string EvidenceKey { get; init; }
    /// <summary>The model on this computer, which answers when <see cref="Backend"/> is Local.</summary>
    public LocalChatEngine? Local { get; init; }
    public McpConnectorService? Connectors { get; init; }
    public string RepositoryUrl { get; init; } = "";

    /// <summary>Something the user must read, in the chat.</summary>
    public required Action<string> Notice { get; init; }
    /// <summary>The run begins: returns where its progress lines go (the run card).</summary>
    public required Func<string, Action<string>> Started { get; init; }
    /// <summary>The run card's final text.</summary>
    public required Action<string> Finished { get; init; }
    /// <summary>A notification for when the window is in the background.</summary>
    public Action<string>? Attention { get; init; }
}

/// <summary>
/// @ComputerUse of the Workplace: what WorkplaceView.ComputerUse.cs does on Windows, around the shared session
/// controller. One per Workplace; it remembers the task for follow-up messages until the context is cleared.
/// </summary>
internal sealed class ComputerUseAgent(IDesktop desktop, IComputerUseViews views, ICaptureEncoder encoder)
{
    private string _navigation = "";

    public string Goal { get; private set; } = "";
    public string Summary { get; private set; } = "";
    public string Application { get; private set; } = "";

    /// <summary>Follow-up messages keep going to Computer Use until <see cref="ClearContext"/>.</summary>
    public bool HasContext => !string.IsNullOrWhiteSpace(Goal);
    public const string ClearedNotice = "Returned to Agent Access. The previous desktop work remains in this chat.";

    public bool Handles(string message) => ComputerUseMention.ShouldRoute(message, Goal);
    public void ClearContext() => Goal = Summary = Application = "";

    /// <summary>For a session that is saved and opened again.</summary>
    public void Restore(string? goal, string? summary, string? application)
        => (Goal, Summary, Application) = (goal ?? "", summary ?? "", application ?? "");

    internal Func<string, Task<OpenRouterModelHealth>>? ModelHealth { get; set; }

    /// <summary>One request to the model: system prompt, text, screenshot (or null). A test answers this itself.</summary>
    internal Func<string, string, string?, CancellationToken, Task<(string Answer, string Reasoning)>>? Complete { get; set; }

    private static ComputerUseCapabilityResult Probe(ComputerUseRequestContext context)
    {
        bool cloud = context.Backend != WorkplaceBackend.Local, hybrid = context.Backend == WorkplaceBackend.Hybrid;
        string id = !cloud ? context.Local?.ModelPath ?? "" : hybrid ? context.Cloud.CustomEndpointConfiguredModelId ?? context.ModelId : context.ModelId;
        return ComputerUseCapability.Evaluate(cloud, hybrid, cloud && context.Cloud.SupportsImageInput(context.ModelId),
            !cloud || context.Cloud.HasImageInputCatalog, context.ModelLabel, id, localProjectorAvailable: !cloud && context.Local?.HasVision == true);
    }

    /// <summary>Runs one message. <paramref name="token"/> is the Workplace's Stop; <paramref name="stop"/> cancels it.</summary>
    public async Task RunAsync(ComputerUseRequestContext context, string message, Action stop, CancellationToken token)
    {
        if (!desktop.IsAvailable)
        {
            context.Notice(desktop.Status);
            return;
        }
        bool cloud = context.Backend != WorkplaceBackend.Local, ownCloud = context.Backend == WorkplaceBackend.Cloud;
        if (ownCloud)
        {
            try { await context.Cloud.EnsureModelCatalogAsync(token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log("Model catalog refresh skipped: " + ex.Message); }
        }

        ComputerUseCapabilityResult capability = Probe(context);
        string goal = ComputerUseMention.StripMentions(message);
        string continuation = string.IsNullOrWhiteSpace(Goal) ? "" :
            $"[PREVIOUS COMPUTER USE TASK]\n{Goal}\n[PREVIOUS RESULT]\n{Summary}\n[WORK APPLICATION]\n{Application}\n"
            + "The current user message takes priority. Interpret it using this context. Preserve existing work; do not search unrelated applications or project files to reconstruct it.";
        using var evidence = new ConversationEvidence(AppDataPaths.Root, context.EvidenceKey,
            string.Join("\n\n", context.Chat.Select(turn => turn.Role + ":\n" + turn.Content)));
        evidence.Record("Computer Use request", goal + "\n" + continuation);
        if (!capability.CanRun)
        {
            context.Notice(capability.Reason + (cloud ? ""
                : "\n\nTip: In Settings → Cloud AI, Axiom Cloud (DeepSeek 4.1F-1017, $9/mo) includes vision and @ComputerUse out of the box."));
            return;
        }
        if (string.IsNullOrWhiteSpace(goal))
        {
            context.Notice("Computer Use is ready. Add a short goal after @ComputerUse, for example: @ComputerUse open the text editor and type hello.");
            return;
        }
        if (ownCloud)
        {
            OpenRouterModelHealth health = await (ModelHealth ?? (id => context.Cloud.GetModelHealthAsync(id, token)))(context.ModelId);
            if (health.IsDown)
            {
                context.Notice($"{context.ModelLabel} is not answering right now: {health.Describe()}. "
                    + "Computer Use needs it to read screenshots, so it would fail. Try again later, or choose another model that reads images.");
                return;
            }
            if (context.Cloud.TryGetRecentImageFailure(context.ModelId, out string imageFailure))
            {
                context.Notice($"{context.ModelLabel} can't look at screenshots right now" + (imageFailure.Length > 0 ? $" ({imageFailure})" : "")
                    + ". Computer Use needs that, so it would fail. Choose another model that reads images, or try again in a few minutes.");
                return;
            }
        }
        // On Wayland this is where the desktop's own dialog appears; nothing is captured or sent before it is accepted.
        if (await desktop.PrepareAsync(token) is { } missing)
        {
            context.Notice(missing);
            return;
        }
        try
        {
            await RunPreparedAsync(context, goal, continuation, capability, evidence, stop, token);
        }
        finally
        {
            desktop.Finish();
        }
    }

    private async Task RunPreparedAsync(ComputerUseRequestContext context, string goal, string continuation, ComputerUseCapabilityResult capability,
        ConversationEvidence evidence, Action stop, CancellationToken token)
    {
        // The user ending the sharing from the desktop stops the run like Stop does. Not on the thread that reports it.
        using CancellationTokenRegistration lost = desktop.Lost.Register(() => _ = Task.Run(() => Platform.UiThread.Invoke(stop)));

        string navigation = await NavigationAsync(context, goal, token);
        _navigation = navigation = continuation + "\n[RECENT CHAT]\n"
            + string.Join("\n\n", context.Chat.TakeLast(6).Select(turn => turn.Role + ": " + turn.Content)) + "\n" + navigation;
        Goal = goal;
        if (context.Backend == WorkplaceBackend.Hybrid)
        {
            try { await context.Cloud.RefreshCustomEndpointMetadataAsync(token, force: true); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log("Hybrid Local metadata refresh skipped: " + ex.Message); }
            capability = Probe(context);
            if (!capability.CanRun)
            {
                context.Notice(capability.Reason);
                return;
            }
        }

        using IDisposable? session = new ComputerUseHost(desktop, views, encoder).Begin();
        if (session == null)
        {
            context.Notice("Computer Use is already running. Stop that session first.");
            return;
        }
        Action<string> line = context.Started(goal);
        try
        {
            ComputerUseSessionResult result = await ComputerUseSessionController.RunAsync(new ComputerUseSessionRequest
            {
                Goal = goal,
                HostWindow = new System.Windows.Window(),
                InitialMode = context.Autopilot ? ComputerUseMode.Autopilot : ComputerUseMode.Ask,
                ActingModelLabel = capability.ActingModelLabel,
                ExecutionSurface = capability.ExecutionSurface,
                NavigationContext = navigation,
                InitialApplication = Application,
                OnApplication = application => Application = application,
                OnEvidence = (kind, content) => evidence.Record("Computer Use " + kind, content),
                OnCapture = capture => evidence.SaveImage(capture.JpegBytes, ".jpg"),
                InferAsync = (system, payload, capture, ct) => AnswerAsync(context, system, payload, capture, ct,
                    value => ComputerUseActionParser.Parse(value).Parsed),
                VerifyAsync = (system, payload, capture, ct) => AnswerAsync(context, system, payload, capture, ct,
                    value => !string.IsNullOrWhiteSpace(ComputerUseVisualAssessment.Parse(value).Evidence)),
                PlanAsync = (system, payload, capture, ct) => PlanAsync(context, system, payload, capture, ct),
                OnChat = text => Platform.UiThread.Invoke(() => line(text)),
                OnStop = stop,
            }, token);

            Summary = desktop.LostReason ?? result.Summary;
            evidence.Record("Computer Use result", Summary);
            context.Finished(Summary);
            Log($"Computer Use {(result.Completed ? "completed" : "stopped unfinished")} after {result.Steps} step(s). {result.Summary}");
            if (!token.IsCancellationRequested)
                context.Attention?.Invoke(result.Completed ? "Computer Use finished." : "Computer Use stopped before completion. Open Axiom to review.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || desktop.LostReason != null)
        {
            Summary = (desktop.LostReason ?? "Computer Use stopped by the user") + "; the requested change was not verified complete.";
            evidence.Record("Computer Use stopped", Summary);
            context.Finished(desktop.LostReason ?? "Computer Use stopped by the user.");
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Workplace.ComputerUse", ex);
            context.Finished(desktop.LostReason ?? "Computer Use failed: " + ex.Message);
            if (!token.IsCancellationRequested)
                context.Attention?.Invoke("Computer Use stopped with an error.");
        }
    }

    private static void Log(string text) => _ = BackendLogService.LogEventAsync("Workplace", text);

    private static async Task<string> NavigationAsync(ComputerUseRequestContext context, string goal, CancellationToken token)
    {
        if (!ComputerUseGoalAnalysis.TryGetRequestedOwnedGitHubRepository(goal, out string name))
            return "";
        if (ComputerUseTrustedNavigation.TryGetGitHubRepositoryUrl(context.RepositoryUrl, name, out string workspaceUrl))
            return ComputerUseTrustedNavigation.CreateContext(workspaceUrl)
                + " The connected workspace matches this requested repository. Navigate to exactly this URL; do not derive or replace its owner. The controller will only accept a non-error page at that exact address as complete.";
        if (context.Connectors?.IsGitHubConnected != true)
            return $"The request refers to the user's GitHub repository named '{name}', but no connected GitHub identity can resolve its owner. Never invent a github.com owner or treat a search guess as success. Use visible, non-error evidence only; otherwise finish this sub-goal as blocked and ask for the repository URL.";
        try
        {
            McpToolExecutionResult repositories = await context.Connectors.ExecuteToolAsync("github_list_repos",
                JsonSerializer.Serialize(new { type = "all", max_results = 50 }), token);
            if (!repositories.Success || !ComputerUseTrustedNavigation.TryFindUniquePublicRepositoryUrl(repositories.Result, name, out string url))
                return $"No unique public repository named '{name}' could be established from connected workspace or GitHub evidence. Do not guess an owner or construct a repository URL; finish this sub-goal as blocked and ask for its URL.";
            return ComputerUseTrustedNavigation.CreateContext(url)
                + " This destination was uniquely confirmed from connected GitHub data. Navigate to exactly this URL; do not derive or replace its owner. The controller will only accept a non-error page at that exact address as complete.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log("Computer Use GitHub destination lookup skipped: " + ex.Message);
            return $"The GitHub repository owner could not be verified for '{name}'. Do not guess an owner or construct a repository URL.";
        }
    }

    private async Task<string> PlanAsync(ComputerUseRequestContext context, string system, string payload, ComputerUseCapture capture, CancellationToken token)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        string request = document.RootElement.GetProperty("request").GetString() ?? "";
        string navigation = document.RootElement.TryGetProperty("navigation_context", out JsonElement element) ? element.GetString() ?? _navigation : _navigation;
        string raw = "";
        try
        {
            // A request that points at the screen cannot be planned without seeing it.
            raw = await AnswerAsync(context, system, payload, capture, token,
                value => ComputerUseTaskContract.TryParse(value, request, out _, out _, out _, strictCitations: false),
                includeScreenshot: ComputerUsePlanning.RefersToScreen(request));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log("Computer Use model planning failed, falling back to deterministic plan: " + ex.Message);
        }
        if (ComputerUseTaskContract.TryParse(raw, request, out _, out _, out _, strictCitations: false))
            return raw;

        // A plain refusal by the planner is kept.
        try
        {
            int first = raw.IndexOf('{'), last = raw.LastIndexOf('}');
            if (first >= 0 && last > first)
            {
                using JsonDocument answer = JsonDocument.Parse(raw[first..(last + 1)]);
                if (answer.RootElement.TryGetProperty("error", out JsonElement error) && !string.IsNullOrWhiteSpace(error.GetString()))
                    return raw;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        Log("Using deterministic Computer Use multi-step fallback plan.");
        return ComputerUseDeterministicPlanBuilder.BuildFallbackPlanJson(request, navigation);
    }

    private async Task<string> AnswerAsync(ComputerUseRequestContext context, string system, string payload, ComputerUseCapture capture,
        CancellationToken token, Func<string, bool> isValid, bool includeScreenshot = true)
    {
        bool points = desktop.PressesByName && desktop.Refusal(pointer: true) == null;
        system = PlatformPrompt.Adapt(system, desktop.IsMac, desktop.PressesByName, points);
        payload = PlatformPrompt.Adapt(payload, desktop.IsMac, desktop.PressesByName, points);
        string? picture = includeScreenshot ? $"data:{capture.MimeType};base64,{Convert.ToBase64String(capture.JpegBytes)}" : null;

        async Task<string> Ask(string prompt, string text)
        {
            (string answer, string reasoning) = await (Complete ?? ((p, t, image, ct) => AskModelAsync(context, p, t, image, ct)))(prompt, text, picture, token);
            return string.IsNullOrWhiteSpace(answer) ? reasoning ?? "" : answer;
        }

        string result = await Ask(system, payload);
        // A malformed response (often a lone code fence) should not cost a desktop step: ask once more, more strictly.
        if (!isValid(result))
        {
            string retry = await Ask(system + "\nFORMAT RECOVERY: Return one compact JSON object now. Do not use Markdown fences or prose.",
                payload + "\n[FORMAT RECOVERY] Return only the JSON object required by the system schema.");
            if (isValid(retry))
                result = retry;
        }
        return result;
    }

    private static async Task<(string, string)> AskModelAsync(ComputerUseRequestContext context, string system, string payload, string? picture, CancellationToken token)
    {
        if (context.Backend == WorkplaceBackend.Local)
            return context.Local is { HasVision: true } local
                ? await local.AskWithPictureAsync(system, payload, picture, token)
                : throw new InvalidOperationException("Computer Use needs a model that reads pictures.");
        var message = new OpenRouterMessage("user", payload, PreserveFullText: true, ImageDataUrls: picture == null ? null : [picture]);
        var response = await context.Cloud.SendConversationStreamAsync([message], context.Cloud.BuildSystemPromptForModel(context.ModelId, system),
            thinkingEnabled: false, modelId: context.ModelId, tools: null, cancellationToken: token, maxTokensOverride: 2048,
            allowModelFallback: false, requireCompleteResponse: true);
        return (response.Text, response.Reasoning);
    }
}
