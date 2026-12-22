using System.Text.RegularExpressions;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// The saved chats and the open one. Same files and same rules as the Windows app: chat_N.json plus chats_index.json,
/// an empty chat is reused instead of piling up, and the first message names the chat.
/// </summary>
public sealed partial class ChatLibrary
{
    private readonly string _folder;
    private readonly JsonChatPersistence _storage;
    private readonly Dictionary<int, ChatBranches> _branches = [];

    public ChatLibrary(string? folder = null)
    {
        _folder = folder ?? AppDataPaths.ChatHistory;
        _storage = new JsonChatPersistence(_folder);
    }

    public const string NewChatName = "New chat";

    public ChatSession Current { get; private set; } = new(NewChatName) { Id = -1 };

    /// <summary>Raised when the list or the open chat changed.</summary>
    public event Action? Changed;

    /// <summary>Pinned first, then newest, each with the sidebar group it belongs to.</summary>
    public IReadOnlyList<(string Group, ChatIndexEntry Entry)> List(DateTime now) => _storage.GetChatIndex()
        .OrderByDescending(entry => entry.IsPinned)
        .ThenByDescending(entry => entry.UpdatedAt)
        .Select(entry => (SidebarHistoryGroups.LabelFor(entry.UpdatedAt, now, entry.IsPinned), entry))
        .ToList();

    /// <summary>Opens the most recent chat, or a new one when there is none.</summary>
    public void OpenLatest()
    {
        ChatIndexEntry? latest = _storage.GetChatIndex().MaxBy(entry => entry.UpdatedAt);
        if (latest == null || !Open(latest.Id))
            StartNew();
    }

    public void StartNew()
    {
        if (Current.Id > 0 && Current.Messages.Count == 0 && Current.AttachedDocuments.Count == 0 && Current.Name == NewChatName)
            return;
        int id = _storage.GetChatIndex().Select(entry => entry.Id).DefaultIfEmpty(0).Max() + 1;
        Current = new ChatSession(NewChatName) { Id = id };
        _storage.SaveChat(Current);
        Changed?.Invoke();
    }

    public bool Open(int id)
    {
        if (_storage.LoadChat(id) is not { } chat)
            return false;
        chat.Id = id;
        // The note that a chat was compacted is for the session it happened in, as on Windows.
        foreach (ChatMessage notice in chat.Messages.Where(message => message.Role == "system").ToList())
            chat.Messages.Remove(notice);
        // The index holds the newest name: renaming there does not rewrite the chat file.
        if (_storage.GetChatIndex().FirstOrDefault(entry => entry.Id == id) is { Name.Length: > 0 } entry)
            chat.Name = entry.Name;
        Current = chat;
        Changed?.Invoke();
        return true;
    }

    /// <summary>True when a file waits to go with the next message.</summary>
    public bool HasPendingFiles => Current.AttachedDocuments.Any(file => file.IsPending);

    /// <summary>Adds files to the open chat. A file with the same name as an earlier one replaces it.</summary>
    public void Attach(IEnumerable<ChatDocumentAttachment> files)
    {
        foreach (ChatDocumentAttachment file in files)
        {
            Current.AttachedDocuments.RemoveAll(old => string.Equals(old.Name, file.Name, StringComparison.OrdinalIgnoreCase));
            Current.AttachedDocuments.Add(file);
        }
        Save(Current);
    }

    public void RemoveFile(ChatDocumentAttachment file)
    {
        if (Current.AttachedDocuments.Remove(file))
            Save(Current);
    }

    /// <summary>
    /// Adds the user's message to the open chat, with the files that wait for it, and names the chat after it when it
    /// has no name yet. A message may be empty when there are files.
    /// </summary>
    public void AddUserMessage(string text)
    {
        List<ChatDocumentAttachment> pending = Current.AttachedDocuments.Where(file => file.IsPending).ToList();
        List<string> pictures = ChatDocumentContext.BuildImageDataUrls(pending.Where(file => file.IsImage && !string.IsNullOrWhiteSpace(file.Base64Data)).ToList());
        if (text.Length == 0)
            text = pictures.Count > 0 ? "Analyze the attached image(s)." : "Analyze the attached file(s).";
        foreach (ChatDocumentAttachment file in pending)
            file.IsPending = false;
        if (string.IsNullOrWhiteSpace(Current.Name) || Current.Name == NewChatName || PlaceholderName().IsMatch(Current.Name))
            Current.Name = TitleFor(text);
        Current.Messages.Add(new ChatMessage("user", text) { AttachedImageSources = pictures });
        Save(Current);
    }

