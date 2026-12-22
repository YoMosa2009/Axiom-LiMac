using System.Text;
using Axiom.Core.Platform;
using LLama;
using LLama.Common;
using LLama.Transformers;
using Malx_AI;
using static Malx_AI.ChatDocumentContext;
using static Malx_AI.ChatReplyText;
using static Malx_AI.LocalChatPrompting;

namespace Axiom.Core.Local;

/// <summary>The inference settings of the Windows settings page, read for every turn.</summary>
public sealed record LocalChatSettings(string SystemPrompt, float Temperature, float MinP);

/// <summary>
/// A model on this computer: load, answer, unload. Follows ImportModelFromPathAsync and the local half of
/// SendUserMessageFromInputCoreAsync in the Windows app. Not here yet: tools, web search, Skills, Canvas,
/// pictures (PORTING.md), and keeping what the model already read for the next turn, so a long chat is read again each time.
/// </summary>
public sealed partial class LocalChatEngine
{
    private const int UiFlushTokens = 16;
    private const int UiFlushMs = 75;

    private LLamaWeights? _model;
    private ModelParams? _params;
    private string? _gemma4Path;

    public bool IsLoaded => _model != null || _gemma4Path != null;
    public bool IsLoading { get; private set; }
    public string ModelName { get; private set; } = string.Empty;
    public string ModelPath { get; private set; } = string.Empty;
    public InferenceBackendPlan? Plan { get; private set; }

    public PersonaMemoryService? Persona { get; set; }

    public Func<LocalChatSettings> Settings { get; set; } = () => new LocalChatSettings(LocalModelDefaults.SystemPrompt, 0.7f, 0.05f);

    /// <summary>Short progress messages for the user.</summary>
    public event Action<string>? Status;
    /// <summary>Warnings that stay in the chat, such as a model moved off the graphics card after a crash.</summary>
    public event Action<string>? Warning;
    /// <summary>Raised on the UI thread when a model was loaded or unloaded.</summary>
    public event Action? Changed;

    /// <summary>The graphics card could not be used and the model runs on the processor instead.</summary>
    public event Action? GpuFailed;

    // ── Loading ────────────────────────────────────────────────────────────

    /// <summary>
    /// Loads the model again after the CPU or GPU choice changed. Choosing the graphics card is a deliberate retry, so
    /// earlier crashes are forgotten. Failures are reported through <see cref="Warning"/>.
    /// </summary>
    public async Task ReloadAsync()
    {
        bool gpu = InferenceBackendService.CurrentMode == InferenceComputeMode.GpuAccelerated;
        Say($"Processing mode set to {(gpu ? "GPU Accelerated" : "CPU Only")}.");
        if (!IsLoaded || IsLoading || _gemma4Path != null)
            return;
        string path = ModelPath;
        if (gpu)
            NativeCrashLedger.RegisterCleanRun(path);
        Say($"Reloading model for {(gpu ? "GPU Accelerated" : "CPU Only")} mode...");
        try
        {
            await LoadAsync(path);
        }
        catch (Exception ex)
        {
            await BackendLogService.LogErrorAsync("LocalChatEngine.ModeSwitch", ex);
            Warning?.Invoke($"Reload failed: {ex.Message}");
        }
    }

