using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// Replaces older, unimportant turns of a chat with summaries. The rules of the Windows app's
/// RunSmartCompactionIfNeededAsync and RunCloudModeCompactionIfNeededAsync, which differ only in who writes the summary.
/// </summary>
internal static class ChatCompactor
{
    private const string ContextSummaryRole = ChatBranches.ContextSummaryRole;
    private const int RecentMessagesKept = 12;

    public static int EstimateTokens(IEnumerable<ChatMessage> messages) => messages.Sum(message => (message.Content?.Length ?? 0) / 4);

    public static async Task CompactAsync(IList<ChatMessage> messages, bool hasAttachments, bool local,
        Func<List<string>, Task<string>> summarize, Action<bool>? compacting, CancellationToken token)
    {
        ChatMessage[] snapshot = messages.ToArray();
        // Kept as they are: important, pinned and recent messages, and the first request.
        int cutoff = Math.Max(0, snapshot.Length - RecentMessagesKept);
        int firstRequest = Array.FindIndex(snapshot, message => message.Role == "user");
        bool[] kept = snapshot.Select((message, index) =>
            index >= cutoff || message.IsPinned || message.IsCompactionProtected
            || index == firstRequest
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

        compacting?.Invoke(true);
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
                    Summary = await SummarizeAsync(contents).ConfigureAwait(false),
                });
                removed.UnionWith(group);
            }
            if (removed.Count == 0)
            {
                await BackendLogService.LogEventAsync("SmartCompaction", $"{(local ? "Local" : "Cloud")} compaction triggered but nothing removable (candidates={candidates.Count}).").ConfigureAwait(false);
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
                messages.Add(new ChatMessage("system", local
                    ? $"── Context optimized at this point to maintain conversation coherence ── ({removed.Count} messages → {summaries.Count} summaries)"
                    : $"── Cloud context optimized ({removed.Count} messages → {summaries.Count} summaries) ──")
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
            compacting?.Invoke(false);
        }

        // A summary that fails or says nothing gives way to the first words of each message.
        async Task<string> SummarizeAsync(List<string> contents)
        {
            try
            {
                string summary = (await summarize(contents).ConfigureAwait(false)).Trim();
                return summary.Length < 20 ? SmartContextCompactionEngine.BuildFallbackSummary(contents) : summary;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return SmartContextCompactionEngine.BuildFallbackSummary(contents);
            }
        }
    }
}