    public void Save(ChatSession chat)
    {
        chat.UpdatedAt = DateTime.Now;
        // Branches first: they hold the messages that a new branch takes off the chat.
        BranchesOf(chat.Id).Save(_folder, chat);
        _storage.SaveChat(chat);
        Changed?.Invoke();
    }

    // ── Branches ───────────────────────────────────────────────────────────

    /// <summary>The open chat's branches; empty until the first one is made.</summary>
    public IReadOnlyList<ChatBranch> Branches => BranchesOf(Current.Id).Items;
    public Guid ActiveBranchId => BranchesOf(Current.Id).ActiveId;

    private ChatBranches BranchesOf(int id)
    {
        if (!_branches.TryGetValue(id, out ChatBranches? branches))
            _branches[id] = branches = ChatBranches.Load(_folder, id);
        return branches;
    }

    /// <summary>Opens a new branch that ends with <paramref name="message"/>. Null when the message is not in the open chat.</summary>
    public ChatBranch? BranchFrom(ChatMessage message)
    {
        int index = Current.Messages.IndexOf(message);
        if (index < 0)
            return null;
        string label = Current.Messages.Skip(index + 1).FirstOrDefault(later => later.Role == "user")?.Content ?? "Branch";
        return Fork(index + 1, index, label.Length > 24 ? label[..24] + "..." : label);
    }

    /// <summary>
    /// Opens a new branch that ends just before a user message, so that it can be sent again: the message itself, or for
    /// a reply the message it answers. Returns that message's text, or null when there is none.
    /// </summary>
    public string? ForkBeforeQuestion(ChatMessage message, string action, string? editedText = null)
    {
        int index = Current.Messages.IndexOf(message);
        while (index >= 0 && Current.Messages[index].Role != "user")
            index--;
        if (index < 0)
            return null;
        string text = (editedText ?? Current.Messages[index].Content ?? string.Empty).Trim();
        if (text.Length == 0)
            return null;
        Fork(index, index, ChatBranchStates.ActionLabel(action, text));
        return text;
    }

    public void OpenBranch(Guid id)
    {
        ChatBranches branches = BranchesOf(Current.Id);
        if (id == branches.ActiveId || branches.Items.All(branch => branch.Id != id))
            return;
        branches.Save(_folder, Current);
        branches.ActiveId = id;
        ShowActiveBranch(branches);
    }

    private ChatBranch Fork(int count, int forkIndex, string label)
    {
        ChatBranches branches = BranchesOf(Current.Id);
        ChatBranch branch = branches.Fork(Current, count, forkIndex, label);
        ShowActiveBranch(branches);
        return branch;
    }

    private void ShowActiveBranch(ChatBranches branches)
    {
        List<ChatMessage> messages = branches.Active!.Messages.Select(ChatBranchStates.ToMessage).ToList();
        Current.Messages.Clear();
        foreach (ChatMessage message in messages)
        {
            // Only pinning protects a reply here, and a branch does not store the pin itself.
            message.IsPinned = message.Role == "assistant" && message.IsCompactionProtected;
            Current.Messages.Add(message);
        }
        Save(Current);
    }

    /// <summary>Keeps a reply whole when older turns are summarised.</summary>
    public void PinMessage(ChatMessage message)
    {
        message.IsPinned = message.IsCompactionProtected = true;
        message.Importance = MessageImportance.High;
        Save(Current);
    }

    public void Rename(int id, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return;
        _storage.UpdateChatMetadata(id, name: name);
        if (Current.Id == id)
            Current.Name = name;
        Changed?.Invoke();
    }

    public void SetPinned(int id, bool pinned)
    {
        _storage.UpdateChatMetadata(id, isPinned: pinned);
        Changed?.Invoke();
    }

    public void Delete(int id)
    {
        _storage.DeleteChat(id);
        ChatBranches.Delete(_folder, id);
        _branches.Remove(id);
        if (Current.Id != id)
        {
            Changed?.Invoke();
            return;
        }
        Current = new ChatSession(NewChatName) { Id = -1 };
        OpenLatest();
    }

    public Task<List<ChatSearchResult>> SearchAsync(string query, CancellationToken token) => _storage.SearchChatsAsync(query, cancellationToken: token);

    internal static string TitleFor(string text)
    {
        string title = Regex.Replace(text.Trim(), @"\s+", " ").Trim('"', '\'', '.', ',', ':', ';', '-', '—');
        if (title.Length > 34)
            title = title[..34].TrimEnd() + "...";
        return title.Length == 0 ? NewChatName : title;
    }

    [GeneratedRegex(@"^Chat\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderName();
}
