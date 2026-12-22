#if DEV_SCRIPT
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Axiom.Desktop.Views;
using Malx_AI;

namespace Axiom.Desktop;

/// <summary>
/// Drives the app for a test run from the file in AXIOM_DEV_SCRIPT, one command per line, without mouse or keyboard.
/// Compiled only with -p:DevScript=true; never part of a build for users.
/// </summary>
internal static class DevScript
{
    private static CustomSkillWindow? _skillDialog;

    public static void Start(MainWindow window, IClassicDesktopStyleApplicationLifetime app)
    {
        if (Environment.GetEnvironmentVariable("AXIOM_DEV_SCRIPT") is not { Length: > 0 } file)
            return;
        // A test never reaches a search engine or OpenRouter.
        window.Session.Engine.SearchWeb = (_, _) => Task.FromResult("No web results were found.");
        window.Session.ModelHealth = _ => Task.FromResult(OpenRouterModelHealth.Unknown);
        window.Opened += async (_, _) =>
        {
            foreach (string line in await File.ReadAllLinesAsync(file))
            {
                string[] parts = line.Split(' ', 2);
                string argument = parts.Length > 1 ? parts[1] : string.Empty;
                try
                {
                    string? result = await RunAsync(window, parts[0], argument);
                    Say($"{DateTime.Now:HH:mm:ss.fff} {parts[0]} -> {result}");
                }
                catch (Exception ex)
                {
                    Say($"{parts[0]} FAILED {ex}");
                }
            }
            app.Shutdown();
        };
    }

    /// <summary>Also into a file: a Mac app that the system starts has no output to read.</summary>
    private static void Say(string line)
    {
        Console.WriteLine("DEV " + line);
        File.AppendAllText(Path.Combine(AppDataPaths.Root, "dev.log"), line + "\n");
    }