    /// <summary>Loads a GGUF file. Throws <see cref="InvalidOperationException"/> with a message for the user.</summary>
    public async Task LoadAsync(string modelPath)
    {
        if (IsMmprojFile(modelPath))
            throw new InvalidOperationException("Selected file is an mmproj projector, not a text model. Local vision is not in this build yet; load the main .gguf model.");
        if (!File.Exists(modelPath))
            throw new InvalidOperationException($"The model file was not found: {modelPath}");
        if (IsLoading)
            throw new InvalidOperationException("Another model is still loading.");

        IsLoading = true;
        try
        {
            await UnloadAsync();
            string name = Path.GetFileNameWithoutExtension(modelPath);

            if (IsGemma4Model(modelPath))
            {
                if (!LocalGemmaCliRunner.TryResolveExecutable(out _))
                    throw new InvalidOperationException("Gemma 4 local runtime not found. Install llama.cpp llama-cli and add it to PATH, or set AXIOM_LLAMA_CLI_PATH.");
                _gemma4Path = modelPath;
                (ModelName, ModelPath) = (name, modelPath);
                Say($"Model ready: {ModelName}");
                return;
            }

            if (!VulkanLibraries.ProcessorCanRunModels)
                throw new InvalidOperationException("Models on this computer need a processor with AVX, which most made since 2011 have. This one does not. Use a cloud model or your own server instead.");

            if (IsQwen3Model(modelPath))
                name = ModelInferenceProfiles.GetQwen3DisplayName(modelPath);
            Say($"Loading: {Path.GetFileName(modelPath)}...");

            uint requestedContext = GetDefaultContextForModel(modelPath);
            var recovery = ResolveCrashRecoveryPlan(modelPath, InferenceBackendService.CurrentMode, requestedContext);
            InferenceBackendPlan plan = await Task.Run(() => InferenceBackendService.CreatePlan(modelPath, recovery.Context, recovery.Mode));
            Say($"Context: {plan.Parameters.ContextSize} tokens | Backend: {plan.BackendName} | GPU Layers: {plan.Parameters.GpuLayerCount} | {plan.Reason}");

            try
            {
                await InitializeAsync(plan);
            }
            catch (Exception ex)
            {
                bool gpuFailed = plan.UsingGpu;
                await BackendLogService.LogErrorAsync(plan.UsingGpu ? "LocalChatEngine.GPUInit" : "LocalChatEngine.ModelInit", ex);
                Say(plan.UsingGpu
                    ? $"GPU init failed ({ex.Message}). Retrying with CPU fallback..."
                    : $"Model initialization failed ({ex.GetBaseException().Message}). Retrying in CPU safe mode...");
                plan = await Task.Run(() => InferenceBackendService.CreatePlan(modelPath, requestedContext, InferenceComputeMode.CpuOnly));
                try
                {
                    await InitializeAsync(plan);
                }
                catch (Exception again)
                {
                    throw new InvalidOperationException($"The model could not be loaded: {again.GetBaseException().Message}", again);
                }
                Say("Fallback mode active: CPU");
                if (gpuFailed)
                {
                    InferenceBackendService.CurrentMode = InferenceComputeMode.CpuOnly;
                    GpuFailed?.Invoke();
                }
            }

            (ModelName, ModelPath, Plan) = (name, modelPath, plan);
            Say($"Model ready: {ModelName}");
        }
        finally
        {
            IsLoading = false;
            RaiseChanged();
        }
    }

    private async Task InitializeAsync(InferenceBackendPlan plan)
    {
        await InferenceBackendService.RunExclusiveAsync(() => Task.Run(() =>
        {
            LLamaWeights weights = LLamaWeights.LoadFromFile(plan.Parameters);
            try
            {
                // Made once here, so that a context that does not fit fails now and not on the first message.
                using (LlamaContextFactory.CreateContext(weights, plan.Parameters)) { }
            }
            catch
            {
                weights.Dispose();
                throw;
            }
            (_model, _params) = (weights, plan.Parameters);
        }));
        // A native crash marker names what died; the crash ledger reads it at the next start.
        NativeDecodeForensics.SetActiveModel(plan.Parameters.ModelPath, plan.UsingGpu, plan.Parameters.GpuLayerCount);
    }

    /// <summary>Frees the model's memory, after a running reply has let go of it.</summary>
    public async Task UnloadAsync()
    {
        if (!IsLoaded)
            return;
        await InferenceBackendService.RunScopedExclusiveAsync(InferenceBackendService.NormalChatScope, () => Task.Run(() =>
        {
            _model?.Dispose();
            _model = null;
            _params = null;
            _gemma4Path = null;
        }));
        (ModelName, ModelPath, Plan) = (string.Empty, string.Empty, null);
        NativeDecodeForensics.SetActiveModel(string.Empty, false, 0);
        RaiseChanged();
    }

    /// <summary>A model that crashed the app on the graphics card gets a smaller context there, then the processor.</summary>
    private (InferenceComputeMode Mode, uint Context) ResolveCrashRecoveryPlan(string modelPath, InferenceComputeMode requested, uint requestedContext)
    {
        if (requested != InferenceComputeMode.GpuAccelerated)
            return (requested, requestedContext);
        int strikes = NativeCrashLedger.GetGpuStrikes(modelPath);
        if (strikes <= 0)
            return (requested, requestedContext);

        if (strikes <= 2)
        {
            uint reduced = strikes == 1
                ? (uint)Math.Max(4096, requestedContext / 2)
                : (uint)Math.Max(2560, requestedContext / 4);
            if (reduced < requestedContext)
            {
                Warning?.Invoke(
                    $"⚠ \"{Path.GetFileName(modelPath)}\" crashed during GPU generation before " +
                    $"(at {requestedContext} ctx). Retrying on GPU with a smaller context window " +
                    $"({reduced} tokens) to reduce VRAM pressure. If it keeps crashing it will load on CPU.");
                return (InferenceComputeMode.GpuAccelerated, reduced);
            }
        }

        InferenceBackendService.CurrentMode = InferenceComputeMode.CpuOnly;
        Warning?.Invoke(
            $"⚠ \"{Path.GetFileName(modelPath)}\" crashed repeatedly during GPU generation. " +
            "Loading on CPU for stability — select GPU Accelerated in Settings to force a GPU retry.");
        return (InferenceComputeMode.CpuOnly, requestedContext);
    }

