using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Malx_AI
{
    /// <summary>What only the Windows app draws a card with: its documents, pictures and brushes.</summary>
    public sealed partial class WorkplaceChatMessage
    {
        internal static IReadOnlyList<ImageSource> LoadImageSources(IEnumerable<string>? sources, int decodePixelWidth = 320)
        {
            if (sources == null)
                return Array.Empty<ImageSource>();

            var list = new List<ImageSource>();
            foreach (string raw in sources)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                try
                {
                    if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        int comma = raw.IndexOf(',');
                        if (comma >= 0 && comma + 1 < raw.Length)
                        {
                            byte[] bytes = Convert.FromBase64String(raw[(comma + 1)..]);
                            using var ms = new MemoryStream(bytes);
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.StreamSource = ms;
                            bmp.DecodePixelWidth = decodePixelWidth;
                            bmp.EndInit();
                            bmp.Freeze();
                            list.Add(bmp);
                        }
                    }
                    else if (File.Exists(raw))
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.UriSource = new Uri(raw, UriKind.Absolute);
                        bmp.DecodePixelWidth = decodePixelWidth;
                        bmp.EndInit();
                        bmp.Freeze();
                        list.Add(bmp);
                    }
                }
                catch
                {
                    // Skip unreadable image paths gracefully.
                }
            }
            return list;
        }

        partial void OnContentChanged()
        {
            OnPropertyChanged(nameof(FormattedDocument));
            OnPropertyChanged(nameof(ExecutionStepsDocument));
            OnPropertyChanged(nameof(ExecutionStepsView));
        }

        // NEVER cache this document. WPF allows a FlowDocument to be hosted by exactly ONE
        // FlowDocumentScrollViewer; the council re-adds streaming cards (and "Show earlier
        // messages" re-materializes containers), so a cached instance gets claimed by a second
        // viewer and throws "Document belongs to another FlowDocumentScrollViewer already" on
        // every refresh. A fresh instance per read gives each viewer its own document. Reads
        // happen once per PropertyChanged, which is already throttled during streaming.
        /// <summary>
        /// A finished run's steps: the summary line, closed, opening to a row per step. A new
        /// control per read, for the same reason as the documents below.
        /// </summary>
        public System.Windows.UIElement? ExecutionStepsView => ExecutionSummary.Count == 0
            ? null
            : new AgentActivityView(ExecutionStepLines, AgentActivityView.DonePrefix + AgentActivityView.StableHash(ExecutionSummary.Steps), openByDefault: false);
        public FlowDocument ExecutionStepsDocument => WorkplaceMarkdownDocumentFactory.Create(
            // The steps in the expander read as muted one-liners, like the live card.
            AgentCardMarkup.Activity(ExecutionSummary.Steps.Split('\n')
                .Select(line => line.TrimStart().StartsWith("- ", StringComparison.Ordinal) ? line.TrimStart()[2..] : line)));
        public FlowDocument FormattedDocument => WorkplaceMarkdownDocumentFactory.Create(
            Role is "assistant" or "agent" or "builder"
                ? PersonaMemoryService.Shared.Presentation.Apply(ExecutionSummary.Body)
                : ExecutionSummary.Body);

        // Brushes are shared, frozen singletons: the old per-access `new SolidColorBrush(...)`
        // allocated a fresh brush every time a card rendered or its bindings refreshed, which is
        // constant churn while a role streams. Frozen brushes are also safely shareable across
        // the UI. Backgrounds are warm-tinted to sit naturally on the app's notebook theme
        // instead of the old cool blue-gray tints.
        private static SolidColorBrush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static readonly SolidColorBrush UserCardBrush = Frozen(0x24, 0x22, 0x1E);
        private static readonly SolidColorBrush ArchitectCardBrush = Frozen(0x1E, 0x1D, 0x26);
        private static readonly SolidColorBrush BuilderCardBrush = Frozen(0x1B, 0x21, 0x1C);
        private static readonly SolidColorBrush CriticCardBrush = Frozen(0x25, 0x20, 0x18);
        private static readonly SolidColorBrush ErrorCardBrush = Frozen(0x26, 0x1A, 0x19);
        private static readonly SolidColorBrush SandboxCardBrush = Frozen(0x19, 0x20, 0x22);
        private static readonly SolidColorBrush MemoryCardBrush = Frozen(0x20, 0x1D, 0x26);
        private static readonly SolidColorBrush SystemCardBrush = Frozen(0x21, 0x1F, 0x1D);

        private static readonly SolidColorBrush UserAccentBrush = Frozen(0xC2, 0xC0, 0xB6);
        private static readonly SolidColorBrush ArchitectAccentBrush = Frozen(0x8B, 0x8D, 0xF5);
        private static readonly SolidColorBrush BuilderAccentBrush = Frozen(0x34, 0xD1, 0x78);
        private static readonly SolidColorBrush CriticAccentBrush = Frozen(0xF5, 0xA6, 0x23);
        private static readonly SolidColorBrush ErrorAccentBrush = Frozen(0xFF, 0x5C, 0x5C);
        private static readonly SolidColorBrush SandboxAccentBrush = Frozen(0x22, 0xB8, 0xCE);
        private static readonly SolidColorBrush WarningAccentBrush = Frozen(0xF9, 0x73, 0x16);
        private static readonly SolidColorBrush MemoryAccentBrush = Frozen(0xA7, 0x8B, 0xFA);
        private static readonly SolidColorBrush SystemAccentBrush = Frozen(0x8A, 0x82, 0x79);

        public SolidColorBrush CardBackground => Role switch
        {
            "user" => UserCardBrush,
            "agent" => BuilderCardBrush,
            "architect" => ArchitectCardBrush,
            "builder" => BuilderCardBrush,
            "critic" or "critic-final" => CriticCardBrush,
            "error" => ErrorCardBrush,
            "sandbox" => SandboxCardBrush,
            "warning" => CriticCardBrush,
            "notice" => CriticCardBrush,
            "memory" => MemoryCardBrush,
            _ => SystemCardBrush
        };

        public SolidColorBrush AccentBrush => Role switch
        {
            "user" => UserAccentBrush,
            "agent" => BuilderAccentBrush,
            "architect" => ArchitectAccentBrush,
            "builder" => BuilderAccentBrush,
            "critic" or "critic-final" => CriticAccentBrush,
            "error" => ErrorAccentBrush,
            "sandbox" => SandboxAccentBrush,
            "warning" => WarningAccentBrush,
            "notice" => WarningAccentBrush,
            "memory" => MemoryAccentBrush,
            _ => SystemAccentBrush
        };
    }
}
