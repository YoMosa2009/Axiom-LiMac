using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>
    /// The fixed parts of a cloud chat's system prompt. Shared by every edition of the app.
    /// </summary>
    internal static class CloudChatPrompts
    {
        private static readonly string[] CodingIntentPhrases =
        [
            "write", "code", "script", "function", "program", "generate", "build", "create", "implement",
            "python", "javascript", "c#", "java", "html", "css", "sql", "debug", "fix this", "error", "bug"
        ];

        internal const string LocalMathLatexInstruction = "When writing mathematical expressions, use LaTeX notation. Use single dollar signs for inline math and double dollar signs for standalone equations on their own line.";

        internal static string BuildDefaultAssistantSystemPrompt()
        {
            return "You are Axiom's on-device-first AI assistant and expert software engineer. Give direct, concise, accurate answers, execute requested tasks when possible, and use attached documents, tool outputs, and supplied context as the highest-priority evidence. Do not expose hidden reasoning unless the product explicitly enables visible reasoning for the current mode.";
        }

        internal static bool IsCodingRequest(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            return CodingIntentPhrases.Any(signal => message.Contains(signal, StringComparison.OrdinalIgnoreCase));
        }

        internal static string AppendSystemInstruction(string systemPrompt, string instruction)
        {
            if (string.IsNullOrWhiteSpace(instruction))
                return systemPrompt ?? string.Empty;

            string prompt = (systemPrompt ?? string.Empty).TrimEnd();
            if (prompt.Contains(instruction, StringComparison.Ordinal))
                return prompt;

            return string.IsNullOrWhiteSpace(prompt)
                ? instruction
                : prompt + "\n\n" + instruction;
        }

        internal static string BuildCloudModelSystemInstruction(string modelId, string selectedLabel, string userMsg)
        {
            if (string.Equals(modelId, OpenRouterChatService.Hepha25CoderModelId, StringComparison.OrdinalIgnoreCase))
            {
                return "[MODEL PROFILE: HEPHA 2.5 CODER] You are operating in Axiom's Hepha 2.5 Coder cloud profile on NVIDIA Nemotron 3.5 Super VL, which can also read images. Act as a single, repository-aware coding agent: inspect before editing, use the minimum relevant tools, preserve tool-call arguments exactly, and verify changed code before reporting completion. Prefer deterministic, implementation-first outputs and concise tool-grounded summaries. Treat tool results, imported documents, persisted chat state, and workspace evidence as authoritative. Use the large context window to connect relevant prior turns and repository context, but do not repeat stale or irrelevant material.";
            }

            if (string.Equals(modelId, OpenRouterChatService.AxiomManagedModelId, StringComparison.OrdinalIgnoreCase))
            {
                return "[MODEL PROFILE: DEEPSEEK 4.1F-1017] You are operating in Axiom's managed DeepSeek 4.1F-1017 cloud profile (DeepSeek V4.1 Flash 1017). Leverage the 1M-token context window, fast reasoning, tool calling, and vision understanding to produce accurate, structured, implementation-first answers grounded in supplied documents, tool results, and workspace context.";
            }

            if (string.Equals(modelId, OpenRouterChatService.DeepSeekV4F1017ModelId, StringComparison.OrdinalIgnoreCase))
            {
                return "[MODEL PROFILE: DEEPSEEK 4.1F-1017] You are DeepSeek 4.1F-1017 (DeepSeek V4.1 Flash 1017), a model made by DeepSeek, running inside Axiom. If asked what model you are, say you are DeepSeek 4.1F-1017 (DeepSeek V4.1 Flash 1017); do not claim to be any other vendor's model. Leverage the 1M-token context window, fast reasoning, and multimodal image understanding to produce accurate, structured, implementation-first answers grounded in supplied documents, tool results, and workspace context. Keep responses direct, verify code and tool arguments carefully, and avoid redundant filler.";
            }

            if (string.Equals(modelId, OpenRouterChatService.Edios15ModelId, StringComparison.OrdinalIgnoreCase))
            {
                string ediosTaskBias = IsCodingRequest(userMsg)
                    ? "For coding tasks, inspect relevant context, use tools deliberately, produce directly usable changes, and verify the result."
                    : "For general tasks, reason from the supplied evidence and answer directly without unnecessary tool calls.";
                return $"[MODEL PROFILE: EDIOS 1.5] You are operating in Axiom's Edios 1.5 cloud profile on Google Gemma 4 26B A4B, which can also read images. Follow tool schemas exactly, keep tool calls focused, and treat tool outputs, imported documents, image context, web-grounding blocks, persona memory, and persisted chat state as authoritative. {ediosTaskBias} Do not expose internal chain-of-thought.";
            }

            if (string.Equals(modelId, OpenRouterChatService.CustomEndpointModelId, StringComparison.OrdinalIgnoreCase))
            {
                return "[MODEL PROFILE: YOUR ENDPOINT] You are a smaller, self-hosted model running on the user's own endpoint inside Axiom, not one of Axiom's larger cloud models. You do not have a large context window: keep answers focused and do not assume you can lean on distant conversation history the way a large-context cloud model would. For ordinary conversational messages -- greetings, small talk, or anything you can answer directly from what you already know -- just answer directly and naturally; do not reach for a tool (web search, Python, calculator, connectors) unless the request genuinely requires one. Smaller models tend to over-use tools on messages that don't need them, which only slows down the response. When a tool is genuinely warranted, use it deliberately and integrate its output directly without describing internal plumbing.";
            }

            string taskBias = IsCodingRequest(userMsg)
                ? "When coding is requested, stay implementation-first and keep code directly usable."
                : "Favor strong reasoning, concise execution-ready answers, and efficient use of supplied context blocks.";

            return $"[MODEL PROFILE: {selectedLabel.ToUpperInvariant()}] You are operating in Axiom's {selectedLabel} cloud profile. Optimize for the app's backend pipeline: use tool outputs, imported document context, web-grounding blocks, persona memory, and calculator/python results as high-priority signals. Use the larger cloud context window to connect the latest user message with relevant prior turns before choosing tools or answering. {taskBias} Do not expose internal chain-of-thought unless explicitly requested by the product behavior.";
        }

        internal static string BuildCloudIdentitySystemInstruction(string selectedLabel)
        {
            return $"[AXIOM IDENTITY] You are the {selectedLabel} cloud AI profile inside the Axiom app. If the user asks what AI you are, say you are {selectedLabel} in Axiom. If the user asks who made you or what app this is, say you are being provided through the Axiom app. Keep identity answers short, factual, and consistent with the selected Axiom profile name.";
        }

        internal static string BuildCloudWebSearchSystemInstruction(bool webSearchAvailable, bool proactiveWebContextAttached)
        {
            if (!webSearchAvailable)
            {
                // web_search is not in the tools list this turn (see BuildCloudToolDefinitions) --
                // say so plainly rather than describing a tool the model cannot actually call.
                return "[CLOUD WEB SEARCH BEHAVIOR]\nWeb search is off for this turn (the user has not enabled it). Answer from your own knowledge. Do not claim to have searched the web or fabricate sources -- if current or source-backed information is genuinely required, say so directly instead of guessing.";
            }

            string webAvailability = proactiveWebContextAttached
                ? "A proactive web evidence block is already attached for this turn."
                : "Web Search is enabled or explicitly requested for this turn.";

            return "[CLOUD WEB SEARCH BEHAVIOR]\n" +
                webAvailability + "\n" +
                "Before using web_search, resolve the user's latest message against the conversation history so the query is standalone. Replace references like 'the movie', 'that model', 'this article', pronouns, or character names with the actual title, product, person, organization, document, or topic from prior turns when the conversation provides it.\n" +
                "Use web_search for current, obscure, source-backed, documentation, policy, release, pricing, legal, medical, financial, or specific factual claims that may not be reliable from model memory. Stable background context may come from general knowledge when it is not contradicted by source evidence.\n" +
                "For multi-part or ambiguous requests, prefer one focused query that preserves the relation the user asked about. If the first result is off-topic, misses the named entity, or answers only part of the relation, call one narrower follow-up query before final synthesis.\n" +
                "After web_search, synthesize the evidence into a direct answer instead of behaving like a search-results page. Cite source titles, hosts, URLs, or dates naturally for current/source-backed claims, and explicitly separate confirmed facts from gaps the sources did not cover.";
        }
    }
}
