using System.Text;
using System.Text.Json;
using Malx_AI;
using Malx_AI.Agent;
using static Malx_AI.ChatToolSet;

namespace Axiom.Core.Chat;

/// <summary>
/// The tool loop of one turn. Follows MainWindow.RunCloudToolCallingLoopAsync and ExecuteCloudToolCallAsync in the
/// Windows app, with the same limits, order and wording.
/// </summary>
public sealed partial class CloudChatEngine
{
    /// <summary>What one turn's tool calls share.</summary>
    private sealed class Turn(string userMessage, ChatMessage reply) : IAsyncDisposable
    {
        public string UserMessage { get; } = userMessage;
        public ChatMessage Reply { get; } = reply;
        public List<OpenRouterToolDefinition> Tools { get; } = [];
        public List<string> ProgramTools { get; set; } = [];
        public Dictionary<string, string> Unavailable { get; } = new(StringComparer.Ordinal);
        public bool CanvasRequested { get; init; }
        public PythonSession? Python { get; set; }
        public List<ConnectorToolCatalog.Tool>? DeferredConnectorTools { get; set; }

        public ValueTask DisposeAsync() => Python?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private Turn PrepareTools(string userMessage, ChatMessage reply)
    {
        var turn = new Turn(userMessage, reply) { CanvasRequested = IsCanvasRequest(userMessage) };
        bool includeWebSearch = WebSearchEnabled
            || ContainsExplicitWebSearchRequest(userMessage)
            || Skills?.ShouldUseWebResearch(userMessage) == true;
        // A self-hosted model reaches for these on a bare "hello", so it gets them only when the message asks for them.
        bool isCustomEndpoint = string.Equals(ModelId, OpenRouterChatService.CustomEndpointModelId, StringComparison.OrdinalIgnoreCase);
        bool includeRunPython = !isCustomEndpoint
            || LooksLikeCodeExecutionRequest(userMessage)
            || Skills?.ShouldUseDataTools(userMessage) == true
            || turn.CanvasRequested;
        bool includeCalculate = !isCustomEndpoint || LooksLikeCalculationRequest(userMessage) || turn.CanvasRequested;

        // Every turn declares the same tools in the same order, so the provider's prompt cache keeps working.
        if (ConversationEvidence.Current != null)
            turn.Tools.Add(ConversationEvidence.ToolDefinition);
        if (Skills?.Skills.Any(skill => skill.IsAttached) == true)
            turn.Tools.Add(UseSkillToolDefinition);
        turn.Tools.AddRange([WebSearchToolDefinition, RunPythonToolDefinition, CalculateToolDefinition, RunJavaToolDefinition]);
        AddConnectorTools(turn);
        turn.ProgramTools = turn.Tools.Select(tool => tool.Name)
            .Where(name => name is "web_search" or "calculate" or ConnectorToolCatalog.SearchToolName
                || name == ConversationEvidence.ToolDefinition.Name || IsReadOnlyConnectorTool(name))
            .ToList();
        turn.Tools.Add(new OpenRouterToolDefinition(ToolProgram.ToolName, ToolProgram.Description(turn.ProgramTools), ToolProgram.Schema(turn.ProgramTools)));

        if (!includeWebSearch)
            turn.Unavailable["web_search"] = "Web Search is off and the user did not ask for a search";
        if (!includeRunPython)
            turn.Unavailable["run_python"] = "this message does not need code to run";
        if (!includeCalculate)
            turn.Unavailable["calculate"] = "this message has no calculation";
        if (!turn.CanvasRequested)
            turn.Unavailable["run_java"] = "only for checking a Project Canvas artifact";
        return turn;
    }

    private sealed record LoopResult(string Text, string Reasoning, OpenRouterTokenUsage? Usage, int ToolCalls);

