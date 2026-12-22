using Axiom.Core.Local;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>Loads and runs a generated model through the real llama.cpp on the machine the tests run on.</summary>
public sealed class LocalModelTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "axiom-model-tests-" + Guid.NewGuid().ToString("N"));

    static LocalModelTests() => NativeBackendInit.Configure(); // as the app does before its first model

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Model(string name = "tiny.gguf", bool endless = false, string[]? reply = null)
    {
        string path = Path.Combine(_folder, name);
        TinyGguf.Write(path, reply, endless);
        return path;
    }

    private static async Task<List<ChatMessage>> SendAsync(LocalChatEngine engine, List<ChatMessage> chat, string text, CancellationToken token = default)
    {
        chat.Add(new ChatMessage("user", text));
        await engine.SendAsync(chat, [], token);
        return chat;
    }

    [Theory]
    [InlineData("tiny.gguf")]               // the chat template inside the file
    [InlineData("tiny-qwen3-4b.gguf")]      // Axiom's own ChatML prompt
    public async Task LoadsStreamsTwoTurnsAndUnloads(string name)
    {
        var engine = new LocalChatEngine();
        var statuses = new List<string>();
        engine.Status += statuses.Add;
        await engine.LoadAsync(Model(name));

        Assert.True(engine.IsLoaded);
        Assert.Contains(statuses, status => status.StartsWith("Context: ") && status.Contains("Backend: CPU | GPU Layers: 0"));
        var chat = await SendAsync(engine, [], "Say hello");
        Assert.Equal("Hello from the tiny local model.", chat[^1].Content.Trim());
        Assert.False(chat[^1].IsStreaming);
        Assert.Equal(engine.ModelName, chat[^1].ModelLabel);
        await SendAsync(engine, chat, "And again, please");
        Assert.Equal(4, chat.Count);
        Assert.Equal("Hello from the tiny local model.", chat[^1].Content.Trim());

        await engine.UnloadAsync();
        Assert.False(engine.IsLoaded);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(engine, chat, "Still there?"));
        Assert.Contains("No model loaded", error.Message);
    }

    [Fact]
    public async Task AModelThatKeptCrashingTheCardLoadsOnTheProcessorUntilTheCardIsChosenAgain()
    {
        string path = Model("crashed.gguf");
        for (int i = 0; i < 3; i++)
            NativeCrashLedger.RecordFromCrashMarker($"Stage:decode | Backend:Vulkan | Ctx:8192 | Model:crashed | ModelPath:{path}");
        var engine = new LocalChatEngine();
        var warnings = new List<string>();
        engine.Warning += warnings.Add;
        try
        {
            InferenceBackendService.CurrentMode = InferenceComputeMode.GpuAccelerated;
            await engine.LoadAsync(path);
            Assert.Equal("CPU", engine.Plan!.BackendName);
            Assert.Equal(InferenceComputeMode.CpuOnly, InferenceBackendService.CurrentMode);
            Assert.Contains(warnings, warning => warning.Contains("crashed repeatedly"));

            InferenceBackendService.CurrentMode = InferenceComputeMode.GpuAccelerated; // the settings box
            await engine.ReloadAsync();
            Assert.Equal(0, NativeCrashLedger.GetGpuStrikes(path));
            Assert.True(engine.IsLoaded);
        }
        finally
        {
            InferenceBackendService.CurrentMode = InferenceComputeMode.CpuOnly;
            await engine.UnloadAsync();
        }
    }

    [Fact]
    public async Task StopRemovesTheHalfReply()
    {
        var engine = new LocalChatEngine();
        await engine.LoadAsync(Model(endless: true));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var chat = new List<ChatMessage>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(engine, chat, "Count for ever", stop.Token));

        Assert.Equal("Generation stopped by user.", error.Message);
        Assert.Single(chat);
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task AQuestionThatWasStoppedDoesNotBlockTheNextOne()
    {
        var engine = new LocalChatEngine();
        await engine.LoadAsync(Model());
        var chat = new List<ChatMessage> { new("user", "Say hello"), new("assistant", "Hello."), new("user", "A question that was stopped") };

        await SendAsync(engine, chat, "Say hello again");

        Assert.Equal("assistant", chat[^1].Role);
        Assert.NotEmpty(chat[^1].Content);
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task AFileThatIsNoModelIsRefusedWithAMessage()
    {
        Directory.CreateDirectory(_folder);
        string path = Path.Combine(_folder, "broken.gguf");
        await File.WriteAllTextAsync(path, "not a model");
        var engine = new LocalChatEngine();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.LoadAsync(path));

        Assert.StartsWith("The model could not be loaded:", error.Message);
        Assert.False(engine.IsLoaded);
    }

    /// <summary>For UI runs: writes model files to the folder named by AXIOM_TINY_GGUF_OUT.</summary>
    [Fact]
    public void WriteModelsForUiRuns()
    {
        if (Environment.GetEnvironmentVariable("AXIOM_TINY_GGUF_OUT") is not { Length: > 0 } folder)
            return;
        TinyGguf.Write(Path.Combine(folder, "tiny-test.gguf"));
        TinyGguf.Write(Path.Combine(folder, "tiny-endless.gguf"), endless: true);
        TinyGguf.Write(Path.Combine(folder, "tiny-qwen3-think.gguf"), ["<think>", "Greeting requested.", "</think>", "Hello", " there."]);
    }
}
