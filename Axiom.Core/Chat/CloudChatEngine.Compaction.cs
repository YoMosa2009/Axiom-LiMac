using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// Compresses older, unimportant turns into summaries when a chat gets close to what the model handles reliably.
/// Follows MainWindow.RunCloudModeCompactionIfNeededAsync in the Windows app.
/// </summary>
public sealed partial class CloudChatEngine
{
    private const string ContextSummaryRole = ChatBranches.ContextSummaryRole;
    private const int MinimumMessagesForCompaction = 8;
    private const int RecentMessagesKept = 12;

    private readonly SmartContextCompactionEngine _compaction = new();

    /// <summary>"Enable automatic context optimization" in Settings; kept in the same file as on Windows.</summary>
    public bool CompactionEnabled
    {
        get => _compaction.IsEnabled;
        set => _compaction.SetEnabled(value);
    }

    /// <summary>True while older turns are being summarised. Not raised on the UI thread.</summary>
    public event Action<bool>? Compacting;

    private async Task CompactIfNeededAsync(IList<ChatMessage> messages, bool hasAttachments, CancellationToken token)
    {
        ChatMessage[] snapshot = messages.ToArray();
        if (!_compaction.IsEnabled || snapshot.Length < MinimumMessagesForCompaction || !service.HasAnyValidCloudCredential)
            return;
        int estimated = snapshot.Sum(message => Math.Max(0, (message.Content?.Length ?? 0) / 4));
        if (!_compaction.ShouldCompact(estimated, service.GetApproximateContextWindowTokens(ModelId), ModelId))
            return;

        // Kept as they are: important, pinned and recent messages, and the first request.
        int cutoff = Math.Max(0, snapshot.Length - RecentMessagesKept);
        bool[] kept = snapshot.Select((message, index) =>
            index >= cutoff || message.IsPinned || message.IsCompactionProtected
            || (index == 0 && message.Role == "user")
            || SmartContextCompactionEngine.ClassifyImportance(message.Role, message.Content, message.IsPinned || message.IsCompactionProtected, hasAttachments) == MessageImportance.High).ToArray();
        var candidates = new List<(int Index, string Content)>();
        var keptContents = new List<string>();
        for (int index = 0; index < snapshot.Length; index++)
        {
            if (snapshot[index].IsCompactionMarker)
                continue;
            if (kept[index])
                keptContents.Add(snapshot[index].Content ?? string.Empty);
            else
                candidates.Add((index, snapshot[index].Content ?? string.Empty));
        }
        if (candidates.Count < 3)
            return;

        Compacting?.Invoke(true);
        try
        {
            var summaries = new List<CompactionSummaryEntry>();
            var removed = new HashSet<int>();
            foreach (List<int> group in SmartContextCompactionEngine.GroupByTopic(candidates))
            {
                token.ThrowIfCancellationRequested();
                if (group.Count < 2)
                {
                    if ((snapshot[group[0]].Content ?? string.Empty).Length < 60)
                        removed.Add(group[0]);
                    continue;
                }
                List<string> contents = group.Select(index => snapshot[index].Content ?? string.Empty).ToList();
                summaries.Add(new CompactionSummaryEntry
                {
                    TopicLabel = SmartContextCompactionEngine.GenerateTopicLabel(contents),
                    OriginalMessageCount = group.Count,
                    Summary = await SummarizeAsync(contents, token).ConfigureAwait(false),
                });
                removed.UnionWith(group);
            }
            if (removed.Count == 0)
            {
                await BackendLogService.LogEventAsync("SmartCompaction", $"Cloud compaction triggered but nothing removable (candidates={candidates.Count}).").ConfigureAwait(false);
                return;
            }

            removed = SmartContextCompactionEngine.ExtendRemovalToAvoidOrphanedTurns(
                snapshot.Select((message, index) => (message.Role, IsProtected: kept[index])).ToList(), removed);
            List<string> missingTopics = SmartContextCompactionEngine.ValidateCompaction(
                snapshot.Where(message => message.IsPinned).Select(message => message.Content).ToList(), [], keptContents, summaries);
            token.ThrowIfCancellationRequested();

            UiThread.Invoke(() =>
            {
                int insertAt = removed.Max();
                foreach (int index in removed.OrderByDescending(index => index))
                    if (index < messages.Count)
                        messages.RemoveAt(index);
                insertAt = Math.Clamp(insertAt - removed.Count(index => index < insertAt), 0, messages.Count);
                foreach (CompactionSummaryEntry entry in summaries)
                    messages.Insert(insertAt++, new ChatMessage(ContextSummaryRole, $"[Compressed: {entry.TopicLabel}] {entry.Summary}")
                    {
                        Importance = MessageImportance.Low,
                        IsCompactionProtected = true,
                    });
                foreach (string topic in missingTopics)
                    messages.Add(new ChatMessage(ContextSummaryRole, $"[Prior context note] {topic}") { Importance = MessageImportance.High, IsCompactionProtected = true });
                messages.Add(new ChatMessage("system", $"── Cloud context optimized ({removed.Count} messages → {summaries.Count} summaries) ──")
                {
                    IsCompactionMarker = true,
                    CompactionSummaries = summaries,
                });
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The chat goes on uncompacted.
            await BackendLogService.LogErrorAsync("SmartCompaction", ex).ConfigureAwait(false);
        }
        finally
        {
            Compacting?.Invoke(false);
        }
    }

    private async Task<string> SummarizeAsync(List<string> contents, CancellationToken token)
    {
        try
        {
            OpenRouterChatResponse response = await service.SendConversationAsync(
                [new OpenRouterMessage("user", SmartContextCompactionEngine.BuildCompressionPrompt(contents))],
                "You are a context compressor. Produce a single concise paragraph. Preserve all key facts, decisions, and code. Output only the summary paragraph — no labels or headings.",
                false, ModelId, null, token).ConfigureAwait(false);
            string summary = (response.Text ?? string.Empty).Trim();
            return summary.Length < 20 ? SmartContextCompactionEngine.BuildFallbackSummary(contents) : summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SmartContextCompactionEngine.BuildFallbackSummary(contents);
        }
    }
}
