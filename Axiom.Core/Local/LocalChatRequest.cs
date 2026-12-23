using System.Text;
using Axiom.Core.Chat;
using LLama.Common;
using Malx_AI;
using static Malx_AI.ChatDocumentContext;
using static Malx_AI.ChatReplyText;
using static Malx_AI.ChatToolSet;
using static Malx_AI.LocalChatPrompting;

namespace Axiom.Core.Local;

/// <summary>The Canvas as it was when the message was sent.</summary>
internal sealed record LocalCanvas(ArtifactRenderInfo Artifact, (double Width, double Height, double ExpandedWidth) PageSize)
{
    public bool IsFollowUp(string? userMessage) => Artifact.SupportsPreview
        && !string.IsNullOrWhiteSpace(Artifact.RawSource)
        && NormalChatToolHarness.LooksLikeCanvasFollowUp(userMessage);
}

/// <summary>Everything a local turn is built from. <see cref="Messages"/> ends with the message being sent.</summary>
internal sealed record LocalRequestInput(
    string ModelName, string ModelPath, int ContextSize, LocalChatSettings Settings, IReadOnlyList<ChatMessage> Messages)
{
    public IReadOnlyList<ChatDocumentAttachment> Files { get; init; } = [];
    public string Persona { get; init; } = string.Empty;
    public string WebContext { get; init; } = string.Empty;
    public AxiomCapabilityRegistry? Skills { get; init; }
    public LocalCanvas? Canvas { get; init; }
    public SandboxPreparation? Sandbox { get; init; }
    /// <summary>A vision projector is loaded with the model.</summary>
    public bool SeesPictures { get; init; }
}

