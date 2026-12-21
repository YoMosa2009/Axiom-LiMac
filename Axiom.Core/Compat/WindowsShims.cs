using Axiom.Core.Platform;

// A few shared files (ChatMessage and others) were written against WPF and use a handful of its types. These stand-ins
// have the same names and behaviour for exactly those members, so the files compile here unchanged and the Windows app
// needs no edits. Add a member only when a linked file needs it.

namespace System.Windows
{
    internal sealed class Application
    {
        private static readonly Application Instance = new();

        /// <summary>Null until the app registers its UI thread, as in a WPF process without an Application.</summary>
        public static Application? Current => UiThread.IsRegistered ? Instance : null;

        public Threading.Dispatcher Dispatcher { get; } = new();
    }
}

namespace System.Windows.Threading
{
    internal sealed class Dispatcher
    {
        public bool CheckAccess() => UiThread.CheckAccess();
        public void Invoke(Action action) => UiThread.Invoke(action);
    }

    internal sealed class DispatcherTimer
    {
        private IDisposable? _running;

        public TimeSpan Interval { get; set; }
        public bool IsEnabled => _running != null;
        public event EventHandler? Tick;

        public void Start() => _running ??= UiThread.StartTimer(Interval, () => Tick?.Invoke(this, EventArgs.Empty));

        public void Stop()
        {
            _running?.Dispose();
            _running = null;
        }
    }
}

namespace System.Windows.Media
{
    /// <summary>A decoded picture. The desktop app supplies the real type through <see cref="ImageSources"/>.</summary>
    public sealed class ImageSource(object image)
    {
        public object Image { get; } = image;
    }

    public static class ImageSources
    {
        /// <summary>Loads a file path or data: URL at a maximum width; returns null when it cannot be read.</summary>
        public static Func<string, int, object?>? Loader { get; set; }
    }
}

namespace Malx_AI
{
    /// <summary>The one member of the Workplace message model that ChatMessage uses.</summary>
    internal static class WorkplaceChatMessage
    {
        internal static IReadOnlyList<System.Windows.Media.ImageSource> LoadImageSources(IEnumerable<string>? sources, int decodePixelWidth = 320)
        {
            var images = new List<System.Windows.Media.ImageSource>();
            foreach (string source in sources ?? [])
            {
                if (System.Windows.Media.ImageSources.Loader?.Invoke(source, decodePixelWidth) is object image)
                    images.Add(new System.Windows.Media.ImageSource(image));
            }
            return images;
        }
    }
}

namespace Malx_AI
{
    /// <summary>
    /// Embedding search needs the local model runtime, which is not ported yet (PORTING.md 3.10). Retrieval then uses
    /// its keyword ranking, as it does on Windows when no embedding model is installed.
    /// </summary>
    internal sealed class LocalSemanticEmbeddingService
    {
        public static LocalSemanticEmbeddingService Shared { get; } = new();
        public bool IsAvailable => false;
        public bool TryGetSimilarity(string left, string right, out double similarity) { similarity = 0; return false; }
        public void PrewarmInBackground(IEnumerable<string> texts) { }
    }
}
