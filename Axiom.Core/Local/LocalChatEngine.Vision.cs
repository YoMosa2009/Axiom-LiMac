using System.Text;
using LLama;
using LLama.Common;
using LLama.Native;
using Malx_AI;
using static Malx_AI.LocalChatPrompting;

namespace Axiom.Core.Local;

/// <summary>
/// Pictures for a model on this computer: the mmproj projector next to it (llama.cpp's mtmd library), as
/// TryLoadMmprojWeightsAsync, LoadExplicitMmprojAsync and AttachPendingImageEmbedsToExecutor do in the Windows app.
/// A projector that fails to load never stops the model: it then answers text only.
/// </summary>
public sealed partial class LocalChatEngine
{
    private const string ProjectorWithoutModelMessage =
        "Selected file is an mmproj projector, not a text model. Load the main .gguf model first, then import this projector to enable vision.";

    private MtmdWeights? _mtmd;

    /// <summary>The loaded model can look at pictures.</summary>
    public bool HasVision => _mtmd != null;
    public string ProjectorPath { get; private set; } = string.Empty;
    /// <summary>The model runs through llama-cli, which is given no pictures.</summary>
    public bool UsesCli => _gemma4Path != null;

    /// <summary>How many pictures were handed to the model with a turn.</summary>
    internal int PicturesShown { get; private set; }

    /// <summary>Picks up the projector next to a model that is being loaded. Only under the load gate.</summary>
    private void LoadProjectorNextTo(string modelPath, LLamaWeights model, bool useGpu)
    {
        DropProjector();
        try
        {
            string path = LocalVisionSupport.FindBestProjectorNextToModel(modelPath);
            if (path.Length > 0)
                UseProjector(path, model, useGpu);
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("LocalChatEngine.MmprojLoad", ex);
            Warning?.Invoke($"Vision projector found but failed to load ({ex.GetBaseException().Message}). Continuing text-only.");
        }
    }

    /// <summary>The user imported a projector while a model is loaded.</summary>
    private async Task ImportProjectorAsync(string projectorPath)
    {
        if (_model == null)
            throw new InvalidOperationException(ProjectorWithoutModelMessage);
        if (!File.Exists(projectorPath))
            throw new InvalidOperationException($"The projector file was not found: {projectorPath}");

        IsLoading = true;
        try
        {
            await InferenceBackendService.RunScopedExclusiveAsync(InferenceBackendService.NormalChatScope, () => Task.Run(() =>
            {
                if (_model is not { } model)
                    throw new InvalidOperationException(ProjectorWithoutModelMessage);
                DropKept(); // its executor was made for the old projector, or for none
                DropProjector();
                try
                {
                    UseProjector(projectorPath, model, InferenceBackendService.CurrentMode != InferenceComputeMode.CpuOnly);
                }
                catch (Exception ex)
                {
                    _ = BackendLogService.LogErrorAsync("LocalChatEngine.MmprojExplicitLoad", ex);
                    Warning?.Invoke($"Projector load failed ({ex.GetBaseException().Message}). Check that it matches the loaded model.");
                }
            }));
        }
        finally
        {
            IsLoading = false;
            RaiseChanged();
        }
    }

    private void UseProjector(string path, LLamaWeights model, bool useGpu)
    {
        VisionLog.Redirect();
        MtmdContextParams parameters = MtmdContextParams.Default();
        parameters.UseGpu = useGpu;
        try
        {
            _mtmd = MtmdWeights.LoadFromFile(path, model, parameters);
        }
        catch (Exception ex) when (useGpu)
        {
            // Most often the card has no room left next to the model.
            _ = BackendLogService.LogErrorAsync("LocalChatEngine.MmprojGpuLoad", ex);
            parameters.UseGpu = false;
            _mtmd = MtmdWeights.LoadFromFile(path, model, parameters);
        }
        ProjectorPath = path;
        Say($"Vision enabled: {Path.GetFileName(path)} (image attachments can be analyzed locally)");
    }