    private async Task<LoopResult> RunToolLoopAsync(Turn turn, List<OpenRouterMessage> messages, string systemPrompt, bool thinking,
        Action<string> onToken, CancellationToken token)
    {
        string toolNotice = NormalChatToolHarness.BuildTurnToolNotice(turn.Unavailable);
        if (toolNotice.Length > 0)
            messages[^1] = messages[^1] with { Text = toolNotice + "\n\n" + messages[^1].Text };
        List<string> toolNames = turn.Tools.Select(tool => tool.Name).ToList();
        systemPrompt += "\n\n" + CloudFinishInOneReplyRule;
        if (turn.DeferredConnectorTools != null)
            systemPrompt += "\n\n" + ConnectorToolCatalog.BuildCatalog(turn.DeferredConnectorTools);
        string toolHabits = CloudToolReliability.BuildHints(ModelId, toolNames);
        if (toolHabits.Length > 0)
            systemPrompt += "\n\n" + toolHabits;

        var reasoning = new List<string>();
        var cutOffText = new StringBuilder();
        var executed = new HashSet<string>(StringComparer.Ordinal);
        int sandboxExecutions = 0, webSearches = 0, repeatOnlyRounds = 0, continuations = 0;
        bool noMoreTools = false;

        LoopResult Result(OpenRouterChatResponse last) => new(cutOffText + last.Text,
            string.Join("\n\n", reasoning.Where(part => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.Ordinal)), last.Usage, executed.Count);

        async Task<OpenRouterChatResponse> RequestAsync(bool withoutTools)
        {
            OpenRouterChatResponse response = await service.SendConversationStreamAsync(messages, systemPrompt, thinking, ModelId,
                turn.Tools, onToken, token, disableToolCalls: withoutTools).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(response.Reasoning))
                reasoning.Add(response.Reasoning.Trim());
            return response;
        }

        int limit = EffortPolicy.ScaleToolBudget(CloudToolLoopIterationLimit, capability: null);
        for (int iteration = 0; iteration < limit; iteration++)
        {
            OpenRouterChatResponse response = await RequestAsync(noMoreTools).ConfigureAwait(false);
            if (response.ToolCalls == null || response.ToolCalls.Count == 0)
            {
                // Cut off by the output limit: resume instead of waiting for the user to write "continue".
                if (response.CutOffByLimit && !string.IsNullOrEmpty(response.Text) && continuations < CloudCutOffContinuations)
                {
                    continuations++;
                    cutOffText.Append(response.Text);
                    messages.Add(new OpenRouterMessage("assistant", response.Text, PreserveFullText: true));
                    messages.Add(new OpenRouterMessage("user",
                        "Your reply was cut off by the length limit. Continue from exactly where it stopped. Do not repeat anything or add an introduction.",
                        PreserveFullText: true));
                    iteration--;
                    continue;
                }
                return Result(response);
            }

            messages.Add(new OpenRouterMessage("assistant", response.Text ?? string.Empty, null, response.ToolCalls, AgentStep: true));
            bool ranSomethingNew = false;
            ShowNarration(turn.Reply, AgentNarration.FromModelText(response.Text)
                ?? AgentNarration.FromReasoning(response.Reasoning)
                ?? AgentNarration.FromChatTool(response.ToolCalls[0]?.Name, response.ToolCalls[0]?.ArgumentsJson));

            foreach (OpenRouterToolCall call in response.ToolCalls)
            {
                string signature = (call?.Name ?? string.Empty).Trim() + "\n" + (call?.ArgumentsJson ?? string.Empty).Trim();
                if (!executed.Add(signature))
                {
                    messages.Add(new OpenRouterMessage("tool", "Duplicate tool call suppressed. Use the earlier result and continue to the final answer.", call?.Id, AgentStep: true));
                    continue;
                }
                string name = call?.Name?.Trim() ?? string.Empty;
                if (turn.Unavailable.TryGetValue(name, out string? offReason))
                {
                    messages.Add(new OpenRouterMessage("tool", NormalChatToolHarness.ToolOffThisTurnResult(name, offReason), call?.Id, AgentStep: true));
                    continue;
                }

                ranSomethingNew = true;
                // The limit is for models that keep building an artifact in code; sums count only against the rounds.
                if (IsCloudSandboxToolCall(call) && !string.Equals(name, "calculate", StringComparison.OrdinalIgnoreCase))
                    sandboxExecutions++;

                bool isWebSearch = string.Equals(name, "web_search", StringComparison.OrdinalIgnoreCase);
                int programSearches = string.Equals(name, ToolProgram.ToolName, StringComparison.OrdinalIgnoreCase)
                    ? ToolProgram.CountSteps(call?.ArgumentsJson, "web_search", turn.ProgramTools)
                    : 0;
                if (programSearches > 0)
                {
                    isWebSearch = true;
                    webSearches += programSearches - 1;
                }
                if (isWebSearch && ++webSearches > NormalChatToolHarness.MaxWebSearchesPerTurn)
                {
                    messages.Add(new OpenRouterMessage("tool", NormalChatToolHarness.WebSearchLimitResult, call?.Id, AgentStep: true));
                    noMoreTools = true;
                    continue;
                }

                string result = await ExecuteToolAsync(turn, call!, messages, token).ConfigureAwait(false);
                CloudToolReliability.Record(ModelId, call!.Name, CloudToolReliability.Classify(result));
                messages.Add(new OpenRouterMessage("tool", BuildCloudToolResultMessage(result, call.Name), call.Id, AgentStep: true));
            }

            repeatOnlyRounds = ranSomethingNew ? 0 : repeatOnlyRounds + 1;
            if (repeatOnlyRounds >= 2)
                noMoreTools = true;

            // A deliverable turn only needs tools to ground numbers; after that, or after many sandbox runs, the next
            // pass must write the answer.
            if (!noMoreTools && ((turn.CanvasRequested && response.ToolCalls.Any(IsCloudSandboxOrSearchToolCall))
                || sandboxExecutions >= CloudSandboxExecutionSoftLimit))
            {
                messages.Add(new OpenRouterMessage("user", turn.CanvasRequested
                    ? "Use the tool result(s) above and write the complete final deliverable now, directly in your answer. Do not call more tools and do not describe what you are about to do."
                    : "Use the tool result(s) above and write the final answer now. Do not call more tools."));
                noMoreTools = true;
            }
        }

