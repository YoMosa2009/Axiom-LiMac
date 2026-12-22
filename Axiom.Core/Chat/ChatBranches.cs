using System.Text.Json;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// The branches of one chat. The open branch's messages are the chat's own; the others wait here. Kept in
/// branches_N.json beside the chat. (The Windows app keeps one list for all chats, so after opening another chat its
/// selector offers branches that belong to the previous one.)
/// </summary>
internal sealed class ChatBranches
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public Guid ActiveId { get; set; }
    public List<ChatBranch> Items { get; set; } = [];

    public ChatBranch? Active => Items.FirstOrDefault(branch => branch.Id == ActiveId);

    private static string FileFor(string folder, int chatId) => Path.Combine(folder, $"branches_{chatId}.json");

    public static ChatBranches Load(string folder, int chatId)
    {
        ChatBranches? saved = File.Exists(FileFor(folder, chatId)) ? JsonPersistenceRecovery.Load<ChatBranches>(FileFor(folder, chatId)).Value : null;
        return saved?.Active != null ? saved : new ChatBranches();
    }

    /// <summary>Copies the chat's messages into the open branch and writes the file. A chat that never branched has none.</summary>
    public void Save(string folder, ChatSession chat)
    {
        if (Active is not { } active)
            return;
        active.Messages = chat.Messages.Where(IsConversation).Select(ChatBranchStates.FromMessage).ToList();
        AtomicFileWriter.WriteAllText(FileFor(folder, chat.Id), JsonSerializer.Serialize(this, Json));
    }

    public static void Delete(string folder, int chatId) => File.Delete(FileFor(folder, chatId));

    /// <summary>Adds a branch holding the chat's first <paramref name="count"/> messages and opens it.</summary>
    public ChatBranch Fork(ChatSession chat, int count, int forkIndex, string label)
    {
        if (Items.Count == 0)
        {
            Items.Add(new ChatBranch());
            ActiveId = Items[0].Id;
        }
        Active!.Messages = chat.Messages.Where(IsConversation).Select(ChatBranchStates.FromMessage).ToList();
        var branch = new ChatBranch
        {
            Name = string.IsNullOrWhiteSpace(label) ? $"Branch {Items.Count}" : label,
            ForkMessageIndex = Math.Max(0, forkIndex),
            Messages = chat.Messages.Take(count).Where(IsConversation).Select(ChatBranchStates.FromMessage).ToList(),
        };
        Items.Add(branch);
        ActiveId = branch.Id;
        return branch;
    }

    public const string ContextSummaryRole = "context-summary";

    private static bool IsConversation(ChatMessage message) => message.Role is "user" or "assistant" or ContextSummaryRole;
}
