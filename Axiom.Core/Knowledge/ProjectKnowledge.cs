using System.Text;
using System.Text.RegularExpressions;
using Malx_AI;

namespace Axiom.Core.Knowledge;

/// <summary>Where the files of the open Workplace project are listed; whoever owns the session provides it.</summary>
public sealed record KnowledgeShelf(Func<string> ProjectId, Func<IReadOnlyList<WorkplaceDocumentDto>> Documents,
    Action<WorkplaceDocumentDto> Add, Action<WorkplaceDocumentDto> Remove, Action Saved);

/// <summary>
/// The Workplace project's knowledge base without its window: files are kept as copies of Axiom's own, indexed, and handed to the
/// model as cited passages. Follows the knowledge base parts of WorkplaceView.xaml.cs. Add, remove and clear are used from the
/// window's thread; the searches may come from a run's thread.
/// </summary>
public sealed class ProjectKnowledge(KnowledgeShelf shelf)
{
    private readonly DocumentRetriever _retriever = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _indexed = string.Empty;
    private bool _engaged;

    public IReadOnlyList<WorkplaceDocumentDto> Documents => shelf.Documents();
    public bool IsBusy { get; private set; }

    /// <summary>The files or the index changed.</summary>
    public event Action? Changed;

    /// <summary>Progress and problems, with the card role the Windows app gives them: system, warning or error.</summary>
    public event Action<string, string>? Notice;

    public string Summary
    {
        get
        {
            IReadOnlyList<WorkplaceDocumentDto> documents = Documents;
            if (documents.Count == 0)
                return "No project files yet. Add files or a folder to retain them with this chat.";
            return $"{documents.Count:N0} file(s) retained • {documents.Count(document => document.ChunkCount > 0):N0} indexed • "
                + $"{documents.Sum(document => Math.Max(0, document.FileSizeBytes)) / 1024d / 1024d:0.##} MB";
        }
    }

