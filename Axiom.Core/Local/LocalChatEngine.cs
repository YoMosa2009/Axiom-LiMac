using System.Security.Cryptography;
using System.Text;
using Axiom.Core.Chat;
using Axiom.Core.Platform;
using LLama;
using LLama.Common;
using LLama.Sampling;
using LLama.Transformers;
using Malx_AI;
using static Malx_AI.ChatReplyText;
using static Malx_AI.ChatToolSet;
using static Malx_AI.LocalChatPrompting;

namespace Axiom.Core.Local;

/// <summary>The inference settings of the Windows settings page, read for every turn.</summary>
public sealed record LocalChatSettings(string SystemPrompt, float Temperature, float MinP);

/// <summary>
/// A model on this computer: load, answer, unload. Follows ImportModelFromPathAsync and the local half of
/// SendUserMessageFromInputCoreAsync in the Windows app; what the model is given is built in <see cref="LocalRequest"/>.
/// Pictures are in LocalChatEngine.Vision.cs.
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
    public AxiomCapabilityRegistry? Skills { get; set; }
    public ICanvasPane? Canvas { get; set; }
    public Func<bool> WebSearchEnabled { get; set; } = () => false;
    internal SmartContextCompactionEngine Compaction { get; set; } = new();
    /// <summary>True while older turns are being summarised. Not raised on the UI thread.</summary>
    public event Action<bool>? Compacting;

    public Func<LocalChatSettings> Settings { get; set; } = () => new LocalChatSettings(LocalModelDefaults.SystemPrompt, 0.7f, 0.05f);

    /// <summary>Short progress messages for the user.</summary>
    public event Action<string>? Status;
    /// <summary>Warnings that stay in the chat, such as a model moved off the graphics card after a crash.</summary>
    public event Action<string>? Warning;
    /// <summary>What a tool is doing right now, or null when it has finished. Not raised on the UI thread.</summary>
    public event Action<string?>? Activity;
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
        if (IsLoading)
            throw new InvalidOperationException("Another model is still loading.");
        if (IsMmprojFile(modelPath))
        {
            await ImportProjectorAsync(modelPath);
            return;
        }
        if (!File.Exists(modelPath))
            throw new InvalidOperationException($"The model file was not found: {modelPath}");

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
                // Before the context, as on Windows, so that the context is sized against what the projector left.
                LoadProjectorNextTo(plan.Parameters.ModelPath, weights, plan.UsingGpu);
                // Made once here, so that a context that does not fit fails now and not on the first message.
                using (LlamaContextFactory.CreateContext(weights, plan.Parameters)) { }
            }
            catch
            {
                DropProjector();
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
            DropKept();
            DropProjector();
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

    private readonly WebSearchService _webSearch = new();
    private Func<string, CancellationToken, Task<string>>? _searchWeb;
    internal Func<string, CancellationToken, Task<string>> SearchWeb
    {
        get => _searchWeb ?? _webSearch.SearchTopSnippetsForNormalChatAsync;
        set => _searchWeb = value;
    }
    internal Func<string?> FindPython { get; set; } = PythonInterpreter.Find;

    /// <summary>
    /// Sends the last user message in <paramref name="messages"/> and adds the reply to the same list.
    /// Throws <see cref="InvalidOperationException"/> with a message for the user when there is no reply.
    /// </summary>
    public async Task SendAsync(IList<ChatMessage> messages, IReadOnlyList<ChatDocumentAttachment> files, CancellationToken token)
    {
        if (!IsLoaded)
            throw new InvalidOperationException("ERROR: No model loaded. Import a model first.");

        ChatMessage question = messages.Last(message => message.Role == "user");
        string userText = question.Content;
        if (Compaction.ShouldCompact(ChatCompactor.EstimateTokens(messages), ContextTokens, ModelName))
        {
            try
            {
                await ChatCompactor.CompactAsync(messages, files.Count > 0, local: true, contents => SummarizeAsync(contents, token), Compacting, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }
        // Compaction can add notes after the question; they belong to the earlier turns, so the question goes last.
        ChatMessage[] all = messages.Where(message => message != question).Append(question).ToArray();
        LocalCanvas? canvas = null;
        if (Canvas is { } pane)
            UiThread.Invoke(() => canvas = new LocalCanvas(pane.Artifact, pane.PageSize));
        var input = new LocalRequestInput(ModelName, ModelPath, ContextTokens, Settings(), all)
        {
            Files = files.ToArray(),
            Persona = Persona == null ? string.Empty : await Persona.GetModelContextAsync(token),
            WebContext = await BuildWebContextAsync(userText, all, token),
            Skills = Skills,
            Canvas = canvas,
            SeesPictures = HasVision,
        };
        LocalRequest request = await Task.Run(() => LocalRequest.Build(input), token);

        var reply = new ChatMessage("assistant", string.Empty)
        {
            ModelLabel = ModelName, IsThinkingInProgress = request.Thinking, IsStreaming = true, IsCanvasDeliveryTurn = request.RoutesToCanvas,
        };
        UiThread.Invoke(() => messages.Add(reply));
        await using var python = new TurnPython();
        try
        {
            if (!string.IsNullOrWhiteSpace(request.Sandbox.CalculatorSignal))
                UiThread.Invoke(() => messages.Add(new ChatMessage("system", request.Sandbox.CalculatorSignal)));
            request = await RunAskedForCodeAsync(request, python, token);

            var response = new StringBuilder();
            var (parsed, answer) = await AnswerAsync(request, response, reply, python, token);
            if (string.IsNullOrWhiteSpace(answer))
            {
                // Once more, as on Windows, when nothing was left after the reasoning was taken out.
                await BackendLogService.LogEventAsync("Qwen3EmptyResponseAfterStrip", $"Retrying after empty response strip. Prompt:{userText}");
                response.Clear();
                UiThread.Invoke(() => reply.Content = string.Empty);
                (parsed, answer) = await AnswerAsync(request, response, reply, python, token);
            }
            UiThread.Invoke(() =>
            {
                reply.FinalizeStreamingContent(!string.IsNullOrWhiteSpace(answer)
                    ? answer
                    : parsed.HasThinking ? ReasoningOnlyResponseNotice : EmptyStrippedResponseNotice);
                reply.ThinkingContent = parsed.HasThinking ? parsed.ThinkingContent : string.Empty;
                reply.IsThinkingInProgress = false;
                reply.IsStreaming = false;
                if (canvas != null && Canvas is { } shown)
                    CloudChatEngine.ShowReplyArtifact(shown, reply, answer, request.RoutesToCanvas, request.CanvasDirective, Say);
            });
            SeedPrefix(request, response.ToString(), answer);
        }
        catch (Exception ex)
        {
            await DropKeptAsync();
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
        finally
        {
            ShowActivity(null);
        }
    }

    /// <summary>The search the Windows app runs before the model answers, when the user wants the web used.</summary>
    private async Task<string> BuildWebContextAsync(string userText, IReadOnlyList<ChatMessage> history, CancellationToken token)
    {
        if (!(WebSearchEnabled() || ContainsExplicitWebSearchRequest(userText) || Skills?.ShouldUseWebResearch(userText) == true))
            return string.Empty;

        string contextual = ConversationSearchContext.BuildContextualSearchPrompt(userText, BuildNormalChatSearchTurns(history));
        if (string.IsNullOrWhiteSpace(contextual))
            contextual = userText.Trim();
        try
        {
            ShowActivity("Searching the web");
            await BackendLogService.LogEventAsync("MainWindow.WebSearch", $"Prompt:{userText}\nContextualPrompt:{contextual}");
            string data = await SearchWeb(contextual, token);
            return IsUsableWebData(data) ? _webSearch.PreparePromptContext(data, 2200) : string.Empty;
        }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested)
        {
            throw new InvalidOperationException("Generation stopped by user.", ex);
        }
        catch (Exception ex)
        {
            await BackendLogService.LogEventAsync("ToolFailReadOnly", $"Tool:WebSearch\nPrompt:{userText}\nError:{ex.Message}");
            return string.Empty;
        }
        finally
        {
            ShowActivity(null);
        }
    }

    // ── Code the turn runs ─────────────────────────────────────────────────

    /// <summary>One turn's Python, started only when something is to be run.</summary>
    private sealed class TurnPython : IAsyncDisposable
    {
        public PythonSession? Session { get; set; }
        public ValueTask DisposeAsync() => Session?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    /// <summary>Python and Java the user put in the message run before the model answers, which then sees the result.</summary>
    private async Task<LocalRequest> RunAskedForCodeAsync(LocalRequest request, TurnPython python, CancellationToken token)
    {
        string text = request.ModelUserText;
        if (request.Sandbox.IsEligible && !string.IsNullOrWhiteSpace(request.Sandbox.ExplicitPythonCode))
        {
            PythonCodeExecutionOutcome outcome = await RunPythonAsync(request.Sandbox.ExplicitPythonCode, request, python, token);
            if (!string.IsNullOrWhiteSpace(outcome.ExecutionResult))
                text += "\n\n" + outcome.ExecutionResult;
        }
        if (request.GenericCanvasTurn && JavaExecutionService.TryExtractExplicitCode(request.UserText, out string java))
        {
            ShowActivity("Running Java");
            text += "\n\n[[JAVA RESULT]]\n" + await JavaExecutionService.ExecuteAsync(java, token) + "\n[[END JAVA RESULT]]";
            ShowActivity(null);
        }
        return text == request.ModelUserText ? request : request with { ModelUserText = text };
    }

    private async Task<PythonCodeExecutionOutcome> RunPythonAsync(string code, LocalRequest request, TurnPython python, CancellationToken token)
    {
        if (python.Session == null)
        {
            if (FindPython() is not { } interpreter)
            {
                Warning?.Invoke(PythonInterpreter.MissingMessage);
                return new PythonCodeExecutionOutcome();
            }
            python.Session = new PythonSession(interpreter);
        }

        ShowActivity("Running Python");
        PythonSession session = python.Session;
        PythonCodeExecutionOutcome outcome = await PythonSandboxCode.ExecuteAndRepairAsync(code, request.UserText,
            run => session.RunAsync(LocalSandbox.WithPreamble(request.Sandbox.PythonPreamble, run), token: token),
            correctionPrompt =>
            {
                string prior = session.PriorOutput.Trim();
                string block = prior.Length == 0 ? string.Empty : "\n\n[Prior computation results]\n" + prior + "\n[/Prior computation results]";
                string system = (CloudChatPrompts.BuildDefaultAssistantSystemPrompt() + "\n\n"
                    + BuildCloudCodingSystemInstruction("python code repair for an online python compiler") + block
                    + "\n\nReturn only a corrected Python code block.").Trim();
                return AskAsideAsync(system, correctionPrompt + block, 200, 0.2f, token);
            },
            message => BackendLogService.LogEventAsync("MainWindow.PythonSandbox", message));
        ShowActivity(null);
        return outcome;
    }

    // Gemma's own program answers one prompt at a time and slowly, so there the first words of each message are the summary.
    private async Task<string> SummarizeAsync(List<string> contents, CancellationToken token) => _gemma4Path != null
        ? string.Empty
        : StripThinkBlocksAndLeadingBlankLines(await AskAsideAsync("You are a context compressor. Produce concise factual summaries.",
            SmartContextCompactionEngine.BuildCompressionPrompt(contents), 256, 0.3f, token));

    /// <summary>A single question to the model on the side, for a script that failed or for a summary of older turns.</summary>
    private async Task<string> AskAsideAsync(string systemPrompt, string userText, int maxTokens, float temperature, CancellationToken token)
    {
        List<string> antiPrompts = ["<|im_end|>", "<|endoftext|>", "<|im_start|>", "<|eot_id|>", "<|start_header_id|>"];
        if (IsGemma4Model(ModelName))
            antiPrompts.AddRange([Gemma4Formatter.TurnClose, "<|/channel|>"]);
        InferenceParams parameters = IsQwen3Model(ModelName)
            ? ModelInferenceProfiles.CreateQwen3InferenceParams(false, maxTokens, antiPrompts)
            : new InferenceParams
            {
                MaxTokens = maxTokens,
                AntiPrompts = antiPrompts,
                SamplingPipeline = new DefaultSamplingPipeline { Temperature = temperature, MinP = 0.05f, TopP = 1.0f, TopK = -1, RepeatPenalty = 1.05f }
            };
        var request = new LocalRequest(ApplyThinkSwitch(systemPrompt, thinking: false), [], [], userText, userText, parameters, false, ContextTokens,
            new LocalChatSettings(systemPrompt, temperature, 0.05f));
        var response = new StringBuilder();
        await GenerateRawAsync(request, response, new ChatMessage("assistant", string.Empty), keep: false, gemmaTokens: maxTokens, token);
        return CleanOutputTokens(response.ToString()).Trim();
    }

    private void ShowActivity(string? label) => Activity?.Invoke(label);

    // ── Generating ─────────────────────────────────────────────────────────

    private string ApplyThinkSwitch(string prompt, bool thinking) =>
        IsQwen3Model(ModelPath) || IsQwen3Model(ModelName) ? AppendQwen3ThinkSwitch(prompt, thinking) : prompt;

    /// <summary>One chat reply: generated, separated from its reasoning, and with its code run.</summary>
    private async Task<(ReasoningParser.ParsedResponse Parsed, string Answer)> AnswerAsync(LocalRequest request, StringBuilder response,
        ChatMessage reply, TurnPython python, CancellationToken token)
    {
        await GenerateRawAsync(request, response, reply, keep: true, request.HasWebContext ? request.Params.MaxTokens : 2048, token);
        EnsureGenerated(response);
        var (parsed, answer) = Separate(request, response.ToString());
        // A small model's outline for the Canvas is no script.
        bool runPython = request.CanvasPlan == null && (request.Sandbox.IsEligible
            || IsPythonCodingRequest(request.UserText)
            || response.ToString().Contains("```python", StringComparison.OrdinalIgnoreCase));
        if (runPython && !string.IsNullOrWhiteSpace(answer))
            answer = StripThinkBlocksAndLeadingBlankLines(await LocalSandbox.AppendResultsAsync(answer, request.Sandbox.IsEligible, code => RunPythonAsync(code, request, python, token)));
        return (parsed, answer);
    }

    private (ReasoningParser.ParsedResponse Parsed, string Answer) Separate(LocalRequest request, string raw)
    {
        string cleaned = CleanOutputTokens(raw);
        string source = request.Thinking ? cleaned : StripThinkBlocksAndLeadingBlankLines(cleaned);
        ReasoningParser.ParsedResponse parsed = request.Thinking && !IsQwen3Model(ModelName)
            ? ReasoningParser.ParseFinalAnswerDelimited(source)
            : ReasoningParser.Parse(source, IsGemma4Model(ModelName));
        return (parsed, StripThinkBlocksAndLeadingBlankLines(SanitizeAssistantOutput(parsed.Answer, request.CalculatorContext.Length > 0)));
    }

    private static void EnsureGenerated(StringBuilder response)
    {
        if (response.Length == 0)
            throw new InvalidOperationException("No response generated - the prompt likely exceeded the context window. " +
                "Try starting a New Chat, removing imported documents, or increasing context length in Settings.");
    }

    private async Task GenerateRawAsync(LocalRequest request, StringBuilder response, ChatMessage reply, bool keep, int gemmaTokens, CancellationToken token)
    {
        if (_gemma4Path is { } gemma)
        {
            List<(string Role, string Content)> turns = request.HasWebContext
                ? []
                : WithoutCurrent(BuildGemma4HistoryTurns(request.History), request.UserText);
            response.Append(await LocalGemmaCliRunner.InferAsync(gemma, Gemma4Formatter.BuildPrompt(request.SystemPrompt, turns, request.ModelUserText, false),
                gemmaTokens, request.Settings.Temperature, request.Settings.MinP,
                [Gemma4Formatter.TurnClose, "<|/channel|>"], token));
        }
        else
            await DecodeAsync(request, response, reply, keep, token);
    }

    private static List<(string Role, string Content)> WithoutCurrent(List<(string Role, string Content)> turns, string userText)
    {
        if (turns.Count > 0 && turns[^1].Role.Equals("user", StringComparison.OrdinalIgnoreCase) && turns[^1].Content == userText)
            turns.RemoveAt(turns.Count - 1);
        return turns;
    }

    // ── What the model already read ────────────────────────────────────────

    /// <summary>A context kept between turns, so that a long chat is not read again each time.</summary>
    private sealed class KeptContext(LLamaContext context, MtmdWeights? projector) : IDisposable
    {
        public LLamaContext Context { get; } = context;
        public InteractiveExecutor Executor { get; } = projector == null ? new(context) : new(context, projector);
        public LLama.ChatSession? Session { get; set; }
        // What the context holds, when the next turn may continue from it.
        public string? SessionSignature { get; set; }
        public string? StrictSignature { get; set; }
        public bool MaySeed { get; set; }
        public void Dispose() => Context.Dispose();
    }

    private KeptContext? _kept;

    /// <summary>How many turns continued from what the model had already read.</summary>
    internal int ContinuedTurns { get; private set; }

    /// <summary>Only under the decode gate.</summary>
    private void DropKept()
    {
        _kept?.Dispose();
        _kept = null;
    }

    private Task DropKeptAsync() => InferenceBackendService.RunScopedExclusiveAsync(InferenceBackendService.NormalChatScope, () =>
    {
        DropKept();
        return Task.CompletedTask;
    });

    private string Signature(string kind, string systemPrompt, IEnumerable<(string Role, string Content)> turns)
    {
        var text = new StringBuilder();
        foreach (string part in new[] { kind, ModelPath, ContextTokens.ToString(), systemPrompt }.Concat(turns.SelectMany(turn => new[] { turn.Role, turn.Content })))
            text.Append(part.Length).Append(':').Append(part).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private string SessionSignatureOf(string systemPrompt, IEnumerable<ChatMessage> history) =>
        Signature("chat-session", systemPrompt, NormalizeMessagesForChatSession(history).Select(message => (message.Role, message.Content)));

    /// <summary>After a clean turn whose context holds exactly what the chat shows, the next turn may continue from it.</summary>
    private void SeedPrefix(LocalRequest request, string raw, string answer)
    {
        if (_kept is not { } kept)
            return;
        bool matches = kept.MaySeed
            && !request.Thinking
            && !request.HasWebContext
            && !request.DocumentAttached
            && !request.HasImageFiles
            && request.CalculatorContext.Length == 0
            && request.Injections.Count == 0
            && request.ModelUserText == request.UserText
            && !string.IsNullOrWhiteSpace(answer)
            && CleanOutputTokens(raw).Trim() == answer.Trim();
        kept.MaySeed = false;
        (kept.SessionSignature, kept.StrictSignature) = (null, null);
        if (!matches)
            return;
        List<ChatMessage> next = NormalizeMessagesForChatSession(request.History);
        next.Add(new ChatMessage("user", request.UserText));
        next.Add(new ChatMessage("assistant", answer));
        if (IsStrictChatMlModel(ModelName) && !IsGemma4Model(ModelName))
            kept.StrictSignature = Signature("strict-chatml", request.SystemPrompt, BuildChatMlHistoryTurns(next));
        else if (!IsGemma4Model(ModelName))
            kept.SessionSignature = SessionSignatureOf(request.SystemPrompt, next);
    }

    private Task DecodeAsync(LocalRequest request, StringBuilder response, ChatMessage reply, bool keep, CancellationToken token) =>
        InferenceBackendService.RunScopedExclusiveAsync(InferenceBackendService.NormalChatScope, () => Task.Run(async () =>
        {
            // Read under the gate: an unload may have won the race.
            if (_model is not { } model || _params is not { } parameters)
                throw new InvalidOperationException("The model was unloaded.");
            bool gemma4 = IsGemma4Model(ModelName);
            bool strict = IsStrictChatMlModel(ModelName) || gemma4;
            // A turn with web sources, or a question on the side, gets a context of its own.
            bool isolated = !keep || request.HasWebContext;
            if (!keep)
                DropKept(); // two contexts at once can be more than the memory holds

            KeptContext? own = null;
            KeptContext Fresh()
            {
                DropKept();
                var made = new KeptContext(LlamaContextFactory.CreateContext(model, parameters), _mtmd);
                if (isolated)
                {
                    own?.Dispose();
                    own = made;
                }
                else
                    _kept = made;
                return made;
            }
            try
            {
                KeptContext? current = isolated ? null : _kept;
                int CountTokens(string text) => model.Tokenize(text ?? string.Empty, true, true, Encoding.UTF8).Length;

                string stage;
                int promptTokens;
                Func<IAsyncEnumerable<string>> stream;
                Func<Task> prime = () => Task.CompletedTask;
                if (strict)
                {
                    List<(string Role, string Content)> turns = isolated
                        ? []
                        : WithoutCurrent(gemma4 ? BuildGemma4HistoryTurns(request.History) : BuildChatMlHistoryTurns(request.History), request.UserText);
                    string? prompt = null;
                    bool maySeed = false;
                    // Pictures belong to the executor that decodes them, and a turn with pictures reads everything again.
                    bool pictures = _mtmd != null && request.Images.Count > 0;
                    if (!isolated && !gemma4 && request.Injections.Count == 0 && !pictures)
                    {
                        int reserve = EffortPolicy.LocalGenerationReserve(request.Params.MaxTokens, request.ContextSize);
                        maySeed = CountTokens(BuildStrictChatMlPrompt(request.SystemPrompt, turns, request.ModelUserText)) <= request.ContextSize - reserve - 64;
                        if (maySeed && current?.StrictSignature == Signature("strict-chatml", request.SystemPrompt, turns))
                        {
                            prompt = BuildStrictChatMlContinuationPrompt(request.ModelUserText);
                            ContinuedTurns++;
                            _ = BackendLogService.LogEventAsync("NormalChatPrefixReuse", $"Path:StrictChatML\nHistoryTurns:{turns.Count}");
                        }
                    }
                    bool continued = prompt != null;
                    if (!continued)
                        current = Fresh();
                    KeptContext used = current!;
                    string userTurn = QueuePictures(used.Executor, request, request.ModelUserText);
                    prompt ??= FitLocalPromptToContextWindow(request.SystemPrompt, turns, userTurn, gemma4, request.Params, request.ContextSize, CountTokens);
                    if (!continued)
                    {
                        if (!request.HasWebContext)
                            prompt = ApplyPreInferenceContextReduction(prompt, request.Injections, request.UserText);
                    }
                    (used.StrictSignature, used.MaySeed) = (null, maySeed);
                    (stage, promptTokens) = (request.HasWebContext ? "NormalChat.IsolatedStrictPrompt" : continued ? "NormalChat.StrictPromptIncremental" : "NormalChat.StrictPrompt",
                        CountTokens(prompt));
                    stream = () => used.Executor.InferAsync(prompt, request.Params, token);
                }
                else
                {
                    ChatSessionPromptPlan plan = FitChatSessionPlanToContextWindow(request.SystemPrompt, isolated ? [] : request.History,
                        request.ModelUserText, request.Params, request.ContextSize, CountTokens);
                    // A question whose reply was stopped has no answer, and the session refuses two user messages in a row.
                    List<ChatMessage> history = plan.HistoryMessages is [.., { Role: "user" }] ? plan.HistoryMessages[..^1] : plan.HistoryMessages;
                    string wanted = SessionSignatureOf(plan.SystemPrompt, plan.HistoryMessages);
                    bool maySeed = !isolated && wanted == SessionSignatureOf(request.SystemPrompt, request.History) && plan.UserMessage == request.ModelUserText;
                    bool continued = !isolated && current?.Session != null && current.SessionSignature == wanted;
                    if (continued)
                    {
                        ContinuedTurns++;
                        _ = BackendLogService.LogEventAsync("NormalChatPrefixReuse",
                            $"Path:ChatSession\nHistoryMessages:{history.Count}\nPromptTokens:{plan.EstimatedPromptTokens}");
                    }
                    else
                    {
                        current = Fresh();
                        var session = new LLama.ChatSession(current.Executor);
                        session.WithHistoryTransform(new PromptTemplateTransformer(model, withAssistant: true));
                        session.AddSystemMessage(request.HasWebContext ? plan.SystemPrompt : FoundationSystemPrompt.Apply(plan.SystemPrompt));
                        current.Session = session;
                        prime = () => ReplayAsync(session, history, token);
                    }
                    KeptContext used = current!;
                    (used.SessionSignature, used.MaySeed) = (null, maySeed);
                    (stage, promptTokens) = (request.HasWebContext ? "NormalChat.IsolatedSessionTurn" : "NormalChat.SessionTurn", plan.EstimatedPromptTokens);
                    string userTurn = QueuePictures(used.Executor, request, plan.UserMessage);
                    stream = () => used.Session!.ChatAsync(new ChatHistory.Message(AuthorRole.User, userTurn), plan.InferenceParams, token);
                }

                // An oversized decode aborts llama.cpp natively and takes the whole app with it.
                if (promptTokens > request.ContextSize - 192)
                {
                    _ = BackendLogService.LogEventAsync("LocalDecodeRefused", $"Stage:{stage}\nPromptTokens:{promptTokens}\nCtx:{request.ContextSize}\nModel:{ModelName}");
                    throw new InvalidOperationException(
                        $"This request needs ~{promptTokens:N0} prompt tokens but the loaded model's context window is {request.ContextSize:N0}. " +
                        "The decode was stopped before it could crash the local backend — try a New Chat, remove or shrink attachments, " +
                        "or load the model with a larger context size.");
                }

                NativeDecodeForensics.BeginDecode(stage, promptTokens, request.ContextSize, ModelName);
                try
                {
                    await prime();
                    await StreamAsync(stream(), response, reply, request.Thinking, token);
                }
                finally
                {
                    NativeDecodeForensics.EndDecode();
                    if ((own ?? _kept) is { } done)
                        DropPictures(done.Executor);
                }
            }
            catch
            {
                DropKept(); // a half-read context must not be continued from
                throw;
            }
            finally
            {
                own?.Dispose();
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
