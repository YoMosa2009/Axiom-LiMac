using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using static Malx_AI.CloudChatPrompts;

namespace Malx_AI
{
    /// <summary>What the model is told about the files attached to a chat. Used by the Windows app and by the Linux and macOS app.</summary>
    public static class ChatDocumentContext
    {
        public const string AttachedDocumentRequiredReferenceInstruction = "The user has attached one or more files. The relevant attached-file text is included below between the [[DOCUMENT CONTEXT]] markers — it is ALREADY provided to you here. Never ask the user to attach, upload, paste, or share the file: you can read it right now. Base your answer on this content.";
        public const string NormalChatAttachmentDialogFilter = "Supported files (documents;spreadsheets;presentations;e-books;notebooks;code;images)|*.pdf;*.txt;*.md;*.markdown;*.json;*.jsonc;*.xml;*.yaml;*.yml;*.toml;*.csv;*.tsv;*.xlsx;*.docx;*.pptx;*.odt;*.ods;*.odp;*.epub;*.ipynb;*.rtf;*.log;*.ini;*.config;*.cs;*.js;*.ts;*.jsx;*.tsx;*.html;*.htm;*.css;*.sql;*.py;*.java;*.cpp;*.c;*.h;*.go;*.rs;*.rb;*.php;*.ps1;*.bat;*.sh;*.tex;*.srt;*.vtt;*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|Documents (*.pdf;*.docx;*.pptx;*.odt;*.odp;*.epub;*.rtf;*.txt;*.md)|*.pdf;*.docx;*.pptx;*.odt;*.odp;*.epub;*.rtf;*.txt;*.md;*.markdown|Spreadsheets and data (*.xlsx;*.ods;*.csv;*.tsv;*.json;*.ipynb)|*.xlsx;*.ods;*.csv;*.tsv;*.json;*.ipynb|Images (*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|All files (*.*)|*.*";
        public const int MaxCloudVisionImagesPerTurn = 4;

        public static bool ContainsDocumentFollowUpCue(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string lower = text.ToLowerInvariant();
            string[] followUpCues =
            [
                "that document", "that file", "those documents", "those files", "the attachment", "attached file",
                "attached document", "continue", "go on", "expand", "elaborate", "more on that", "what about that"
            ];

            return followUpCues.Any(lower.Contains);
        }

        public static int AddChatDocumentChunksToRetriever(DocumentRetriever retriever, IEnumerable<ChatDocumentAttachment>? documents)
        {
            if (retriever == null || documents == null)
                return 0;

            int chunkCount = 0;
            foreach (var doc in documents)
            {
                // Images only carry a placeholder summary — indexing it pollutes retrieval.
                if (doc == null || !doc.HasTextContent || doc.IsImage)
                    continue;

                List<DocumentChunk> chunks = DocumentChunker.ChunkDocument(doc.Name, doc.Content);
                if (chunks.Count > 0)
                {
                    retriever.AddChunks(chunks);
                    chunkCount += chunks.Count;
                }
            }

            return chunkCount;
        }

        public static DocumentRetriever BuildChatDocumentRetriever(IEnumerable<ChatDocumentAttachment> documents)
        {
            var retriever = new DocumentRetriever();
            AddChatDocumentChunksToRetriever(retriever, documents);
            return retriever;
        }

        public static string GetAttachmentKindLabel(ChatDocumentAttachment doc)
        {
            if (doc.IsImage)
                return "image";

            string extension = Path.GetExtension(doc.Name ?? string.Empty).ToLowerInvariant();
            return extension switch
            {
                ".pdf" => "PDF document",
                ".docx" or ".odt" or ".rtf" => "word-processing document",
                ".xlsx" or ".ods" or ".csv" or ".tsv" => "spreadsheet",
                ".pptx" or ".odp" => "presentation",
                ".epub" => "e-book",
                ".ipynb" => "Jupyter notebook",
                ".md" or ".markdown" or ".txt" => "text document",
                _ => "text/code file"
            };
        }