    /// <summary>Before the model is freed: the projector refers to it.</summary>
    private void DropProjector()
    {
        try { _mtmd?.Dispose(); }
        catch (Exception ex) { _ = BackendLogService.LogErrorAsync("LocalChatEngine.MmprojUnload", ex); }
        _mtmd = null;
        ProjectorPath = string.Empty;
    }

    /// <summary>
    /// Hands the turn's pictures to the executor and returns the user turn with one "&lt;image&gt;" per picture and the
    /// note that names them in order.
    /// </summary>
    private string QueuePictures(InteractiveExecutor executor, LocalRequest request, string userText)
    {
        DropPictures(executor);
        if (_mtmd == null || request.Images.Count == 0)
            return userText;

        var names = new List<string>();
        foreach (ChatDocumentAttachment image in request.Images)
        {
            try
            {
                if (_mtmd.LoadMedia(Convert.FromBase64String(image.Base64Data)) is not { } embed)
                    continue;
                executor.Embeds.Add(embed);
                names.Add(image.Name);
                PicturesShown++;
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogEventAsync("LocalVisionEmbed", $"Failed:{image.Name}\n{ex.Message}");
            }
        }

        string note = AttachmentReferenceResolver.BuildVisionOrderNote(names);
        string text = note.Length == 0 ? userText : note + "\n\n" + userText;
        if (request.NoteUnseenImages && names.Count < request.Images.Count)
            text += "\n\n" + LocalVisionSupport.BuildUnavailableNote(request.Images.Count - names.Count);
        return LocalVisionSupport.PrependImageMarkers(text, names.Count);
    }

    private static void DropPictures(InteractiveExecutor executor)
    {
        foreach (var embed in executor.Embeds)
        {
            try { embed?.Dispose(); }
            catch { }
        }
        executor.Embeds.Clear();
    }

    /// <summary>
    /// One question about one picture, apart from the chat: what a step of @ComputerUse asks, with the screenshot as a
    /// data URL (null when the step needs none). The reasoning is returned too, for a model that only reasoned.
    /// </summary>
    internal async Task<(string Answer, string Reasoning)> AskWithPictureAsync(string systemPrompt, string userText, string? pictureDataUrl, CancellationToken token)
    {
        if (!IsLoaded)
            throw new InvalidOperationException("The local model is not loaded any more. Load it again, or choose another model.");
        ChatDocumentAttachment[] pictures = pictureDataUrl == null ? [] :
        [
            new ChatDocumentAttachment
            {
                Name = "computer-use-screenshot.jpg", Kind = "image", MimeType = "image/jpeg",
                Base64Data = pictureDataUrl[(pictureDataUrl.IndexOf(',') + 1)..],
            },
        ];
        int maxTokens = pictures.Length > 0 ? 1536 : 2048;
        List<string> antiPrompts = BuildLocalAntiPrompts(IsGemma4Model(ModelName), LocalModelCapabilityProfile.FromModel(ModelPath).IsSubOneB);
        InferenceParams parameters = IsQwen3Model(ModelPath)
            ? ModelInferenceProfiles.CreateQwen3InferenceParams(false, maxTokens, antiPrompts)
            : CreateGenericInferenceParams(maxTokens, antiPrompts, 0.2f, 0.05f);
        var request = new LocalRequest(ApplyThinkSwitch(systemPrompt, thinking: false), [], [], userText, userText, parameters, false, ContextTokens,
            new LocalChatSettings(systemPrompt, 0.2f, 0.05f))
        {
            Images = pictures,
            NoteUnseenImages = true,
        };
        var response = new StringBuilder();
        await GenerateRawAsync(request, response, new ChatMessage("assistant", string.Empty), keep: false, gemmaTokens: maxTokens, token).ConfigureAwait(false);
        EnsureGenerated(response);
        var (parsed, answer) = Separate(request, response.ToString());
        return (answer, parsed.HasThinking ? parsed.ThinkingContent : string.Empty);
    }
}