    /// <summary>
    /// Run once at startup: a marker left by a session that died while generating becomes a strike against that
    /// model on the graphics card. Returns the warning to show, or null.
    /// </summary>
    public static string? ConsumeCrashReport()
    {
        if (NativeDecodeForensics.ConsumeCrashReport() is not { } report)
            return null;
        _ = BackendLogService.LogEventAsync("PreviousSessionNativeCrash", report + "\n" + NativeLlamaLogCapture.ReadTail(40));
        string? crashedModel = NativeCrashLedger.RecordFromCrashMarker(report);
        return "⚠ The previous session crashed inside the local inference backend while processing a prompt. " +
            (crashedModel != null
                ? $"\"{crashedModel}\" will be loaded on CPU for stability next time it runs (a clean run re-enables GPU)."
                : "If this repeats, try a smaller attachment, a New Chat, or switch to CPU mode.");
    }

    // ── A turn ─────────────────────────────────────────────────────────────

    private sealed record Turn(
        string SystemPrompt, List<ChatMessage> History, List<PromptInjectionBlockInfo> Injections, string UserText,
        string ModelUserText, InferenceParams Params, bool Thinking, int ContextSize, LocalChatSettings Settings);

    /// <summary>
    /// Sends the last user message in <paramref name="messages"/> and adds the reply to the same list.
    /// Throws <see cref="InvalidOperationException"/> with a message for the user when there is no reply.
    /// </summary>
    public async Task SendAsync(IList<ChatMessage> messages, IReadOnlyList<ChatDocumentAttachment> files, CancellationToken token)
    {
        if (!IsLoaded)
            throw new InvalidOperationException("ERROR: No model loaded. Import a model first.");

        ChatMessage[] all = messages.ToArray();
        string userText = all.Last(message => message.Role == "user").Content;
        LocalChatSettings settings = Settings();
        files = files.ToArray();
        string persona = Persona == null ? string.Empty : await Persona.GetModelContextAsync(token);
        Turn turn = await Task.Run(() => Prepare(all, userText, files, settings, persona), token);

        var reply = new ChatMessage("assistant", string.Empty) { ModelLabel = ModelName, IsThinkingInProgress = turn.Thinking, IsStreaming = true };
        UiThread.Invoke(() => messages.Add(reply));
        try
        {
            var response = new StringBuilder();
            var (parsed, answer) = await GenerateAsync(turn, response, reply, token);
            if (string.IsNullOrWhiteSpace(answer))
            {
                // Once more, as on Windows, when nothing was left after the reasoning was taken out.
                await BackendLogService.LogEventAsync("Qwen3EmptyResponseAfterStrip", $"Retrying after empty response strip. Prompt:{userText}");
                response.Clear();
                UiThread.Invoke(() => reply.Content = string.Empty);
                (parsed, answer) = await GenerateAsync(turn, response, reply, token);
            }
            UiThread.Invoke(() =>
            {
                reply.FinalizeStreamingContent(!string.IsNullOrWhiteSpace(answer)
                    ? answer
                    : parsed.HasThinking ? ReasoningOnlyResponseNotice : EmptyStrippedResponseNotice);
                reply.ThinkingContent = parsed.HasThinking ? parsed.ThinkingContent : string.Empty;
                reply.IsThinkingInProgress = false;
                reply.IsStreaming = false;
            });
        }
        catch (Exception ex)
        {
            UiThread.Invoke(() =>
            {
                reply.IsThinkingInProgress = false;
                reply.IsStreaming = false;
                messages.Remove(reply);
            });
            if (ex is OperationCanceledException)
                throw new InvalidOperationException("Generation stopped by user.", ex);
            if (ex is InvalidOperationException)
                throw;
            _ = BackendLogService.LogErrorAsync("LocalChatEngine.Send", ex);
            throw new InvalidOperationException($"Inference error: {ex.GetBaseException().Message}", ex);
        }
    }