        public static string FormatAttachmentSize(long bytes)
        {
            if (bytes >= 1024 * 1024)
                return $"{bytes / (1024.0 * 1024.0):F1} MB";
            if (bytes >= 1024)
                return $"{bytes / 1024.0:F0} KB";
            return $"{Math.Max(0, bytes)} B";
        }

        public static IReadOnlyList<AttachmentReferenceEntry> BuildChatAttachmentIndex(
            IReadOnlyList<ChatDocumentAttachment>? documents)
            => AttachmentReferenceResolver.BuildIndex(
                (documents ?? []).Select(doc => (doc.Name, doc.IsImage, GetAttachmentKindLabel(doc))));

        public static bool ShouldUseDocumentContext(string query, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments)
        {
            // Any non-empty query with documents attached should be able to see them.
            return chatDocuments is { Count: > 0 } && !string.IsNullOrWhiteSpace(query);
        }

        public static bool ShouldInjectPersistentDocumentContext(string currentUserMessage, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments, IReadOnlyList<ChatMessage> chatMessages)
        {
            if (chatDocuments == null || chatDocuments.Count == 0)
                return false;

            // When documents are attached, ANY real user message should be answered with the
            // document in context — the user attached the file precisely to discuss it. The old
            // gate required >=2 words or an explicit doc cue, which silently dropped the document
            // for short prompts like "summarize", "explain", or "review"; the model then truthfully
            // replied that it could not read the attached file (the core "can't read the file"
            // complaint). The per-turn document budget already bounds how much is injected, so
            // injecting whenever the turn has any content is safe and correct.
            if (!string.IsNullOrWhiteSpace(currentUserMessage))
                return true;

            if (ShouldUseDocumentContext(currentUserMessage, chatDocuments)
                || MentionsAttachedDocumentName(currentUserMessage, chatDocuments)
                || ContainsDocumentFollowUpCue(currentUserMessage))
            {
                return true;
            }

            return chatMessages
                .TakeLast(8)
                .Any(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                    && (ShouldUseDocumentContext(m.Content, chatDocuments)
                        || MentionsAttachedDocumentName(m.Content, chatDocuments)
                        || ContainsDocumentFollowUpCue(m.Content)));
        }

        public static string BuildDocumentRetrievalQuery(string currentUserMessage, IReadOnlyList<ChatMessage> chatMessages, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(currentUserMessage))
                parts.Add(currentUserMessage.Trim());

