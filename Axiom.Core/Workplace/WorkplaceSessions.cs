using Malx_AI;

namespace Axiom.Core.Workplace;

/// <summary>The saved Workplace sessions, in the same file and format as the Windows app (chat_advanced_state.json).</summary>
public sealed class WorkplaceSessions
{
    private readonly ChatAdvancedStatePersistence _storage = new();
    private readonly ChatAdvancedStateSnapshot _state;
    private readonly object _saving = new();

    public WorkplaceSessions()
    {
        _state = _storage.Load() ?? new ChatAdvancedStateSnapshot();
        _state.WorkplaceChats.RemoveAll(entry => entry.Id <= 0 || entry.Snapshot == null);
        foreach (WorkplaceChatStateEntry entry in _state.WorkplaceChats)
        {
            if (string.IsNullOrWhiteSpace(entry.ProjectFolderPath))
                entry.ProjectFolderPath = entry.Snapshot.ProjectFolderPath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(entry.Snapshot.SessionTitle))
                entry.Name = entry.Snapshot.SessionTitle;
        }
        Current = _state.WorkplaceChats.Find(entry => entry.Id == _state.CurrentWorkplaceChatId) ?? _state.WorkplaceChats.MinBy(entry => entry.Id) ?? Add(string.Empty);
    }

    public WorkplaceChatStateEntry Current { get; private set; }

    public event Action? Changed;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<WorkplaceChatStateEntry> List() =>
        _state.WorkplaceChats.OrderByDescending(entry => entry.UpdatedAt).ThenByDescending(entry => entry.Id).ToList();

    public WorkplaceChatStateEntry StartNew(string projectFolder)
    {
        Current = Add(projectFolder);
        Save();
        return Current;
    }

    public bool Open(int id)
    {
        if (_state.WorkplaceChats.Find(entry => entry.Id == id) is not { } entry)
            return false;
        Current = entry;
        Save();
        return true;
    }

    public void Delete(int id)
    {
        _state.WorkplaceChats.RemoveAll(entry => entry.Id == id);
        // Deleting the last session leaves a fresh one, as on Windows.
        if (Current.Id == id)
            Current = _state.WorkplaceChats.MinBy(entry => entry.Id) ?? Add(string.Empty);
        Save();
    }

    public void Rename(int id, string name)
    {
        if (_state.WorkplaceChats.Find(entry => entry.Id == id) is not { } entry || string.IsNullOrWhiteSpace(name))
            return;
        entry.Name = entry.Snapshot.SessionTitle = name.Trim();
        Save();
    }

    /// <summary>Keeps <paramref name="snapshot"/> as the open session's content.</summary>
    public void Store(WorkplaceSessionSnapshot snapshot)
    {
        Current.Snapshot = snapshot;
        Current.Name = snapshot.SessionTitle;
        Current.ProjectFolderPath = snapshot.ProjectFolderPath;
        Current.UpdatedAt = snapshot.UpdatedAt;
        Save();
    }

    private WorkplaceChatStateEntry Add(string projectFolder)
    {
        _state.WorkplaceChatCounter = Math.Max(_state.WorkplaceChatCounter, _state.WorkplaceChats.Select(entry => entry.Id).DefaultIfEmpty(0).Max()) + 1;
        var entry = new WorkplaceChatStateEntry
        {
            Id = _state.WorkplaceChatCounter,
            Name = NewSessionName,
            ProjectFolderPath = projectFolder,
            Snapshot = new WorkplaceSessionSnapshot { SessionTitle = NewSessionName, ProjectFolderPath = projectFolder, SingleModelMode = true, ProjectKnowledgeBaseId = Guid.NewGuid().ToString("N") }
        };
        _state.WorkplaceChats.Add(entry);
        return entry;
    }

    public const string NewSessionName = "New session";

    private void Save()
    {
        _state.CurrentWorkplaceChatId = Current.Id;
        try
        {
            lock (_saving)
                _storage.Save(_state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = BackendLogService.LogErrorAsync("Workplace.SaveSessions", ex);
        }
        Changed?.Invoke();
    }
}
