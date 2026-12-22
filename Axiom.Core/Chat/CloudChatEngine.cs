using System.Diagnostics;
using System.Text;
using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// One cloud chat turn: builds the request, streams the reply into a <see cref="ChatMessage"/> and settles it.
/// Follows MainWindow.HandleCloudChatRequestAsync in the Windows app. Not here yet: tools, web search,
/// Skills, connectors, Canvas, and choosing older turns by topic (PORTING.md 2.x).
/// </summary>
public sealed class CloudChatEngine(OpenRouterChatService service)
{
    private const int UiUpdateIntervalMs = 80;
    private const int MinimumHistoryTokens = 6000;
    private const int MaxContinuations = 4;

    public string ModelId { get; set; } = OpenRouterChatService.DefaultModelId;
    public bool ThinkingEnabled { get; set; }

    /// <summary>
    /// Sends the last user message in <paramref name="messages"/> and adds the reply to the same list.
    /// Every file in <paramref name="files"/> stays part of the conversation, also after the turn it came with.
    /// Throws <see cref="InvalidOperationException"/> with a message for the user when the request fails.
    /// </summary>
    public async Task SendAsync(IList<ChatMessage> messages, IReadOnlyList<ChatDocumentAttachment> files, CancellationToken token)
    {
        if (!service.HasCredentialForModel(ModelId))
            throw new InvalidOperationException("Add an OpenRouter key or your own server in Settings to start chatting.");

        ChatMessage[] history = messages.ToArray();
        string userText = history.Last(message => message.Role == "user").Content;
        List<OpenRouterMessage> request = BuildHistory(history[..^1]);
        files = files.ToArray();
        List<ChatDocumentAttachment> pictures = ChatDocumentContext.SelectVisionAttachments(files, SupportsImages);
        request.Add(new OpenRouterMessage("user", AddTurnContext(userText, history[..^1]), PreserveFullText: true,
            ImageDataUrls: ChatDocumentContext.BuildImageDataUrls(pictures)));
        string systemPrompt = await Task.Run(() => AddFiles(BuildSystemPrompt(), userText, history, files, pictures), token);

        var reply = new ChatMessage("assistant", string.Empty) { ModelLabel = service.ResolveModelLabel(ModelId), IsThinkingInProgress = true, IsStreaming = true };
        UiThread.Invoke(() => messages.Add(reply));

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

            var finished = new StringBuilder();
            var reasoning = new List<string>();
            OpenRouterChatResponse response;
            for (int continuations = 0; ; continuations++)
            {
                response = await service.SendConversationStreamAsync(request, systemPrompt, EffortPolicy.RequestsReasoning(ThinkingEnabled),
                    ModelId, onToken: OnToken, cancellationToken: token).ConfigureAwait(false);
                finished.Append(response.Text);
                if (!string.IsNullOrWhiteSpace(response.Reasoning))
                    reasoning.Add(response.Reasoning.Trim());
                if (!response.CutOffByLimit || string.IsNullOrEmpty(response.Text) || continuations >= MaxContinuations)
                    break;
                // Cut off by the output limit: resume instead of waiting for the user to write "continue".
                request.Add(new OpenRouterMessage("assistant", response.Text, PreserveFullText: true));
                request.Add(new OpenRouterMessage("user",
                    "Your reply was cut off by the length limit. Continue from exactly where it stopped. Do not repeat anything or add an introduction.",
                    PreserveFullText: true));
            }
            Settle(reply, finished.ToString(), string.Join("\n\n", reasoning.Distinct()), stopped: false, response.Usage);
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

    internal string BuildSystemPrompt()
    {
        string label = service.ResolveModelLabel(ModelId);
        string prompt = CloudChatPrompts.BuildDefaultAssistantSystemPrompt();
        foreach (string block in new[]
        {
            EffortPolicy.BuildSystemInstruction(),
            CloudChatPrompts.BuildCloudModelSystemInstruction(ModelId, label, string.Empty),
            CloudChatPrompts.BuildCloudWebSearchSystemInstruction(webSearchAvailable: false, proactiveWebContextAttached: false),
            CloudChatPrompts.BuildCloudIdentitySystemInstruction(label),
            CloudChatPrompts.LocalMathLatexInstruction,
        })
            prompt = CloudChatPrompts.AppendSystemInstruction(prompt, block);
        return service.BuildSystemPromptForModel(ModelId, prompt);
    }

    /// <summary>Earlier turns, newest kept first until the model's history budget is used, in their original order.</summary>
    internal List<OpenRouterMessage> BuildHistory(IReadOnlyList<ChatMessage> earlier)
    {
        int budget = Math.Max(MinimumHistoryTokens, NormalChatToolHarness.ComputeHistoryTokenBudget(service.GetApproximateContextWindowTokens(ModelId)));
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

    private static string AddTurnContext(string userText, IEnumerable<ChatMessage> earlier)
    {
        // The user's standing rules from every earlier turn, including turns the budget left out.
        string? rules = ConstraintLedger.BuildBlock(earlier.Where(message => message.Role == "user").Select(message => message.Content));
        return string.IsNullOrWhiteSpace(rules) ? userText : rules.Trim() + "\n\n" + userText;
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
