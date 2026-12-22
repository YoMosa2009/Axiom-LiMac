using Axiom.Core.ComputerUse;
using Axiom.Core.Local;
using Axiom.Core.Workplace;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>Pictures for a model on this computer, with a generated model and projector run by the real llama.cpp and mtmd.</summary>
public sealed class LocalVisionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "axiom-vision-tests-" + Guid.NewGuid().ToString("N"));

    static LocalVisionTests() => NativeBackendInit.Configure();

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string Dot = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhWMsgQAAAABJRU5ErkJggg==";

    private static ChatDocumentAttachment Picture(string name, string data = Dot) =>
        new() { Name = name, Kind = "image", MimeType = "image/png", Base64Data = data };

    private string Put(string name)
    {
        string path = Path.Combine(_folder, name);
        if (LocalVisionSupport.IsMmprojFile(path))
            TinyGguf.WriteProjector(path);
        else
            TinyGguf.Write(path);
        return path;
    }

    private static async Task<List<ChatMessage>> SendAsync(LocalChatEngine engine, List<ChatMessage> chat, string text, params ChatDocumentAttachment[] files)
    {
        chat.Add(new ChatMessage("user", text));
        await engine.SendAsync(chat, files, CancellationToken.None);
        return chat;
    }

    [Theory]
    [InlineData("tiny.gguf")]          // the chat template inside the file
    [InlineData("tiny-qwen3-4b.gguf")] // Axiom's own ChatML prompt
    public async Task TheProjectorNextToAModelLetsItTakePictures(string name)
    {
        string projector = Put("mmproj-tiny.gguf");
        var engine = new LocalChatEngine();
        var statuses = new List<string>();
        var warnings = new List<string>();
        engine.Status += statuses.Add;
        engine.Warning += warnings.Add;
        await engine.LoadAsync(Put(name));

        Assert.Empty(warnings);
        Assert.True(engine.HasVision);
        Assert.Equal(projector, engine.ProjectorPath);
        Assert.Contains("Vision enabled: mmproj-tiny.gguf (image attachments can be analyzed locally)", statuses);

        var files = new[] { Picture("first.png"), Picture("second.png") };
        var chat = await SendAsync(engine, [], "What is in these pictures?", files);
        Assert.Equal("Hello from the tiny local model.", chat[^1].Content.Trim());
        Assert.Equal(2, engine.PicturesShown);
        // With pictures in the chat every turn is read again, pictures and all.
        await SendAsync(engine, chat, "And the second one?", files);
        Assert.Equal("Hello from the tiny local model.", chat[^1].Content.Trim());
        Assert.Equal(4, engine.PicturesShown);
        Assert.Equal(0, engine.ContinuedTurns);

        // A picture that cannot be read is left out and the turn still answers.
        await SendAsync(engine, chat, "Once more", Picture("broken.png", Convert.ToBase64String([1, 2, 3])));
        Assert.False(string.IsNullOrWhiteSpace(chat[^1].Content));
        Assert.Equal(4, engine.PicturesShown);

        var (answer, _) = await engine.AskWithPictureAsync("Look.", "What is on the screen?", "data:image/png;base64," + Dot, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(answer));
        Assert.Equal(5, engine.PicturesShown);

        await engine.UnloadAsync();
        Assert.False(engine.HasVision);
        Assert.Empty(engine.ProjectorPath);
    }

    /// <summary>llama.cpp ends the whole app on some decodes that do not fit; this must be an answer or a message.</summary>
    [Fact]
    public async Task PicturesThatDoNotFitTheContextDoNotEndTheApp()
    {
        Put("mmproj-tiny.gguf");
        var engine = new LocalChatEngine();
        await engine.LoadAsync(Put("tiny.gguf"));
        var files = Enumerable.Range(0, engine.ContextTokens / 4 + 200).Select(n => Picture($"{n}.png")).ToArray();
        Exception? failure = await Record.ExceptionAsync(() => SendAsync(engine, [], "What is in these pictures?", files));
        TestContext.Current.SendDiagnosticMessage($"context {engine.ContextTokens}, shown {engine.PicturesShown}: {failure}");
        Assert.NotNull(failure);
        // And the model still answers afterwards.
        var chat = await SendAsync(engine, [], "Say hello");
        Assert.Equal("Hello from the tiny local model.", chat[^1].Content.Trim());
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task AProjectorThatDoesNotLoadLeavesTheModelAnsweringTextOnly()
    {
        string model = Put("tiny.gguf");
        File.WriteAllText(Path.Combine(_folder, "mmproj-broken.gguf"), "not a model");
        var engine = new LocalChatEngine();
        var warnings = new List<string>();
        engine.Warning += warnings.Add;
        await engine.LoadAsync(model);

        Assert.True(engine.IsLoaded);
        Assert.False(engine.HasVision);
        Assert.StartsWith("Vision projector found but failed to load (", Assert.Single(warnings));
        var chat = await SendAsync(engine, [], "Say hello", Picture("first.png"));
        Assert.Equal("Hello from the tiny local model.", chat[^1].Content.Trim());
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task AnImportedProjectorIsBoundToTheLoadedModel()
    {
        // The projector is in another folder, so loading the model does not find it.
        string projector = Path.Combine(_folder, "elsewhere", "mmproj-tiny.gguf");
        TinyGguf.WriteProjector(projector);
        var engine = new LocalChatEngine();
        var warnings = new List<string>();
        engine.Warning += warnings.Add;

        var early = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.LoadAsync(projector));
        Assert.Contains("Load the main .gguf model first", early.Message);

        await engine.LoadAsync(Put("tiny.gguf"));
        string name = engine.ModelName;
        var chat = await SendAsync(engine, [], "Say hello");
        Assert.False(engine.HasVision);
        await engine.LoadAsync(projector);
        Assert.True(engine.HasVision);
        Assert.Equal(name, engine.ModelName);
        await SendAsync(engine, chat, "Look at this", Picture("first.png"));
        Assert.False(string.IsNullOrWhiteSpace(chat[^1].Content));

        // One made for a model of another size is refused, and the model stays.
        string other = Path.Combine(_folder, "elsewhere", "mmproj-other.gguf");
        TinyGguf.WriteProjector(other, textWidth: 64);
        await engine.LoadAsync(other);
        Assert.False(engine.HasVision);
        Assert.StartsWith("Projector load failed (", Assert.Single(warnings));
        await SendAsync(engine, chat, "Still there?");
        Assert.False(string.IsNullOrWhiteSpace(chat[^1].Content));
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task ComputerUseTakesALocalModelOnlyWhenItCanSee()
    {
        var engine = new LocalChatEngine();
        var notices = new List<string>();
        var agent = new ComputerUseAgent(new FakeDesktop(), new FakeViews(), new FakeEncoder());
        Task Go() => agent.RunAsync(new ComputerUseRequestContext
        {
            Cloud = new OpenRouterChatService(), Local = engine, Backend = WorkplaceBackend.Local, ModelId = "", ModelLabel = engine.ModelName,
            Autopilot = false, EvidenceKey = "test-" + Guid.NewGuid().ToString("N"),
            Notice = notices.Add, Started = _ => _ => { }, Finished = _ => { },
        }, "@ComputerUse", () => { }, CancellationToken.None);

        await engine.LoadAsync(Put("tiny.gguf"));
        await Go();
        Assert.StartsWith("Computer Use needs a compatible mmproj projector next to the local model", notices[^1]);

        Put("mmproj-tiny.gguf");
        await engine.LoadAsync(engine.ModelPath);
        await Go();
        Assert.StartsWith("Computer Use is ready.", notices[^1]);
        await engine.UnloadAsync();
    }

    [Fact]
    public void ARequestShowsEveryPictureOnlyWhenTheModelCanSeeAndTheWebIsNotInIt()
    {
        var input = new LocalRequestInput("tiny", "tiny.gguf", 8192, new LocalChatSettings("Be brief.", 0.7f, 0.05f), [new ChatMessage("user", "Describe the picture")])
        {
            Files = [Picture("first.png"), Picture("second.png"), new ChatDocumentAttachment { Name = "notes.txt", Content = "Plain notes." }],
        };

        LocalRequest blind = LocalRequest.Build(input);
        Assert.Empty(blind.Images);
        Assert.True(blind.HasImageFiles);
        Assert.Contains("cannot be analyzed by the current model", blind.SystemPrompt);

        LocalRequest seeing = LocalRequest.Build(input with { SeesPictures = true });
        Assert.Equal(["first.png", "second.png"], seeing.Images.Select(image => image.Name));
        Assert.Contains("provided to you directly in this chat", seeing.SystemPrompt);

        LocalRequest web = LocalRequest.Build(input with { SeesPictures = true, WebContext = "[[WEB SEARCH DATA]]\nSomething found.\n[[END WEB SEARCH DATA]]" });
        Assert.Empty(web.Images);
    }
}