            // Include recent user messages regardless of doc-cue for richer retrieval context
            foreach (string prior in chatMessages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Content))
                .Select(m => m.Content.Trim())
                .Reverse()
                .Where(text => !string.Equals(text, currentUserMessage?.Trim(), StringComparison.Ordinal))
                .Take(3))
            {
                parts.Add(prior);
            }

            // Add document name stems as additional keyword hints
            foreach (var doc in (chatDocuments ?? []).Take(4))
            {
                string stem = Path.GetFileNameWithoutExtension(doc.Name);
                if (!string.IsNullOrWhiteSpace(stem) && stem.Length >= 3)
                    parts.Add(stem);
            }

            return string.Join("\n", parts.Distinct(StringComparer.Ordinal));
        }

        public static string BuildPersistentDocumentContextBlock(string currentUserMessage, bool isCloudMode, IReadOnlyList<ChatDocumentAttachment> chatDocuments, IReadOnlyList<ChatMessage> chatMessages, int contextSize)
        {
            int attachedCount = chatDocuments?.Count ?? 0;
            bool hasTextDocs = chatDocuments?.Any(doc => doc.HasTextContent && !doc.IsImage) ?? false;
            if (!hasTextDocs || !ShouldInjectPersistentDocumentContext(currentUserMessage, chatDocuments, chatMessages))
            {
                if (attachedCount > 0)
                {
                    // Documents are attached but nothing will be injected — log why, because
                    // the model will answer "please provide the document" and the cause
                    // (failed text extraction vs. injection gate) is invisible otherwise.
                    _ = BackendLogService.LogEventAsync(
                        "DocumentContextInjection",
                        $"Injected:false\nAttachedDocs:{attachedCount}\nDocsWithText:{chatDocuments?.Count(d => d.HasTextContent && !d.IsImage) ?? 0}\nReason:{(hasTextDocs ? "GateRejected" : "NoExtractedText")}\nPrompt:{currentUserMessage}");
                }

                return string.Empty;
            }

            // Cloud: routed models expose ~131k-token windows, so documents get a generous
            // fixed budget (~15k tokens) — most attachments inject whole instead of chunked.
            // Local: the budget must leave room for generation and system/history, but the old
            // flat 2,048-token reserve starved documents on small context windows (a 3k-ctx
            // model floored at 1,500 chars — barely a paragraph). The reserve now scales with
            // the window (ComputeLocalMaxGenerationTokens), and the inference MaxTokens uses the
            // SAME value, so the budget and the actual decode stay consistent and never overflow.
            int generationReserve = ComputeLocalMaxGenerationTokens(contextSize, documentAttached: true);
            int sysHistReserve = Math.Clamp(contextSize / 8, 256, 1100);
            int localUsableTokens = Math.Max(700, contextSize - generationReserve - sysHistReserve);
            // The cap scales with the window: the old flat 16,000-char ceiling wasted most
            // of an 8k+ context, forcing chunk retrieval where the whole file would fit.
            int maxChars = isCloudMode
                ? 60000
                : Math.Clamp(localUsableTokens * 3, 1800, 48000);

            var textDocuments = chatDocuments.Where(doc => doc.HasTextContent && !doc.IsImage).ToList();

            // When every attached document fits in the budget, inject them whole — retrieval
            // can only lose information, and "read/analyze this file" needs the full text.
            int fullInjectionSize = textDocuments.Sum(doc => doc.Content.Length + doc.Name.Length + 32);
            if (fullInjectionSize <= maxChars)
            {
                var fullBuilder = new StringBuilder();
                fullBuilder.AppendLine();
                fullBuilder.AppendLine("[[DOCUMENT CONTEXT]]");
                foreach (ChatDocumentAttachment doc in textDocuments)
                {
                    fullBuilder.AppendLine($"=== {doc.Name} (complete) ===");
                    fullBuilder.AppendLine(doc.Content.Trim());
                }
                fullBuilder.AppendLine("[[END DOCUMENT CONTEXT]]");
                string fullBlock = fullBuilder.ToString();
                _ = BackendLogService.LogEventAsync(
                    "DocumentContextInjection",
                    $"Injected:true\nMode:FullDocuments\nDocs:{textDocuments.Count}\nChars:{fullBlock.Length}\nBudgetChars:{maxChars}\nCtx:{contextSize}\nCloud:{isCloudMode}");
                return fullBlock;
            }

            string query = BuildDocumentRetrievalQuery(currentUserMessage, chatMessages, chatDocuments);
            DocumentRetriever turnRetriever = BuildChatDocumentRetriever(textDocuments);
            // The char budget above is the hard limit; the chunk cap just bounds retrieval
            // work, so let larger windows pull more chunks instead of clipping at 10.
            int maxChunks = isCloudMode
                ? 24
                : Math.Clamp(turnRetriever.CalculateMaxChunksForContext(contextSize), 2, 16);
            // allowFallback: documents are attached and the turn warrants document context, so
            // always provide at least representative chunks — an empty result makes the model
            // claim the file is unreadable.
            List<DocumentChunk> relevantChunks = turnRetriever.RetrieveRelevantChunks(query, maxChunks, allowFallback: true)
                .GroupBy(chunk => $"{chunk.FileName}:{chunk.ChunkId}")
                .Select(group => group.First())
                .ToList();

            if (relevantChunks.Count == 0)
            {
                _ = BackendLogService.LogEventAsync(
                    "DocumentContextInjection",
                    $"Injected:false\nAttachedDocs:{attachedCount}\nReason:RetrievalReturnedNoChunks\nPrompt:{currentUserMessage}");
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.AppendLine();
            builder.AppendLine("[[DOCUMENT CONTEXT]]");

            int charsUsed = 0;
            foreach (DocumentChunk chunk in relevantChunks)
            {
                string entry = $"=== {chunk.FileName} | chunk {chunk.ChunkId + 1} ===\n{chunk.Content.Trim()}\n";
                if (charsUsed + entry.Length > maxChars)
                {
                    int remaining = maxChars - charsUsed;
                    if (remaining > 160)
                    {
                        string truncated = entry[..Math.Min(entry.Length, remaining)].TrimEnd();
                        builder.AppendLine(truncated);
                        builder.AppendLine("[...truncated to preserve context budget]");
                    }
                    break;
                }

                builder.Append(entry);
                charsUsed += entry.Length;
            }

            builder.AppendLine("[[END DOCUMENT CONTEXT]]");
            string chunkBlock = builder.ToString();
            _ = BackendLogService.LogEventAsync(
                "DocumentContextInjection",
                $"Injected:true\nMode:RetrievedChunks\nChunks:{relevantChunks.Count}\nChars:{chunkBlock.Length}\nBudgetChars:{maxChars}\nCtx:{contextSize}\nCloud:{isCloudMode}");
            return chunkBlock;
        }

        public static bool MentionsAttachedDocumentName(string? message, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments)
        {
            if (string.IsNullOrWhiteSpace(message) || chatDocuments == null || chatDocuments.Count == 0)
                return false;

            string normalized = message.Trim();
            return chatDocuments.Any(doc =>
            {
                if (string.IsNullOrWhiteSpace(doc?.Name))
                    return false;

                string fileName = Path.GetFileNameWithoutExtension(doc.Name)?.Trim() ?? string.Empty;
                if (fileName.Length >= 3 && normalized.Contains(fileName, StringComparison.OrdinalIgnoreCase))
                    return true;

                return normalized.Contains(doc.Name.Trim(), StringComparison.OrdinalIgnoreCase);
            });
        }

        public static string AppendAttachedDocumentContextToSystemPrompt(string systemPrompt, string documentContext)
        {
            if (string.IsNullOrWhiteSpace(documentContext))
                return systemPrompt;

            return AppendSystemInstruction(
                systemPrompt,
                AttachedDocumentRequiredReferenceInstruction + "\n\n" + documentContext);
        }

        public static string BuildAttachmentKindSummary(IReadOnlyList<ChatDocumentAttachment> chatDocuments)
        {
            if (chatDocuments.Count == 0)
                return string.Empty;

            int textCount = chatDocuments.Count(doc => !doc.IsImage);
            int imageCount = chatDocuments.Count(doc => doc.IsImage);
            var parts = new List<string>();
            if (textCount > 0)
                parts.Add(textCount == 1 ? "1 text/file document" : $"{textCount} text/file documents");
            if (imageCount > 0)
                parts.Add(imageCount == 1 ? "1 image" : $"{imageCount} images");

            return string.Join(" and ", parts);
        }

        public static string BuildAttachedDocumentMemoryBlock(IReadOnlyList<ChatDocumentAttachment> chatDocuments, string? currentUserMessage, bool imagesAreVisible)
        {
            if (chatDocuments.Count == 0)
                return string.Empty;

            // Compact per-document manifest. Always injected while documents are attached, so the
            // model can identify every file (name, type, size) even when the full content does not
            // fit the current turn's document budget. Entries are numbered in attach order because
            // the user refers to them by position ("the 3rd attached image").
            IReadOnlyList<AttachmentReferenceEntry> index = BuildChatAttachmentIndex(chatDocuments);
            var builder = new StringBuilder();
            builder.Append("[ATTACHED DOCUMENT MEMORY] The following files are attached to this chat and remain persistent conversation context for follow-up questions:");
            for (int i = 0; i < chatDocuments.Count && i < Math.Min(12, index.Count); i++)
            {
                ChatDocumentAttachment doc = chatDocuments[i];
                AttachmentReferenceEntry entry = index[i];
                builder.Append("\n- ").Append(entry.Number).Append(". ").Append(doc.Name)
                    .Append(" (").Append(entry.KindLabel)
                    .Append(", ").Append(entry.PositionLabel)
                    .Append(", ").Append(FormatAttachmentSize(doc.FileSizeBytes));
                if (!doc.IsImage && doc.HasTextContent)
                    builder.Append($", ~{Math.Max(1, doc.Content.Length / 6):N0} words");
                builder.Append(')');
            }

            if (chatDocuments.Count > 12)
                builder.Append($"\n- ... plus {chatDocuments.Count - 12} more attached files");

            builder.Append("\nIf document excerpts are provided for the current turn, use them directly instead of saying the files are unavailable.");

            bool hasImages = chatDocuments.Any(doc => doc.IsImage && !string.IsNullOrWhiteSpace(doc.Base64Data));
            if (imagesAreVisible)
                builder.Append(" Image attachments are provided to you directly in this chat — analyze them when relevant.");
            else if (hasImages)
                builder.Append(" Image attachments cannot be analyzed by the current model (no vision support); only their file names are known to you. Say so if asked about image content.");

            builder.Append("\nThe numbering above is authoritative: \"the first attached image\" is the first image in that list, \"attachment 2\" is number 2, and so on. Never renumber or reorder them.");

            // Positional references are resolved here rather than left to the model, so a tiny
            // local model maps "the 3rd attached image" to the same file a large cloud model does.
            string resolution = AttachmentReferenceResolver.BuildResolutionBlock(currentUserMessage, index);
            if (!string.IsNullOrEmpty(resolution))
                builder.Append("\n\n").Append(resolution);

            return builder.ToString();
        }

        /// <summary>
        /// How many tokens to reserve for the model's reply on the LOCAL path. On a small
        /// context window (common when a big model is squeezed onto limited VRAM) a fixed
        /// 2,048-token reserve leaves almost nothing for an attached document — the document
        /// budget then collapses to its floor and the model sees only a sliver of the file.
        /// When a document is attached we deliberately trade some reply headroom for document
        /// room: a "summarize this file" answer is short, but it must actually see the file.
        /// This is the single source of truth shared by the document budget, the inference
        /// MaxTokens, and the prompt fit-guards so all three agree.
        /// </summary>
        public static int ComputeLocalMaxGenerationTokens(int contextSize, bool documentAttached)
        {
            if (contextSize >= 8192)
                return 2048;
            if (contextSize >= 6144)
                return documentAttached ? 1536 : 2048;
            if (contextSize >= 4096)
                return documentAttached ? 1024 : 1536;
            return documentAttached ? 768 : 1024;
        }

        /// <summary>
        /// The images sent with this turn, kept in attach order. Order matters: the user says
        /// "the 2nd attached image", so image 2 in the payload must be the second image attached,
        /// not the second-newest. When more images are attached than one turn allows, the most
        /// recent ones are kept — still in attach order.
        /// </summary>
        public static List<ChatDocumentAttachment> SelectVisionAttachments(IReadOnlyList<ChatDocumentAttachment> chatDocuments, bool supportsImages)
        {
            if (!supportsImages)
                return new List<ChatDocumentAttachment>();

            List<ChatDocumentAttachment> images = (chatDocuments ?? [])
                .Where(doc => doc.IsImage && !string.IsNullOrWhiteSpace(doc.Base64Data) && !string.IsNullOrWhiteSpace(doc.MimeType))
                .ToList();

            return images.Count <= MaxCloudVisionImagesPerTurn
                ? images
                : images.Skip(images.Count - MaxCloudVisionImagesPerTurn).ToList();
        }

        public static List<string> BuildImageDataUrls(IReadOnlyList<ChatDocumentAttachment> images)
            => images
                .Select(doc => $"data:{doc.MimeType};base64,{doc.Base64Data}")
                .ToList();
    }
}
