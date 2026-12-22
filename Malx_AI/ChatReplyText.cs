using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>
    /// Cleans model replies for display and for the next request. Shared by every edition of the app.
    /// </summary>
    internal static class ChatReplyText
    {
        private static readonly Regex QwenThinkBlockStripRegex = new(@"<think>[\s\S]*?</think>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LeadingBlankLinesRegex = new(@"^(?:[^\S\r\n]*\r?\n)+", RegexOptions.Compiled);
        private static readonly Regex CloudHistoryBracketedMetadataBlockRegex = new(@"\[\[(?<label>WEB SEARCH RESULTS|PYTHON RESULT|CALCULATOR RESULTS|VERIFIED CONSTANTS|PRIOR COMPUTATION RESULTS|PYTHON EXECUTION RESULTS)\]\][\s\S]*?\[\[END \k<label>\]\]\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CloudHistoryPlainMetadataBlockRegex = new(@"(?ims)^[ \t]*(?:WEB SEARCH RESULTS|PYTHON RESULT|CALCULATOR RESULTS|VERIFIED CONSTANTS|PRIOR COMPUTATION RESULTS|PYTHON EXECUTION RESULTS)(?::|\s*$)\s*(?:\r?\n)?[\s\S]*?(?=^[ \t]*(?:WEB SEARCH RESULTS|PYTHON RESULT|CALCULATOR RESULTS|VERIFIED CONSTANTS|PRIOR COMPUTATION RESULTS|PYTHON EXECUTION RESULTS)(?::|\s*$)|^\s*$|\z)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

        // Plain text on purpose: a message bubble only switches to HTML rendering when its text
        // looks like markdown, so an HTML placeholder was displayed literally, tags included.
        internal const string EmptyStrippedResponseNotice = "The model did not produce a response for this input.";

        // Shown when the model streamed reasoning but no answer -- usually the whole token budget
        // went to thinking. Naming that is far more actionable than "no response".
        internal const string ReasoningOnlyResponseNotice = "The model spent this turn on reasoning and returned no answer. Open \u201CView reasoning\u201D to see it, or turn Thinking off (or raise the response limit) and try again.";

        internal static string StripThinkBlocksAndLeadingBlankLines(string content)
        {
            if (string.IsNullOrEmpty(content))
                return string.Empty;

            // Normalize reasoning-tag dialects (<thinking>, [THINK], <seed:think>, ...) to the
            // canonical <think> form first so one strip pass covers every local model family.
            string cleaned = QwenThinkBlockStripRegex.Replace(ReasoningParser.NormalizeReasoningMarkers(content), string.Empty);

            // Closing-only </think>: R1-style chat templates open the think block inside the
            // prompt, so the output stream carries only the closer — everything before it is
            // chain-of-thought, not answer. An unclosed <think> is deliberately left intact:
            // StripThinkArtifactsForStreaming uses that marker to hide in-progress reasoning.
            int closeIdx = cleaned.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (closeIdx >= 0)
            {
                int openIdx = cleaned.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
                if (openIdx < 0 || openIdx > closeIdx)
                    cleaned = cleaned[(closeIdx + "</think>".Length)..];
            }

            return LeadingBlankLinesRegex.Replace(cleaned, string.Empty);
        }

        internal static string StripThinkArtifactsForStreaming(string content)
        {
            if (string.IsNullOrEmpty(content))
                return string.Empty;

            string cleaned = StripThinkBlocksAndLeadingBlankLines(content);
            int lastOpenIndex = cleaned.LastIndexOf("<think", StringComparison.OrdinalIgnoreCase);
            int lastCloseIndex = cleaned.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (lastOpenIndex >= 0 && lastOpenIndex > lastCloseIndex)
                cleaned = cleaned[..lastOpenIndex];

            cleaned = RemoveTrailingPartialTag(cleaned, "<think>");
            cleaned = RemoveTrailingPartialTag(cleaned, "</think>");
            return LeadingBlankLinesRegex.Replace(cleaned, string.Empty);
        }

        internal static string RemoveTrailingPartialTag(string content, string fullTag)
        {
            if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(fullTag))
                return content ?? string.Empty;

            int maxPartialLength = Math.Min(fullTag.Length - 1, content.Length);
            for (int partialLength = maxPartialLength; partialLength > 0; partialLength--)
            {
                string suffix = content[^partialLength..];
                if (fullTag.StartsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return content[..^partialLength];
            }

            return content;
        }

        internal static string SanitizeAssistantContentForInference(string content)
        {
            return StripThinkBlocksAndLeadingBlankLines(CleanOutputTokens(content ?? string.Empty));
        }

        internal static string CleanOutputTokens(string raw)
        {
            return raw
                .Replace("<|im_end|>", "", StringComparison.OrdinalIgnoreCase)
                .Replace("<|im_start|>", "", StringComparison.OrdinalIgnoreCase)
                .Replace("<|endoftext|>", "", StringComparison.OrdinalIgnoreCase)
                .Replace("<|eot_id|>", "", StringComparison.OrdinalIgnoreCase)
                .Replace("<|start_header_id|>", "", StringComparison.OrdinalIgnoreCase)
                .Replace("<|end_header_id|>", "", StringComparison.OrdinalIgnoreCase)
                .Replace("<|begin_of_text|>", "", StringComparison.OrdinalIgnoreCase)
                .Replace("<|turn>", "", StringComparison.OrdinalIgnoreCase)
                .Replace("<turn|>", "", StringComparison.OrdinalIgnoreCase)
                .Trim();
        }

        internal static string CleanCloudReasoningForDisplay(string reasoning)
        {
            if (string.IsNullOrWhiteSpace(reasoning))
                return string.Empty;

            string cleaned = CleanOutputTokens(reasoning);
            cleaned = StripThinkBlocksAndLeadingBlankLines(cleaned);
            cleaned = Regex.Replace(cleaned, @"(?:\r?\n){3,}", Environment.NewLine + Environment.NewLine);
            return cleaned.Trim();
        }

        internal static string CleanAssistantContentForOpenRouterHistory(string content)
        {
            string cleaned = SanitizeAssistantContentForInference(content);
            if (string.IsNullOrWhiteSpace(cleaned))
                return string.Empty;

            cleaned = CloudHistoryBracketedMetadataBlockRegex.Replace(cleaned, string.Empty);
            cleaned = CloudHistoryPlainMetadataBlockRegex.Replace(cleaned, string.Empty);
            cleaned = Regex.Replace(cleaned, @"(?:\r?\n){3,}", Environment.NewLine + Environment.NewLine);
            return cleaned.Trim();
        }

        internal static string AppendGenerationStoppedLabel(string content)
        {
            string normalized = (content ?? string.Empty).TrimEnd();
            if (string.IsNullOrWhiteSpace(normalized))
                return string.Empty;

            return normalized + "\n\n<sub>Generation stopped.</sub>";
        }
    }
}
