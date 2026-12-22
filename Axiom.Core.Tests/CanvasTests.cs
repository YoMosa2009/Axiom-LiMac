using System.Collections.ObjectModel;
using Axiom.Core.Chat;
using Malx_AI;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

public sealed class CanvasTests
{
    private sealed class Pane : ICanvasPane
    {
        public ArtifactRenderInfo Artifact { get; private set; } = ArtifactRenderInfo.None(string.Empty);
        public (double Width, double Height, double ExpandedWidth) PageSize => (420, 700, 1000);
        public string Status { get; private set; } = string.Empty;
        public void Show(ArtifactRenderInfo artifact) => Artifact = artifact;
        public void SetStatus(string text) => Status = text;
    }

    [Fact]
    public void AProjectPageBringsItsOwnFilesAndNothingFromElsewhere()
    {
        string root = Directory.CreateTempSubdirectory("axiom-page-").FullName;
        try
        {
            string page = Directory.CreateDirectory(Path.Combine(root, "page")).FullName;
            foreach (string folder in new[] { "js", "css", "img", ".git" })
                Directory.CreateDirectory(Path.Combine(page, folder));
            void Put(string name, string text) => File.WriteAllText(Path.Combine(page, name), text);
            Put("js/app.js", "var s = '</script>'; load('img/t.png');");
            Put("js/main.mjs", "import * as THREE from 'three'; import { b } from './b.mjs'; export const a = 1;");
            Put("js/b.mjs", "import { a } from './main.mjs'; export const b = 'IN-B';");
            Put("css/look.css", "body { background: url(../img/t.png) } @import 'more.css';");
            Put("css/more.css", "p { color: red }");
            Put("img/t.png", "PNG");
            Put(".git/config.txt", "HIDDEN");
            File.WriteAllText(Path.Combine(root, "outside.txt"), "OUTSIDE");
            const string html = """
                <!DOCTYPE html><html><head><link rel="stylesheet" href="css/look.css?v=1"></head><body>
                <a href="img/t.png">link</a><img alt="x > y" src=img/t.png><!-- <img src="img/t.png"> -->
                <script src="js/app.js" defer></script><script type="module" src="./js/main.mjs"></script>
                <script>fetch('../outside.txt'); fetch('.git/config.txt'); fetch("/etc/hostname.txt");</script></body></html>
                """;

            string result = CanvasProjectFiles.Inline(html, page);

            static string Data(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
            Assert.Contains("<img alt=\"x > y\" src=\"data:image/png;base64," + Data("PNG"), result);
            Assert.Contains("<a href=\"img/t.png\">", result);
            Assert.Contains("<!-- <img src=\"img/t.png\"> -->", result);
            Assert.Contains("defer src=\"data:text/javascript", result);
            Assert.Contains("\"img/t.png\":\"data:image/png", result); // for the script that loads it
            Assert.Contains("\"axiom-file/js/b.mjs\":\"data:text/javascript", result);
            Assert.Contains("import \"three\";", result); // so that the library step sees it
            Assert.DoesNotContain(Data("OUTSIDE"), result);
            Assert.DoesNotContain(Data("HIDDEN"), result);
            string css = System.Text.RegularExpressions.Regex.Match(result, "data:text/css;charset=utf-8;base64,([A-Za-z0-9+/=]+)").Groups[1].Value;
            Assert.Contains("url(\"data:image/png", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(css)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string Page(string script) =>
        "```html\n<!DOCTYPE html>\n<html><head><title>Test</title></head><body><h1>Test</h1><p>Some words on the page.</p><script>" + script + "</script></body></html>\n```";

    /// <summary>A page written straight into the reply, which is the form that is checked while it runs.</summary>
    private static string Unfenced(string script) => Page(script).Replace("```html\n", string.Empty).Replace("\n```", string.Empty);

    private static (CloudChatEngine Engine, Pane Pane, ObservableCollection<ChatMessage> Messages) Setup(FakeChatServer server, string question)
    {
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 32768);
        var pane = new Pane();
        var engine = new CloudChatEngine(service) { ModelId = OpenRouterChatService.CustomEndpointModelId, Canvas = pane };
        return (engine, pane, [new ChatMessage("user", question)]);
    }

    [Fact]
    public async Task ACanvasTurnOpensItsPageAndLeavesTheTalkInTheChat()
    {
        using var server = new FakeChatServer(new Reply(["Here is the page.\n\n" + Page("1;")]));
        (CloudChatEngine engine, Pane pane, var messages) = Setup(server, "@ProjectCanvas make a page");

        await engine.SendAsync(messages, [], default);

        // As on Windows, a fenced block counts as a file the model wrote, so its kind is Document; it renders as a page.
        Assert.True(pane.Artifact.SupportsPreview);
        Assert.Contains("<h1>Test</h1>", pane.Artifact.RenderSource);
        Assert.True(messages[^1].HasCanvasArtifact);
        Assert.DoesNotContain("<script>", messages[^1].CanvasReplyText);
        Assert.Contains("<script>", messages[^1].Content);
        var sent = server.Requests[0].GetProperty("messages");
        string asked = sent[sent.GetArrayLength() - 1].GetProperty("content").ToString();
        Assert.Contains("[PROJECT CANVAS SIZE]", asked);
        Assert.Contains("[PROJECT CANVAS MODE]", asked);
    }

    [Fact]
    public async Task AFollowUpCarriesTheOpenArtifactsSource()
    {
        using var server = new FakeChatServer(new Reply([Page("1;")]), new Reply([Page("2;")]));
        (CloudChatEngine engine, Pane pane, var messages) = Setup(server, "@ProjectCanvas make a page");
        await engine.SendAsync(messages, [], default);
        messages.Add(new ChatMessage("user", "Fix the button in it"));

        await engine.SendAsync(messages, [], default);

        var sent = server.Requests[1].GetProperty("messages");
        Assert.Contains("[CURRENT PROJECT CANVAS ARTIFACT]", sent[sent.GetArrayLength() - 1].GetProperty("content").ToString());
        Assert.Contains("2;", pane.Artifact.RawSource);
    }

    [Fact]
    public async Task APageThatFailsItsCheckIsFixedOnceBeforeItIsShown()
    {
        using var server = new FakeChatServer(new Reply([Page("1;").Replace("<head>", "<head><style>")]), new Reply([Page("2;")]));
        (CloudChatEngine engine, Pane pane, var messages) = Setup(server, "@ProjectCanvas make a page");
        var said = new List<string>();
        engine.Status += said.Add;

        await engine.SendAsync(messages, [], default);

        Assert.Equal(2, server.Requests.Count);
        Assert.DoesNotContain("<style>", pane.Artifact.RawSource);
        Assert.Contains("Checking the result: fixing one problem before showing it", said);
    }

    [Fact]
    public async Task APageThatFailsWhenItRunsIsFixedOnlyOnce()
    {
        using var server = new FakeChatServer(new Reply([Unfenced("missing();")]), new Reply([Page("document.title = 'fixed';")]));
        (CloudChatEngine engine, Pane pane, var messages) = Setup(server, "@ProjectCanvas make a page");
        await engine.SendAsync(messages, [], default);
        const string probe = "{\"errors\":[\"ReferenceError: missing is not defined\"],\"overflow\":0,\"text\":30,\"media\":0}";

        Assert.True(await engine.HandleCanvasProbeAsync(pane.Artifact, probe));
        Assert.Contains("fixed", pane.Artifact.RawSource);
        Assert.Contains("fixed", messages[^1].Content);
        Assert.False(await engine.HandleCanvasProbeAsync(pane.Artifact, probe));
        Assert.Equal(2, server.Requests.Count);
        Assert.Contains("·", pane.Status);
    }

    [Fact]
    public async Task AnOrdinaryQuestionStaysInTheChat()
    {
        using var server = new FakeChatServer(new Reply(["Four."]));
        (CloudChatEngine engine, Pane pane, var messages) = Setup(server, "What is two and two?");

        await engine.SendAsync(messages, [], default);

        Assert.Equal(ArtifactKind.None, pane.Artifact.Kind);
        Assert.False(messages[^1].HasCanvasArtifact);
    }

    [Fact]
    public void TheCanvasPageNamesNoNetworkSourceAndKeepsTheArtifactInASandbox()
    {
        string page = CanvasPage.Build("<html><head></head><body><p title=\"a&b\">x</p></body></html>", AppContext.BaseDirectory, probe: false, "#000000");

        Assert.DoesNotContain("http:", CanvasPage.Policy);
        Assert.DoesNotContain("https:", CanvasPage.Policy);
        Assert.Contains("default-src 'none'", CanvasPage.Policy);
        Assert.Contains("frame-src 'none'", CanvasPage.Policy);
        Assert.Contains("sandbox=\"allow-scripts\"", page);
        Assert.DoesNotContain("allow-same-origin", page);
        // The artifact cannot leave the attribute it is written into.
        Assert.Contains("title=&quot;a&amp;b&quot;", page);
    }

    [Fact]
    public void ClassicScriptsGoByDataAddressSoThatTheirErrorsHaveAMessage()
    {
        string page = CanvasPage.Build("<html><head></head><body><!-- <script>kept()</script> --><svg><script>inSvg()</script></svg>"
            + "<script type=\"x-shader/x-fragment\">void main(){}</script><script type=\"module\">asModule()</script>"
            + "<script defer type=\"text/javascript\">mine()</script></body></html>", AppContext.BaseDirectory, probe: false, "#000000");

        Assert.DoesNotContain("mine()", page);
        Assert.DoesNotContain("defer", page);
        Assert.Contains("base64," + Convert.ToBase64String("mine()"u8), page);
        foreach (string kept in new[] { "kept()", "inSvg()", "void main(){}", "asModule()" })
            Assert.Contains(kept, page);
    }

    [Fact]
    public void LibraryAddressesAreAnsweredFromTheBundledFiles()
    {
        string folder = TestSetup.NewFolder();
        void Write(string path, string text)
        {
            string full = Path.Combine(folder, "Assets", "vendor", "three", path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        Write("r160/build/three.module.js", "export const REVISION = '160';");
        Write("r160/examples/jsm/controls/OrbitControls.js", "import { REVISION } from 'three';\nexport class OrbitControls {}");
        Write("r128/build/three.min.js", "window.THREE = { s: '</script>' };");

        string page = CanvasLibraries.Inline(
            "<html><head><script type=\"importmap\">{\"imports\":{\"three\":\"https://unpkg.com/three@0.160.0/build/three.module.js\",\"three/addons/\":\"https://unpkg.com/three@0.160.0/examples/jsm/\"}}</script></head><body>"
            + "<script src=\"https://cdnjs.cloudflare.com/ajax/libs/three.js/r128/three.min.js\"></script>"
            + "<script type=\"module\">import * as THREE from 'three'; import { OrbitControls } from 'three/addons/controls/OrbitControls.js';</script></body></html>", folder);

        Assert.DoesNotContain("unpkg.com", page);
        Assert.DoesNotContain("cdnjs", page);
        Assert.Contains("window.THREE = { s: '<\\/script>' };", page);
        Assert.Contains("data:text/javascript;base64,", page);
        Assert.Contains("\"three/addons/controls/OrbitControls.js\":\"data:text/javascript", page);
    }

    [Fact]
    public void AnAddressOutsideTheBundleIsLeftToBeBlocked()
    {
        const string page = "<script src=\"https://example.com/x.js\"></script>";

        Assert.Equal(page, CanvasLibraries.Inline(page, TestSetup.NewFolder()));
    }

    [Fact]
    public void ThePrintPagesPolicyStandsBeforeAnythingThePageChose()
    {
        // The snapshot is the page's own word: a head it only seems to have must not swallow the policy.
        string page = CanvasPage.BuildPrintPage("<html><!-- <head> --><script>alert(1)</script></html>");

        Assert.StartsWith("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none';", page);
        Assert.DoesNotContain("script-src", page);
    }
}
