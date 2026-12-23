using System.Collections.ObjectModel;
using Axiom.Core.Knowledge;
using Axiom.Core.Local;
using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Core.Workplace;

/// <summary>Which kind of model drives a Workplace run. Cloud and Hybrid Local use exactly one model, without a fallback.</summary>
public enum WorkplaceBackend { Cloud, Hybrid, Local }

/// <summary>
/// The Workplace without its window: the open session, its cards and the agent run. Follows WorkplaceView of the
/// Windows app (single model, Agent Access). Members are used on the UI thread; a run reports back to it.
/// </summary>
internal sealed partial class AgentWorkspace
{
    // The same keys in agent_settings.json as the Windows app.
    private const string ScopeAllKey = "workplace_agent_scope_all";
    private const string ScopeFolderKey = "workplace_agent_scope_folder";
    private const string ApprovalModeKey = "workplace_agent_approval_mode";

    private readonly OpenRouterChatService _cloud;
    private readonly LocalChatEngine _local;
    private readonly List<(string Role, string Content)> _history = [];
    private string _knowledgeBaseId = Guid.NewGuid().ToString("N");

    public AgentWorkspace(OpenRouterChatService cloud, LocalChatEngine local, AxiomCapabilityRegistry skills, WorkplaceSessions? sessions = null)
    {
        _cloud = cloud;
        _local = local;
        _skills = skills;
        _browser = new AgentBackgroundBrowser(ApproveBrowserActionAsync, () => ApprovalMode != AgentApprovalMode.Auto, OpenForUser);
        Sessions = sessions ?? new WorkplaceSessions();
        Restore();
    }

    public WorkplaceSessions Sessions { get; }
    public ObservableCollection<WorkplaceChatMessage> Cards { get; } = [];

    /// <summary>Files of this session. Those still pending go with the next message.</summary>
    public List<WorkplaceFile> Files { get; } = [];

    /// <summary>The same files as the project's knowledge base: copies of Axiom's own, indexed for cited passages.</summary>
    public ProjectKnowledge Knowledge => _knowledge ??= MakeKnowledge();
    private ProjectKnowledge? _knowledge;

    private ProjectKnowledge MakeKnowledge()
    {
        var knowledge = new ProjectKnowledge(new KnowledgeShelf(() => _knowledgeBaseId, () => Files.Select(file => file.Document).ToList(),
            document => Files.Add(new WorkplaceFile(document) { IsPending = false }),
            document => Files.RemoveAll(file => file.Document == document),
            () => { Save(); Changed?.Invoke(); }));
        knowledge.Notice += AddLog;
        return knowledge;
    }

    public string Title { get; private set; } = WorkplaceSessions.NewSessionName;
    public bool IsRunning { get; private set; }
    public string Status { get; private set; } = "Ready";
    public bool WebSearchEnabled { get; set; } = true;

    /// <summary>What the user can do about the last provider failure, until the next message.</summary>
    public RunFailureAdvice? Failure { get; private set; }

    /// <summary>Anything the window shows besides the cards changed.</summary>
    public event Action? Changed;

    /// <summary>A run ended or needs the user; for a notification when the window is in the background.</summary>
    public event Action<string>? Attention;

    // ── The model ───────────────────────────────────────────────────────

    public WorkplaceBackend Backend { get; private set; } = WorkplaceBackend.Cloud;
    public string CloudModelId { get; private set; } = OpenRouterChatService.DefaultModelId;

    /// <summary>False until this session or the user named a model; it then follows the one selected in Chat.</summary>
    public bool HasChosenModel { get; private set; }

    public void UseModel(WorkplaceBackend backend, string? cloudModelId = null)
    {
        if (IsRunning)
            return;
        Backend = backend;
        if (backend == WorkplaceBackend.Cloud && cloudModelId != null)
            CloudModelId = _cloud.NormalizeSelectableModelId(cloudModelId);
        HasChosenModel = true;
        Save();
        Changed?.Invoke();
    }

    /// <summary>Saves the cloud model picked here in the setting Chat reads too. Set by the app, which has the settings.</summary>
    public Action<string>? SaveCloudModel { get; set; }

