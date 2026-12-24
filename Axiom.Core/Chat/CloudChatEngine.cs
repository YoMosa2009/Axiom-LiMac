using System.Diagnostics;
using System.Text;
using Axiom.Core.Local;
using Axiom.Core.Platform;
using Malx_AI;
using static Malx_AI.ChatToolSet;

namespace Axiom.Core.Chat;

/// <summary>
/// One cloud chat turn: builds the request, streams the reply into a <see cref="ChatMessage"/> and settles it.
/// Follows MainWindow.HandleCloudChatRequestAsync in the Windows app; the tool loop is in the other half of this class.
/// </summary>
public sealed partial class CloudChatEngine(OpenRouterChatService service)
{
    private const int UiUpdateIntervalMs = 80;
    private const int MinimumHistoryTokens = 6000;

    public string ModelId { get; set; } = OpenRouterChatService.DefaultModelId;
    public bool ThinkingEnabled { get; set; }
    public bool WebSearchEnabled { get; set; }
    public AxiomCapabilityRegistry? Skills { get; set; }
    public PersonaMemoryService? Persona { get; set; }

    /// <summary>The speed of the reply in progress, or of the last one.</summary>
    internal GenerationMonitor Speed { get; } = new();

    /// <summary>A better reason than "add a key", when there is one: the saved key may still be locked.</summary>
    internal Func<string?>? WhyNoKey { get; set; }

    /// <summary>What a tool is doing right now, or null when it has finished. Not raised on the UI thread.</summary>
    public event Action<string?>? Activity;

    /// <summary>Something the user has to know that is not part of the reply. Not raised on the UI thread.</summary>
    public event Action<string>? Notice;

    private readonly WebSearchService _webSearch = new();
    private Func<string, CancellationToken, Task<string>>? _searchWeb;
    internal Func<string, CancellationToken, Task<string>> SearchWeb
    {
        get => _searchWeb ?? _webSearch.SearchTopSnippetsForNormalChatAsync;
        set => _searchWeb = value;
    }
    internal Func<string?> FindPython { get; set; } = PythonInterpreter.Find;
    internal int PythonTimeoutMs { get; set; } = PythonSession.DefaultTimeoutMs;
    private Func<string, bool>? _isCanvasRequest;
    internal Func<string, bool> IsCanvasRequest
    {
        get => _isCanvasRequest ?? ShouldRouteToCanvas;
        set => _isCanvasRequest = value;
    }

