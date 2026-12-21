using System.Text.RegularExpressions;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// The saved chats and the open one. Same files and same rules as the Windows app: chat_N.json plus chats_index.json,
/// an empty chat is reused instead of piling up, and the first message names the chat.
/// </summary>
public sealed partial class ChatLibrary(JsonChatPersistence storage)
{
    public const string NewChatName = "New chat";

    public ChatSession Current { get; private set; } = new(NewChatName) { Id = -1 };

    /// <summary>Raised when the list or the open chat changed.</summary>
    public event Action? Changed;

    /// <summary>Pinned first, then newest, each with the sidebar group it belongs to.</summary>
    public IReadOnlyList<(string Group, ChatIndexEntry Entry)> List(DateTime now) => storage.GetChatIndex()
        .OrderByDescending(entry => entry.IsPinned)
        .ThenByDescending(entry => entry.UpdatedAt)
        .Select(entry => (SidebarHistoryGroups.LabelFor(entry.UpdatedAt, now, entry.IsPinned), entry))
        .ToList();

    /// <summary>Opens the most recent chat, or a new one when there is none.</summary>
    public void OpenLatest()
    {
        ChatIndexEntry? latest = storage.GetChatIndex().MaxBy(entry => entry.UpdatedAt);
        if (latest == null || !Open(latest.Id))
            StartNew();
    }

    public void StartNew()
    {
        if (Current.Id > 0 && Current.Messages.Count == 0 && Current.Name == NewChatName)
            return;
        int id = storage.GetChatIndex().Select(entry => entry.Id).DefaultIfEmpty(0).Max() + 1;
        Current = new ChatSession(NewChatName) { Id = id };
        storage.SaveChat(Current);
        Changed?.Invoke();
    }

    public bool Open(int id)
    {
        if (storage.LoadChat(id) is not { } chat)
            return false;
        chat.Id = id;
        // The index holds the newest name: renaming there does not rewrite the chat file.
        if (storage.GetChatIndex().FirstOrDefault(entry => entry.Id == id) is { Name.Length: > 0 } entry)
            chat.Name = entry.Name;
        Current = chat;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Adds the user's message to the open chat and names the chat after it when it has no name yet.</summary>
    public void AddUserMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(Current.Name) || Current.Name == NewChatName || PlaceholderName().IsMatch(Current.Name))
            Current.Name = TitleFor(text);
        Current.Messages.Add(new ChatMessage("user", text));
        Save(Current);
    }

    public void Save(ChatSession chat)
    {
        chat.UpdatedAt = DateTime.Now;
        storage.SaveChat(chat);
        Changed?.Invoke();
    }

    public void Rename(int id, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return;
        storage.UpdateChatMetadata(id, name: name);
        if (Current.Id == id)
            Current.Name = name;
        Changed?.Invoke();
    }

    public void SetPinned(int id, bool pinned)
    {
        storage.UpdateChatMetadata(id, isPinned: pinned);
        Changed?.Invoke();
    }

    public void Delete(int id)
    {
        storage.DeleteChat(id);
        if (Current.Id != id)
        {
            Changed?.Invoke();
            return;
        }
        Current = new ChatSession(NewChatName) { Id = -1 };
        OpenLatest();
    }

    public Task<List<ChatSearchResult>> SearchAsync(string query, CancellationToken token) => storage.SearchChatsAsync(query, cancellationToken: token);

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
