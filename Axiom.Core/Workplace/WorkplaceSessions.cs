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

    /// <summary>The project folders of the sidebar: the ones the user added, and those of the saved sessions.</summary>
    public IReadOnlyList<string> Folders() => _state.PinnedProjectFolders
        .Concat(List().Select(entry => entry.ProjectFolderPath)).Where(folder => !string.IsNullOrWhiteSpace(folder)).Distinct(PathNames).ToList();

    public void AddFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || _state.PinnedProjectFolders.Contains(folder.Trim(), PathNames))
            return;
        _state.PinnedProjectFolders.Add(folder.Trim());
        Save();
    }

    /// <summary>Takes a folder out of the sidebar. One that still has sessions stays, as on Windows.</summary>
    public void RemoveFolder(string folder)
    {
        _state.PinnedProjectFolders.RemoveAll(pinned => PathNames.Equals(pinned, folder));
        Save();
    }

    /// <summary>Gives a session that is not open its project folder.</summary>
    public void AssignFolder(int id, string folder)
    {
        if (_state.WorkplaceChats.Find(entry => entry.Id == id) is not { } entry)
            return;
        entry.ProjectFolderPath = entry.Snapshot.ProjectFolderPath = folder;
        entry.UpdatedAt = entry.Snapshot.UpdatedAt = DateTime.Now;
        AddFolder(folder);
        Save();
    }

    // Linux tells "Project" and "project" apart.
    public static StringComparer PathNames { get; } = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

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