    /// <summary>PrepareNormalChatRequestContextAsync of the Windows app, without the parts that are not ported.</summary>
    private Turn Prepare(ChatMessage[] all, string userText, IReadOnlyList<ChatDocumentAttachment> files, LocalChatSettings settings, string persona)
    {
        var capability = LocalModelCapabilityProfile.FromModel(string.IsNullOrWhiteSpace(ModelPath) ? ModelName : ModelPath);
        bool subOneB = capability.IsSubOneB;
        int contextSize = (int)(_params?.ContextSize ?? (uint)GetDefaultContextForModel(ModelPath));

        ThinkingGateDecision gate = EvaluateThinkingGate(userText, true);
        bool thinking = !subOneB && (gate.UseThinking || EffortPolicy.RequestsReasoning(userEnabled: false));
        _ = BackendLogService.LogEventAsync("ThinkingGate", $"Score:{gate.Score}\nDecision:{gate.Decision}\nToggle:Automatic\nPrompt:{userText}");

        ChatMessage[] earlier = all[..^1];
        string documentContext = BuildPersistentDocumentContextBlock(userText, isCloudMode: false, files, all, contextSize);
        bool documentAttached = !string.IsNullOrWhiteSpace(documentContext);

        string prompt = CloudChatPrompts.AppendSystemInstruction(settings.SystemPrompt, EffortPolicy.BuildSystemInstruction());
        // Sub-1B models skip the notes: their prompts are deliberately minimal and they copy stray text.
        if (!subOneB)
            prompt = CloudChatPrompts.AppendSystemInstruction(prompt, persona);
        if (files.Count > 0)
            prompt += "\n\n" + BuildAttachedDocumentMemoryBlock(files, userText, imagesAreVisible: false);
        if (thinking)
            prompt = prompt.TrimEnd() + "\n\n" + LocalThinkingInstruction + "\n" + ReasoningParser.FinalAnswerDelimiter;
        prompt = CloudChatPrompts.AppendSystemInstruction(prompt, CloudChatPrompts.LocalMathLatexInstruction);
        if (subOneB)
            prompt = BuildSubOneBNormalChatSystemPrompt(prompt, hasWebContext: false, documentAttached);
        prompt = ApplyThinkSwitch(prompt, thinking);

        List<ChatMessage> history = SelectRelevantChatHistory(userText, all.Select(CloneMessageForInferenceContext).ToList(), contextSize, files,
            keepsContext: _ => false,
            similarity: (left, right) => ComputeWordOverlapRatio(ExtractSignificantWords(left ?? string.Empty), ExtractSignificantWords(right ?? string.Empty)));
        if (subOneB)
            history = ReduceHistoryForSubOneB(history);
        else if (capability.IsCompactClass)
            history = ReduceHistoryForCompactLocalModel(history);

        if (!subOneB)
        {
            string rules = ConstraintLedger.BuildBlock(earlier.Where(message => message.Role == "user").Select(message => message.Content),
                capability.IsCompactClass ? 600 : ConstraintLedger.DefaultMaxChars);
            if (rules.Length > 0)
                prompt += "\n\n" + rules;
        }

        bool gemma4 = IsGemma4Model(ModelName);
        List<string> antiPrompts = BuildLocalAntiPrompts(gemma4, subOneB);
        int maxTokens = ComputeLocalMaxGenerationTokens(contextSize, documentAttached);
        if (subOneB)
            maxTokens = Math.Min(maxTokens, documentAttached ? 768 : 512);
        maxTokens = EffortPolicy.ScaleGenerationTokens(maxTokens, capability, Math.Max(512, contextSize / 3));
        InferenceParams parameters = IsQwen3Model(ModelName)
            ? ModelInferenceProfiles.CreateQwen3InferenceParams(thinking, maxTokens, antiPrompts)
            : subOneB
                ? CreateSubOneBInferenceParams(maxTokens, antiPrompts)
                : CreateGenericInferenceParams(maxTokens, antiPrompts, settings.Temperature, settings.MinP);

        // The document rides in the user turn: some chat templates silently drop the system message.
        string modelUserText = userText;
        if (documentAttached)
            modelUserText = AttachedDocumentRequiredReferenceInstruction
                + "\n\n" + documentContext.Trim()
                + "\n\n--- End of attached document content ---\n\n"
                + "Question: " + modelUserText;
        string reference = AttachmentReferenceResolver.BuildResolutionBlock(userText, BuildChatAttachmentIndex(files));
        if (!string.IsNullOrWhiteSpace(reference))
            modelUserText += "\n\n" + reference;
        if (subOneB)
            modelUserText = BuildSubOneBNormalChatUserTurn(modelUserText);

        return new Turn(prompt, history, CollectPromptInjectionInfos(history), userText, modelUserText, parameters, thinking, contextSize, settings);
    }