    private static async Task<string?> RunAsync(MainWindow window, string command, string argument)
    {
        switch (command)
        {
            case "ready":
                return await UntilAsync(() => window.Transcript?.IsReady == true, 20);
            case "server": // url model key
                string[] values = argument.Split(' ');
                return "works=" + await window.Session.SaveCustomEndpointAsync(values[0], values[1], values[2]) + " | " + window.Session.Platform.Secrets.Status;
            case "saveserver": // As "server", without waiting: a locked keyring may be asking for its password.
                string[] pending = argument.Split(' ');
                _ = window.Session.SaveCustomEndpointAsync(pending[0], pending[1], pending[2]);
                return "saving";
            case "haskey":
                return await UntilAsync(() => window.Session.ServerKey.Length > 0, 10);
            case "send":
                window.FindControl<TextBox>("Input")!.Text = argument;
                _ = window.SendAsync();
                return "sent";
            case "attach": // Paths, separated by spaces.
                await window.AttachFilesAsync(argument.Split(' '));
                return window.Session.Chats.Current.AttachedDocuments.Count + " files, tray " + window.FindControl<WrapPanel>("Tray")!.Children.Count;
            case "paste": // With the clipboard the test filled.
                window.FindControl<TextBox>("Input")!.Paste();
                return "pasting";
            case "action": // name index: a button under a message, by its place in the chat
                string[] action = argument.Split(' ');
                _ = window.RunMessageActionAsync(action[0], window.Session.Chats.Current.Messages[int.Parse(action[1])]);
                return $"{window.Session.Chats.Branches.Count} branches";
            case "branch":
                window.FindControl<ComboBox>("BranchBox")!.SelectedIndex = int.Parse(argument);
                return string.Join(" | ", window.Session.Chats.Branches.Select(branch => branch.Name)) + " -> " + window.Session.Chats.Current.Messages.Count + " messages";
            case "shortcut":
                return window.RunShortcut(Enum.Parse<AppShortcutAction>(argument)).ToString();
            case "search":
                window.FindControl<TextBox>("SearchBox")!.Text = argument;
                return argument;
            case "found": // Opens the first message found for the text.
                window.OpenFound((await window.Session.Chats.SearchAsync(argument, default)).First(result => result.MessageId != null));
                return window.Session.Chats.Current.Name;
            case "closewindows":
                foreach (Avalonia.Controls.Window owned in window.OwnedWindows.ToList())
                    owned.Close();
                return "closed";
            case "web": // on | off
                window.FindControl<ToggleButton>("WebButton")!.IsChecked = argument == "on";
                return argument;
            case "websearch": // What every web search returns from now on, so that a test never reaches a search engine.
                window.Session.Engine.SearchWeb = async (_, token) =>
                {
                    await Task.Delay(8000, token);
                    return "[[WEB SEARCH DATA]]\n" + argument + " https://example.com/source\n[[END WEB SEARCH DATA]]";
                };
                return argument;
            case "meter":
                return $"{window.FindControl<TextBlock>("ContextLabel")!.Text} | {window.FindControl<TextBlock>("SpeedTitle")!.Text} {window.FindControl<TextBlock>("SpeedValue")!.Text} | "
                    + (window.FindControl<Border>("ContextNotice")!.IsVisible ? window.FindControl<TextBlock>("ContextNoticeText")!.Text : "no notice");
            case "health": // uptime percentage for every model in the menu
                double uptime = double.Parse(argument, System.Globalization.CultureInfo.InvariantCulture);
                window.Session.ModelHealth = _ => Task.FromResult(new OpenRouterModelHealth(true, uptime, uptime, uptime, false, "TestProvider"));
                return argument;
            case "activity":
                return window.FindControl<TextBlock>("ActivityLine")!.Text ?? string.Empty;
            case "stop":
                window.StopReply();
                return "stopped";
            case "idle":
                return await UntilAsync(() => !window.IsReplying, 30);
            case "script":
                return await window.Transcript!.RunScriptAsync(argument);
            case "settings":
                window.ShowSettings(argument == "open");
                return argument;
            case "theme":
                AppTheme.Apply(argument);
                return AppTheme.Current.Id;
            case "menu": // Opens a menu, so that a picture can show it above the web view.
                window.FindControl<Button>(argument)!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return argument;
            case "new":
                window.Session.Chats.StartNew();
                return window.Session.Chats.Current.Id.ToString();
            case "next": // The script for the copy that an update starts.
                Environment.SetEnvironmentVariable("AXIOM_DEV_SCRIPT", argument);
                return argument;
            case "version":
                return window.AppUpdates.VersionText;
            case "update": // Waits for the offer, takes it, and waits for the end: closing, or a message.
                await UntilAsync(() => window.AppUpdates.IsBannerOpen, 15);
                Say($"offer: {window.AppUpdates.Title} | {window.AppUpdates.Detail.ReplaceLineEndings(" / ")} | {window.AppUpdates.Action}");
                if (argument == "look")
                    return "looked";
                window.RunUpdateAction();
                await UntilAsync(() => !window.AppUpdates.IsBusy, 90);
                return $"{window.AppUpdates.Title} | {window.AppUpdates.Detail}";
            case "status":
                return window.FindControl<TextBlock>("StatusText")!.Text + " | " + window.AppUpdates.Status;
            case "wait":
                await Task.Delay(int.Parse(argument));
                return argument;
            case "shot": // The test runner takes the picture of its virtual screen when it sees this file.
                await Task.Delay(700);
                await File.WriteAllTextAsync(argument + ".want", string.Empty);
                return await UntilAsync(() => !File.Exists(argument + ".want"), 15);
            case "canvasshow": // A file holding a reply: its artifact opens in the Canvas.
                window.ProjectCanvas.Show(ArtifactRenderService.DetectForNormalChat(await File.ReadAllTextAsync(argument)));
                await Task.Delay(2500);
                return CanvasState(window);
            case "canvas": // state | source | expand | close | a button of the header
                if (argument == "close")
                    window.ProjectCanvas.SetOpen(false);
                else if (argument != "state")
                    window.ProjectCanvas.GetVisualDescendants().OfType<Button>()
                        .First(button => argument == "source" ? button.Content as string == "Source" : Avalonia.Automation.AutomationProperties.GetName(button)?.Contains("canvas", StringComparison.OrdinalIgnoreCase) == true)
                        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(2500);
                return CanvasState(window);
            case "canvassave": // As Save..., to this path, without the file dialog.
                await window.ProjectCanvas.SaveToAsync(argument);
                return File.Exists(argument) ? $"{new FileInfo(argument).Length} bytes" : "not written";
            case "canvasjs":
                return await window.ProjectCanvas.View.Web!.InvokeScript(argument);
            case "replies":
                return string.Join(" || ", window.Session.Chats.Current.Messages.Select(m => $"{m.Role}: {m.RichRenderContent.ReplaceLineEndings(" ")}"));
            case "capability": // skills | plugins: opens the flyout.
                window.FindControl<Button>(argument == "plugins" ? "PluginsButton" : "SkillsButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(600);
                return argument;
            case "attachskill": // name: as its Attach button.
                AxiomSkillDefinition skill = window.Session.Engine.Skills!.Skills.First(found => found.Name == argument);
                window.Session.Engine.Skills.SetSkillAttached(skill.Id, true);
                return skill.Id + " attached";
            case "newskill": // delivery name: shows the dialog filled in, "create" sends it.
                string[] draft = argument.Split(' ', 2);
                var dialog = new CustomSkillWindow();
                dialog.Fill(draft[1], "Answer with one short page about the topic.", int.Parse(draft[0]));
                _ = window.CreateSkillAsync(dialog);
                _skillDialog = dialog;
                return "shown";
            case "create":
                await _skillDialog!.SubmitAsync();
                await Task.Delay(500);
                return string.Join(", ", window.Session.Engine.Skills!.Skills.Where(found => !found.IsBuiltIn).Select(found => found.Name + " " + found.DeliverableFormat));
            case "type": // Into the message box, with the caret after it.
                TextBox input = window.FindControl<TextBox>("Input")!;
                input.Focus();
                input.Text = argument;
                input.CaretIndex = argument.Length;
                await Task.Delay(300);
                return argument;
            case "key": // Sent to the message box.
                window.FindControl<TextBox>("Input")!.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Enum.Parse<Avalonia.Input.Key>(argument) });
                await Task.Delay(300);
                return window.FindControl<TextBox>("Input")!.Text ?? string.Empty;
            case "canvasraw": // mode file: a page straight into a Canvas web view, for the attack test.
                string[] raw = argument.Split(' ', 2);
                return await CanvasAttackAsync(window, raw[0], raw[1]);
            default:
                return "unknown command";
        }
    }

    private static string CanvasState(MainWindow window)
    {
        ProjectCanvasPanel canvas = window.ProjectCanvas;
        return $"open={canvas.IsOpen} width={canvas.Bounds.Width:F0} kind={canvas.Artifact.Kind} status={canvas.StatusLine} refusal={canvas.Refusal ?? "none"}";
    }

    /// <summary>AXIOM_DEV_ENGINE=gtk makes Linux use WebKitGTK although WPE WebKit is there.</summary>
    internal static void ChooseEngine(Avalonia.Controls.WebViewEnvironmentRequestedEventArgs e)
    {
        if (e is Avalonia.Platform.LinuxWpeWebViewEnvironmentRequestedEventArgs wpe && Environment.GetEnvironmentVariable("AXIOM_DEV_ENGINE") == "gtk")
#pragma warning disable CS0618 // Test builds only; the replacement is set on the control, not here.
            wpe.PreferWebKitGtkInstead = true;
#pragma warning restore CS0618
    }

    /// <summary>
    /// full = as the app shows a page; page = policy and sandbox without the engine's blocking; guard = the engine's
    /// blocking around the bare page; none = neither, to show that the attacks and the listener work.
    /// </summary>
    private static async Task<string> CanvasAttackAsync(MainWindow window, string mode, string file)
    {
        Environment.SetEnvironmentVariable("AXIOM_DEV_CANVAS_UNGUARDED", mode is "page" or "none" ? "1" : null);
        string source = await File.ReadAllTextAsync(file);
        var view = new CanvasView();
        var host = new Avalonia.Controls.Window { Width = 700, Height = 600, Content = view, Title = "canvas " + mode };
        host.Show();
        try
        {
            string page = mode is "full" or "page" ? Axiom.Core.Chat.CanvasPage.Build(source, AppContext.BaseDirectory, probe: false, "#FFFFFF") : source;
            if (await view.ShowAsync(page) is { } refusal)
                return "REFUSED " + refusal;
            int messages = 0;
            view.Web!.WebMessageReceived += (_, m) => Say($"APP MESSAGE from the canvas {++messages}: {m.Body}");
            string engine = view.Web.TryGetPlatformHandle()?.GetType().Name ?? "?";
            // The page reports when it has run through; a slow start only makes that later.
            string report = string.Empty;
            for (int i = 0; i < 90 && report.Length == 0; i++)
            {
                await Task.Delay(1000);
                report = CanvasView.Unquote(await view.Web.InvokeScript(Axiom.Core.Chat.CanvasPage.ReadProbeScript));
            }
            await Task.Delay(2000); // What the last moves may still send.
            if (report.Length == 0)
                foreach (string probe in new[] { "String(1+1)", "document.readyState+' '+location.href+' html='+document.documentElement.outerHTML.length+' probe='+typeof window.axiomProbe", "(document.getElementById('out')||{}).textContent||''" })
                {
                    string? answer = await view.Web.InvokeScript(probe);
                    Say($"diag {probe} => {(answer == null ? "null" : answer.Length > 600 ? answer[..600] : answer)}");
                }
            string picture = file + ".png";
            await File.WriteAllTextAsync(picture + ".want", string.Empty); // The test runner takes the picture.
            await UntilAsync(() => !File.Exists(picture + ".want"), 15);
            string address = CanvasView.Unquote(await view.Web.InvokeScript("location.href"));
            return $"engine={engine} address={address} windows={window.OwnedWindows.Count} messages={messages} report={report}";
        }
        finally
        {
            Environment.SetEnvironmentVariable("AXIOM_DEV_CANVAS_UNGUARDED", null);
            host.Close();
        }
    }

    private static async Task<string> UntilAsync(Func<bool> condition, int seconds)
    {
        for (int i = 0; i < seconds * 20; i++)
        {
            if (condition())
                return "ok";
            await Task.Delay(50);
        }
        return "TIMEOUT";
    }
}
#endif
