using System;
using System.Collections.Generic;
using System.Linq;

namespace Malx_AI
{
    /// <summary>Copies chat messages into and out of a branch, and names branches. Shared by every Axiom app.</summary>
    internal static class ChatBranchStates
    {
        public static ChatMessageState FromMessage(ChatMessage msg)
        {
            return new ChatMessageState
            {
                Id = msg.Id,
                Role = msg.Role,
                Content = msg.Content,
                ThinkingContent = msg.ThinkingContent,
                ThinkingHeaderText = msg.ThinkingHeaderText,
                ModelLabel = msg.ModelLabel,
                Timestamp = msg.Timestamp,
                Importance = msg.Importance.ToString(),
                IsCompactionProtected = msg.IsCompactionProtected,
                IsCompactionMarker = msg.IsCompactionMarker,
                CompactionSummaries = msg.CompactionSummaries,
                CloudPromptTokens = msg.CloudPromptTokens,
                CloudCompletionTokens = msg.CloudCompletionTokens,
                CloudTotalTokens = msg.CloudTotalTokens,
                CanvasReplyText = msg.CanvasReplyText,
                AttachedImageSources = msg.AttachedImageSources?.ToList() ?? new List<string>()
            };
        }

        public static ChatMessage ToMessage(ChatMessageState state)
        {
            return new ChatMessage(state.Role, state.Content)
            {
                Id = state.Id,
                ThinkingContent = state.ThinkingContent,
                ThinkingHeaderText = string.IsNullOrWhiteSpace(state.ThinkingHeaderText) ? "Thinking" : state.ThinkingHeaderText,
                ModelLabel = state.ModelLabel,
                Timestamp = state.Timestamp,
                Importance = Enum.TryParse<MessageImportance>(state.Importance, out var importance) ? importance : MessageImportance.Low,
                IsCompactionProtected = state.IsCompactionProtected,
                CloudPromptTokens = state.CloudPromptTokens,
                CloudCompletionTokens = state.CloudCompletionTokens,
                CloudTotalTokens = state.CloudTotalTokens,
                CanvasReplyText = state.CanvasReplyText,
                AttachedImageSources = state.AttachedImageSources?.ToList() ?? new List<string>()
            };
        }

        public static string ActionLabel(string prefix, string content)
        {
            string firstLine = (content ?? string.Empty)
                .Replace("\r\n", "\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0) ?? "Branch";
            string label = string.IsNullOrWhiteSpace(prefix) ? firstLine : $"{prefix}: {firstLine}";
            return label.Length > 32 ? label[..32] + "..." : label;
        }
    }
}
