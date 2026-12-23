using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.Agent;
using Malx_AI.ComputerUse;

namespace Axiom.Core.Workplace;

/// <summary>One agent run after another: RunComputerAgentTurnAsync and RunComputerAgentTurnCoreAsync of the Windows app.</summary>
internal sealed partial class AgentWorkspace
{
    private const string StartingStatus = "Starting...";
    private const int MaxPicturesPerTurn = 4;

    private readonly AgentBackgroundTaskManager _backgroundTasks = new();
    private readonly BrowserControlService _browserControl = new();
    private AgentActiveTaskState? _task;
    private AgentRunCard? _card;
    private AgentUserMessageInbox? _inbox;
    private CancellationTokenSource? _stop;
    private bool _sessionRunning;
    private string _trackerPath = string.Empty;
    private readonly List<string> _touchedFiles = [];

    /// <summary>Speed of the reply in progress or the last one.</summary>
    public GenerationMonitor Speed { get; } = new();

    /// <summary>Turns a PNG screenshot into what the model gets; the desktop app sends a smaller JPEG.</summary>
    internal Func<byte[], (byte[] Bytes, string Mime)>? EncodePicture { get; set; }

    /// <summary>
    /// Sends <paramref name="text"/>: it starts a run, answers an open question, or reaches the running agent at its
    /// next step. Returns false when nothing was sent, so that the text stays in the message box.
    /// </summary>
    /// <param name="forModel">What the model reads, when that is more than the card shows (review comments, a goal).</param>
    /// <param name="title">The session's title if this is its first message; made from the text otherwise.</param>
    public async Task<bool> SendAsync(string text, string? forModel = null, string? title = null)
    {
        text = text.Trim();
        if (forModel == null && WorkplaceGoals.TryParseCommand(text, out GoalCommand? command) && command != null)
            return RunGoalCommand(command);
        // Files wait for a message the user writes.
        List<WorkplaceFile> pending = forModel == null ? Files.Where(file => file.IsPending).ToList() : [];
        if (Question != null && text.Length > 0)
        {
            Question.AnswerWith(text);
            return true;
        }
        if (text.Length == 0 && pending.Count == 0)
            return false;
        if (!IsRunning)
        {
            RecordRun();
            UseUsableCloudModel();
        }
        if (forModel == null && text.Length > 0 && ComputerUse != null)
        {
            if (IsRunning && ComputerUseMention.IsInvoked(text))
            {
                ShowNotice("Axiom is still working. @ComputerUse can run once it finishes, or after you press Stop.");
                return false;
            }
            if (!IsRunning && ComputerUse.Handles(text))
                return await RunComputerUseAsync(text);
        }
        List<string> pictures = pending.Where(file => file.Document.IsImage).Select(file => file.Document.FilePath).ToList();
        if (text.Length == 0)
            text = pictures.Count > 0 ? "Analyze the attached image(s)." : "Analyze the attached file(s).";

        if (IsRunning)
        {
            if (_inbox == null)
            {
                ShowNotice("Axiom is still working on the last request. Wait for it to finish, or press Stop.");
                return false;
            }
            pending.ForEach(file => file.IsPending = false);
            PostToRun(text, pictures, forModel ?? text);
            Changed?.Invoke();
            return true;
        }

        if (MissingModel() is { } missing)
        {
            ShowNotice(missing);
            return false;
        }

        Failure = null;
        IsRunning = true;
        ClearForNewRun();
        SetTitleFrom(title ?? text);
        ReportActivity("Working");
        pending.ForEach(file => file.IsPending = false);
        AddCard("user", text, pictures);
        _history.Add(("user", text));
        text = forModel ?? text;
        Save(); // The question outlives a crash, and the list shows the new title.
        Changed?.Invoke();
        using var evidence = new ConversationEvidence(AppDataPaths.Root, "workplace-" + _knowledgeBaseId,
            string.Join("\n\n", Cards.Select(card => card.Role + ":\n" + card.Content)) + "\nCurrent user request:\n" + text);
        using (GenerationTelemetry.Use(Speed))
        {
            try
            {
                await RunUntilNothingWaitsAsync(text);
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("Workplace.Run", ex);
                ShowNotice("The run could not start: " + ex.Message);
            }
            finally
            {
                FinishRun();
            }
        }
        return true;
    }

