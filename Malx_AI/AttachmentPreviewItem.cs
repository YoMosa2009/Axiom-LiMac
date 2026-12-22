using System;
using System.IO;

namespace Malx_AI
{
    /// <summary>One staged attachment as the preview tray needs to draw it.</summary>
    public sealed class AttachmentPreviewItem
    {
        /// <summary>1-based position among every file attached to the chat — the number the
        /// model counts with, so the badge and "the 2nd attached file" always agree.</summary>
        public int Number { get; init; }
        public string Name { get; init; } = string.Empty;
        public string KindLabel { get; init; } = string.Empty;
        public string SizeLabel { get; init; } = string.Empty;
        public bool IsImage { get; init; }
        public string? Base64Data { get; init; }
        public string? FilePath { get; init; }
        /// <summary>"image 2 of 3" / "file 1 of 2" — how the user can refer to this one.</summary>
        public string PositionLabel { get; init; } = string.Empty;
        public int TotalCount { get; init; }

        public string BuildTooltip()
        {
            string size = string.IsNullOrWhiteSpace(SizeLabel) ? string.Empty : $", {SizeLabel}";
            string phrase = IsImage ? "attached image" : "attached file";
            string ordinal = OrdinalPhrase(GetKindPosition(PositionLabel));
            string hint = string.IsNullOrEmpty(ordinal)
                ? string.Empty
                : $"\nRefer to it as \"the {ordinal} {phrase}\".";

            return $"{Name} — {KindLabel}{size}"
                + $"\nAttachment {Number} of {Math.Max(Number, TotalCount)}"
                + (string.IsNullOrWhiteSpace(PositionLabel) ? string.Empty : $" · {PositionLabel}")
                + hint;
        }

        // "image 2 of 3" -> 2
        private static int GetKindPosition(string positionLabel)
        {
            if (string.IsNullOrWhiteSpace(positionLabel))
                return 0;

            string[] parts = positionLabel.Split(' ');
            return parts.Length >= 2 && int.TryParse(parts[1], out int position) ? position : 0;
        }

        private static string OrdinalPhrase(int position) => position switch
        {
            1 => "first",
            2 => "second",
            3 => "third",
            4 => "fourth",
            5 => "fifth",
            6 => "sixth",
            7 => "seventh",
            8 => "eighth",
            9 => "ninth",
            10 => "tenth",
            > 10 => position + Suffix(position),
            _ => string.Empty
        };

        private static string Suffix(int value) => (value % 100) switch
        {
            11 or 12 or 13 => "th",
            _ => (value % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" }
        };

        public string GetGlyph()
        {
            if (IsImage)
                return "\U0001F5BC";

            return GetExtensionLabel() switch
            {
                "PDF" => "\U0001F4D5",
                "DOCX" or "DOC" or "ODT" or "RTF" => "\U0001F4C4",
                "XLSX" or "XLS" or "ODS" or "CSV" or "TSV" => "\U0001F4CA",
                "PPTX" or "PPT" or "ODP" => "\U0001F4FD",
                "EPUB" => "\U0001F4DA",
                "IPYNB" => "\U0001F4D3",
                "MD" or "TXT" => "\U0001F4DD",
                _ => "\U0001F4CE"
            };
        }

        public string GetExtensionLabel()
        {
            string extension = Path.GetExtension(Name ?? string.Empty).TrimStart('.');
            return extension.Length is > 0 and <= 5 ? extension.ToUpperInvariant() : string.Empty;
        }
    }
}
