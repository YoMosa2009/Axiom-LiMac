using System.Diagnostics;
using Axiom.Core.Knowledge;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class KnowledgeTests
{
    private sealed class Project
    {
        public string Id = Guid.NewGuid().ToString("N");
        public readonly List<WorkplaceDocumentDto> Documents = [];
        public readonly List<string> Notices = [];
        public readonly string Folder = TestSetup.NewFolder();
        public readonly ProjectKnowledge Knowledge;

        public Project()
        {
            Knowledge = New();
        }

        public ProjectKnowledge New()
        {
            var knowledge = new ProjectKnowledge(new KnowledgeShelf(() => Id, () => Documents.ToList(), Documents.Add, document => Documents.Remove(document), () => { }));
            knowledge.Notice += (role, text) => Notices.Add($"{role}: {text}");
            return knowledge;
        }

        public string Write(string relative, string text)
        {
            string path = Path.Combine(Folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
    }

    [Fact]
    public async Task AddedFilesAreCopiedIndexedAndCited()
    {
        var project = new Project();
        project.Write("notes/harbour.md", "The harbour master keeps the lighthouse key in the blue drawer.");
        project.Write("other.txt", "Bread rises when the yeast is warm.");

        await project.Knowledge.AddAsync([project.Folder]);

        Assert.Equal(2, project.Documents.Count);
        Assert.All(project.Documents, document =>
        {
            Assert.True(ProjectKnowledgeStorage.IsStoredWithinProject(project.Id, document.FilePath));
            Assert.Equal("Indexed", document.IndexStatus);
            Assert.StartsWith("Indexed • 1 chunks • ", document.Info);
        });
        Assert.Contains(project.Notices, notice => notice.EndsWith("now contains 2 file(s)"));
        Assert.StartsWith("2 file(s) retained • 2 indexed • ", project.Knowledge.Summary);

        string found = project.Knowledge.SearchForTool("lighthouse key", 8192);
        Assert.Contains("harbour.md | passage 1]", found);
        Assert.StartsWith("[Source 1 | ", found);
        Assert.Contains("lighthouse", found.Split("[Source 2")[0]);

        // Adding the same file again keeps one.
        await project.Knowledge.AddAsync([project.Folder]);
        Assert.Equal(2, project.Documents.Count);
    }

    [Fact]
    public async Task ARestoredSessionIsIndexedAgainAndRemovedFilesAreForgotten()
    {
        var project = new Project();
        await project.Knowledge.AddAsync([project.Write("a.txt", "The otter sleeps in the reed bed.")]);
        ProjectKnowledge restored = project.New();

        string packet = await restored.PacketForAsync("where does the otter sleep", 8192);
        Assert.Contains("[Source 1 | a.txt | passage 1]", packet);

        string stored = project.Documents[0].FilePath;
        await restored.RemoveAsync(project.Documents[0]);
        Assert.Empty(project.Documents);
        Assert.False(File.Exists(stored));
        Assert.Equal(string.Empty, restored.SearchForTool("otter", 8192));
    }

    [Fact]
    public async Task AMissingStoredFileIsSaidAndClearingRemovesEverything()
    {
        var project = new Project();
        await project.Knowledge.AddAsync([project.Write("a.txt", "alpha"), project.Write("b.txt", "beta")]);
        File.Delete(project.Documents[0].FilePath);
        ProjectKnowledge restored = project.New();
        await restored.RefreshAsync();
        Assert.Equal("File unavailable", project.Documents[0].IndexStatus);

        string left = project.Documents[1].FilePath;
        await restored.ClearAsync();
        Assert.Empty(project.Documents);
        Assert.False(File.Exists(left));
    }

    [Fact]
    public async Task FilesWithoutTextAreKeptAndAnEmptyChoiceIsSaid()
    {
        var project = new Project();
        await project.Knowledge.AddAsync([project.Write("blank.txt", "   ")]);
        Assert.Equal(0, project.Documents.Single().ChunkCount);
        Assert.StartsWith("Retained • ", project.Documents.Single().Info);

        await project.Knowledge.AddAsync([Path.Combine(project.Folder, "nothing-here")]);
        Assert.Contains(project.Notices, notice => notice == "warning: No readable files were found in the selected item.");
    }

    [Fact]
    public async Task NamesThatDifferByCaseAloneStayTwoFiles()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "the disk may not tell the two names apart");
        var project = new Project();
        project.Write("Readme.txt", "walrus");
        project.Write("readme.txt", "narwhal");
        await project.Knowledge.AddAsync([project.Folder]);

        Assert.Equal(2, project.Documents.Count);
        Assert.Equal(2, project.Documents.Select(document => document.RetrievalKey.ToLowerInvariant()).Distinct().Count());
        Assert.Contains("walrus", project.Knowledge.SearchForTool("walrus", 8192));
        Assert.Contains("narwhal", project.Knowledge.SearchForTool("narwhal", 8192));
    }

    [Fact]
    public void LinksDoNotLeadOutOfTheChosenFolder()
    {
        var project = new Project();
        string outside = TestSetup.NewFolder();
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "outside");
        string inner = project.Write("inner/kept.txt", "inside");
        LinkFolder(Path.Combine(project.Folder, "way-out"), outside);
        LinkFolder(Path.Combine(project.Folder, "inner", "circle"), project.Folder);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(project.Folder, "file-out"), Path.Combine(outside, "secret.txt"));
            // Looks as if it stays inside; the linked folder on the way takes it out.
            File.CreateSymbolicLink(Path.Combine(project.Folder, "file-round"), "way-out/secret.txt");
            File.CreateSymbolicLink(Path.Combine(project.Folder, "file-in"), inner);
            File.CreateSymbolicLink(Path.Combine(project.Folder, "loop"), "loop");
        }

        List<string> names;
        try
        {
            names = ProjectKnowledgeStorage.ExpandDroppedPaths([project.Folder]).Select(file => file.RelativePath.Replace('\\', '/').Split('/', 2)[1]).ToList();
        }
        finally
        {
            // Other tests walk the data folder; a link in a circle must not stay in it.
            Directory.Delete(Path.Combine(project.Folder, "inner", "circle"));
            Directory.Delete(Path.Combine(project.Folder, "way-out"));
        }

        Assert.Equal(OperatingSystem.IsWindows() ? ["inner/kept.txt"] : new[] { "file-in", "inner/kept.txt" }, names);
    }

    // A junction on Windows, which needs no extra rights.
    private static void LinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true, CreateNoWindow = true })!;
        mklink.WaitForExit();
        Assert.Equal(0, mklink.ExitCode);
    }

    [Fact]
    public void TheBudgetFollowsTheModelAndClipsAPassage()
    {
        Assert.Equal([420, 600, 1100, 2200, 4800, 7000], new[] { 2048, 4096, 8192, 16384, 20000, 100000 }.Select(ProjectKnowledge.TokenBudget));
        var chunk = new DocumentChunk { FileName = "big.txt", ChunkId = 2, Content = new string('x', 4000), TokenCount = 1000 };

        string packet = ProjectKnowledge.Packet([chunk, chunk], 100);

        Assert.Contains("[Source 1 | big.txt | passage 3]", packet);
        Assert.Contains("[passage clipped to the context budget]", packet);
        Assert.DoesNotContain("[Source 2", packet);
    }

    [Fact]
    public async Task TheEmbeddingModelRanksByMeaning()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AXIOM_EMBEDDING_MODEL")), "set AXIOM_EMBEDDING_MODEL to an embedding GGUF");
        LocalSemanticEmbeddingService embeddings = LocalSemanticEmbeddingService.Shared;
        Assert.True(embeddings.IsAvailable, embeddings.Status);
        Assert.True(embeddings.TryGetSimilarity("how do I reset my password", "steps to recover account login credentials", out double near));
        Assert.True(embeddings.TryGetSimilarity("how do I reset my password", "the whale migrates north in spring", out double far));
        Assert.True(near > far + 0.1, $"{near} against {far}");
    }
}