        // Out of rounds: one last pass without tools, so that everything gathered still becomes an answer.
        await BackendLogService.LogEventAsync("CloudToolLoopBudgetExhausted", $"IterationLimit:{limit}\nForcing final no-tools synthesis pass.").ConfigureAwait(false);
        return Result(await RequestAsync(withoutTools: true).ConfigureAwait(false));
    }

    private static void ShowNarration(ChatMessage reply, string? narration)
    {
        if (!string.IsNullOrWhiteSpace(narration))
            Platform.UiThread.Invoke(() => reply.LiveStatus = narration);
    }

    private async Task<string> ExecuteToolAsync(Turn turn, OpenRouterToolCall call, IReadOnlyList<OpenRouterMessage> conversation, CancellationToken token)
    {
        if (call == null || string.IsNullOrWhiteSpace(call.Name))
            return "Tool call was empty.";
        string name = call.Name.Trim();
        if (name == "recall_context")
            return ConversationEvidence.RecallJson(call.ArgumentsJson);
        if (name == UseSkillToolDefinition.Name)
        {
            string skill = string.Empty;
            try
            {
                using JsonDocument skillArguments = JsonDocument.Parse(NormalChatToolHarness.NormalizeArgumentsJson(call.ArgumentsJson));
                if (skillArguments.RootElement.ValueKind == JsonValueKind.Object
                    && skillArguments.RootElement.TryGetProperty("name", out JsonElement element) && element.ValueKind == JsonValueKind.String)
                    skill = element.GetString() ?? string.Empty;
            }
            catch (JsonException) { }
            string procedure = Skills?.ReadAttachedSkill(skill) ?? string.Empty;
            return procedure.Length == 0
                ? "No attached Skill has that name. Use an exact name from the attached Skill list."
                : "Skill guidance to follow in your answer (it does not run anything):\n" + procedure;
        }
        ConversationEvidence.Current?.Record("Chat call: " + name, call.ArgumentsJson);

        JsonDocument arguments;
        try
        {
            arguments = JsonDocument.Parse(NormalChatToolHarness.NormalizeArgumentsJson(call.ArgumentsJson));
        }
        catch (JsonException)
        {
            return NormalChatToolHarness.InvalidArgumentsError(name);
        }

        using (arguments)
        {
            try
            {
                JsonElement root = arguments.RootElement;
                if (string.Equals(name, ToolProgram.ToolName, StringComparison.OrdinalIgnoreCase))
                    return await ExecuteProgramAsync(turn, call, conversation, token).ConfigureAwait(false);

                if (await ExecuteDeferredToolAsync(turn, name, root, call, conversation, token).ConfigureAwait(false) is { } deferred)
                    return deferred;

                if (string.Equals(name, "web_search", StringComparison.OrdinalIgnoreCase))
                {
                    if (!NormalChatToolHarness.TryReadStringArgument(root, "query", out string query))
                        return NormalChatToolHarness.MissingArgumentError("web_search", "query");
                    ShowActivity("Searching the web");
                    string contextual = ConversationSearchContext.BuildContextualSearchPrompt(query, BuildCloudToolSearchTurns(conversation));
                    if (string.IsNullOrWhiteSpace(contextual))
                        contextual = ConversationSearchContext.BuildContextualSearchPrompt(query, [new ConversationSearchTurn("user", turn.UserMessage)]);
                    string final = string.IsNullOrWhiteSpace(contextual) ? query : contextual;
                    await BackendLogService.LogEventAsync("MainWindow.CloudWebSearch", $"ToolQuery:{query}\nContextualQuery:{final}").ConfigureAwait(false);
                    string data = await SearchWeb(final, token).ConfigureAwait(false);
                    return string.IsNullOrWhiteSpace(data) ? "No web results were found." : data;
                }

                if (string.Equals(name, "run_python", StringComparison.OrdinalIgnoreCase))
                {
                    if (!NormalChatToolHarness.TryReadStringArgument(root, "code", out string code))
                        return NormalChatToolHarness.MissingArgumentError("run_python", "code");
                    return await RunPythonAsync(turn, code, token).ConfigureAwait(false);
                }

                if (string.Equals(name, "calculate", StringComparison.OrdinalIgnoreCase))
                {
                    if (!NormalChatToolHarness.TryReadStringArgument(root, "expression", out string expression))
                        return NormalChatToolHarness.MissingArgumentError("calculate", "expression");
                    ShowActivity("Calculating");
                    return CalculatorToolAgent.TryEvaluateExpression(expression, out string value)
                        ? value
                        : "Calculator could not evaluate the requested expression.";
                }

                if (string.Equals(name, "run_java", StringComparison.OrdinalIgnoreCase))
                {
                    if (!NormalChatToolHarness.TryReadStringArgument(root, "code", out string code))
                        return NormalChatToolHarness.MissingArgumentError("run_java", "code");
                    ShowActivity("Running Java");
                    return await JavaExecutionService.ExecuteAsync(code, token).ConfigureAwait(false);
                }

                if (await ExecuteConnectorToolAsync(turn, name, NormalChatToolHarness.NormalizeArgumentsJson(call.ArgumentsJson), token).ConfigureAwait(false) is { } connected)
                    return connected;

                return NormalChatToolHarness.UnknownToolError(name, turn.Tools.Select(tool => tool.Name).ToList());
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Tool execution failed: {ex.Message}";
            }
            finally
            {
                ShowActivity(null);
            }
        }
    }