    /// <summary>Anonymous usage counts (mode only, never content); off when diagnostics are off.</summary>
    private void RecordRun()
    {
        string backend = Backend == WorkplaceBackend.Local ? "local" : Backend == WorkplaceBackend.Hybrid ? "hybrid"
            : _cloud.IsManagedEndpointModel(CloudModelId) ? "axiom-cloud" : "openrouter";
        DiagnosticsService.RecordFeature("Workplace.Run", backend + " single");
    }

    /// <summary>What belongs to the last message only: its log entries and the targets read in the user's browser.</summary>
    private void ClearForNewRun()
    {
        SystemLog.Clear();
        UnreadLogEntries = 0;
        _liveBrowser?.Reset();
    }

    public void Stop()
    {
        if (!IsRunning)
            return;
        Status = "Stopping…";
        if (_inbox != null && Backend == WorkplaceBackend.Hybrid && _activity == ThinkingLabel)
            Interlocked.Exchange(ref _stoppedMidTurnTicks, DateTime.UtcNow.Ticks);
        _stop?.Cancel();
        Changed?.Invoke();
    }

    /// <summary>Ends a running task and its background commands before the app closes.</summary>
    public async Task CloseAsync()
    {
        _closing = true;
        if (Goal != null)
            WorkplaceGoals.RestoreAfterRestart(Goal);
        Stop();
        for (int i = 0; i < 100 && IsRunning; i++)
            await Task.Delay(50);
        foreach (var task in _backgroundTasks.ListTasks().Where(task => task.IsRunning))
            _backgroundTasks.StopTask(task.Id);
        Save();
    }

    /// <summary>
    /// Shows the message where the user wrote it and hands it to the running agent. The run goes on in a fresh card
    /// below it, so that the conversation reads in order.
    /// </summary>
    private void PostToRun(string text, IReadOnlyList<string> pictures, string forModel)
    {
        AddCard("user", text, pictures);
        _history.Add(("user", forModel));
        _inbox!.Post(forModel);
        if (_card is not { } run || !_sessionRunning)
            return;
        WorkplaceChatMessage previous = run.Card;
        WorkplaceChatMessage next = run.SplitAfter(null, "Got it. Pausing at the next safe point to read your message");
        // A card that had nothing but the live plan or status left would be an empty box.
        if (string.IsNullOrWhiteSpace(previous.Content))
            Cards.Remove(previous);
        Cards.Add(next);
    }

    /// <summary>Runs a turn, then keeps going with anything the user sent that the run did not get to.</summary>
    private async Task RunUntilNothingWaitsAsync(string request)
    {
        for (string? next = request; next != null;)
        {
            var inbox = _inbox = new AgentUserMessageInbox();
            try
            {
                await RunTurnAsync(next);
            }
            finally
            {
                _inbox = null;
                _sessionRunning = false;
            }

            next = null;
            IReadOnlyList<string> waiting = inbox.TakeAll();
            if (waiting.Count == 0)
                continue;
            // They are in the chat already. In the history they belong after the run's answer.
            foreach (string message in waiting)
            {
                int index = _history.FindLastIndex(turn => turn.Role == "user" && turn.Content == message);
                if (index >= 0)
                    _history.RemoveAt(index);
            }
            next = string.Join("\n\n", waiting);
            _history.Add(("user", next));
            Log("Agent Access: continuing with the message sent during the last run.");
        }
    }