    public async Task AddAsync(IEnumerable<string> paths)
    {
        List<string> picked = paths.ToList();
        await _gate.WaitAsync();
        try
        {
            IsBusy = true;
            await IndexIfChangedAsync();
            IReadOnlyList<ProjectKnowledgeSourceFile> sources = await Task.Run(() => ProjectKnowledgeStorage.ExpandDroppedPaths(picked));
            if (sources.Count == 0)
            {
                Notice?.Invoke("warning", "No readable files were found in the selected item.");
                return;
            }
            Notice?.Invoke("system", $"Adding {sources.Count} file(s) to this project knowledge base...");
            string project = shelf.ProjectId();
            foreach (ProjectKnowledgeSourceFile source in sources)
                if (!await AddOneAsync(source, project))
                    return; // Another session is open now; these files are not for it.
            Notice?.Invoke("system", $"✓ Project knowledge base now contains {Documents.Count} file(s)");
            _indexed = Signature();
            shelf.Saved();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice?.Invoke("error", $"File processing failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            _gate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>False when the project changed meanwhile.</summary>
    private async Task<bool> AddOneAsync(ProjectKnowledgeSourceFile source, string project)
    {
        string stored;
        try
        {
            stored = await Task.Run(() => ProjectKnowledgeStorage.CopyIntoProjectAsync(project, source.SourcePath, source.RelativePath));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice?.Invoke("warning", $"Could not retain {Path.GetFileName(source.SourcePath)}: {ex.Message}");
            return true;
        }

        StringComparison same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Documents.Any(document => string.Equals(document.FilePath, stored, same)))
            return true;

        string name = Path.GetFileName(stored);
        string extension = Path.GetExtension(stored).TrimStart('.');
        var document = new WorkplaceDocumentDto
        {
            Id = Guid.NewGuid().ToString("N"), Name = name, FilePath = stored, OriginalPath = source.SourcePath,
            RelativePath = source.RelativePath.Length == 0 ? name : source.RelativePath,
            Type = extension.Length == 0 ? "FILE" : extension.ToUpperInvariant(), FileSizeBytes = new FileInfo(stored).Length, IndexStatus = "Stored"
        };
        await IndexAsync(document, announce: true);
        if (shelf.ProjectId() != project)
        {
            ProjectKnowledgeStorage.RemoveStoredFile(project, stored);
            return false;
        }
        shelf.Add(document);
        Changed?.Invoke();
        return true;
    }

    private async Task IndexAsync(WorkplaceDocumentDto document, bool announce)
    {
        // The retriever tells files apart without regard to case, so names that differ by case alone need a mark.
        string key = document.RetrievalKey.Length > 0 ? document.RetrievalKey
            : (document.RelativePath.Length > 0 ? document.RelativePath.Replace('\\', '/') : document.Name);
        var taken = Documents.TakeWhile(other => other.Id != document.Id).Select(other => other.RetrievalKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string unique = key;
        for (int number = 2; taken.Contains(unique); number++)
            unique = $"{key} ({number})";
        document.RetrievalKey = unique;
        document.ChunkCount = 0;
        string size = $"{document.FileSizeBytes / 1024d:N0} KB";
        try
        {
            ChatDocumentAttachment read = (await Task.Run(() => ChatAttachmentImportService.ImportAsync(document.FilePath))).Attachment;
            document.MimeType = read.MimeType;
            document.IsImage = read.IsImage;
            document.Base64Data = read.IsImage ? read.Base64Data : string.Empty;
            if (read.IsImage)
            {
                document.Type = "IMAGE";
                document.IndexStatus = "Vision attachment";
                document.Info = $"Vision attachment • {size}";
                if (announce)
                    Notice?.Invoke("system", $"Image retained for Builder vision: {document.RelativePath}");
                return;
            }
            string text = read.Content ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                document.IndexStatus = "Stored (no extractable text)";
                document.Info = $"Retained • {size} • no text extractor";
                if (announce)
                    Notice?.Invoke("warning", $"{document.RelativePath} was retained, but has no extractable text to retrieve.");
                return;
            }
            List<DocumentChunk> chunks = await Task.Run(() =>
            {
                List<DocumentChunk> made = DocumentChunker.ChunkDocument(unique, text);
                _retriever.AddChunks(made);
                return made;
            });
            if (chunks.Count == 0)
            {
                document.IndexStatus = "Stored (no indexable text)";
                document.Info = $"Retained • {size} • no indexable text";
                return;
            }
            document.ChunkCount = chunks.Count;
            document.IndexStatus = "Indexed";
            document.Info = $"Indexed • {chunks.Count} chunks • {text.Length:N0} chars • ~{chunks.Sum(chunk => chunk.TokenCount):N0} tokens";
            if (announce)
                Notice?.Invoke("system", $"✓ {document.RelativePath} indexed ({chunks.Count} chunks)");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Still kept with the project; the list says that its text cannot be read.
            document.IndexStatus = "Stored (metadata only)";
            string why = Regex.Replace(ex.Message, @"\s+", " ").Trim();
            document.Info = $"Retained • {size} • {(why.Length <= 80 ? why : why[..80].TrimEnd() + "…")}";
            if (announce)
                Notice?.Invoke("warning", $"{document.RelativePath} was retained as a binary attachment; its contents cannot be indexed yet.");
        }
    }

    public async Task RemoveAsync(WorkplaceDocumentDto document)
    {
        await _gate.WaitAsync();
        try
        {
            shelf.Remove(document);
            ProjectKnowledgeStorage.RemoveStoredFile(shelf.ProjectId(), document.FilePath);
            _engaged &= Documents.Count > 0;
            shelf.Saved();
            Notice?.Invoke("system", $"Removed {(document.RelativePath.Length > 0 ? document.RelativePath : document.Name)} from this project knowledge base.");
            await IndexIfChangedAsync();
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    public async Task ClearAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (WorkplaceDocumentDto document in Documents.ToList())
                shelf.Remove(document);
            ProjectKnowledgeStorage.RemoveProject(shelf.ProjectId());
            _retriever.ClearChunks();
            _indexed = Signature();
            _engaged = false;
            shelf.Saved();
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>Indexes what a restored or switched session lists. Cheap when nothing changed.</summary>
    public async Task RefreshAsync()
    {
        await _gate.WaitAsync();
        try { await IndexIfChangedAsync(); }
        finally { _gate.Release(); }
    }

    private string Signature() => shelf.ProjectId() + "|" + string.Join("|", Documents.Select(document => document.Id + document.FilePath));

    private async Task IndexIfChangedAsync()
    {
        if (Signature() == _indexed)
            return;
        string project = shelf.ProjectId();
        _retriever.ClearChunks();
        foreach (WorkplaceDocumentDto document in Documents)
            document.RetrievalKey = string.Empty;
        foreach (WorkplaceDocumentDto document in Documents.ToList())
        {
            if (shelf.ProjectId() != project)
                return; // Another session is open now; its own change starts this again.
            // Sessions from before the knowledge base get a copy of their own now.
            if (!ProjectKnowledgeStorage.IsStoredWithinProject(project, document.FilePath) && File.Exists(document.FilePath))
            {
                string original = document.FilePath;
                try
                {
                    document.FilePath = await ProjectKnowledgeStorage.CopyIntoProjectAsync(project, original,
                        document.RelativePath.Length > 0 ? document.RelativePath : document.Name);
                    if (document.OriginalPath.Length == 0)
                        document.OriginalPath = original;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _ = BackendLogService.LogErrorAsync("Knowledge.Copy", ex);
                }
            }
            if (!File.Exists(document.FilePath))
            {
                document.ChunkCount = 0;
                document.IndexStatus = "File unavailable";
                document.Info = "Retained metadata, but the stored file is unavailable.";
                continue;
            }
            document.FileSizeBytes = new FileInfo(document.FilePath).Length;
            await IndexAsync(document, announce: false);
        }
        if (shelf.ProjectId() != project)
            return;
        _indexed = Signature();
        shelf.Saved();
        Changed?.Invoke();
    }

    // ── What the model gets ─────────────────────────────────────────────

    /// <summary>The evidence budget for a model with this much room for its input, in tokens.</summary>
    public static int TokenBudget(int contextTokens) => contextTokens switch
    {
        <= 3072 => 420,
        <= 4096 => 600,
        <= 8192 => 1100,
        <= 16384 => 2200,
        _ => Math.Clamp((int)(contextTokens * 0.24), 3000, 7000)
    };

    /// <summary>
    /// The cited passages that go with a message, or empty when the request has nothing to do with the files (Windows does this
    /// for its runs without Agent Access).
    /// </summary>
    public async Task<string> PacketForAsync(string request, int contextTokens)
    {
        await _gate.WaitAsync();
        try
        {
            await IndexIfChangedAsync();
            IReadOnlyList<WorkplaceDocumentDto> documents = Documents;
            if (!documents.Any(document => !document.IsImage))
                return string.Empty;
            bool wanted = AsksForDocuments(request, documents);
            _engaged |= wanted;
            int budget = TokenBudget(contextTokens);
            List<DocumentChunk> chunks = await Task.Run(() => _retriever.RetrieveRelevantChunks(request, Math.Max(1, budget / 250), allowFallback: wanted));
            _engaged |= chunks.Count > 0;
            return chunks.Count == 0 ? string.Empty : Packet(chunks, budget);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The search_project_knowledge tool: cited passages, or empty when nothing matches.</summary>
    public string SearchForTool(string query, int contextTokens)
    {
        if (!_gate.Wait(0))
            return "Project knowledge is still indexing. Continue from the cited passages already supplied to this turn.";
        try
        {
            if (Signature() != _indexed)
                return "Project knowledge is still indexing. Continue from the cited passages already supplied to this turn.";
            int budget = Math.Max(600, TokenBudget(contextTokens) / 2);
            List<DocumentChunk> chunks = _retriever.RetrieveRelevantChunks(query, Math.Max(1, budget / 250), allowFallback: false);
            return chunks.Count == 0 ? string.Empty : Packet(chunks, budget);
        }
        finally
        {
            _gate.Release();
        }
    }

    // The Windows ShouldUseDocumentContext. Once a turn worked with the files, later ones keep them.
    private bool AsksForDocuments(string request, IReadOnlyList<WorkplaceDocumentDto> documents)
    {
        string text = request.ToLowerInvariant();
        return _engaged
            || new[] { "document", "pdf", "file", "attached", "uploaded", "from the text", "in the file", "summarize", "summarise", "key points", "analyze", "analyse", "extract", "review" }
                .Any(text.Contains)
            || documents.Select(document => Path.GetFileNameWithoutExtension(document.Name).ToLowerInvariant())
                .Any(stem => !string.IsNullOrWhiteSpace(stem) && text.Contains(stem, StringComparison.Ordinal));
    }

    internal static string Packet(List<DocumentChunk> chunks, int tokenBudget)
    {
        var packet = new StringBuilder();
        int used = 0;
        for (int i = 0; i < chunks.Count && used < tokenBudget; i++)
        {
            DocumentChunk chunk = chunks[i];
            string content = chunk.Content;
            int tokens = Math.Max(1, chunk.TokenCount), left = tokenBudget - used;
            if (tokens > left)
            {
                int allowed = Math.Max(240, left * 4);
                if (content.Length > allowed)
                    content = content[..allowed].TrimEnd() + "\n[passage clipped to the context budget]";
                tokens = left;
            }
            packet.AppendLine($"[Source {i + 1} | {chunk.FileName} | passage {chunk.ChunkId + 1}]");
            packet.AppendLine(content);
            packet.AppendLine();
            used += tokens;
        }
        return packet.ToString();
    }
}