    private string ApplyThinkSwitch(string prompt, bool thinking) =>
        IsQwen3Model(ModelPath) || IsQwen3Model(ModelName) ? AppendQwen3ThinkSwitch(prompt, thinking) : prompt;

    private async Task<(ReasoningParser.ParsedResponse Parsed, string Answer)> GenerateAsync(Turn turn, StringBuilder response, ChatMessage reply, CancellationToken token)
    {
        if (_gemma4Path is { } gemma)
        {
            List<(string Role, string Content)> turns = WithoutCurrent(BuildGemma4HistoryTurns(turn.History), turn.UserText);
            response.Append(await LocalGemmaCliRunner.InferAsync(gemma, Gemma4Formatter.BuildPrompt(turn.SystemPrompt, turns, turn.ModelUserText, false),
                2048, turn.Settings.Temperature, turn.Settings.MinP, [Gemma4Formatter.TurnClose, "<|/channel|>"], token));
        }
        else
            await DecodeAsync(turn, response, reply, token);

        if (response.Length == 0)
            throw new InvalidOperationException("No response generated - the prompt likely exceeded the context window. " +
                "Try starting a New Chat, removing imported documents, or increasing context length in Settings.");

        string cleaned = CleanOutputTokens(response.ToString());
        string source = turn.Thinking ? cleaned : StripThinkBlocksAndLeadingBlankLines(cleaned);
        ReasoningParser.ParsedResponse parsed = turn.Thinking && !IsQwen3Model(ModelName)
            ? ReasoningParser.ParseFinalAnswerDelimited(source)
            : ReasoningParser.Parse(source, IsGemma4Model(ModelName));
        return (parsed, StripThinkBlocksAndLeadingBlankLines(SanitizeAssistantOutput(parsed.Answer, calculatorUsed: false)));
    }

    private static List<(string Role, string Content)> WithoutCurrent(List<(string Role, string Content)> turns, string userText)
    {
        if (turns.Count > 0 && turns[^1].Role.Equals("user", StringComparison.OrdinalIgnoreCase) && turns[^1].Content == userText)
            turns.RemoveAt(turns.Count - 1);
        return turns;
    }

    private Task DecodeAsync(Turn turn, StringBuilder response, ChatMessage reply, CancellationToken token) =>
        InferenceBackendService.RunScopedExclusiveAsync(InferenceBackendService.NormalChatScope, () => Task.Run(async () =>
        {
            // Read under the gate: an unload may have won the race.
            if (_model is not { } model || _params is not { } parameters)
                throw new InvalidOperationException("The model was unloaded.");
            using LLamaContext context = LlamaContextFactory.CreateContext(model, parameters);
            var executor = new InteractiveExecutor(context);
            int CountTokens(string text) => context.Tokenize(text ?? string.Empty, addBos: true, special: true).Length;

            string stage;
            int promptTokens;
            Func<IAsyncEnumerable<string>> stream;
            Func<Task> prime = () => Task.CompletedTask;
            if (IsStrictChatMlModel(ModelName) || IsGemma4Model(ModelName))
            {
                bool gemma4 = IsGemma4Model(ModelName);
                List<(string Role, string Content)> turns = WithoutCurrent(
                    gemma4 ? BuildGemma4HistoryTurns(turn.History) : BuildChatMlHistoryTurns(turn.History), turn.UserText);
                string prompt = FitLocalPromptToContextWindow(turn.SystemPrompt, turns, turn.ModelUserText, gemma4, turn.Params, turn.ContextSize, CountTokens);
                prompt = ApplyPreInferenceContextReduction(prompt, turn.Injections, turn.UserText);
                (stage, promptTokens) = ("NormalChat.StrictPrompt", CountTokens(prompt));
                stream = () => executor.InferAsync(prompt, turn.Params, token);
            }
            else
            {
                ChatSessionPromptPlan plan = FitChatSessionPlanToContextWindow(turn.SystemPrompt, turn.History, turn.ModelUserText, turn.Params, turn.ContextSize, CountTokens);
                var session = new LLama.ChatSession(executor);
                session.WithHistoryTransform(new PromptTemplateTransformer(model, withAssistant: true));
                session.AddSystemMessage(FoundationSystemPrompt.Apply(plan.SystemPrompt));
                (stage, promptTokens) = ("NormalChat.SessionTurn", plan.EstimatedPromptTokens);
                // A question whose reply was stopped has no answer, and the session refuses two user messages in a row.
                if (plan.HistoryMessages is [.., { Role: "user" }])
                    plan.HistoryMessages.RemoveAt(plan.HistoryMessages.Count - 1);
                prime = () => ReplayAsync(session, plan.HistoryMessages, token);
                stream = () => session.ChatAsync(new ChatHistory.Message(AuthorRole.User, plan.UserMessage), plan.InferenceParams, token);
            }

            // An oversized decode aborts llama.cpp natively and takes the whole app with it.
            if (promptTokens > turn.ContextSize - 192)
            {
                _ = BackendLogService.LogEventAsync("LocalDecodeRefused", $"Stage:{stage}\nPromptTokens:{promptTokens}\nCtx:{turn.ContextSize}\nModel:{ModelName}");
                throw new InvalidOperationException(
                    $"This request needs ~{promptTokens:N0} prompt tokens but the loaded model's context window is {turn.ContextSize:N0}. " +
                    "The decode was stopped before it could crash the local backend — try a New Chat, remove or shrink attachments, " +
                    "or load the model with a larger context size.");
            }

            NativeDecodeForensics.BeginDecode(stage, promptTokens, turn.ContextSize, ModelName);
            try
            {
                await prime();
                await StreamAsync(stream(), response, reply, turn.Thinking, token);
            }
            finally
            {
                NativeDecodeForensics.EndDecode();
            }
        }, token));

