using System.Collections.ObjectModel;
using Axiom.Core.Chat;
using Malx_AI;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

public sealed class PersonaTests
{
    private static string NotesFile() => Path.Combine(TestSetup.NewFolder(), "persona-memory.json");

    private static async Task<(string System, string User)> SendAsync(PersonaMemoryService persona)
    {
        using var server = new FakeChatServer(new Reply(["Done"]));
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 8192);
        var engine = new CloudChatEngine(service) { ModelId = OpenRouterChatService.CustomEndpointModelId, Persona = persona };
        await engine.SendAsync(new ObservableCollection<ChatMessage> { new("user", "Hello there") }, [], default);
        var messages = server.Requests[0].GetProperty("messages");
        return (messages[0].GetProperty("content").GetString()!, messages[messages.GetArrayLength() - 1].GetProperty("content").GetString()!);
    }

    [Fact]
    public async Task SharedNotesTravelInTheUsersTurnAndNeverInTheSystemPrompt()
    {
        var persona = new PersonaMemoryService(NotesFile());
        await persona.SaveAsync("I keep bees.");

        (string system, string user) = await SendAsync(persona);

        Assert.Contains("[ABOUT THE USER]", user);
        Assert.Contains("I keep bees.", user);
        Assert.EndsWith("Hello there", user);
        Assert.DoesNotContain("I keep bees.", system);
    }

    [Fact]
    public async Task NotesThatAreNotSharedAreNotSent()
    {
        var persona = new PersonaMemoryService(NotesFile());
        await persona.SaveAsync("I keep bees.", shareWithModel: false);

        (string system, string user) = await SendAsync(persona);

        Assert.DoesNotContain("bees", system + user);
    }

    [Fact]
    public async Task ThePageCountsWordsSavesAndKeepsTheSwitch()
    {
        string file = NotesFile();
        var page = new PersonaMemoryViewModel(new PersonaMemoryService(file));
        await page.InitializeAsync();
        Assert.Equal("Empty — add context about yourself and save.", page.Status);
        page.PersonaText = "No emojis, please.";
        Assert.Equal("3 words", page.WordCountLabel);
        Assert.Equal("Unsaved changes.", page.Status);
        await page.SaveAsync();
        Assert.Equal("Saved.", page.Status);
        page.ShareWithModel = false;
        for (int i = 0; i < 100 && page.Status == "Saved."; i++)
            await Task.Delay(20);
        Assert.Equal("Normal Chat will not use your notes.", page.Status);

        var again = new PersonaMemoryViewModel(new PersonaMemoryService(file));
        await again.InitializeAsync();
        Assert.Equal("No emojis, please.", again.PersonaText);
        Assert.False(again.ShareWithModel);
        Assert.Equal("Loaded.", again.Status);
    }
}
