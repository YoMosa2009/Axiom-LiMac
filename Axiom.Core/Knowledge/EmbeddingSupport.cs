using Axiom.Core.Local;

namespace Malx_AI
{
    public sealed partial class LocalSemanticEmbeddingService
    {
        static partial void BeforeLoad(ref string? blocked)
        {
            if (!VulkanLibraries.ProcessorCanRunModels)
                blocked = "Semantic embeddings need a processor with AVX on Linux; retrieval uses keyword ranking.";
            else
                NativeBackendInit.Configure(); // Before any other LLamaSharp type, as for chat models.
        }
    }
}