    /// <summary>
    /// Sends the last user message in <paramref name="messages"/> and adds the reply to the same list.
    /// Every file in <paramref name="files"/> stays part of the conversation, also after the turn it came with.
    /// Throws <see cref="InvalidOperationException"/> with a message for the user when the request fails.
    /// </summary>
    public async Task SendAsync(IList<ChatMessage> messages, IReadOnlyList<ChatDocumentAttachment> files, CancellationToken token, string chatId = "current")
    {
        if (!service.HasCredentialForModel(ModelId))
            throw new InvalidOperationException(WhyNoKey?.Invoke() ?? "Add an OpenRouter key or your own server in Settings to start chatting.");

        ChatMessage[] history = messages.ToArray();
        ChatMessage question = history.Last(message => message.Role == "user");
        string userText = question.Content;
        files = files.ToArray();
        // Recorded before anything is summarised away, so recall_context can still find it.
        using var evidence = new ConversationEvidence(AppDataPaths.Root, "chat-" + chatId,
            string.Join("\n\n", history.Select(message => message.Role + ":\n" + message.Content)));
        try
        {
            await CompactIfNeededAsync(messages, files.Count > 0, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        // Compaction can add notes after the question; they belong to the earlier turns, so the question goes last.
        history = messages.Where(message => message.Role != "system" && message != question).Append(question).ToArray();
        using IDisposable speed = GenerationTelemetry.Use(Speed);
        List<OpenRouterMessage> request = BuildHistory(history, userText, files);
        List<ChatDocumentAttachment> pictures = ChatDocumentContext.SelectVisionAttachments(files, SupportsImages);
        string systemPrompt = await Task.Run(() => AddFiles(BuildSystemPrompt(), userText, history, files, pictures), token);

        var reply = new ChatMessage("assistant", string.Empty) { ModelLabel = service.ResolveModelLabel(ModelId), IsThinkingInProgress = true, IsStreaming = true, IsCanvasDeliveryTurn = IsCanvasRequest(userText) };
        UiThread.Invoke(() => messages.Add(reply));
        await using Turn turn = PrepareTools(userText, reply);

        var received = new StringBuilder();
        var clock = Stopwatch.StartNew();
        long lastUpdate = 0;
        bool first = true;
        try
        {
            void OnToken(string chunk)
            {
                if (string.IsNullOrEmpty(chunk))
                    return;
                string? snapshot = null;
                lock (received)
                {
                    received.Append(chunk);
                    // The first piece always shows at once, because it ends the "Thinking" state.
                    if (first || clock.ElapsedMilliseconds - lastUpdate >= UiUpdateIntervalMs)
                    {
                        snapshot = received.ToString();
                        lastUpdate = clock.ElapsedMilliseconds;
                        first = false;
                    }
                }
                if (snapshot != null)
                    UiThread.Invoke(() =>
                    {
                        reply.IsThinkingInProgress = false;
                        reply.PreferPlainTextRendering = true;
                        reply.SetStreamingContent(ChatReplyText.StripThinkArtifactsForStreaming(snapshot));
                    });
            }

            string webContext = await BuildWebContextAsync(userText, history, token).ConfigureAwait(false);
            // Persona notes ride in the user's turn, as data from the user, and not on a turn that builds a deliverable.
            string persona = Persona == null || turn.CanvasRequested ? string.Empty : await Persona.GetModelContextAsync(token).ConfigureAwait(false);
            bool thinking = EffortPolicy.RequestsReasoning(ThinkingEnabled) && !turn.CanvasRequested;
            request.Add(new OpenRouterMessage("user", AddTurnContext(userText, history[..^1], persona, webContext, thinking), PreserveFullText: true,
                ImageDataUrls: ChatDocumentContext.BuildImageDataUrls(pictures)));
            (int earlier, int promptChars) = (request.Count - 1, request[^1].Text.Length);
            LoopResult result = await RunToolLoopAsync(turn, request, systemPrompt, thinking, OnToken, token).ConfigureAwait(false);
            await BackendLogService.LogEventAsync("OpenRouterLatency",
                $"Model:{service.ResolveModelLabel(ModelId)}\nThinking:{thinking}\nHistoryMessages:{earlier}\nPromptChars:{promptChars}\nToolCalls:{result.ToolCalls}\nElapsedMs:{clock.ElapsedMilliseconds}").ConfigureAwait(false);
            // A canvas page or SVG is checked, and fixed once if needed, before it is shown.
            string finalText = await PreflightCanvasAsync(userText, result.Text ?? string.Empty, token).ConfigureAwait(false);
            Settle(reply, finalText, result.Reasoning, stopped: false, result.Usage);
            RouteToCanvas(reply, userText, finalText);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            string partial;
            lock (received)
                partial = received.ToString();
            if (string.IsNullOrWhiteSpace(partial))
                Remove(messages, reply);
            else
                Settle(reply, partial, string.Empty, stopped: true, usage: null);
        }
        catch (OperationCanceledException)
        {
            Remove(messages, reply);
            throw new InvalidOperationException($"{service.ResolveModelLabel(ModelId)} timed out waiting for a response. The model may be overloaded — wait a moment and try again.");
        }
        catch
        {
            Remove(messages, reply);
            throw;
        }
    }

    public int ContextWindowTokens => Math.Max(512, service.GetApproximateContextWindowTokens(ModelId));

    /// <summary>
    /// How much of the model's context the chat takes: the provider's last exact count plus an estimate of what came
    /// after it, or an estimate of everything before there is one. As in the Windows app.
    /// </summary>
    public (int Tokens, bool HasProviderBaseline) CountContextTokens(IEnumerable<ChatMessage> messages)
    {
        List<ChatMessage> conversation = messages.Where(message => message.Role is "user" or "assistant").ToList();
        int lastExact = conversation.FindLastIndex(message => message.CloudTotalTokens > 0);
        int estimate = service.EstimateConversationTokensForBudget(conversation.Skip(lastExact + 1)
            .Select(message => new OpenRouterMessage(message.Role, ChatReplyText.CleanAssistantContentForOpenRouterHistory(message.Content))));
        return lastExact < 0 ? (estimate, false) : (Math.Max(0, conversation[lastExact].CloudTotalTokens + estimate), true);
    }

    /// <summary>True when the chosen model can look at pictures.</summary>
    public bool SupportsImages => service.SupportsImageInput(ModelId);

    /// <summary>Tells the model which files are attached, which picture is which, and what the documents say.</summary>
    private string AddFiles(string prompt, string userText, IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatDocumentAttachment> files, IReadOnlyList<ChatDocumentAttachment> pictures)
    {
        if (files.Count == 0)
            return prompt;
        prompt += "\n\n" + ChatDocumentContext.BuildAttachedDocumentMemoryBlock(files, userText, imagesAreVisible: pictures.Count > 0);
        prompt = CloudChatPrompts.AppendSystemInstruction(prompt, AttachmentReferenceResolver.BuildVisionOrderNote(pictures.Select(picture => picture.Name)));
        return ChatDocumentContext.AppendAttachedDocumentContextToSystemPrompt(prompt, ChatDocumentContext.BuildPersistentDocumentContextBlock(
            userText, isCloudMode: true, files, messages, service.GetApproximateContextWindowTokens(ModelId)));
    }

    /// <summary>"System Prompt" in Settings; empty for the built-in one.</summary>
    public Func<string> SystemPrompt { get; set; } = () => string.Empty;

    internal string BuildSystemPrompt()
    {
        string label = service.ResolveModelLabel(ModelId);
        string own = SystemPrompt().Trim();
        string prompt = own.Length > 0 ? own : CloudChatPrompts.BuildDefaultAssistantSystemPrompt();
        foreach (string block in new[]
        {
            EffortPolicy.BuildSystemInstruction(),
            CloudChatPrompts.BuildCloudModelSystemInstruction(ModelId, label, string.Empty),
            CloudChatPrompts.BuildCloudWebSearchSystemInstruction(webSearchAvailable: WebSearchEnabled, proactiveWebContextAttached: false),
            CloudChatPrompts.BuildCloudIdentitySystemInstruction(label),
            CloudChatPrompts.LocalMathLatexInstruction,
        })
            prompt = CloudChatPrompts.AppendSystemInstruction(prompt, block);
        return service.BuildSystemPromptForModel(ModelId, prompt);
    }

    /// <summary>
    /// The turns before the question, in their order. When they do not all fit: an early turn on the same subject, the
    /// last ones, and then those closest to the question. Two differences from Windows, on purpose: a question that shares
    /// no word with the chat keeps its history ("and the second one you mentioned?" has none in common), and when the
    /// budget is still too small the oldest turn goes, not the newest.
    /// </summary>
    internal List<OpenRouterMessage> BuildHistory(IReadOnlyList<ChatMessage> messages, string question, IReadOnlyList<ChatDocumentAttachment> files)
    {
        int budget = Math.Max(MinimumHistoryTokens, NormalChatToolHarness.ComputeHistoryTokenBudget(service.GetApproximateContextWindowTokens(ModelId)));
        List<ChatMessage> earlier = LocalChatPrompting.SelectRelevantChatHistory(question, messages, budget, files.ToArray(), keepsContext: _ => true, LocalRequest.Similarity);
        var kept = new List<OpenRouterMessage>();
        for (int index = earlier.Count - 1; index >= 0; index--)
        {
            ChatMessage message = earlier[index];
            string text = message.Role switch
            {
                "user" => message.Content,
                "assistant" => ChatReplyText.CleanAssistantContentForOpenRouterHistory(message.Content),
                _ => string.Empty,
            };
            if (string.IsNullOrWhiteSpace(text))
                continue;
            int tokens = service.EstimateTokenCountForBudget(text);
            if (kept.Count > 0 && tokens > budget)
                break;
            kept.Add(new OpenRouterMessage(message.Role, text));
            budget -= tokens;
        }
        kept.Reverse();
        return kept;
    }

    /// <summary>What travels in front of the user's words, so that the system prompt stays the same from turn to turn.</summary>
    private string AddTurnContext(string userText, IEnumerable<ChatMessage> earlier, string persona, string webContext, bool thinking)
    {
        var blocks = new List<string?>
        {
            persona,
            Skills?.BuildSystemInstruction(userText, "Normal Chat / Cloud or Hybrid Local", capableModel: true, skillToolAvailable: true),
            BuildCanvasInstruction(userText),
            BuildConnectorInstruction(userText),
            BuildCloudCodingSystemInstruction(userText),
            string.IsNullOrWhiteSpace(webContext) ? null
                : "[CLOUD WEB EVIDENCE FOR THIS TURN]\nA proactive web evidence block is attached below. Use it as authoritative for current/source-backed claims.",
            AppendSingleTurnSystemTail(string.Empty, webContext, thinking),
            // The user's standing rules from every earlier turn, including turns the budget left out.
            ConstraintLedger.BuildBlock(earlier.Where(message => message.Role == "user").Select(message => message.Content)),
        };
        string context = string.Join(Environment.NewLine + Environment.NewLine,
            blocks.Where(block => !string.IsNullOrWhiteSpace(block)).Select(block => block!.Trim()));
        return context.Length == 0 ? userText : context + "\n\n" + userText;
    }

    private void Settle(ChatMessage reply, string text, string reasoning, bool stopped, OpenRouterTokenUsage? usage) => UiThread.Invoke(() =>
    {
        string cleaned = string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : ChatReplyText.StripThinkBlocksAndLeadingBlankLines(ChatReplyText.CleanOutputTokens(text));
        if (stopped)
            cleaned = ChatReplyText.AppendGenerationStoppedLabel(cleaned);
        reply.FinalizeStreamingContent(!string.IsNullOrWhiteSpace(cleaned)
            ? cleaned
            : string.IsNullOrWhiteSpace(reasoning) ? ChatReplyText.EmptyStrippedResponseNotice : ChatReplyText.ReasoningOnlyResponseNotice);
        reply.ThinkingContent = ChatReplyText.CleanCloudReasoningForDisplay(reasoning);
        reply.ThinkingHeaderText = string.IsNullOrWhiteSpace(reasoning) ? "Thinking" : "View reasoning";
        reply.IsThinkingInProgress = false;
        reply.IsThinkingExpanded = false;
        reply.IsStreaming = false;
        reply.PreferPlainTextRendering = false;
        reply.ModelLabel = AnsweringModelLabel();
        reply.CloudPromptTokens = usage?.PromptTokens ?? 0;
        reply.CloudCompletionTokens = usage?.CompletionTokens ?? 0;
        reply.CloudTotalTokens = usage?.TotalTokens ?? 0;
    });

    /// <summary>Names the stand-in when the chosen free model was busy and another one answered.</summary>
    private string AnsweringModelLabel()
    {
        string chosen = service.ResolveModelLabel(ModelId), served = service.DetectedModelLabel;
        return service.IsCustomEndpointModel(ModelId) || string.IsNullOrWhiteSpace(served) || string.Equals(served, chosen, StringComparison.OrdinalIgnoreCase)
            ? chosen
            : $"{served} · {chosen} was busy";
    }

    private static void Remove(IList<ChatMessage> messages, ChatMessage reply) => UiThread.Invoke(() =>
    {
        reply.IsThinkingInProgress = false;
        reply.IsStreaming = false;
        messages.Remove(reply);
    });
}