    private static async Task ReplayAsync(LLama.ChatSession session, List<ChatMessage> history, CancellationToken token)
    {
        IReadOnlyList<PromptInjectionBlockInfo> injections = CollectPromptInjectionInfos(history);
        string latestUser = history.LastOrDefault(message => message.Role.Equals("user", StringComparison.OrdinalIgnoreCase))?.Content ?? string.Empty;
        bool lastWasUser = false;
        foreach (ChatMessage message in history)
        {
            token.ThrowIfCancellationRequested();
            string content = ApplyPreInferenceContextReduction(message.Content ?? string.Empty, injections, latestUser);
            if (string.IsNullOrWhiteSpace(content))
                continue;
            if (message.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                await session.AddAndProcessUserMessage(content, token);
                lastWasUser = true;
            }
            else if (message.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) && lastWasUser)
            {
                await session.AddAndProcessAssistantMessage(content, token);
                lastWasUser = false;
            }
        }
    }

    private async Task StreamAsync(IAsyncEnumerable<string> pieces, StringBuilder response, ChatMessage reply, bool thinking, CancellationToken token)
    {
        // While reasoning nothing is shown until the answer is separated from it at the end.
        bool hideThinkTags = !thinking && (IsQwen3Model(ModelName) || LocalModelCapabilityProfile.IsLikelyReasoningModel(ModelName));
        int count = 0, waiting = 0;
        long lastFlush = Environment.TickCount64;
        void Flush()
        {
            string text = hideThinkTags ? StripThinkArtifactsForStreaming(CleanOutputTokens(response.ToString())) : response.ToString();
            waiting = 0;
            lastFlush = Environment.TickCount64;
            UiThread.Invoke(() =>
            {
                reply.PreferPlainTextRendering = true;
                reply.SetStreamingContent(text);
            });
        }

        GenerationMonitor? monitor = GenerationTelemetry.Current;
        monitor?.BeginReply("Local");
        try
        {
            await foreach (string piece in pieces.WithCancellation(token))
            {
                response.Append(piece);
                monitor?.ReportTokens(++count);
                if (!thinking && (++waiting >= UiFlushTokens || Environment.TickCount64 - lastFlush >= UiFlushMs))
                    Flush();
            }
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            monitor?.EndReply();
        }
        if (waiting > 0)
            Flush();
    }

    private void Say(string text) => Status?.Invoke(text);

    private void RaiseChanged() => UiThread.Invoke(() => Changed?.Invoke());
}

/// <summary>The Windows defaults of the inference settings.</summary>
public static class LocalModelDefaults
{
    public const string SystemPrompt = "You are a helpful AI assistant and expert software engineer. Provide clear, concise, and accurate responses. Execute tasks directly and provide final output unless explicitly asked for step-by-step guidance.";
}
