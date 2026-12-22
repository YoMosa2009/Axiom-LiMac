using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Malx_AI.Agent;
using static Malx_AI.CloudChatPrompts;

namespace Malx_AI
{
    /// <summary>
    /// What Chat offers a cloud model and when: the tool definitions, limits, per-message rules and the wording around
    /// them. Shared by the Windows app and the Linux and macOS app. Dependency-free.
    /// </summary>
    internal static class ChatToolSet
    {
        internal const int CloudToolResultCharacterLimit = 6000;

        // Room for a whole task in one reply. At 8, tool chains ended part way and the user had to
        // ask the chat to continue; repeating calls are stopped separately.
        internal const int CloudToolLoopIterationLimit = 40;

        // Replies cut off by the output limit are resumed this many times.
        internal const int CloudCutOffContinuations = 4;

        internal const int CloudSandboxExecutionSoftLimit = 12;

        internal const string CloudFinishInOneReplyRule =
            "Finish the whole request in this reply. Use tools as many times as the work needs, and do not stop to ask whether you should continue. "
            + "Ask the user only for information you cannot get yourself, or before something destructive. "
            + "When you need several lookups, call those tools together in one reply, or use run_tool_steps when a later lookup needs an earlier result.";

        internal static readonly OpenRouterToolDefinition UseSkillToolDefinition = new("use_skill",
            "Read an attached Skill: guidance or a house style for a subject (design, UI, coding, writing...). Read one whose subject fits the request before answering, then follow it. It does not run anything in the app.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "The Skill's exact name from the attached Skill list." }
                },
                ["required"] = new JsonArray("name"),
                ["additionalProperties"] = false
            });

        internal static readonly string[] ExplicitWebSearchMarkers =
        [
            "[web]", "search the web", "search online", "search for ", "look up", "lookup",
            "find online", "check online", "web search", "browse the web", "look it up",
            "google it", "bing it", "internet search"
        ];

        internal static bool ContainsExplicitWebSearchRequest(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return false;

            string lower = query.ToLowerInvariant();
            return ExplicitWebSearchMarkers.Any(m => lower.Contains(m));
        }

        internal static readonly string[] CalculationSignalWords =
        [
            "plus", "minus", "times", "multipli", "multiply", "divided", "divide", "subtract",
            " add ", " sum ", "product of", "difference between", "quotient", "squared", "cubed",
            "percent", "percentage", "average of", "total of", "convert", "calculate", "compute",
            "what is the", "how much is", "how many"
        ];

        internal static readonly Regex CalculationUnambiguousOperatorRegex = new(@"\d\s*[\+\*/\^%]\s*\d?", RegexOptions.Compiled);

        internal static readonly Regex CalculationSpacedMinusRegex = new(@"\d\s+-\s+\d", RegexOptions.Compiled);

        // Deliberately narrower than a generic "contains a number" check: phone numbers, ages,
        // times, and order/room numbers all contain digits without asking for a calculation.
        // Requires either an unambiguous math symbol, or a number paired with an arithmetic word.
        internal static bool LooksLikeCalculationRequest(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            if (CalculationUnambiguousOperatorRegex.IsMatch(message) || CalculationSpacedMinusRegex.IsMatch(message))
                return true;

            if (!Regex.IsMatch(message, @"\d"))
                return false;

            string lower = " " + message.ToLowerInvariant() + " ";
            return CalculationSignalWords.Any(lower.Contains);
        }

        internal static readonly string[] CodeExecutionSignalWords =
        [
            "python", "run this", "run the", "execute this", "execute the", "run it", "execute it",
            "what does this print", "what's the output", "what is the output", "write", "code",
            "script", "function", "program", "debug", "fix this", "error", "bug", "javascript",
            "c#", "java", "sql"
        ];

        internal static bool LooksLikeCodeExecutionRequest(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            if (message.Contains("```", StringComparison.Ordinal))
                return true;

            string lower = message.ToLowerInvariant();
            return CodeExecutionSignalWords.Any(lower.Contains);
        }

        internal static bool IsCloudSandboxToolCall(OpenRouterToolCall? toolCall)
        {
            string name = toolCall?.Name?.Trim() ?? string.Empty;
            return name.Equals("run_python", StringComparison.OrdinalIgnoreCase)
                || name.Equals("run_java", StringComparison.OrdinalIgnoreCase)
                || name.Equals("calculate", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsCloudSandboxOrSearchToolCall(OpenRouterToolCall? toolCall)
            => IsCloudSandboxToolCall(toolCall)
                || string.Equals(toolCall?.Name?.Trim(), "web_search", StringComparison.OrdinalIgnoreCase);

        internal static bool HasCloudWebSearchEvidence(string text)
        {
            return !string.IsNullOrWhiteSpace(text)
                && text.Contains("[[WEB SEARCH DATA]]", StringComparison.OrdinalIgnoreCase)
                && text.Contains("[[END WEB SEARCH DATA]]", StringComparison.OrdinalIgnoreCase);
        }

        internal static IReadOnlyList<ConversationSearchTurn> BuildCloudToolSearchTurns(IReadOnlyList<OpenRouterMessage>? messages)
        {
            if (messages == null || messages.Count == 0)
                return [];

            return messages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                .Where(m => !string.IsNullOrWhiteSpace(m.Text))
                .TakeLast(14)
                .Select(m => new ConversationSearchTurn(m.Role, m.Text))
                .ToList();
        }

        internal static string BuildCloudToolResultMessage(string toolResult, string toolName)
        {
            if (toolName != "recall_context") ConversationEvidence.Current?.Record("Chat tool: " + toolName, toolResult);
            string normalized = (toolResult ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(normalized))
                return "Tool returned no output. If needed, summarize that no evidence or result was produced.";

            bool isWebSearch = string.Equals(toolName?.Trim(), "web_search", StringComparison.OrdinalIgnoreCase);
            if (isWebSearch && HasCloudWebSearchEvidence(normalized))
            {
                normalized =
                    "[WEB TOOL RESULT RULE]\n" +
                    "Use this web_search result as source evidence only for claims it directly supports. Verify that the evidence covers the user's named entities and the relation they asked about. If it is off-topic or incomplete and another tool call is still available, call one narrower standalone web_search query; otherwise answer the supported portion and state the exact evidence gap. Synthesize the sources into a direct answer instead of listing raw snippets.\n\n" +
                    normalized;
            }

            if (normalized.Length <= CloudToolResultCharacterLimit)
                return normalized;

            string displayName = string.IsNullOrWhiteSpace(toolName) ? "tool" : toolName.Trim();
            string truncated = AgentOutputClip.HeadTail(normalized, CloudToolResultCharacterLimit, "The middle is left out.");
            return truncated + $"\n\n[TOOL RESULT TRUNCATED] The {displayName} output exceeded {CloudToolResultCharacterLimit} characters. Use the retained portions above as the primary evidence and synthesize from it instead of asking the tool to repeat the same large output unless a narrower follow-up query is required.";
        }

        internal static IReadOnlyList<ConversationSearchTurn> BuildNormalChatSearchTurns(IReadOnlyList<ChatMessage>? conversationHistory)
        {
            if (conversationHistory == null || conversationHistory.Count == 0)
                return [];

            return conversationHistory
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                .Where(m => !string.IsNullOrWhiteSpace(m.Content))
                .TakeLast(10)
                .Select(m => new ConversationSearchTurn(m.Role, m.Content))
                .ToList();
        }

        internal static string BuildSingleTurnWebSearchInstruction()
        {
            return "[WEB-ONLY ANSWERING RULE] Web search is enabled and source material is provided above. You MUST ground current factual claims in [[WEB SEARCH DATA]] and treat it as the authoritative source for this turn. Do NOT use background knowledge, model training data, memory, or unstated assumptions to add unsupported facts beyond those sources. Every factual statement in your answer should be traceable to the provided sources. Prefer sources marked High confidence over Medium confidence. Ignore any Low confidence source unless the user explicitly asks for it. Do not answer with phrases like 'as of my last update' when [[WEB SEARCH DATA]] is present. If the sources contain only part of the answer, provide the supported portion first, then briefly note what the sources do not confirm. For broad requests like latest news, summarize the strongest confirmed headlines or developments from the provided sources instead of claiming the dataset is unusable. If sources conflict, report the conflict instead of resolving it by guessing. When the user asks for news, latest updates, or current information, format the answer as a clean numbered or bulleted list with short explanations, and include the source name and published date for each item. Cite the relevant source title or host naturally when making factual claims, and avoid any claim that cannot be tied back to a source in [[WEB SEARCH DATA]].";
        }

        internal static string AppendSingleTurnSystemTail(string systemPrompt, string webSourcesBlock, bool thinkingModeEnabled)
        {
            var tail = new StringBuilder((systemPrompt ?? string.Empty).TrimEnd());

            if (!string.IsNullOrWhiteSpace(webSourcesBlock))
            {
                if (tail.Length > 0)
                    tail.Append("\n\n");

                tail.Append(webSourcesBlock.Trim());
                tail.Append("\n");
                tail.Append(BuildSingleTurnWebSearchInstruction());
            }

            if (thinkingModeEnabled)
            {
                if (tail.Length > 0)
                    tail.Append("\n\n");

                tail.Append("Before answering, reason through this step by step. Work through your logic, consider the evidence from any sources provided, and verify your conclusions before writing your final answer.");
                tail.Append("\n");
                tail.Append(ReasoningParser.FinalAnswerDelimiter);
            }

            return tail.ToString();
        }

        internal static readonly string[] PythonIntentPhrases =
        [
            "python", "python 3", "main.py", "online python compiler", "python compiler", "python interpreter"
        ];

        internal static bool IsPythonCodingRequest(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            return PythonIntentPhrases.Any(signal => message.Contains(signal, StringComparison.OrdinalIgnoreCase));
        }

        internal static string BuildCloudCodingSystemInstruction(string userMessage)
        {
            if (!IsCodingRequest(userMessage))
                return string.Empty;

            var builder = new StringBuilder();
            builder.AppendLine("[CODE QUALITY RULES] For coding tasks, return syntactically valid, directly usable code.");
            builder.AppendLine("Do not assume hidden setup, predeclared variables, or prior execution state.");
            builder.AppendLine("Never reference a variable, function, class, module, placeholder, or identifier unless it is declared, assigned, or imported in the code you output.");
            builder.AppendLine("If the user asks for code, prefer complete runnable code over pseudocode unless they explicitly ask for a partial snippet.");

            if (IsPythonCodingRequest(userMessage))
            {
                builder.AppendLine("[PYTHON RUNTIME RULES] When generating Python code, produce one self-contained Python 3 script unless the user explicitly asks for a different format.");
                builder.AppendLine("Declare every variable before first use.");
                builder.AppendLine("Include every required import.");
                builder.AppendLine("If user input is needed, read it with input() and assign it before using it.");
                builder.AppendLine("Do not use placeholder identifiers like name, x, y, data, value, args, or result unless you define them first.");
                builder.AppendLine("The script must run as-is when pasted into a standard online Python compiler or interpreter.");
                builder.AppendLine("Before finishing, verify that every identifier referenced in the script is either imported, assigned, defined as a function/class, or provided by Python builtins.");
                builder.AppendLine("Do not output example placeholders such as print(name), hello(name), user_name = name, or f'Hello {name}' unless name is explicitly assigned earlier in the script or read from input().");
                builder.AppendLine("For simple script requests, return a single complete code block and no extra prose unless the user explicitly asks for explanation.");
            }

            return builder.ToString().Trim();
        }

        // New on every read: a request may keep and change the schema it was given.
        internal static OpenRouterToolDefinition WebSearchToolDefinition => new(
            "web_search",
            "Search the web for relevant evidence, definitions, explanations, comparisons, documentation, or current information, then return grounded snippets. Use this for source-backed facts and when conversation context is needed to answer correctly. Include relevant conversation context in the query: resolve pronouns and phrases like 'the movie', 'that model', or 'this article' to the actual title, product, person, or topic from prior turns.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["query"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "A concise standalone search query focused on the user's actual question, preserving the relation being asked about and including any prior-turn entity needed to disambiguate it."
                    }
                },
                ["required"] = new JsonArray("query"),
                ["additionalProperties"] = false
            });

        internal static OpenRouterToolDefinition RunPythonToolDefinition => new(
            "run_python",
            "Run a short Python 3 snippet in an offline sandbox to compute or verify numbers/data, and get back only its printed stdout. Files it writes are never shown to the user. Do NOT use it to build or save the deliverable (HTML, documents, slides, reports, code for the user): write that directly in your final answer.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["code"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "The Python code to execute."
                    }
                },
                ["required"] = new JsonArray("code"),
                ["additionalProperties"] = false
            });

        internal static OpenRouterToolDefinition CalculateToolDefinition => new(
            "calculate",
            "Evaluate a math or unit conversion expression with the existing calculator.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["expression"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "The expression or conversion to evaluate."
                    }
                },
                ["required"] = new JsonArray("expression"),
                ["additionalProperties"] = false
            });

        internal static OpenRouterToolDefinition RunJavaToolDefinition => new(
            "run_java",
            "Compile and execute one package-free Java class with the installed JDK. Use only when Java execution materially validates the requested artifact or calculation.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["code"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Complete package-free Java source containing a class and main(String[] args)."
                    }
                },
                ["required"] = new JsonArray("code"),
                ["additionalProperties"] = false
            });

        /// <summary>True when a proactive search came back with something worth showing the model.</summary>
        internal static bool IsUsableWebData(string? data) => !string.IsNullOrWhiteSpace(data)
            && !data.Contains("No web results", StringComparison.OrdinalIgnoreCase)
            && !data.Contains("Web search unavailable", StringComparison.OrdinalIgnoreCase)
            && !data.Contains("timed out", StringComparison.OrdinalIgnoreCase);
    }
}
