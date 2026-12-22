using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using LLama.Common;
using LLama.Sampling;
using static Malx_AI.ChatDocumentContext;
using static Malx_AI.ChatReplyText;

namespace Malx_AI
{
    /// <summary>How a chat turn is prepared for a local model. Shared by the Windows app and the Linux and macOS app.</summary>
    internal static class LocalChatPrompting
    {
        internal sealed class PromptInjectionBlockInfo
        {
            public string Label { get; init; } = string.Empty;
            public int TurnAge { get; init; }
            public bool IsCurrentTurn { get; init; }
            public bool IsCurrentPreflight { get; init; }
        }

        internal sealed class ThinkingGateDecision
        {
            public int Score { get; init; }
            public bool UseThinking { get; init; }
            public bool UseReasoningPhaseCap { get; init; }
            public string Decision { get; init; } = string.Empty;
        }

        internal sealed class ChatTurnContextCandidate
        {
            public int UserMessageIndex { get; init; }
            public int StartIndex { get; init; }
            public int EndIndex { get; init; }
            public double Score { get; set; }
        }

        internal sealed class ChatSessionPromptPlan
        {
            public string SystemPrompt = string.Empty;
            public List<ChatMessage> HistoryMessages = new();
            public string UserMessage = string.Empty;
            public InferenceParams InferenceParams = null!;
            public int EstimatedPromptTokens;
        }

        internal static class Gemma4Formatter
        {
            public const string TurnOpen = "<|turn>";
            public const string TurnClose = "<turn|>";
            public const string ThinkControlToken = "<|channel|>thought";

            public static string BuildPrompt(string systemPrompt, IReadOnlyList<(string Role, string Content)> turns, string userPrompt, bool enableThinking)
            {
                var sb = new StringBuilder();
                systemPrompt = FoundationSystemPrompt.Apply(systemPrompt);
                string systemText = enableThinking
                    ? ThinkControlToken + "\n" + systemPrompt
                    : systemPrompt;

                sb.Append(TurnOpen).Append("system\n");
                sb.Append(systemText).Append('\n');
                sb.Append(TurnClose).Append('\n');

                foreach (var (role, content) in turns)
                {
                    sb.Append(TurnOpen).Append(role).Append('\n');
                    sb.Append(content).Append('\n');
                    sb.Append(TurnClose).Append('\n');
                }

                sb.Append(TurnOpen).Append("user\n");
                sb.Append(userPrompt).Append('\n');
                sb.Append(TurnClose).Append('\n');

                sb.Append(TurnOpen).Append("model\n");
                return sb.ToString();
            }
        }

        internal const int ContextSelectionThresholdTokens = 1500;

        // Compaction-generated summaries use this role (not "system") so they survive
        // IsNormalChatNotificationRole's persistence filter, which treats "system" as a
        // disposable toast. ExpandContextSummariesForWireFormat below converts them into a
        // synthetic user/assistant pair before they reach the model, so this role never needs
        // to be understood by NormalizeMessagesForChatSession/BuildChatMlHistoryTurns/
        // BuildOpenRouterConversationHistory.
        internal const string ContextSummaryRole = "context-summary";

        /// <summary>Added to the system prompt of a turn that reasons first, before the final answer delimiter.</summary>
        internal const string LocalThinkingInstruction = "Before answering, reason through this step by step. Work through your logic, consider the evidence from any sources provided, and verify your conclusions before writing your final answer.";

        /// <summary>Qwen3's own switch for reasoning, as the last line of the system prompt.</summary>
        internal static string AppendQwen3ThinkSwitch(string? baseSystemPrompt, bool thinkingEnabled)
        {
            string prompt = (baseSystemPrompt ?? string.Empty).TrimEnd();
            if (prompt.EndsWith("/no_think", StringComparison.OrdinalIgnoreCase))
                prompt = prompt[..^"/no_think".Length].TrimEnd();
            else if (prompt.EndsWith("/think", StringComparison.OrdinalIgnoreCase))
                prompt = prompt[..^"/think".Length].TrimEnd();

            string controlToken = thinkingEnabled ? "/think" : "/no_think";
            _ = BackendLogService.LogEventAsync("Qwen3ThinkSwitch", $"Appended:{controlToken}\nThinkingEnabled:{thinkingEnabled}");
            return string.IsNullOrWhiteSpace(prompt)
                ? controlToken
                : prompt + "\n" + controlToken;
        }

        /// <summary>
        /// Cross-family stop tokens. The executor stops on the model's native end token, but a mismatched template can
        /// leave a model generating past its turn end. Listing every family's turn terminator is a cheap safety net.
        /// </summary>
        internal static List<string> BuildLocalAntiPrompts(bool isGemma4, bool isSubOneB)
        {
            var antiPrompts = new List<string>
            {
                "<|im_end|>", "<|endoftext|>", "<|im_start|>", "<|eot_id|>", "<|start_header_id|>",
                "<end_of_turn>",          // Gemma 1/2/3
                "<|end_of_text|>",        // Llama 3 / Granite
                "<|end_of_role|>",        // Granite role turns
                "<|endofturn|>"           // misc ChatML variants
            };
            if (isGemma4)
            {
                antiPrompts.Add(Gemma4Formatter.TurnClose);
                antiPrompts.Add("<|/channel|>");
            }
            if (isSubOneB)
            {
                antiPrompts.Add("\nSystem:");
                antiPrompts.Add("\nUser:");
                antiPrompts.Add("\nAssistant:");
                antiPrompts.Add("\nRole:");
            }
            return antiPrompts;
        }

