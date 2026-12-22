using System.Text;
using LLama.Common;
using LLama.Sampling;
using Malx_AI;
using static Malx_AI.LocalChatPrompting;

namespace Axiom.Core.Local;

public sealed partial class LocalChatEngine
{
    /// <summary>The loaded model's context window.</summary>
    public int ContextTokens => (int)(_params?.ContextSize ?? (uint)GetDefaultContextForModel(ModelPath));

    /// <summary>One reply for the Workplace agent: its own instructions and transcript, nothing from the chat.</summary>
    internal async Task<string> CompleteAsync(string systemPrompt, string userText, int maxTokens, float temperature, ModelSampling? sampling, CancellationToken token)
    {
        if (!IsLoaded)
            throw new InvalidOperationException("The local model is not loaded any more. Load it again, or choose another model.");
        List<string> antiPrompts = BuildLocalAntiPrompts(IsGemma4Model(ModelName), LocalModelCapabilityProfile.FromModel(ModelPath).IsSubOneB);
        // The same order as the Windows app: a reviewed setting for this model, then its family, then the general one.
        InferenceParams parameters = sampling != null
            ? new InferenceParams
            {
                MaxTokens = maxTokens,
                AntiPrompts = antiPrompts,
                SamplingPipeline = new DefaultSamplingPipeline
                {
                    Temperature = (float)sampling.Temperature,
                    TopP = (float)(sampling.TopP ?? 0.95),
                    TopK = sampling.TopK ?? 40,
                    MinP = (float)(sampling.MinP ?? 0.05),
                    RepeatPenalty = (float)(sampling.RepeatPenalty ?? 1.05),
                    PresencePenalty = (float)(sampling.PresencePenalty ?? 0.0)
                }
            }
            : IsQwen3Model(ModelPath)
                ? ModelInferenceProfiles.CreateQwen3InferenceParams(LocalModelCapabilityProfile.IsLikelyReasoningModel(ModelPath), maxTokens, antiPrompts)
                : CreateGenericInferenceParams(maxTokens, antiPrompts, temperature, 0.05f);
        var settings = new LocalChatSettings(systemPrompt, temperature, 0.05f);
        var request = new LocalRequest(ApplyThinkSwitch(systemPrompt, thinking: false), [], [], userText, userText, parameters, false, ContextTokens, settings);
        // The reply goes to the agent, not to a chat, so its live text has nowhere to show.
        var response = new StringBuilder();
        await GenerateRawAsync(request, response, new ChatMessage("assistant", string.Empty), keep: false, gemmaTokens: 2048, token).ConfigureAwait(false);
        EnsureGenerated(response);
        var (_, answer) = Separate(request, response.ToString());
        return answer;
    }
}