    private void FinishRun()
    {
        ReportActivity(null);
        FlushReasoning();
        _reasoningThisTurn = false;
        foreach (WorkplaceChatMessage card in Cards.Where(card => card.IsThinkingWorking))
            card.IsThinkingWorking = false;
        Approval?.Resolve(AgentApprovalOutcome.Deny);
        Question?.Close();
        _stop?.Dispose();
        _stop = null;
        IsRunning = false;
        Status = "Ready";
        Save();
        Changed?.Invoke();
    }

    private async Task RunTurnAsync(string request)
    {
        if (Backend == WorkplaceBackend.Cloud)
        {
            OpenRouterModelHealth health = await ModelHealth(CloudModelId);
            if (health.IsDown)
                ShowNotice($"{ModelLabel} may not answer: {health.Describe()}. Trying anyway; if it fails, try again later or choose another model.");
        }

        if (UsesDefaultFolder)
            Directory.CreateDirectory(DefaultFolder);
        // Attached files, and paths written in this message, may be read wherever they are.
        AgentScope scope = BuildScope() with
        {
            ReadableAttachments = Files.SelectMany(file => new[] { file.Document.FilePath, file.Document.OriginalPath })
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Concat(AgentScope.PathsNamedIn(request)).Distinct(StringComparer.Ordinal).ToList(),
            ReadableInternal = [TrackerPath()]
        };
        bool usesCloud = UsesCloudService;
        bool projectScope = !WholeComputer && !UsesDefaultFolder;
        LocalModelCapabilityProfile? capability = usesCloud ? null : LocalModelCapabilityProfile.FromModel(_local.ModelPath);
        AgentTier tier = AgentPromptBuilder.TierFor(capability, usesCloud);

        string prompt = AgentPromptBuilder.Build(tier, scope, ApprovalMode, usesCloud, trackerFilePath: TrackerPath(), browserSummary: BrowserSummary(),
            visionCapable: SeesPictures, modelName: ModelLabel == "Agent" ? null : ModelLabel);
        _askSession = new AskUserSession(AskUserPolicy.Budget(EffortPolicy.Current, capableModel: tier == AgentTier.Full));
        prompt += "\n\n" + AskUserPolicy.Instructions(_askSession.Budget);

        // The agent's own notes about this project from earlier sessions.
        AgentMemoryStore? memory = null;
        if (tier == AgentTier.Full && projectScope && !IsOff("agent_project_memory"))
        {
            try
            {
                memory = AgentMemoryStore.ForProject(AppDataPaths.Root, scope.WorkingDirectory);
                prompt += "\n\n" + AgentMemoryStore.PromptSection(memory.IndexForPrompt());
            }
            catch (Exception ex)
            {
                memory = null;
                _ = BackendLogService.LogErrorAsync("Workplace.ProjectMemory", ex);
            }
        }
        // Ranked by this message, so it rides with the message: a system prompt that changes throws away the prompt cache.
        string repoMap = projectScope && !IsOff("agent_repo_map")
            ? await BuildRepoMapAsync(scope.WorkingDirectory, request, RepoMap.BudgetFor(tier, CompactionPolicy(capability, string.Empty).ContextTokens))
            : string.Empty;
        string capabilities = _skills.BuildSystemInstruction(request, "Workplace Agent", includeMatchedSkills: false,
            capableModel: usesCloud || capability?.SizeClass == LocalModelSizeClass.TenBPlus, skillToolAvailable: true);
        if (capabilities.Length > 0)
            prompt += "\n\n" + capabilities;
        if (!WebSearchEnabled)
            prompt += "\nWeb research is off. Use browser navigation only for an explicitly requested browser action.";

        _stop?.Dispose();
        _stop = new CancellationTokenSource();
        CancellationToken token = _stop.Token;

        bool followsUp = _task != null;
        AgentFollowUpKind kind = followsUp ? AgentFollowUpKind.Contextual : AgentFollowUpKind.NewTask;
        _task ??= new AgentActiveTaskState { OriginalGoal = request };
        AgentActiveTaskState task = _task;
        task.FileBackup ??= CreateBackup();
        string goal = followsUp ? ContinuationGoal(task, request, kind) : request;
        task.LastTurnGoal = request;
        List<string>? allowed = followsUp ? task.SessionAllowList : null;
        AgentFileBackup backup = task.FileBackup;
        int savedBefore = backup.Saved.Count;

        if (Files.Count > 0)
            goal += "\n\n" + DescribeFiles(request);
        string rules = ConstraintLedger.BuildBlock(AgentRunText.EarlierUserTurns(_history, request));
        if (rules.Length > 0)
            goal += "\n\n" + rules;
        if (repoMap.Length > 0)
            goal += "\n\n" + repoMap;

        AgentRunCard card = StartCard(request);
        UpdateTracker(request, "Agent execution started");

        int observation = tier == AgentTier.Full
            ? AgentOutputClip.ObservationBudget(AgentRunText.ObservationBudgetFor(tier), CompactionPolicy(capability, string.Empty).ContextTokens)
            : AgentRunText.ObservationBudgetFor(tier);
        int maxSteps = AgentPromptBuilder.MaxStepsFor(tier, EffortPolicy.Current, capability, usesCloud);
        bool metered = Backend == WorkplaceBackend.Cloud && _cloud.IsManagedEndpointModel(CloudModelId);
        maxSteps = EffortPolicy.CapManagedAgentSteps(maxSteps, AgentPromptBuilder.MaxStepsFor(tier, EffortLevel.High, capability, usesCloud), metered);
        AgentTurnPolicy policy = AgentTurnPolicy.For(kind, tier).WithEffort(EffortPolicy.Current, tier);
        if (EffortPolicy.Current == EffortLevel.Ultra && tier == AgentTier.Full && !policy.AnswerOnly)
            policy = policy with { Reviewer = (review, ct) => ReviewAsync(review, scope.WorkingDirectory, ct) };
        if (!policy.AnswerOnly && EffortPolicy.Current != EffortLevel.Light && !IsOff("agent_autonomy"))
        {
            AgentAutonomy autonomy = AgentAutonomy.For(tier, metered, EffortPolicy.Current);
            // Waiting helps a busy server. A model on this computer fails the same way again.
            policy = policy with { Autonomy = usesCloud ? autonomy : autonomy with { ModelRetries = 0 } };
            prompt += "\n\n" + AgentAutonomy.Instructions;
        }
        IAgentModel model = BuildModel(prompt, observation);
        if (!string.IsNullOrWhiteSpace(model.Unavailable))
        {
            CompleteCard(card, model.Unavailable);
            return;
        }
        if (policy.AnswerOnly)
            maxSteps = Math.Min(maxSteps, AgentTurnPolicy.QuestionTurnSteps);
        _ = BackendLogService.LogEventAsync("Workplace.AgentPrompt",
            $"systemChars:{prompt.Length} systemHash:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)))[..12]} goalChars:{goal.Length}");
        AgentCompactionPolicy compaction = CompactionPolicy(capability, prompt);
        policy = policy with { Compaction = compaction, ObservationChars = observation };
        // The project's own build check runs its scripts, so only where commands may run without a question.
        if (!policy.AnswerOnly && EffortPolicy.Current != EffortLevel.Light && ApprovalMode == AgentApprovalMode.Auto && tier != AgentTier.Micro
            && !WholeComputer && !IsOff("agent_build_check") && ProjectChecks.Detect(scope.WorkingDirectory) is { } check)
        {
            policy = policy with
            {
                ProjectCheck = async (changed, ct) => check.Covers(changed) ? await ProjectChecks.RunAsync(check, ProjectChecks.DefaultTimeout, ct, scope).ConfigureAwait(false) : null
            };
        }

        // Its size depends on the model's window; a small one has no room for it.
        AgentExchange? carried = null;
        if (followsUp && tier != AgentTier.Micro && compaction.ContextTokens >= (usesCloud ? 8000 : 16000))
        {
            int free = compaction.ContextTokens - compaction.FixedPromptTokens - compaction.ReserveTokens;
            carried = AgentContextManager.BuildCarryOver(task.AccumulatedExchanges, Math.Min(free * 7 / 8, 80_000));
        }
        Log($"Computer Agent: {tier} tier, {EffortPolicy.Current} effort ({maxSteps} steps), {ApprovalMode} approval, {kind} turn, scope {scope.Describe()}.");
        Status = "Agent working…";
        Changed?.Invoke();

        AgentRunJournal journal = _runningJournal = BeginJournal(backup);
        var tools = new AgentToolExecutor(scope, backup, _backgroundTasks, _browserControl, readBudgetChars: observation - 256,
            screenshotDirectory: Path.Combine(AppDataPaths.Root, "WorkplaceCaptures"), workplaceToolAsync: RunWorkplaceToolAsync,
            windowCaptureAsync: CaptureWindowAsync)
        {
            DocumentTextReader = async (path, ct) => (await Task.Run(() => ChatAttachmentImportService.ImportAsync(path), ct).ConfigureAwait(false)).Attachment.Content,
            ModelImageEncoder = EncodePicture,
            Memory = memory
        };
        var session = new AgentSession(scope, maxSteps, tools) { Plan = followsUp ? task.Plan : AgentPlan.Empty };
        ConnectCard(session, card, request, compaction);
        if (session.Plan.HasOpenItems)
            ShowPlan(card, session.Plan, request);

        var trackedSteps = new List<string>();
        AgentRunResult result;
        _sessionRunning = true;
        try
        {
            result = await session.RunAsync(goal, ApprovalMode, model, RequestApprovalAsync, ReportActivity, token, carried == null ? null : [carried], allowed,
                onStep: step =>
                {
                    NoteModelResponding();
                    _ = BackendLogService.LogEventAsync("ComputerAgent.Tool", $"tool:{step.Call.Tool} elapsedMs:{step.ElapsedMilliseconds} succeeded:{step.Result?.Succeeded}");
                    AddStep(card, step);
                    NoteTouchedFile(step, scope.WorkingDirectory);
                    trackedSteps.Add(WorkplaceTaskTrackerFileService.StepLine(step));
                    UpdateTracker(request, step.Call.DescribeShort(), trackedSteps);
                },
                inbox: _inbox, commandReviewMode: ReviewMode, policy: policy);
        }
        catch (Exception ex)
        {
            await BackendLogService.LogErrorAsync("ComputerAgent", ex);
            CompleteCard(card, DescribeFailure(ex, token.IsCancellationRequested));
            EndJournal(backup, journal);
            await OfferUndoAsync(journal, card.Card);
            if (!token.IsCancellationRequested)
                Attention?.Invoke("Agent Access stopped with an error.");
            return;
        }
        finally
        {
            _sessionRunning = false;
            _runningJournal = null;
            EndJournal(backup, journal);
        }

        _lastResult = result;
        task.Plan = session.Plan;
        task.StoppedOnStepLimit = result.StoppedOnStepLimit;
        task.LastStatusMessage = result.FinalMessage;
        if (result.Exchanges is { Count: > 0 } exchanges)
        {
            List<AgentExchange> all = AgentContextManager.AppendTurn(task.AccumulatedExchanges, exchanges, carried, request, result.FinalMessage);
            task.AccumulatedExchanges.Clear();
            task.AccumulatedExchanges.AddRange(all);
            task.TouchedFiles.UnionWith(AgentContextManager.ExtractTouchedFiles(exchanges));
            task.VerifiedDependencies.UnionWith(AgentContextManager.ExtractVerifiedDependencies(exchanges));
        }
        task.SessionAllowList.AddRange(session.SessionAllowList.Except(task.SessionAllowList).ToList());
        _ = BackendLogService.LogEventAsync("ComputerAgent", $"tier:{tier} effort:{EffortPolicy.Current} mode:{ApprovalMode} turn:{kind} "
            + $"steps:{result.Steps.Count}/{maxSteps} limit:{result.StoppedOnStepLimit} cancelled:{result.Cancelled}");

        UpdateTracker(request, result.FinalMessage, result.Steps.Select(WorkplaceTaskTrackerFileService.StepLine));
        // After the tracker, so that this turn is its latest summary until the next one starts.
        task.Turns.Add(new AgentTurnRecord(request, result.FinalMessage, result.Steps.Count, result.StoppedOnStepLimit));

        string answer = result.FinalMessage;
        string backupNote = AgentRunText.DescribeBackups(backup, savedBefore);
        if (backupNote.Length > 0)
            answer += "\n\n" + backupNote;
        CompleteCard(card, answer);
        _history.Add(("assistant", answer));
        await OfferUndoAsync(journal, card.Card);
        if (!result.Cancelled && !token.IsCancellationRequested)
            Attention?.Invoke(result.StoppedOnStepLimit
                ? "Agent Access reached its step limit. Open Axiom to review."
                : "Agent Access run ended. Open Axiom to review the result.");
    }