        internal static readonly string[] ComplexityReasoningPhrases =
        [
            "debug", "fix this", "why does", "trace", "step by step", "explain how", "walk me through"
        ];

        internal static readonly string[] ComplexityAnalysisWords =
        [
            "design", "architect", "compare", "evaluate", "analyze", "plan"
        ];

        internal static readonly string[] ComplexityConditionalWords =
        [
            "if", "when", "unless", "assuming", "given that"
        ];

        internal static readonly string[] ConversationalFollowUpPhrases =
        [
            "continue", "go on", "expand", "elaborate", "more on that", "what about that", "how about that",
            "based on that", "from that", "compare that", "same topic", "same subject", "tell me more"
        ];

        internal static readonly HashSet<string> CappedInjectionLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            "WEB SEARCH DATA",
            "PROJECT KNOWLEDGE BASE",
            "PRIOR KNOWLEDGE",
            "CALCULATOR TOOL RESULTS"
        };

        internal static readonly HashSet<string> StalePrunableInjectionLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            "WEB SEARCH DATA",
            "PRIOR KNOWLEDGE",
            "CALCULATOR TOOL RESULTS",
            "PYTHON RESULT"
        };

        internal static readonly Regex LabeledInjectionBlockRegex = new(@"\[\[(?<label>[A-Z0-9 _-]+)\]\]\s*(?<body>[\s\S]*?)\s*\[\[END \k<label>\]\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        internal static readonly Regex LocalDocumentContextBlockRegex = new(@"\[\[DOCUMENT CONTEXT\]\]\s*(?<body>[\s\S]*?)\s*\[\[END DOCUMENT CONTEXT\]\]", RegexOptions.Compiled);

        /// <summary>Output budget for a sub-1B model writing a slide outline or chart data.</summary>
        internal const int SubOneBStructuredCanvasMaxTokens = 900;

        internal static bool IsQwen3Model(string modelFilePath)
        {
            if (string.IsNullOrWhiteSpace(modelFilePath))
                return false;

            string fileName = Path.GetFileName(modelFilePath);
            return fileName.Contains("qwen3", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsStrictChatMlModel(string modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName))
            {
                return false;
            }

            return modelName.Contains("NVIDIA-Nemotron-3-Nano-4B-Q4_K_M", StringComparison.OrdinalIgnoreCase)
                   || modelName.Contains("Qwen2.5-4B", StringComparison.OrdinalIgnoreCase)
                   || modelName.Contains("Qwen3", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsGemma4Model(string modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName))
                return false;

            return modelName.Contains("gemma-4", StringComparison.OrdinalIgnoreCase)
                   || modelName.Contains("gemma4", StringComparison.OrdinalIgnoreCase)
                   || modelName.Contains("gemma_4", StringComparison.OrdinalIgnoreCase);
        }

        // Returns true for Gemma 1/2/3/3n — these are loaded via LLamaSharp (not CLI runner)
        // and use the chat template embedded in the GGUF file.
        internal static bool IsGemmaModel(string modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName))
                return false;
            return modelName.Contains("gemma", StringComparison.OrdinalIgnoreCase)
                   && !IsGemma4Model(modelName);
        }

        internal static bool IsMmprojFile(string modelPath)
        {
            string file = System.IO.Path.GetFileName(modelPath);
            return file.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)
                   || file.Contains("mmproj-", StringComparison.OrdinalIgnoreCase);
        }

        // Returns the context size to REQUEST for a model before loading it. The request
        // is an upper bound, not an allocation: BuildSafeModelParams shrinks it from real
        // memory math (GGUF KV geometry vs. free VRAM/RAM). The old file-size table here
        // pre-capped large models at 2-3k tokens regardless of available memory — a 9B
        // quant over 8 GB was stranded at 3,072 even on machines that fit 8k+ comfortably.
        internal static uint GetDefaultContextForModel(string modelFilePath)
        {
            if (IsQwen3Model(modelFilePath)) return 8192u;

            // Prefer the model's trained context from the GGUF header, capped at 16k —
            // beyond that the KV cache dominates desktop memory for little chat benefit.
            GgufModelMetadata? meta = GgufMetadataReader.TryRead(modelFilePath);
            if (meta?.ContextLength is > 0)
                return (uint)Math.Clamp(meta.ContextLength, 1024, 16384);

            return 8192u;
        }

        internal static ChatMessage CloneMessageForInferenceContext(ChatMessage message)
        {
            string content = string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                ? SanitizeAssistantContentForInference(message.Content)
                : message.Content ?? string.Empty;

            return new ChatMessage(message.Role, content)
            {
                Id = message.Id,
                Timestamp = message.Timestamp,
                ModelLabel = message.ModelLabel,
                ThinkingContent = message.ThinkingContent,
                ThinkingHeaderText = message.ThinkingHeaderText,
                IsPinned = message.IsPinned,
                Importance = message.Importance,
                IsCompactionProtected = message.IsCompactionProtected,
                IsCompactionMarker = message.IsCompactionMarker,
                CompactionSummaries = message.CompactionSummaries,
                CloudPromptTokens = message.CloudPromptTokens,
                CloudCompletionTokens = message.CloudCompletionTokens,
                CloudTotalTokens = message.CloudTotalTokens
            };
        }

        internal static InferenceParams CreateGenericInferenceParams(int maxTokens, IEnumerable<string> antiPrompts, float temperature, float minP)
        {
            return new InferenceParams
            {
                MaxTokens = maxTokens,
                AntiPrompts = antiPrompts?.ToList() ?? new List<string>(),
                SamplingPipeline = new DefaultSamplingPipeline
                {
                    Temperature = temperature,
                    MinP = minP,
                    // TopK/TopP were -1 / 1.0, i.e. sample over the ENTIRE vocabulary every
                    // token. On large-vocab models (Gemma's is ~256k) that is a real per-token
                    // cost on both CPU and GPU. A 40-token top-k plus 0.95 nucleus is the
                    // standard quality-neutral default and shrinks the candidate set ~1000x.
                    TopP = 0.95f,
                    TopK = 40,
                    RepeatPenalty = 1.1f
                }
            };
        }

        internal static InferenceParams CreateSubOneBInferenceParams(int maxTokens, IEnumerable<string> antiPrompts)
        {
            return new InferenceParams
            {
                MaxTokens = Math.Clamp(maxTokens, 128, 768),
                AntiPrompts = antiPrompts?.ToList() ?? new List<string>(),
                SamplingPipeline = new DefaultSamplingPipeline
                {
                    Temperature = 0.15f,
                    MinP = 0.03f,
                    TopP = 0.9f,
                    TopK = 20,
                    RepeatPenalty = 1.18f
                }
            };
        }

        /// <summary>
        /// Sampling for a small model filling in Axiom's outline format. Low temperature keeps it
        /// on the format; the repeat penalty stays light because the format repeats its own
        /// keywords ("SLIDE:", "- ") every few lines, which the usual sub-1B penalty of 1.18
        /// pushes the model away from.
        /// </summary>
        internal static InferenceParams CreateSmallModelStructuredParams(int maxTokens, IEnumerable<string> antiPrompts)
        {
            return new InferenceParams
            {
                MaxTokens = Math.Clamp(maxTokens, 256, SubOneBStructuredCanvasMaxTokens),
                AntiPrompts = antiPrompts?.ToList() ?? new List<string>(),
                SamplingPipeline = new DefaultSamplingPipeline
                {
                    Temperature = 0.3f,
                    MinP = 0.05f,
                    TopP = 0.9f,
                    TopK = 30,
                    RepeatPenalty = 1.05f
                }
            };
        }

        internal static InferenceParams CloneInferenceParams(InferenceParams source, int? maxTokens = null)
        {
            var clone = new InferenceParams
            {
                MaxTokens = maxTokens ?? source.MaxTokens,
                AntiPrompts = source.AntiPrompts?.ToList() ?? new List<string>(),
                SamplingPipeline = source.SamplingPipeline
            };
            return clone;
        }

        internal static string BuildSubOneBNormalChatSystemPrompt(string currentPrompt, bool hasWebContext, bool hasDocumentContext)
        {
            string compactPrompt = ClipForSubOneBPrompt(currentPrompt, 3200);
            string evidenceRule = hasWebContext || hasDocumentContext
                ? "Use the provided context first. If the answer is not in the context, say what is missing."
                : "Use general knowledge when enough. If unsure, say so briefly.";

            var sb = new StringBuilder();
            sb.AppendLine("You are Axiom running a very small local model.");
            sb.AppendLine("Follow the latest user task only.");
            sb.AppendLine("Do not repeat system text, role text, labels, or the user's question.");
            sb.AppendLine("Answer directly in short clear sentences.");
            sb.AppendLine("For code, output only working code plus a brief note if needed.");
            sb.AppendLine("For math, give the result and only the necessary steps.");
            sb.AppendLine(evidenceRule);
            if (!string.IsNullOrWhiteSpace(compactPrompt))
            {
                sb.AppendLine();
                sb.AppendLine("[IMPORTANT CONTEXT]");
                sb.AppendLine(compactPrompt);
                sb.AppendLine("[/IMPORTANT CONTEXT]");
            }

            return sb.ToString().Trim();
        }

        internal static string BuildSubOneBNormalChatUserTurn(string userTurn)
        {
            string task = (userTurn ?? string.Empty).Trim();
            return "TASK:\n" + task + "\n\nWrite the final answer now. Do not restate the task.";
        }

        internal static string ClipForSubOneBPrompt(string text, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length <= maxChars)
                return text ?? string.Empty;

            int head = Math.Max(400, maxChars / 3);
            int tail = Math.Max(400, maxChars - head - 80);
            return text[..head].TrimEnd()
                + "\n[...middle context omitted for tiny local model...]\n"
                + text[^tail..].TrimStart();
        }

        internal static string BuildStrictChatMlPrompt(string systemPrompt, string userPrompt)
        {
            return BuildStrictChatMlPrompt(systemPrompt, null, userPrompt);
        }

        internal static string BuildStrictChatMlPrompt(string systemPrompt, IReadOnlyList<(string Role, string Content)>? historyTurns, string userPrompt)
        {
            var sb = new StringBuilder();
            sb.Append("<|im_start|>system\n").Append(FoundationSystemPrompt.Apply(systemPrompt)).Append("<|im_end|>\n");

            foreach (var (role, content) in historyTurns ?? [])
                sb.Append("<|im_start|>").Append(role).Append('\n').Append(content).Append("<|im_end|>\n");

            sb.Append("<|im_start|>user\n").Append(userPrompt).Append("<|im_end|>\n<|im_start|>assistant\n");
            return sb.ToString();
        }

        internal static string BuildStrictChatMlContinuationPrompt(string userPrompt)
        {
            return "<|im_end|>\n<|im_start|>user\n"
                + (userPrompt ?? string.Empty)
                + "<|im_end|>\n<|im_start|>assistant\n";
        }

        internal static List<(string Role, string Content)> BuildChatMlHistoryTurns(IEnumerable<ChatMessage> selectedMessages)
        {
            var turns = new List<(string Role, string Content)>();
            foreach (var msg in selectedMessages ?? [])
            {
                if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(msg.Content))
                        turns.Add(("user", msg.Content));
                    continue;
                }

                if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    string cleaned = SanitizeAssistantContentForInference(msg.Content);
                    if (!string.IsNullOrWhiteSpace(cleaned)
                        && turns.Count > 0
                        && string.Equals(turns[^1].Role, "user", StringComparison.OrdinalIgnoreCase))
                        turns.Add(("assistant", cleaned));
                }
            }

            return turns;
        }

        internal static bool IsLikelyConversationFollowUp(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            string lower = message.Trim().ToLowerInvariant();
            if (ContainsDocumentFollowUpCue(lower))
                return true;

            if (ConversationalFollowUpPhrases.Any(lower.Contains))
                return true;

            if (lower.Length <= 80 && Regex.IsMatch(lower, @"\b(it|that|this|they|them|those|these|same|again|also)\b", RegexOptions.IgnoreCase))
                return true;

            return false;
        }

        internal static HashSet<string> ExtractSignificantWords(string text)
        {
            var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "the","and","for","with","that","this","from","into","about","have","has","are",
                "was","were","will","just","what","how","can","does","please","make","create",
                "write","give","need","want","should","could","would","also","like","using","you",
                "your","they","them","their","there","here","then","than"
            };

            return Regex.Matches(text ?? string.Empty, @"\b[a-z][a-z0-9_]{2,}\b", RegexOptions.IgnoreCase)
                .Select(m => m.Value)
                .Where(w => !stopWords.Contains(w))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        internal static double ComputeWordOverlapRatio(HashSet<string> leftWords, HashSet<string> rightWords)
        {
            if (leftWords.Count == 0 || rightWords.Count == 0)
                return 0;

            int overlap = leftWords.Intersect(rightWords, StringComparer.OrdinalIgnoreCase).Count();
            return (double)overlap / Math.Max(leftWords.Count, rightWords.Count);
        }

        internal static int ScoreQueryComplexity(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return 0;

            int score = 0;
            int questionMarks = message.Count(c => c == '?');
            if (questionMarks > 1)
                score += (questionMarks - 1) * 2;

            string lower = message.ToLowerInvariant();
            if (ComplexityReasoningPhrases.Any(lower.Contains))
                score += 2;
            if (ComplexityAnalysisWords.Any(w => Regex.IsMatch(lower, $@"\b{Regex.Escape(w)}\b")))
                score += 2;
            if (ComplexityConditionalWords.Any(w => Regex.IsMatch(lower, $@"\b{Regex.Escape(w)}\b")))
                score += 1;
            if (message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 120)
                score += 1;

            return Math.Clamp(score, 0, 10);
        }

        internal static ThinkingGateDecision EvaluateThinkingGate(string message, bool toggleEnabled)
        {
            int score = ScoreQueryComplexity(message);
            if (!toggleEnabled)
            {
                return new ThinkingGateDecision
                {
                    Score = score,
                    UseThinking = false,
                    UseReasoningPhaseCap = false,
                    Decision = "ToggleOff"
                };
            }

            if (score <= 2)
            {
                return new ThinkingGateDecision
                {
                    Score = score,
                    UseThinking = false,
                    UseReasoningPhaseCap = false,
                    Decision = "BypassThinking"
                };
            }

            if (score >= 8)
            {
                return new ThinkingGateDecision
                {
                    Score = score,
                    UseThinking = true,
                    UseReasoningPhaseCap = true,
                    Decision = "ThinkingCapped400"
                };
            }

            return new ThinkingGateDecision
            {
                Score = score,
                UseThinking = true,
                UseReasoningPhaseCap = false,
                Decision = "ThinkingNormal"
            };
        }

        internal static string CapOversizedInjectionBlock(string prompt, string label)
        {
            if (string.IsNullOrWhiteSpace(prompt) || string.IsNullOrWhiteSpace(label))
                return prompt;

            string pattern = $@"\[\[{Regex.Escape(label)}\]\]\s*(?<body>[\s\S]*?)\s*\[\[END {Regex.Escape(label)}\]\]";
            return Regex.Replace(prompt, pattern, match =>
            {
                string body = match.Groups["body"].Value.Trim();
                if (body.Length <= 1200)
                    return match.Value;

                int cut = body.LastIndexOf(' ', 1200);
                if (cut <= 0)
                    cut = 1200;

                string truncated = body[..cut].TrimEnd() + "...";
                return $"[[{label}]]\n{truncated}\n[[END {label}]]";
            }, RegexOptions.IgnoreCase);
        }

        internal static string CapOversizedInjections(string prompt)
        {
            string result = prompt ?? string.Empty;
            foreach (string label in CappedInjectionLabels)
                result = CapOversizedInjectionBlock(result, label);
            return result;
        }

        internal static string PruneStaleToolInjections(string prompt, IReadOnlyList<PromptInjectionBlockInfo> injections, string currentUserMessage)
        {
            if (string.IsNullOrWhiteSpace(prompt) || injections == null || injections.Count == 0)
                return prompt;

            string result = prompt;
            foreach (PromptInjectionBlockInfo injection in injections)
            {
                if (injection.IsCurrentTurn || injection.IsCurrentPreflight || injection.TurnAge <= 2)
                    continue;
                if (!StalePrunableInjectionLabels.Contains(injection.Label))
                    continue;

                string pattern = $@"\[\[{Regex.Escape(injection.Label)}\]\]\s*(?<body>[\s\S]*?)\s*\[\[END {Regex.Escape(injection.Label)}\]\]\s*";
                Match match = Regex.Match(result, pattern, RegexOptions.IgnoreCase);
                if (!match.Success)
                    continue;

                double overlap = WebSearchService.GetWordOverlap(match.Groups["body"].Value, currentUserMessage);
                if (overlap < 0.15)
                    result = result.Remove(match.Index, match.Length);
            }

            return result.Trim();
        }

        internal static List<PromptInjectionBlockInfo> CollectPromptInjectionInfos(IEnumerable<ChatMessage> selectedMessages)
        {
            var infos = new List<PromptInjectionBlockInfo>();
            if (selectedMessages == null)
                return infos;

            int userTurnIndex = -1;
            foreach (ChatMessage message in selectedMessages)
            {
                if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
                    userTurnIndex++;

                if (string.IsNullOrWhiteSpace(message.Content))
                    continue;

                foreach (Match match in LabeledInjectionBlockRegex.Matches(message.Content))
                {
                    infos.Add(new PromptInjectionBlockInfo
                    {
                        Label = match.Groups["label"].Value.Trim(),
                        TurnAge = Math.Max(0, userTurnIndex),
                        IsCurrentTurn = false,
                        IsCurrentPreflight = false
                    });
                }
            }

            if (infos.Count == 0)
                return infos;

            int latestTurn = infos.Max(i => i.TurnAge);
            return infos.Select(i => new PromptInjectionBlockInfo
            {
                Label = i.Label,
                TurnAge = Math.Max(0, latestTurn - i.TurnAge + 1),
                IsCurrentTurn = false,
                IsCurrentPreflight = false
            }).ToList();
        }

        internal static string ApplyPreInferenceContextReduction(string prompt, IReadOnlyList<PromptInjectionBlockInfo> injections, string currentUserMessage)
        {
            string capped = CapOversizedInjections(prompt);
            return PruneStaleToolInjections(capped, injections, currentUserMessage);
        }

        internal static string ShrinkDocumentContextBlock(string systemPrompt)
        {
            Match match = LocalDocumentContextBlockRegex.Match(systemPrompt ?? string.Empty);
            if (!match.Success)
                return systemPrompt ?? string.Empty;

            string body = match.Groups["body"].Value;
            if (body.Length <= 1000)
                return systemPrompt!;

            string truncated = body[..(body.Length / 2)].TrimEnd()
                + "\n[...document context truncated to fit the model's context window]";
            return systemPrompt!.Remove(match.Index, match.Length)
                .Insert(match.Index, $"[[DOCUMENT CONTEXT]]\n{truncated}\n[[END DOCUMENT CONTEXT]]");
        }

        // Compaction can insert a "context-summary" entry at an arbitrary position in history
        // (wherever the compacted group happened to be), so the message immediately before or
        // after it could be either role. Expanding it into a self-contained user/assistant pair
        // means it always forms a well-formed alternating unit regardless of its neighbors,
        // instead of risking silent collapse in NormalizeMessagesForChatSession's consecutive-
        // user handling.
        internal static List<ChatMessage> ExpandContextSummariesForWireFormat(List<ChatMessage> messages)
        {
            var expanded = new List<ChatMessage>(messages.Count);
            foreach (ChatMessage message in messages)
            {
                if (string.Equals(message.Role, ContextSummaryRole, StringComparison.OrdinalIgnoreCase))
                {
                    expanded.Add(new ChatMessage("user",
                        $"(System note) Retain this summary of earlier discussion for context:\n{message.Content}"));
                    expanded.Add(new ChatMessage("assistant", "Understood — I'll keep that context in mind."));
                }
                else
                {
                    expanded.Add(message);
                }
            }
            return expanded;
        }

        internal static List<ChatMessage> NormalizeMessagesForChatSession(IEnumerable<ChatMessage> messages)
        {
            var normalized = new List<ChatMessage>();
            if (messages == null)
                return normalized;

            ChatMessage? pendingUser = null;
            foreach (ChatMessage message in messages)
            {
                if (message == null)
                    continue;

                ChatMessage normalizedMessage = CloneMessageForInferenceContext(message);
                if (string.IsNullOrWhiteSpace(normalizedMessage.Content))
                    continue;

                if (string.Equals(normalizedMessage.Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    pendingUser = normalizedMessage;
                    continue;
                }

                if (string.Equals(normalizedMessage.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    if (pendingUser != null)
                    {
                        normalized.Add(pendingUser);
                        pendingUser = null;
                    }

                    if (normalized.Count > 0 && string.Equals(normalized[^1].Role, "user", StringComparison.OrdinalIgnoreCase))
                        normalized.Add(normalizedMessage);
                }
            }

            if (pendingUser != null)
                normalized.Add(pendingUser);

            return normalized;
        }

        internal static List<ChatMessage> ReduceHistoryForSubOneB(IReadOnlyList<ChatMessage> selectedMessages)
        {
            if (selectedMessages == null || selectedMessages.Count == 0)
                return new List<ChatMessage>();

            var reduced = selectedMessages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                .TakeLast(4)
                .Select(CloneMessageForInferenceContext)
                .ToList();

            const int maxCharsPerMessage = 900;
            for (int i = 0; i < reduced.Count; i++)
            {
                string content = reduced[i].Content ?? string.Empty;
                if (content.Length <= maxCharsPerMessage)
                    continue;

                reduced[i] = new ChatMessage(
                    reduced[i].Role,
                    content[..350].TrimEnd()
                    + "\n[...older content shortened for tiny local model...]\n"
                    + content[^450..].TrimStart())
                {
                    Id = reduced[i].Id,
                    Timestamp = reduced[i].Timestamp,
                    ModelLabel = reduced[i].ModelLabel,
                    Importance = reduced[i].Importance
                };
            }

            return reduced;
        }

        // Milder counterpart of ReduceHistoryForSubOneB for compact (1-4B) local models: they hold
        // a conversation well but lose instruction-following precision when many long turns are
        // replayed, and every replayed token is decode latency. Recent turns stay whole enough to
        // preserve continuity; only genuinely long messages get middle-clipped.
        internal static List<ChatMessage> ReduceHistoryForCompactLocalModel(IReadOnlyList<ChatMessage> selectedMessages)
        {
            if (selectedMessages == null || selectedMessages.Count == 0)
                return new List<ChatMessage>();

            var reduced = selectedMessages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                .TakeLast(12)
                .Select(CloneMessageForInferenceContext)
                .ToList();

            const int maxCharsPerMessage = 2600;
            for (int i = 0; i < reduced.Count; i++)
            {
                string content = reduced[i].Content ?? string.Empty;
                if (content.Length <= maxCharsPerMessage)
                    continue;

                reduced[i] = new ChatMessage(
                    reduced[i].Role,
                    content[..1000].TrimEnd()
                    + "\n[...older content shortened for compact local model...]\n"
                    + content[^1400..].TrimStart())
                {
                    Id = reduced[i].Id,
                    Timestamp = reduced[i].Timestamp,
                    ModelLabel = reduced[i].ModelLabel,
                    Importance = reduced[i].Importance
                };
            }

            return reduced;
        }

        internal static string SanitizeAssistantOutput(string output, bool calculatorUsed)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            string sanitized = output;
            sanitized = Regex.Replace(sanitized,
                @"\[\[CALCULATOR TOOL RESULTS\]\][\s\S]*?\[\[END CALCULATOR TOOL RESULTS\]\]",
                string.Empty,
                RegexOptions.IgnoreCase);
            sanitized = Regex.Replace(sanitized,
                @"\[PAUSE:\s*PYTHON_MATH\s*\|[\s\S]*?\]",
                string.Empty,
                RegexOptions.IgnoreCase);

            if (calculatorUsed)
            {
                sanitized = Regex.Replace(sanitized,
                    @"```python[\s\S]*?```",
                    string.Empty,
                    RegexOptions.IgnoreCase);
            }

            return sanitized.Trim();
        }

        internal static List<(string Role, string Content)> BuildGemma4HistoryTurns(IEnumerable<ChatMessage> selectedMessages)
        {
            var turns = new List<(string Role, string Content)>();
            foreach (var msg in selectedMessages)
            {
                if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(msg.Content))
                        turns.Add(("user", msg.Content));
                    continue;
                }

                if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    string cleanedAssistant = SanitizeAssistantContentForInference(msg.Content);
                    cleanedAssistant = ReasoningParser.Parse(cleanedAssistant, true).Answer;
                    if (!string.IsNullOrWhiteSpace(cleanedAssistant)
                        && turns.Count > 0
                        && string.Equals(turns[^1].Role, "user", StringComparison.OrdinalIgnoreCase))
                        turns.Add(("model", cleanedAssistant));
                }
            }

            return turns;
        }

        /// <summary>
        /// Guarantees the rendered single-shot prompt fits the loaded model's context window.
        /// An oversized decode does not throw — llama.cpp asserts and aborts the entire process
        /// (ucrtbase 0xc0000409) — so this trims, in order: oldest history turns, the document
        /// context block, then system/user text, until the prompt plus the generation reserve fit.
        /// </summary>
        internal static string FitLocalPromptToContextWindow(
            string systemPrompt,
            List<(string Role, string Content)> historyTurns,
            string userPrompt,
            bool isGemma4,
            InferenceParams inferenceParams,
            int contextSize,
            Func<string, int> countTokens)
        {
            int generationReserve = EffortPolicy.LocalGenerationReserve(inferenceParams?.MaxTokens ?? 2048, contextSize);
            int promptBudget = contextSize - generationReserve - 64;
            if (promptBudget < 512)
                promptBudget = Math.Max(384, contextSize / 2);

            string system = systemPrompt ?? string.Empty;
            var turns = new List<(string Role, string Content)>(historyTurns ?? []);
            string user = userPrompt ?? string.Empty;

            string BuildPrompt() => isGemma4
                ? Gemma4Formatter.BuildPrompt(system, turns, user, false)
                : BuildStrictChatMlPrompt(system, turns, user);

            string prompt = BuildPrompt();
            int initialTokens = countTokens(prompt);
            if (initialTokens <= promptBudget)
                return prompt;

            while (turns.Count > 0)
            {
                turns.RemoveAt(0);
                prompt = BuildPrompt();
                if (countTokens(prompt) <= promptBudget)
                {
                    LogLocalPromptFitGuard(contextSize, promptBudget, initialTokens, countTokens(prompt), historyTurns?.Count - turns.Count ?? 0);
                    return prompt;
                }
            }

            for (int attempt = 0; attempt < 8; attempt++)
            {
                // The document block now lives in the user turn; shrink it there first, then
                // fall back to the system prompt (older callers may still place it there).
                string shrunkUser = ShrinkDocumentContextBlock(user);
                string shrunkSystem = ShrinkDocumentContextBlock(system);
                if (string.Equals(shrunkUser, user, StringComparison.Ordinal)
                    && string.Equals(shrunkSystem, system, StringComparison.Ordinal))
                    break;

                user = shrunkUser;
                system = shrunkSystem;
                prompt = BuildPrompt();
                if (countTokens(prompt) <= promptBudget)
                {
                    LogLocalPromptFitGuard(contextSize, promptBudget, initialTokens, countTokens(prompt), historyTurns?.Count ?? 0);
                    return prompt;
                }
            }

            int tokens = countTokens(prompt);
            while (tokens > promptBudget && system.Length > 800)
            {
                system = system[..(system.Length * 3 / 4)];
                prompt = BuildPrompt();
                tokens = countTokens(prompt);
            }

            while (tokens > promptBudget && user.Length > 400)
            {
                user = user[..(user.Length * 3 / 4)];
                prompt = BuildPrompt();
                tokens = countTokens(prompt);
            }

            LogLocalPromptFitGuard(contextSize, promptBudget, initialTokens, countTokens(prompt), historyTurns?.Count ?? 0);
            return prompt;
        }

        /// <summary>
        /// Tokenizer-verified fit guard for the ChatSession (non-strict-template) path. That
        /// path decodes the system prompt, every replayed history message, and the user turn
        /// natively without ever passing through <see cref="FitLocalPromptToContextWindow"/>,
        /// so an attached-document turn could overflow the context window and abort llama.cpp
        /// — killing the process. Trims, in order: oldest history messages, the document
        /// context block, the system tail, then the user tail; as a last resort it shrinks
        /// the generation reserve instead of refusing the turn.
        /// </summary>
        internal static ChatSessionPromptPlan FitChatSessionPlanToContextWindow(
            string systemPrompt,
            IEnumerable<ChatMessage> historyMessages,
            string userMessage,
            InferenceParams inferenceParams,
            int contextSize,
            Func<string, int> countTokens)
        {
            int generationReserve = EffortPolicy.LocalGenerationReserve(inferenceParams?.MaxTokens ?? 2048, contextSize);

            List<ChatMessage> history = NormalizeMessagesForChatSession(historyMessages);
            string system = systemPrompt ?? string.Empty;
            string user = userMessage ?? string.Empty;

            // Chat templates wrap every message in role markers the raw token count misses.
            int TemplateOverhead() => (history.Count + 2) * 16 + 128;
            int PromptBudget() => contextSize - generationReserve - TemplateOverhead();
            int TotalTokens() => countTokens(system)
                + history.Sum(m => countTokens(m.Content ?? string.Empty))
                + countTokens(user);

            int initialTokens = TotalTokens();
            int tokens = initialTokens;
            int droppedMessages = 0;

            while (tokens > PromptBudget() && history.Count > 0)
            {
                history.RemoveAt(0);
                droppedMessages++;
                tokens = TotalTokens();
            }

            for (int attempt = 0; attempt < 8 && tokens > PromptBudget(); attempt++)
            {
                // The document block rides in the user turn now; shrink it there first.
                string shrunkUser = ShrinkDocumentContextBlock(user);
                string shrunkSystem = ShrinkDocumentContextBlock(system);
                if (string.Equals(shrunkUser, user, StringComparison.Ordinal)
                    && string.Equals(shrunkSystem, system, StringComparison.Ordinal))
                    break;

                user = shrunkUser;
                system = shrunkSystem;
                tokens = TotalTokens();
            }

            while (tokens > PromptBudget() && system.Length > 800)
            {
                system = system[..(system.Length * 3 / 4)];
                tokens = TotalTokens();
            }

            while (tokens > PromptBudget() && user.Length > 400)
            {
                user = user[..(user.Length * 3 / 4)];
                tokens = TotalTokens();
            }

            InferenceParams fittedParams = inferenceParams!;
            if (tokens > PromptBudget())
            {
                int remainingForGeneration = contextSize - tokens - TemplateOverhead();
                if (remainingForGeneration >= 256)
                    fittedParams = CloneInferenceParams(inferenceParams!, remainingForGeneration);
            }

            if (tokens != initialTokens || droppedMessages > 0)
            {
                _ = BackendLogService.LogEventAsync(
                    "LocalPromptFitGuard",
                    $"Path:ChatSession\nCtx:{contextSize}\nBudget:{PromptBudget()}\nInitialTokens:{initialTokens}\nFinalTokens:{tokens}\nHistoryMessagesDropped:{droppedMessages}\nMaxTokens:{fittedParams?.MaxTokens ?? 0}");
            }

            return new ChatSessionPromptPlan
            {
                SystemPrompt = system,
                HistoryMessages = history,
                UserMessage = user,
                InferenceParams = fittedParams!,
                EstimatedPromptTokens = tokens
            };
        }

        private static void LogLocalPromptFitGuard(int contextSize, int promptBudget, int initialTokens, int finalTokens, int droppedTurns)
        {
            _ = BackendLogService.LogEventAsync(
                "LocalPromptFitGuard",
                $"Ctx:{contextSize}\nBudget:{promptBudget}\nInitialTokens:{initialTokens}\nFinalTokens:{finalTokens}\nHistoryTurnsDropped:{droppedTurns}");
        }

        internal static List<ChatMessage> SelectRelevantChatHistory(string currentUserMessage, IReadOnlyList<ChatMessage> sourceMessages, int contextBudget, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments,
            Func<string, bool> keepsContext, Func<string?, string?, double> similarity)
        {
            var allMessages = (sourceMessages ?? [])
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(m.Role, ContextSummaryRole, StringComparison.OrdinalIgnoreCase))
                .Where(m => !string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                         || !string.IsNullOrWhiteSpace(m.Content))
                .Select(CloneMessageForInferenceContext)
                .ToList();
            allMessages = ExpandContextSummariesForWireFormat(allMessages);

            if (allMessages.Count > 0
                && string.Equals(allMessages[^1].Role, "user", StringComparison.OrdinalIgnoreCase)
                && string.Equals(allMessages[^1].Content?.Trim(), currentUserMessage?.Trim(), StringComparison.Ordinal))
            {
                allMessages.RemoveAt(allMessages.Count - 1);
            }

            bool shouldStartFresh = false;
            if (allMessages.Count >= 4 && !string.IsNullOrWhiteSpace(currentUserMessage))
            {
                if (!IsLikelyConversationFollowUp(currentUserMessage)
                    && !keepsContext(currentUserMessage)
                    && !ShouldInjectPersistentDocumentContext(currentUserMessage, chatDocuments, sourceMessages))
                {
                    HashSet<string> currentWords = ExtractSignificantWords(currentUserMessage);
                    if (currentWords.Count >= 3)
                    {
                        List<string> recentUserMessages = allMessages
                            .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Content))
                            .TakeLast(3)
                            .Select(m => m.Content)
                            .ToList();

                        if (recentUserMessages.Count > 0)
                        {
                            double maxRecentOverlap = recentUserMessages
                                .Select(message => similarity(currentUserMessage, message))
                                .DefaultIfEmpty(0)
                                .Max();

                            shouldStartFresh = maxRecentOverlap < 0.08 && ScoreQueryComplexity(currentUserMessage) <= 6;
                        }
                    }
                }
            }

            if (shouldStartFresh)
            {
                _ = BackendLogService.LogEventAsync(
                    "ContextSelection",
                    $"Selected:0\nDiscarded:{allMessages.Count}\nReason:TopicShiftReset\nPrompt:{currentUserMessage}");
                return new List<ChatMessage>();
            }

            // Scale the keep-everything threshold with the context window: a fixed 1500-token
            // gate throws away history that an 8k+ context could easily hold.
            int keepAllThreshold = Math.Max(ContextSelectionThresholdTokens, (int)(contextBudget * 0.35));
            int totalTokens = allMessages.Sum(m => Math.Max(0, (m.Content?.Length ?? 0) / 4));
            if (totalTokens <= keepAllThreshold)
                return allMessages;

            var userIndices = new List<int>();
            for (int i = 0; i < allMessages.Count; i++)
            {
                if (string.Equals(allMessages[i].Role, "user", StringComparison.OrdinalIgnoreCase))
                    userIndices.Add(i);
            }

            if (userIndices.Count <= 1)
                return allMessages;

            var candidates = new List<ChatTurnContextCandidate>();
            for (int i = 0; i < userIndices.Count - 1; i++)
            {
                int startIndex = userIndices[i];
                int endIndex = (i + 1 < userIndices.Count) ? userIndices[i + 1] - 1 : allMessages.Count - 1;
                candidates.Add(new ChatTurnContextCandidate
                {
                    UserMessageIndex = i,
                    StartIndex = startIndex,
                    EndIndex = endIndex,
                    Score = similarity(currentUserMessage, allMessages[startIndex].Content)
                });
            }

            int firstThirdCount = Math.Max(1, candidates.Count / 3);
            ChatTurnContextCandidate? anchor = candidates
                .Take(firstThirdCount)
                .OrderByDescending(c => c.Score)
                .ThenBy(c => c.StartIndex)
                .FirstOrDefault();

            if (anchor == null || anchor.Score <= 0)
                anchor = candidates.FirstOrDefault();

            var selectedRanges = new HashSet<int>();
            void IncludeRange(ChatTurnContextCandidate? candidate)
            {
                if (candidate == null)
                    return;

                for (int i = candidate.StartIndex; i <= candidate.EndIndex; i++)
                    selectedRanges.Add(i);
            }

            IncludeRange(anchor);

            int recentUserCount = Math.Min(2, userIndices.Count);
            for (int i = userIndices.Count - recentUserCount; i < userIndices.Count; i++)
            {
                if (i < 0)
                    continue;

                int startIndex = userIndices[i];
                int endIndex = i + 1 < userIndices.Count ? userIndices[i + 1] - 1 : allMessages.Count - 1;
                for (int msgIndex = startIndex; msgIndex <= endIndex; msgIndex++)
                    selectedRanges.Add(msgIndex);
            }

            int selectedTokens = selectedRanges.Sum(i => Math.Max(0, (allMessages[i].Content?.Length ?? 0) / 4));
            foreach (var candidate in candidates
                .Where(c => anchor == null || c.StartIndex != anchor.StartIndex)
                .OrderByDescending(c => c.Score)
                .ThenByDescending(c => c.StartIndex))
            {
                bool alreadyIncluded = Enumerable.Range(candidate.StartIndex, candidate.EndIndex - candidate.StartIndex + 1)
                    .All(selectedRanges.Contains);
                if (alreadyIncluded)
                    continue;

                int candidateTokens = 0;
                for (int i = candidate.StartIndex; i <= candidate.EndIndex; i++)
                    candidateTokens += Math.Max(0, (allMessages[i].Content?.Length ?? 0) / 4);

                if (selectedTokens + candidateTokens > contextBudget && selectedRanges.Count > 0)
                    continue;

                for (int i = candidate.StartIndex; i <= candidate.EndIndex; i++)
                    selectedRanges.Add(i);
                selectedTokens += candidateTokens;
            }

            var selected = allMessages
                .Where((m, index) => selectedRanges.Contains(index))
                .ToList();

            _ = BackendLogService.LogEventAsync(
                "ContextSelection",
                $"Selected:{selected.Count}\nDiscarded:{allMessages.Count - selected.Count}\nAnchorTurn:{(anchor?.UserMessageIndex ?? 0) + 1}\nAnchorMessageIndex:{anchor?.StartIndex ?? 0}");

            return selected;
        }
    }
}