/// <summary>What the model is given for one turn, and what the turn needs once it has answered.</summary>
internal sealed record LocalRequest(
    string SystemPrompt, List<ChatMessage> History, List<PromptInjectionBlockInfo> Injections, string UserText,
    string ModelUserText, InferenceParams Params, bool Thinking, int ContextSize, LocalChatSettings Settings)
{
    public SandboxPreparation Sandbox { get; init; } = LocalSandbox.Prepare(string.Empty);
    public string CalculatorContext { get; init; } = string.Empty;
    public bool HasWebContext { get; init; }
    public bool DocumentAttached { get; init; }
    /// <summary>The pictures the model is shown: every one attached to the chat, in attach order.</summary>
    public IReadOnlyList<ChatDocumentAttachment> Images { get; init; } = [];
    public bool HasImageFiles { get; init; }
    /// <summary>Tells the model about a picture it could not be given.</summary>
    public bool NoteUnseenImages { get; init; }
    public SmallModelCanvasPlan? CanvasPlan { get; init; }
    /// <summary>The message asked for the Canvas itself, by @ProjectCanvas, by name, or by changing what is open there.</summary>
    public bool GenericCanvasTurn { get; init; }
    /// <summary>The rendering Skill, or the small model's plan, that turns the reply into an artifact.</summary>
    public SkillCanvasDirective? CanvasDirective { get; init; }
    public bool RoutesToCanvas => GenericCanvasTurn || CanvasDirective != null;

    /// <summary>PrepareNormalChatRequestContextAsync of the Windows app.</summary>
    public static LocalRequest Build(LocalRequestInput input)
    {
        ChatMessage[] all = input.Messages.ToArray();
        string userText = all.Last(message => message.Role == "user").Content;
        ChatMessage[] earlier = all[..Array.FindLastIndex(all, message => message.Role == "user")];
        IReadOnlyList<ChatDocumentAttachment> files = input.Files;
        int contextSize = input.ContextSize;
        var capability = LocalModelCapabilityProfile.FromModel(string.IsNullOrWhiteSpace(input.ModelPath) ? input.ModelName : input.ModelPath);
        bool subOneB = capability.IsSubOneB;
        SandboxPreparation sandbox = input.Sandbox ?? LocalSandbox.Prepare(userText);

        // The Canvas exists only where there is a window for it.
        LocalCanvas? canvas = input.Canvas;
        bool followUp = canvas?.IsFollowUp(userText) == true;
        bool generic = canvas != null && (ProjectCanvasRules.IsRequested(userText) || followUp);
        SkillCanvasDirective? Resolve(string message) => canvas == null ? null : input.Skills?.ResolveCanvasDirective(message);
        SkillCanvasDirective? skillDirective = Resolve(userText);
        bool wantsCanvas = generic || skillDirective != null;

        // Writing a whole artifact scores high on complexity, and reasoning then spends the budget and shows nothing.
        ThinkingGateDecision gate = EvaluateThinkingGate(userText, true);
        bool thinking = gate.UseThinking && !wantsCanvas;
        _ = BackendLogService.LogEventAsync("ThinkingGate", $"Score:{gate.Score}\nDecision:{(gate.UseThinking && wantsCanvas ? "ProjectCanvasBypass" : gate.Decision)}\nToggle:Automatic\nPrompt:{userText}");

        // Small local models cannot author a canvas artifact; they write a short outline and Axiom composes it.
        SkillCanvasTier tier = LocalModelCapabilityProfile.ResolveCanvasTier(capability);
        SmallModelCanvasPlan? plan = canvas == null ? null : SmallModelCanvasPlanner.Resolve(
            userText, earlier.Where(message => message.Role == "user").Select(message => message.Content).ToList(), Resolve, generic, tier);
        if (plan != null)
            _ = BackendLogService.LogEventAsync("SmallModelCanvasPlan",
                $"Tier:{tier}\nFormat:{plan.Directive.SmallModelFormat}\nSkill:{plan.Directive.SkillName}\nFollowUp:{plan.IsFollowUp}\nTask:{plan.Task}");
        if (subOneB)
            thinking = false;
        else if (!wantsCanvas && EffortPolicy.RequestsReasoning(userEnabled: false))
            thinking = true;

        string webContext = input.WebContext;
        bool hasWeb = !string.IsNullOrWhiteSpace(webContext);
        if (subOneB && hasWeb)
        {
            // Raw snippets are copy-bait for a sub-1B model; FACT lines say the same in a form it uses.
            string digested = LocalToolIntentRouter.DigestObservation(LocalToolIntentRouter.ToolWebSearch, userText, webContext, maxFacts: 4);
            if (!string.IsNullOrWhiteSpace(digested))
                webContext = digested;
        }

        string documentContext = BuildPersistentDocumentContextBlock(userText, isCloudMode: false, files, all, contextSize);
        bool documentAttached = !string.IsNullOrWhiteSpace(documentContext);

        string prompt = CloudChatPrompts.AppendSystemInstruction(input.Settings.SystemPrompt, EffortPolicy.BuildSystemInstruction());
        // Sub-1B models and canvas turns skip the notes: their prompts are deliberately minimal and they copy stray text.
        if (!subOneB && plan == null && !wantsCanvas)
            prompt = CloudChatPrompts.AppendSystemInstruction(prompt, input.Persona);
        void Add(string? block)
        {
            if (!string.IsNullOrWhiteSpace(block))
                prompt += "\n\n" + block;
        }
        Add(input.Skills?.BuildSystemInstruction(userText, "Normal Chat / Local", capableModel: capability.SizeClass == LocalModelSizeClass.TenBPlus));
        if (plan != null)
            Add(plan.Directive.BuildSystemInstruction("Normal Chat", tier));
        else if (wantsCanvas)
            Add(ProjectCanvasRules.BuildInstruction(skillDirective, generic, CanvasContext(canvas!, followUp), capability));
        if (files.Count > 0)
            Add(BuildAttachedDocumentMemoryBlock(files, userText, imagesAreVisible: input.SeesPictures));
        // Tool instructions are copy-bait on a small model's canvas turn.
        if (plan == null && sandbox.IsEligible)
            Add(sandbox.SystemPromptInjection);
        prompt = AppendSingleTurnSystemTail(prompt, webContext, thinking);
        prompt = CloudChatPrompts.AppendSystemInstruction(prompt, CloudChatPrompts.LocalMathLatexInstruction);
        if (subOneB && plan != null)
            prompt = SmallModelCanvasPlanner.MicroSystemPrompt; // what it must follow is in the user turn, next to the task
        else if (subOneB)
            prompt = BuildSubOneBNormalChatSystemPrompt(prompt, hasWeb, documentAttached);
        if (subOneB)
            _ = BackendLogService.LogEventAsync("SubOneBLocalMode",
                $"Surface:NormalChat{(plan != null ? " (canvas)" : string.Empty)}\nModel:{input.ModelName}\nEvidence:{capability.Evidence}\nParams:{capability.ParameterCount}");
        // The document rides in the user turn below: several chat templates silently drop the system message.
        if (IsQwen3Model(input.ModelPath) || IsQwen3Model(input.ModelName))
            prompt = AppendQwen3ThinkSwitch(prompt, thinking);

        List<ChatMessage> history = SelectRelevantChatHistory(userText, all.Select(CloneMessageForInferenceContext).ToList(), contextSize, files,
            keepsContext: message => canvas?.IsFollowUp(message) == true || ContainsExplicitWebSearchRequest(message), Similarity);
        if (plan != null)
            history = []; // the task already carries the request; earlier replies are copied by small models
        else if (subOneB)
            history = ReduceHistoryForSubOneB(history);
        else if (capability.IsCompactClass)
            history = ReduceHistoryForCompactLocalModel(history);

        if (!subOneB && plan == null)
            Add(ConstraintLedger.BuildBlock(earlier.Where(message => message.Role == "user").Select(message => message.Content),
                capability.IsCompactClass ? 600 : ConstraintLedger.DefaultMaxChars));

        List<PromptInjectionBlockInfo> injections = CollectPromptInjectionInfos(history);
        if (hasWeb)
        {
            history = history.Where(message => message.Role.Equals("user", StringComparison.OrdinalIgnoreCase)).ToList();
            injections.Clear();
        }

        List<string> antiPrompts = BuildLocalAntiPrompts(IsGemma4Model(input.ModelName), subOneB);
        int maxTokens = ComputeLocalMaxGenerationTokens(contextSize, documentAttached);
        if (subOneB)
            maxTokens = Math.Min(maxTokens, documentAttached ? 768 : 512);
        maxTokens = EffortPolicy.ScaleGenerationTokens(maxTokens, capability, Math.Max(512, contextSize / 3));
        // A 5-7 slide outline needs about 400-700 tokens; the sub-1B cap of 512 cut decks off.
        if (subOneB && plan != null)
            maxTokens = Math.Max(maxTokens, SubOneBStructuredCanvasMaxTokens);
        InferenceParams parameters = subOneB && plan != null
            ? CreateSmallModelStructuredParams(maxTokens, antiPrompts)
            : IsQwen3Model(input.ModelName)
                ? ModelInferenceProfiles.CreateQwen3InferenceParams(thinking, maxTokens, antiPrompts)
                : subOneB
                    ? CreateSubOneBInferenceParams(maxTokens, antiPrompts)
                    : CreateGenericInferenceParams(maxTokens, antiPrompts, input.Settings.Temperature, input.Settings.MinP);

        // The sandbox's score can miss a plain conversion the intent router knows; a checked result beats prose sums.
        string calculator = sandbox.CalculatorContext;
        if (string.IsNullOrWhiteSpace(calculator)
            && LocalToolIntentRouter.TryRouteIntent(userText, webSearchEnabled: false, codebaseToolsEnabled: false, out LocalToolIntentRouter.ToolIntent? intent)
            && intent?.Tool == LocalToolIntentRouter.ToolCalculate
            && CalculatorToolAgent.TryBuildContext(userText, out string routed, out _))
        {
            calculator = routed;
            _ = BackendLogService.LogEventAsync("NormalChatRouterCalc", $"Prompt:{userText}");
        }

        string modelUserText = plan != null ? SmallModelCanvasPlanner.BuildUserTurn(plan) : userText + calculator;
        if (hasWeb)
            modelUserText += "\n\n" + (subOneB
                ? "Answer using the FACT lines provided in context. If a needed fact is missing there, say so briefly. Do not invent sources or current facts."
                : WebGroundedUserTurnInstruction);
        if (documentAttached)
            modelUserText = AttachedDocumentRequiredReferenceInstruction
                + "\n\n" + documentContext.Trim()
                + "\n\n--- End of attached document content ---\n\n"
                + "Question: " + modelUserText;
        // Last, next to the generation point: the nearest instruction is the one a small model follows most reliably.
        string reference = AttachmentReferenceResolver.BuildResolutionBlock(userText, BuildChatAttachmentIndex(files));
        if (!string.IsNullOrWhiteSpace(reference))
            modelUserText += "\n\n" + reference;
        if (subOneB && plan == null)
            modelUserText = BuildSubOneBNormalChatUserTurn(modelUserText);

        return new LocalRequest(prompt, history, injections, userText, modelUserText, parameters, thinking, contextSize, input.Settings)
        {
            Sandbox = sandbox,
            CalculatorContext = calculator,
            HasWebContext = hasWeb,
            DocumentAttached = documentAttached,
            // A turn with web sources is shown no pictures, as on Windows.
            Images = input.SeesPictures && !hasWeb ? files.Where(file => file.IsImage && !string.IsNullOrWhiteSpace(file.Base64Data)).ToList() : [],
            HasImageFiles = files.Any(file => file.IsImage),
            CanvasPlan = plan,
            GenericCanvasTurn = generic,
            CanvasDirective = plan?.Directive ?? skillDirective,
        };
    }

    private const string WebGroundedUserTurnInstruction = "[WEB TURN RULE] For this answer, treat [[WEB SEARCH DATA]] as the source of truth for factual claims. Do not use prior assistant messages, memory, or model background knowledge to add details that are not explicitly supported by those sources. If a requested detail is missing, answer with what the sources do confirm and briefly call out the missing detail instead of refusing the whole answer. For broad current-information requests, synthesize the most relevant supported developments from the sources. For news or latest-update requests, present the answer as a clean list with short explanations and include the source name and date for each item. If a fact is not in the sources, omit it rather than inferring it from training data.";

    private static string CanvasContext(LocalCanvas canvas, bool followUp)
    {
        var block = new StringBuilder();
        string size = NormalChatToolHarness.BuildCanvasSizeHint(canvas.PageSize.Width, canvas.PageSize.Height, canvas.PageSize.ExpandedWidth);
        if (size.Length > 0)
            block.AppendLine(size);
        ProjectCanvasRules.AppendCurrentArtifact(block, followUp ? canvas.Artifact.RawSource : null);
        return block.ToString().Trim();
    }

    internal static double Similarity(string? left, string? right)
    {
        double lexical = ComputeWordOverlapRatio(ExtractSignificantWords(left ?? string.Empty), ExtractSignificantWords(right ?? string.Empty));
        return LocalSemanticEmbeddingService.Shared.TryGetSimilarity(left, right, out double semantic)
            ? Math.Max(lexical, Math.Clamp((semantic - 0.20) / 0.55, 0, 1))
            : lexical;
    }
}