    /// <summary>Whether the agent is told that its model can look at pictures. A local one can with a projector next to it.</summary>
    internal bool SeesPictures => UsesCloudService ? _cloud.SupportsImageInput(RequestModelId)
        : LocalVisionSupport.FindBestProjectorNextToModel(_local.ModelPath).Length > 0;

    private static bool IsOff(string setting) => string.Equals(AgentSettings.Read(setting), "off", StringComparison.OrdinalIgnoreCase);

    private static string? _browserSummary;
    private static string BrowserSummary()
    {
        if (_browserSummary == null)
        {
            DetectedBrowserInfo info = BrowserControlService.DetectSingleBrowser();
            _browserSummary = $"{info.DisplayName} (search: {info.DefaultSearchEngineName})";
        }
        return _browserSummary;
    }

    private static async Task<string> BuildRepoMapAsync(string folder, string request, int budget)
    {
        if (budget <= 0)
            return string.Empty;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            string map = await Task.Run(() => RepoMap.Build(folder, request, budget, limit.Token), limit.Token);
            return map.Length == 0 ? string.Empty : RepoMap.PromptSection(map);
        }
        catch (OperationCanceledException)
        {
            Log("Agent Access: repo map skipped (the folder took too long to read).");
            return string.Empty;
        }
    }

    private string ContinuationGoal(AgentActiveTaskState task, string request, AgentFollowUpKind kind)
    {
        string digest = AgentFollowUp.BuildRunDigest(AgentContextManager.LastTurn(task.AccumulatedExchanges), task.LastStatusMessage, task.StoppedOnStepLimit,
            _backgroundTasks.ListTasks().Select(running => $"{running.Id} {running.Title} ({(running.IsRunning ? "running" : "finished")})").ToList());
        string goal = AgentContextManager.BuildContinuationGoal(task.OriginalGoal, request, task.TouchedFiles, task.LastStatusMessage, task.VerifiedDependencies,
            task.FileBackup!.Saved.Count > 0 ? task.FileBackup.Root : null, kind, digest);
        return task.Plan.HasOpenItems
            ? goal + "\n\n[YOUR PLAN FROM THE LAST TURN]\n" + task.Plan.Render() + "\nKeep it, change it or clear it with update_plan so it fits the current request."
            : goal;
    }

    private string DescribeFiles(string request)
    {
        var index = AttachmentReferenceResolver.BuildIndex(Files.Select(file => (file.Document.Name, file.Document.IsImage, file.Document.IsImage ? "image" : "document")));
        string resolution = AttachmentReferenceResolver.BuildResolutionBlock(request, index);
        return AgentRunText.DescribeAttachments(Files.Select(file => (file.Document.Name, file.Document.IsImage, file.Document.FilePath, file.Document.OriginalPath)))
            + "\n\n" + (string.IsNullOrEmpty(resolution) ? AttachmentReferenceResolver.BuildManifest(index) : AttachmentReferenceResolver.BuildManifest(index) + "\n\n" + resolution);
    }

    private string DescribeFailure(Exception ex, bool stopped)
    {
        if (ex is not AgentFatalException && !stopped)
        {
            RunFailureAdvice advice = RunFailureAdvisor.Classify((int?)(ex as HttpRequestException)?.StatusCode, ex.Message);
            if (advice.Kind is not (RunFailureKind.Unknown or RunFailureKind.Cancelled))
            {
                Failure = advice;
                return $"**{advice.Title}.** {advice.Hint}"
                    + (advice.RetryAfterSeconds is int wait ? $" You can try again in about {wait} s." : string.Empty)
                    + " Completed steps are kept; send \"continue\" to pick up from here.";
            }
        }
        return $"The agent stopped: {ex.Message}";
    }

    private static AgentFileBackup CreateBackup()
    {
        string folder = Path.Combine(AppDataPaths.Root, "AgentBackups");
        AgentFileBackup.PruneOld(folder, TimeSpan.FromDays(14));
        return new AgentFileBackup(Path.Combine(folder, DateTime.Now.ToString("yyyy-MM-dd_HHmmss")));
    }

    // ── The model ───────────────────────────────────────────────────────

    /// <summary>How a cloud model is doing right now. A test answers this itself.</summary>
    internal Func<string, Task<OpenRouterModelHealth>> ModelHealth { get => _modelHealth ?? (id => _cloud.GetModelHealthAsync(id)); set => _modelHealth = value; }
    private Func<string, Task<OpenRouterModelHealth>>? _modelHealth;

    private IAgentModel BuildModel(string prompt, int observation)
    {
        if (!UsesCloudService)
        {
            ModelSampling? sampling = ModelSettingsRegistry
                .Resolve(_local.ModelPath, ModelSettingsRegistry.UserEntries(OpenRouterChatService.ModelSettingsUserFilePath))
                .SamplingFor(LocalModelCapabilityProfile.IsLikelyReasoningModel(_local.ModelPath), ModelUse.Coding);
            float temperature = LocalChatPrompting.IsQwen3Model(_local.ModelPath) ? 0.6f : 0.2f;
            return new TextProtocolAgentModel((system, transcript, ct) => _local.CompleteAsync(system, transcript, 2048, temperature, sampling, ct), prompt, observation, _history);
        }

        List<string>? pictures = _cloud.SupportsImageInput(SelectedModelId)
            ? Files.Where(file => file.Document is { IsImage: true, MimeType.Length: > 0, Base64Data.Length: > 0 }).Take(MaxPicturesPerTurn)
                .Select(file => LocalVisionSupport.BuildImageDataUrl(file.Document.MimeType, file.Document.Base64Data)).ToList()
            : null;
        string root = BuildScope().RootPath;
        return new CloudAgentModel(_cloud, RequestModelId, prompt, _history, pictures is { Count: > 0 } ? pictures : null, EffortPolicy.RequestsReasoning(userEnabled: false))
        {
            Limits = AgentTurnLimits.For(EffortPolicy.Current, selfHosted: Backend == WorkplaceBackend.Hybrid),
            // A cut-off write_file is only kept when it creates a new file.
            TargetExists = path =>
            {
                try
                {
                    return File.Exists(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
                {
                    return true;
                }
            },
            OnToolCallProgress = (tool, chars) => ReportActivityDetail(AgentRunText.DescribeToolCallProgress(tool, chars)),
            OnWaiting = ReportActivityDetail,
            OnReasoning = QueueReasoning,
            OnText = piece =>
            {
                NoteModelResponding();
                NoteOutput(piece);
            },
            OnTokenUsageRecorded = (sent, received) => UiThread.Invoke(() =>
            {
                NoteMeasuredContext(sent, received);
            })
        };
    }

    public int ContextWindow => UsesCloudService ? _cloud.GetApproximateContextWindowTokens(RequestModelId) : _local.ContextTokens;

    private AgentCompactionPolicy CompactionPolicy(LocalModelCapabilityProfile? capability, string prompt) => UsesCloudService
        // The system prompt plus about 3K tokens of tool definitions.
        ? AgentCompactionPolicy.For(_cloud.GetApproximateContextWindowTokens(RequestModelId), cloudOrHybrid: true, LocalModelSizeClass.Unknown,
            reserveTokens: Backend == WorkplaceBackend.Hybrid ? CloudAgentModel.HybridLocalTurnMaxTokens : CloudAgentModel.AgentTurnMaxTokens,
            fixedPromptTokens: AgentRunCompactor.EstimateTokens(prompt) + 3000)
        : AgentCompactionPolicy.For(_local.ContextTokens, cloudOrHybrid: false, capability?.SizeClass ?? LocalModelSizeClass.Unknown,
            reserveTokens: 2048, fixedPromptTokens: AgentRunCompactor.EstimateTokens(prompt));

    /// <summary>
    /// Ultra's review: the same model, without the conversation, reads the request and the changed files and lists
    /// defects. It returns none on any failure, so a review problem never blocks a finished run.
    /// </summary>
    private async Task<IReadOnlyList<string>> ReviewAsync(AgentReviewRequest review, string folder, CancellationToken token)
    {
        IReadOnlyList<(string Path, string Content)> files = await AgentRunText.ReadChangedFilesAsync(review.ChangedFiles, folder, token);
        if (files.Count == 0)
            return [];
        string payload = AgentQualityGates.BuildReviewPayload(review.Goal, files);
        try
        {
            string reply;
            if (UsesCloudService)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromMinutes(Backend == WorkplaceBackend.Hybrid ? 8 : 4));
                reply = (await _cloud.SendConversationStreamAsync([new OpenRouterMessage("user", payload, PreserveFullText: true)], AgentQualityGates.ReviewSystemPrompt,
                    thinkingEnabled: false, modelId: RequestModelId, cancellationToken: limit.Token, maxTokensOverride: 1500, allowModelFallback: false)).Text ?? string.Empty;
            }
            else
                reply = await _local.CompleteAsync(AgentQualityGates.ReviewSystemPrompt, payload, 1024, 0.2f, null, token);
            return AgentQualityGates.ParseReviewIssues(reply);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogEventAsync("ComputerAgent.Review", "skipped: " + ex.Message);
            return [];
        }
    }

    // ── The task tracker ────────────────────────────────────────────────

    private void SetTitleFrom(string request)
    {
        if (WorkplaceSessionTitleGenerator.IsPlaceholderName(Title))
            Title = WorkplaceSessionTitleGenerator.GenerateTitle(request, ProjectFolder);
    }

    private string TrackerPath()
    {
        if (_trackerPath.Length == 0)
        {
            string? folder = Directory.Exists(ProjectFolder) ? ProjectFolder : null;
            _trackerPath = WorkplaceTaskTrackerFileService.ResolveTrackerPath(folder, _knowledgeBaseId, AppDataPaths.Root);
        }
        return _trackerPath;
    }

    private void UpdateTracker(string request, string summary, IEnumerable<string>? steps = null)
    {
        _trackerTokens = -1;
        try
        {
            WorkplaceTaskTrackerFileService.InitializeOrUpdateTracker(TrackerPath(), Title, request, steps?.ToList(), _touchedFiles, _backgroundTasks.ListTasks(),
                summary, _task?.OriginalGoal, _task?.Turns, _task?.Plan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine("Tracker update: " + ex.Message);
        }
    }

    private void NoteTouchedFile(AgentStep step, string folder)
    {
        if (step.Result is not { Succeeded: true } || step.Call.Tool is not (AgentToolNames.WriteFile or AgentToolNames.AppendFile or AgentToolNames.EditFile))
            return;
        string path = Path.GetFullPath(Path.Combine(folder, step.Call.Arg("path")));
        if (!_touchedFiles.Contains(path))
            _touchedFiles.Add(path);
    }
}