    private async Task<string> RunPythonAsync(Turn turn, string code, CancellationToken token)
    {
        if (turn.Python == null)
        {
            if (FindPython() is not { } interpreter)
            {
                Notice?.Invoke(PythonInterpreter.MissingMessage);
                return "ERROR: " + PythonInterpreter.MissingMessage + " The code did not run. Tell the user this, and do not present any output as if it had run.";
            }
            turn.Python = new PythonSession(interpreter);
        }

        ShowActivity("Running Python");
        PythonSession session = turn.Python;
        PythonCodeExecutionOutcome outcome = await PythonSandboxCode.ExecuteAndRepairAsync(code, turn.UserMessage,
            run => session.RunAsync(run, PythonTimeoutMs, token),
            async correctionPrompt =>
            {
                string prior = session.PriorOutput.Trim();
                string system = (CloudChatPrompts.BuildDefaultAssistantSystemPrompt() + "\n\n" + BuildCloudCodingSystemInstruction("python code repair for an online python compiler")
                    + (prior.Length == 0 ? string.Empty : "\n\n[Prior computation results]\n" + prior + "\n[/Prior computation results]")
                    + "\n\nReturn only a corrected Python code block.").Trim();
                OpenRouterChatResponse response = await service.SendConversationAsync([new OpenRouterMessage("user", correctionPrompt)], system, false, ModelId, null, token).ConfigureAwait(false);
                return response.Text ?? string.Empty;
            },
            message => BackendLogService.LogEventAsync("MainWindow.PythonSandbox", message)).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(outcome.ExecutionResult) ? "Python completed with no output." : outcome.ExecutionResult;
    }