    /// <summary>A cloud model of the model menu. Returns why it cannot be used, or null.</summary>
    public string? ChooseCloudModel(string id)
    {
        if (IsRunning)
            return null;
        if (!_cloud.HasCredentialForModel(id))
            return Refuse(_cloud.IsManagedEndpointModel(id) ? "That model needs an Axiom subscription. Sign in under Settings → Cloud AI."
                : "That model needs an OpenRouter API key in Settings.");
        UseModel(WorkplaceBackend.Cloud, id);
        SaveCloudModel?.Invoke(CloudModelId);
        AddLog("system", $"Workplace now uses {_cloud.ResolveModelLabel(CloudModelId)}.");
        return null;
    }

    /// <summary>"Choose a local model…" of the model menu. Returns why the file cannot be used, or null.</summary>
    public async Task<string?> ChooseLocalModelAsync(string path)
    {
        if (IsRunning)
            return null;
        if (LocalVisionSupport.IsMmprojFile(path))
            return Refuse("That file is a vision projector (mmproj), not a model. Choose the main .gguf model file.");
        try
        {
            await _local.LoadAsync(path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ = BackendLogService.LogErrorAsync("Workplace.ModelImport", ex);
            return Refuse("ERROR: " + ex.Message);
        }
        UseModel(WorkplaceBackend.Local);
        AddLog("system", $"Workplace now uses {_local.ModelName} on this computer.");
        return null;
    }

    private string Refuse(string problem)
    {
        AddLog("error", problem);
        return problem;
    }

    /// <summary>A cloud model whose key or subscription is gone gives way to one that can run.</summary>
    private void UseUsableCloudModel()
    {
        if (Backend == WorkplaceBackend.Cloud && _cloud.HasValidCloudCredential && !_cloud.HasCredentialForModel(CloudModelId))
            CloudModelId = _cloud.HasValidManagedEndpoint ? OpenRouterChatService.AxiomManagedModelId : OpenRouterChatService.DefaultModelId;
    }

    /// <summary>Takes over the model selected in Chat, as long as none was chosen here or the chosen cloud model has no key any more while that one does.</summary>
    public void FollowModel(WorkplaceBackend backend, string cloudModelId)
    {
        bool lost = Backend == WorkplaceBackend.Cloud && !_cloud.HasCredentialForModel(CloudModelId)
            && backend == WorkplaceBackend.Cloud && _cloud.HasCredentialForModel(cloudModelId);
        if (HasChosenModel && !lost || IsRunning)
            return;
        Backend = backend;
        if (backend == WorkplaceBackend.Cloud)
            CloudModelId = _cloud.NormalizeSelectableModelId(cloudModelId);
        Changed?.Invoke();
    }

    private bool UsesCloudService => Backend != WorkplaceBackend.Local;
    private string SelectedModelId => Backend == WorkplaceBackend.Hybrid ? OpenRouterChatService.CustomEndpointModelId : CloudModelId;
    // The agent talks to Hybrid Local by the model id the user configured there.
    private string RequestModelId => Backend == WorkplaceBackend.Hybrid ? _cloud.CustomEndpointConfiguredModelId ?? SelectedModelId : SelectedModelId;

    public string ModelLabel => UsesCloudService ? _cloud.ResolveModelLabel(SelectedModelId)
        : _local.ModelName.Length > 0 ? _local.ModelName : "Agent";

    /// <summary>Why a run cannot start with the selected model, or null.</summary>
    private string? MissingModel() => Backend switch
    {
        WorkplaceBackend.Local when !_local.IsLoaded => "Choose a model first: pick a cloud, Hybrid Local or local model in the model menu.",
        WorkplaceBackend.Hybrid when !_cloud.HasValidCustomEndpoint => "Hybrid Local needs a custom endpoint configured in Settings.",
        WorkplaceBackend.Cloud when !_cloud.HasValidCloudCredential => "Workplace cloud mode needs an Axiom subscription or a valid OpenRouter API key in Settings.",
        WorkplaceBackend.Cloud when !_cloud.HasCredentialForModel(CloudModelId) && _cloud.IsManagedEndpointModel(CloudModelId)
            => "That model needs an Axiom subscription. Sign in under Settings → Cloud AI.",
        WorkplaceBackend.Cloud when !_cloud.HasCredentialForModel(CloudModelId) => "Workplace cloud mode needs a valid OpenRouter API key in Settings.",
        _ => null
    };

    // ── Where the agent works, and what it asks ─────────────────────────

    public AgentApprovalMode ApprovalMode { get; private set; } = AgentApprovalMode.Auto;
    public CommandReviewMode ReviewMode { get; private set; } = CommandReviewMode.AutoReview;
    public bool WholeComputer { get; private set; }

    /// <summary>The chosen project folder, or empty.</summary>
    public string ProjectFolder { get; private set; } = string.Empty;

    /// <summary>
    /// Where a run works when no folder is chosen: "Axiom" in the home folder, made when it is first needed. Windows uses
    /// the drive it is installed on. Here "/" and the home folder are too broad for the sandbox, so every command would
    /// be refused there.
    /// </summary>
    internal static string DefaultFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Axiom");

    private bool UsesDefaultFolder => !WholeComputer && string.IsNullOrWhiteSpace(ProjectFolder);

    private AgentScope BuildScope() => WholeComputer
        ? AgentScope.WholeComputer()
        : AgentScope.Folder(UsesDefaultFolder ? DefaultFolder : ProjectFolder);

    /// <summary>An existing folder limits the agent to it; an empty path lets it work anywhere on this computer.</summary>
    public void SetProjectFolder(string? folder)
    {
        string clean = folder?.Trim() ?? string.Empty;
        if (IsRunning || clean.Length > 0 && !Directory.Exists(clean))
            return;
        ProjectFolder = clean;
        WholeComputer = clean.Length == 0;
        AgentSettings.Write(ScopeFolderKey, clean);
        AgentSettings.Write(ScopeAllKey, WholeComputer ? "1" : "0");
        _trackerPath = string.Empty;
        Save();
        Changed?.Invoke();
    }

    public void SetReviewMode(CommandReviewMode mode)
    {
        ReviewMode = mode;
        ApprovalMode = mode == CommandReviewMode.ManualReview ? AgentApprovalMode.Manual : AgentApprovalMode.Auto;
        AgentSettings.Write(ApprovalModeKey, ApprovalMode == AgentApprovalMode.Auto ? "auto" : "manual");
        Save();
        Changed?.Invoke();
    }

    // ── Sessions ────────────────────────────────────────────────────────

    /// <summary>False while a run works in the open session.</summary>
    public bool StartNew(string projectFolder = "")
    {
        if (IsRunning)
            return false;
        Save();
        Sessions.StartNew(projectFolder);
        KeepReviewMode();
        Restore(keepModel: true);
        SetProjectFolder(projectFolder);
        return true;
    }

    public bool Open(int id)
    {
        if (IsRunning)
            return false;
        Save();
        if (!Sessions.Open(id))
            return false;
        Restore();
        return true;
    }

    public bool Delete(int id)
    {
        bool open = Sessions.Current.Id == id;
        if (open && IsRunning)
            return false;
        bool last = Sessions.List().Count == 1;
        Sessions.Delete(id);
        if (open && last)
            KeepReviewMode();
        if (open)
            Restore();
        return true;
    }

    /// <summary>A new session asks as much as the one before it, as on Windows: "review every command" must not go off by itself.</summary>
    private void KeepReviewMode() => Sessions.Current.Snapshot.CommandReviewMode = ReviewMode.ToString();

    public void Rename(int id, string name)
    {
        Sessions.Rename(id, name);
        if (Sessions.Current.Id == id && name.Trim().Length > 0)
            Title = name.Trim();
        Changed?.Invoke();
    }

    private void Restore(bool keepModel = false)
    {
        WorkplaceSessionSnapshot saved = Sessions.Current.Snapshot;
        _task = null;
        _liveBrowser?.Reset();
        _ = Task.Run(CloseBrowserAsync); // another session's page
        _undoable.Clear();
        _superseded.Clear();
        _journals.Clear();
        _touchedFiles.Clear();
        _openedFiles.Clear();
        _trackerPath = string.Empty;
        SystemLog.Clear();
        UnreadLogEntries = 0;
        Failure = null;
        Status = "Ready";
        _knowledgeBaseId = string.IsNullOrWhiteSpace(saved.ProjectKnowledgeBaseId) ? Guid.NewGuid().ToString("N") : saved.ProjectKnowledgeBaseId;

        Title = WorkplaceSessionTitleGenerator.IsPlaceholderName(saved.SessionTitle)
            ? WorkplaceSessionTitleGenerator.GenerateTitle(saved.ChatCards.FirstOrDefault(card => card.Role == "user")?.Content, saved.ProjectFolderPath)
            : saved.SessionTitle.Trim();
        if (string.IsNullOrWhiteSpace(Title))
            Title = WorkplaceSessions.NewSessionName;
        ReviewMode = Enum.TryParse(saved.CommandReviewMode, true, out CommandReviewMode mode) ? mode : CommandReviewMode.AutoReview;
        ApprovalMode = ReviewMode == CommandReviewMode.ManualReview ? AgentApprovalMode.Manual : AgentApprovalMode.Auto;
        WholeComputer = AgentSettings.Read(ScopeAllKey) == "1";
        ProjectFolder = saved.ProjectFolderPath ?? string.Empty;
        // A folder that is gone must not quietly widen where the agent may work.
        if (ProjectFolder.Length > 0)
            WholeComputer = false;

        if (!keepModel)
        {
            HasChosenModel = saved.CloudModeEnabled || saved.SingleModel.ModelPath.Length > 0;
            if (HasChosenModel)
                Backend = !saved.CloudModeEnabled ? WorkplaceBackend.Local : saved.HybridLocalCouncilSelected ? WorkplaceBackend.Hybrid : WorkplaceBackend.Cloud;
            if (Backend == WorkplaceBackend.Cloud && HasChosenModel)
                CloudModelId = _cloud.NormalizeSelectableModelId(saved.SingleModel.CloudModelId);
        }

        RestoreMeasuredContext(saved);
        RestoreGoal(saved.Goal);
        RestoreComputerUse(saved);
        Files.Clear();
        Files.AddRange(saved.Documents.Select(document => new WorkplaceFile(document) { IsPending = false }));
        Cards.Clear();
        foreach (WorkplaceChatMessageDto card in saved.ChatCards)
        {
            var message = new WorkplaceChatMessage
            {
                Role = card.Role, Content = card.Content, Timestamp = card.Timestamp, ModelLabel = card.ModelLabel,
                AttachedImagePaths = card.AttachedImagePaths, FileChanges = card.FileChanges, CheckpointRoot = card.CheckpointRoot
            };
            if (!string.IsNullOrWhiteSpace(card.Thinking))
                message.SetThinking(card.Thinking, null);
            (card.Role is "system" or "error" or "warning" or "memory" ? SystemLog : Cards).Add(message);
        }
        // Only the cards are saved: the model's conversation is rebuilt from them.
        _history.Clear();
        _history.AddRange(WorkplaceHistoryRestore.FromCards(Cards.Select(card => (card.Role, card.Content))));
        Changed?.Invoke();
    }

    private void Save()
    {
        // As on Windows, a session keeps what it does not show here (its Canvas, for example).
        WorkplaceSessionSnapshot saved = Sessions.Current.Snapshot;
        saved.SessionTitle = Title;
        saved.ProjectFolderPath = ProjectFolder;
        saved.ProjectKnowledgeBaseId = _knowledgeBaseId;
        saved.CommandReviewMode = ReviewMode.ToString();
        saved.Goal = Goal;
        SaveComputerUse(saved);
        SaveMeasuredContext(saved);
        saved.SingleModelMode = true;
        saved.CloudModeEnabled = HasChosenModel && UsesCloudService;
        saved.HybridLocalCouncilSelected = Backend == WorkplaceBackend.Hybrid;
        saved.SingleModel = new WorkplaceCouncilModelDto
        {
            UseCloud = UsesCloudService, CloudModelId = CloudModelId,
            ModelPath = HasChosenModel && !UsesCloudService ? _local.ModelPath : string.Empty, DisplayName = UsesCloudService ? string.Empty : _local.ModelName
        };
        saved.Documents = Files.Select(file => file.Document).ToList();
        saved.ChatCards = Cards.Select(card => new WorkplaceChatMessageDto
        {
            Role = card.Role, Content = card.Content, Timestamp = card.Timestamp, ModelLabel = card.ModelLabel, CheckpointRoot = card.CheckpointRoot,
            AttachedImagePaths = [.. card.AttachedImagePaths], FileChanges = [.. card.FileChanges],
            Thinking = card.ThinkingContent.Length == 0 ? null : card.ThinkingContent
        }).ToList();
        saved.SavedAt = DateTime.Now;
        if (Cards.Count > 0)
            saved.UpdatedAt = Cards[^1].Timestamp;
        Sessions.Store(saved);
    }

    // ── Files ───────────────────────────────────────────────────────────

    /// <summary>Copies files into the session's own store, so that they stay when the originals move. Returns what could not be added.</summary>
    public async Task<IReadOnlyList<string>> AttachAsync(IEnumerable<string> paths)
    {
        var problems = new List<string>();
        foreach (ProjectKnowledgeSourceFile source in await Task.Run(() => ProjectKnowledgeStorage.ExpandDroppedPaths(paths)))
        {
            try
            {
                ChatDocumentAttachment read = (await Task.Run(() => ChatAttachmentImportService.ImportAsync(source.SourcePath))).Attachment;
                string copy = await Task.Run(() => ProjectKnowledgeStorage.CopyIntoProjectAsync(_knowledgeBaseId, source.SourcePath, source.RelativePath));
                Files.RemoveAll(old => old.Document.RelativePath == source.RelativePath);
                Files.Add(new WorkplaceFile(new WorkplaceDocumentDto
                {
                    Id = Guid.NewGuid().ToString("N"), Name = read.Name, FilePath = copy, OriginalPath = source.SourcePath, RelativePath = source.RelativePath,
                    Type = read.Kind, MimeType = read.MimeType, Base64Data = read.IsImage ? read.Base64Data : string.Empty, IsImage = read.IsImage, FileSizeBytes = read.FileSizeBytes
                }));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                problems.Add($"{Path.GetFileName(source.SourcePath)}: {ex.Message}");
                AddLog("warning", $"Could not attach {Path.GetFileName(source.SourcePath)}: {ex.Message}");
            }
        }
        Save();
        Changed?.Invoke();
        return problems;
    }

    /// <summary>The number and kind of every file of the session, as the model and the user name them ("the 2nd spreadsheet").</summary>
    public IReadOnlyList<AttachmentReferenceEntry> FileIndex() =>
        AttachmentReferenceResolver.BuildIndex(Files.Select(file => (file.Document.Name, file.Document.IsImage, KindLabel(file.Document))));

    private static string KindLabel(WorkplaceDocumentDto document) => document.IsImage ? "image" : Path.GetExtension(document.Name).ToLowerInvariant() switch
    {
        ".pdf" => "PDF document",
        ".docx" or ".odt" or ".rtf" => "word-processing document",
        ".xlsx" or ".ods" or ".csv" or ".tsv" => "spreadsheet",
        ".pptx" or ".odp" => "presentation",
        ".epub" => "e-book",
        ".ipynb" => "Jupyter notebook",
        ".md" or ".markdown" or ".txt" => "text document",
        _ => "text/code file"
    };

    public void RemoveFile(WorkplaceFile file)
    {
        if (!Files.Remove(file))
            return;
        ProjectKnowledgeStorage.RemoveStoredFile(_knowledgeBaseId, file.Document.FilePath);
        AddLog("system", $"Removed attachment: {file.Document.Name}");
        Save();
        Changed?.Invoke();
    }

    private void AddCard(string role, string content, IReadOnlyList<string>? pictures = null) => UiThread.Invoke(() =>
        Cards.Add(new WorkplaceChatMessage { Role = role, Content = content.Trim(), AttachedImagePaths = pictures ?? [], ModelLabel = role == "agent" ? ModelLabel : null }));

    /// <summary>Something the user must see, in the conversation itself.</summary>
    public void ShowNotice(string text) => AddCard("notice", text);

    private static void Log(string text) => _ = BackendLogService.LogEventAsync("Workplace", text);
}

/// <summary>A file of a session. While pending it waits to go with the next message.</summary>
internal sealed record WorkplaceFile(WorkplaceDocumentDto Document)
{
    public bool IsPending { get; set; } = true;
}
