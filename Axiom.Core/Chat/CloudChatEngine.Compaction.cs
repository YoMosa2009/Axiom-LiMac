using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>Compresses older, unimportant turns into summaries when a chat gets close to what the model handles reliably.</summary>
public sealed partial class CloudChatEngine
{
    private const string ContextSummaryRole = ChatBranches.ContextSummaryRole;
    private const int MinimumMessagesForCompaction = 8;

    /// <summary>The switch and thresholds; the engine for local models uses the same ones.</summary>
    internal SmartContextCompactionEngine Compaction { get; } = new();

    /// <summary>"Enable automatic context optimization" in Settings; kept in the same file as on Windows.</summary>
    public bool CompactionEnabled
    {
        get => Compaction.IsEnabled;
        set => Compaction.SetEnabled(value);
    }

    /// <summary>True while older turns are being summarised. Not raised on the UI thread.</summary>
    public event Action<bool>? Compacting;

    private Task CompactIfNeededAsync(IList<ChatMessage> messages, bool hasAttachments, CancellationToken token) =>
        messages.Count < MinimumMessagesForCompaction || !service.HasAnyValidCloudCredential
        || !Compaction.ShouldCompact(ChatCompactor.EstimateTokens(messages), service.GetApproximateContextWindowTokens(ModelId), ModelId)
            ? Task.CompletedTask
            : ChatCompactor.CompactAsync(messages, hasAttachments, local: false, async contents => (await service.SendConversationAsync(
                [new OpenRouterMessage("user", SmartContextCompactionEngine.BuildCompressionPrompt(contents))],
                "You are a context compressor. Produce a single concise paragraph. Preserve all key facts, decisions, and code. Output only the summary paragraph — no labels or headings.",
                false, ModelId, null, token).ConfigureAwait(false)).Text ?? string.Empty, Compacting, token);
}