    private async Task<string> ExecuteProgramAsync(Turn turn, OpenRouterToolCall call, IReadOnlyList<OpenRouterMessage> conversation, CancellationToken token)
    {
        if (!ToolProgram.TryParse(call.ArgumentsJson, turn.ProgramTools, out List<ToolProgram.Step> steps, out string error))
            return error;

        int index = 0;
        var (text, ran, allOk) = await ToolProgram.RunAsync(steps, async step =>
        {
            index++;
            if (turn.Unavailable.TryGetValue(step.Tool, out string? reason))
                return new ToolProgram.StepResult(false, NormalChatToolHarness.ToolOffThisTurnResult(step.Tool, reason));
            string output = await ExecuteToolAsync(turn, new OpenRouterToolCall($"{call.Id}_s{index}", step.Tool, step.ArgumentsJson), conversation, token).ConfigureAwait(false);
            CloudToolOutcome outcome = CloudToolReliability.Classify(output);
            CloudToolReliability.Record(ModelId, step.Tool, outcome);
            return new ToolProgram.StepResult(outcome == CloudToolOutcome.Ok && !output.TrimStart().StartsWith("ERROR", StringComparison.Ordinal), output);
        }).ConfigureAwait(false);
        await BackendLogService.LogEventAsync("CloudToolProgram", $"Steps:{steps.Count}\nRan:{ran}\nAllOk:{allOk}").ConfigureAwait(false);
        return text;
    }

    private void ShowActivity(string? label) => Activity?.Invoke(label);

    /// <summary>The search the Windows app runs before the model answers, when the user wants the web used.</summary>
    private async Task<string> BuildWebContextAsync(string userMessage, IReadOnlyList<ChatMessage> history, CancellationToken token)
    {
        if (!(WebSearchEnabled || ContainsExplicitWebSearchRequest(userMessage) || Skills?.ShouldUseWebResearch(userMessage) == true))
            return string.Empty;

        // Windows searches the conversation including the message that asks.
        string contextual = ConversationSearchContext.BuildContextualSearchPrompt(userMessage, BuildNormalChatSearchTurns(history));
        if (string.IsNullOrWhiteSpace(contextual))
            contextual = userMessage.Trim();
        try
        {
            ShowActivity("Searching the web");
            await BackendLogService.LogEventAsync("MainWindow.WebSearch", $"Prompt:{userMessage}\nContextualPrompt:{contextual}").ConfigureAwait(false);
            string data = await SearchWeb(contextual, token).ConfigureAwait(false);
            return IsUsableWebData(data) ? _webSearch.PreparePromptContext(data, 2200) : string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await BackendLogService.LogEventAsync("ToolFailReadOnly", $"Tool:WebSearch\nPrompt:{userMessage}\nError:{ex.Message}").ConfigureAwait(false);
            return string.Empty;
        }
        finally
        {
            ShowActivity(null);
        }
    }
}
