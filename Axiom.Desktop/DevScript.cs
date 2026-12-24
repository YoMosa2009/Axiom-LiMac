#if DEV_SCRIPT
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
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
    private static ScreenshotViewerWindow? _viewer;

    public static void Start(MainWindow window, IClassicDesktopStyleApplicationLifetime app)
    {
        if (Environment.GetEnvironmentVariable("AXIOM_DEV_SCRIPT") is not { Length: > 0 } file)
            return;
        // A test never reaches a search engine or OpenRouter.
        window.Session.Engine.SearchWeb = (_, _) => Task.FromResult("No web results were found.");
        window.Session.ModelHealth = _ => Task.FromResult(OpenRouterModelHealth.Unknown);
        // Feedback goes nowhere real: to the test's own server, or to a closed port.
        FeedbackDelivery.Web3FormsEndpoint = Environment.GetEnvironmentVariable("AXIOM_FEEDBACK_ENDPOINT") ?? "http://127.0.0.1:9/";
        window.OnceOpened(async () =>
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
        });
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
            case "connectors": // url: a fake Google, GitHub and Todoist, and a browser that follows their redirect.
                Malx_AI.Mcp.McpHttp.TestServer = new Uri(argument);
                Malx_AI.Mcp.McpHttp.OpenBrowser = url => _ = Task.Run(async () =>
                {
                    using var browser = new HttpClient(Malx_AI.Mcp.McpHttp.CreateHandler());
                    await browser.GetAsync(url);
                });
                return argument;
            case "server": // url model key
                string[] values = argument.Split(' ');
                return "works=" + await window.Session.SaveCustomEndpointAsync(values[0], values[1], values[2]) + " | " + window.Session.Platform.Secrets.Status;
            case "saveserver": // As "server", without waiting: a locked keyring may be asking for its password.
                string[] pending = argument.Split(' ');
                _ = window.Session.SaveCustomEndpointAsync(pending[0], pending[1], pending[2]);
                return "saving";
            case "haskey":
                return await UntilAsync(() => window.Session.ServerKey.Length > 0, 10);
            case "mic": // Switches voice typing on or off, as the button does.
                var mic = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("MicButton")!;
                mic.IsChecked = mic.IsChecked != true;
                return $"on={mic.IsChecked}";
            case "send":
                window.FindControl<TextBox>("Input")!.Text = argument;
                _ = window.SendAsync();
                return "sent";
            case "attach": // Paths, separated by spaces.
                await window.AttachFilesAsync(argument.Split(' '));
                return window.Session.Chats.Current.AttachedDocuments.Count + " files, tray " + window.FindControl<WrapPanel>("Tray")!.Children.Count;
            case "paste": // With the clipboard the test filled.
                window.FindControl<TextBox>("Input")!.Paste();
                await Task.Delay(1500);
                return window.FindControl<TextBox>("Input")!.Text ?? string.Empty;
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
            case "row": // list index what: rename | pin | menu, for a row of ChatList or WorkplaceList, counted from 0.
                await Task.Delay(400); // a list that has just changed is not laid out yet
                string[] ask = argument.Split(' ');
                Button more = window.FindControl<StackPanel>(ask[0])!.GetVisualDescendants().OfType<Button>().Where(button => ToolTip.GetTip(button) as string == "More actions").ElementAt(int.Parse(ask[1]));
                if (ask[2] == "menu")
                    more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                else if (ask[2] == "pin")
                    window.Session.Chats.SetPinned(window.Session.Chats.List(DateTime.Now)[int.Parse(ask[1])].Entry.Id, true);
                else
                    _ = window.RenameAsync(window.Session.Chats.List(DateTime.Now)[int.Parse(ask[1])].Entry);
                await Task.Delay(500);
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
                    + (window.FindControl<Border>("ContextNotice")!.IsVisible ? window.FindControl<TextBlock>("ContextNoticeText")!.Text : "no notice")
                    + (window.FindControl<StackPanel>("CompactionMeter")!.IsVisible ? " | " + window.FindControl<TextBlock>("CompactionLabel")!.Text : string.Empty);
            case "health": // uptime percentage for every model in the menu
                double uptime = double.Parse(argument, System.Globalization.CultureInfo.InvariantCulture);
                window.Session.ModelHealth = _ => Task.FromResult(new OpenRouterModelHealth(true, uptime, uptime, uptime, false, "TestProvider"));
                return argument;
            case "activity":
                return window.FindControl<TextBlock>("ActivityLine")!.Text ?? string.Empty;
            case "import": // Loads a model file, as the file picker would.
                await window.LoadLocalModelAsync(argument);
                return $"loaded={window.Session.Local.IsLoaded} name={window.Session.Local.ModelName}";
            case "unload":
                await window.UnloadLocalModelAsync();
                return $"loaded={window.Session.Local.IsLoaded}";
            case "last": // The newest message.
                var newest = window.Session.Chats.Current.Messages.LastOrDefault();
                return newest == null ? "none" : $"{newest.Role} [{newest.ModelLabel}] {newest.Content.ReplaceLineEndings(" ")}";
            case "mode": // cpu or gpu, as the settings box does.
                await window.Session.SetProcessingModeAsync(argument == "gpu" ? InferenceComputeMode.GpuAccelerated : InferenceComputeMode.CpuOnly);
                return $"loaded={window.Session.Local.IsLoaded} backend={window.Session.Local.Plan?.BackendName} mode={InferenceBackendService.CurrentMode}";
            case "set": // temperature, minp or prompt
                string[] setting = argument.Split(' ', 2);
                if (setting[0] == "temperature") window.Session.LocalTemperature = double.Parse(setting[1], System.Globalization.CultureInfo.InvariantCulture);
                else if (setting[0] == "minp") window.Session.LocalMinP = double.Parse(setting[1], System.Globalization.CultureInfo.InvariantCulture);
                else window.Session.SystemPrompt = setting[1];
                return argument;
            case "fakemodel": // url name size sha256: what the guide offers to download, from a local server.
                string[] file = argument.Split(' ');
                FirstRunGuideWindow.Models = [new ModelDownloadRecommendation(new ModelDownloadManifest(file[0],
                    Path.Combine(AppDataPaths.LocalModels, file[1]), long.Parse(file[2]), file[3]), Path.GetFileNameWithoutExtension(file[1]), string.Empty)];
                return file[1];
            case "firstrun": // What happens at a start without a test script.
                return $"shown={await window.ShowFirstRunGuideIfNeededAsync()}";
            case "guide": // Opens the model page, as the sidebar button does.
                _ = window.OpenGuideAsync(startOnModelPage: true);
                return "opened";
            case "press": // A button of the open dialog, by name.
                Button button = window.OwnedWindows.Last().FindControl<Button>(argument)!;
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return argument;
            case "read": // A line of text in the open dialog, by name.
                return window.OwnedWindows.LastOrDefault()?.FindControl<TextBlock>(argument)?.Text ?? "(no dialog)";
            case "throw": // An error nobody catches, on the interface thread.
                Dispatcher.UIThread.Post(() => throw new InvalidOperationException(argument));
                await Task.Delay(700);
                return "thrown";
            case "notice":
                return window.FindControl<TextBlock>("NoticeText")!.Text;
            case "stop":
                window.StopReply();
                return "stopped";
            case "suggest": // What an OpenRouter key without quota makes the app say.
                window.Suggest(CloudUpgradeSuggestionPolicy.TryEvaluateByokExhausted(false, false, false, true));
                return "shown";
            case "idle":
                return await UntilAsync(() => !window.IsReplying, 30);
            case "script":
                return await window.Transcript!.RunScriptAsync(argument);
            case "page": // chat, workplace or persona: a tab of the sidebar.
                window.FindControl<Button>(char.ToUpperInvariant(argument[0]) + argument[1..] + "Tab")!
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return argument;
            case "work":
                return await WorkAsync(window.Workplace!, argument);
            case "persona": // type <text> | save | share on|off | look
                var notes = window.FindControl<PersonaPage>("Persona")!;
                string[] note = argument.Split(' ', 2);
                if (note[0] == "type") notes.FindControl<TextBox>("NotesBox")!.Text = note[1].Replace("\\n", "\n");
                else if (note[0] == "save") notes.FindControl<Button>("SaveButton")!.Command!.Execute(null);
                else if (note[0] == "share") notes.FindControl<CheckBox>("ShareBox")!.IsChecked = note[1] == "on";
                await Task.Delay(300);
                return notes.FindControl<TextBlock>("WordsText")!.Text + " | " + notes.FindControl<TextBlock>("StatusText")!.Text;
            case "settings": // open | close | Inference | Cloud | Connectors | General | Profile | Usage
                window.ShowSettings(argument != "close");
                if (argument is not ("open" or "close"))
                    window.FindControl<SettingsPanel>("Settings")!.ShowPage(argument);
                return argument;
            case "tap": // page name: a button or box on a settings page.
                string[] tap = argument.Split(' ');
                OnPage<Button>(window, tap[0], tap[1]).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(300);
                return argument;
            case "fill": // page name text
                string[] fill = argument.Split(' ', 3);
                OnPage<TextBox>(window, fill[0], fill[1]).Text = fill.Length > 2 ? fill[2] : string.Empty;
                return fill[1];
            case "tick": // page name on|off
                string[] tick = argument.Split(' ');
                OnPage<CheckBox>(window, tick[0], tick[1]).IsChecked = tick[2] == "on";
                await Task.Delay(300);
                return argument;
            case "show": // page name: a line of text on a settings page.
                string[] show = argument.Split(' ');
                return OnPage<TextBlock>(window, show[0], show[1]).Text;
            case "scroll": // How far down the settings page.
                window.FindControl<SettingsPanel>("Settings")!.FindControl<ScrollViewer>("Scroll")!.Offset = new Avalonia.Vector(0, double.Parse(argument));
                await Task.Delay(300);
                return argument;
            case "usage": // used limit: the daily bar as if OpenRouter had answered.
                string[] count = argument.Split(' ');
                OpenRouterKeyInfo info = new(int.Parse(count[0]), int.Parse(count[1]), true, Math.Max(0, int.Parse(count[1]) - int.Parse(count[0])), true);
                window.FindControl<SettingsPanel>("Settings")!.FindControl<CloudAiPage>("Cloud")!.ShowUsage(info);
                return OpenRouterKeyUsage.Label(info);
            case "answer": // A button of the open dialog, by its text.
                window.OwnedWindows.Last().GetVisualDescendants().OfType<Button>().First(found => found.Content as string == argument)
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(500);
                return argument;
            case "dialog": // The title and the lines of the open dialog.
                await Task.Delay(500);
                return window.OwnedWindows.LastOrDefault() is { } open
                    ? open.Title + " | " + string.Join(" / ", open.GetVisualDescendants().OfType<TextBlock>().Where(line => line.IsEffectivelyVisible && line.Text?.Length > 0).Select(line => line.Text!.ReplaceLineEndings(" ")))
                    : "(no dialog)";
            case "type": // name text: a box of the open dialog; "-" for its only one.
                string[] typed = argument.Split(' ', 2);
                window.OwnedWindows.Last().GetVisualDescendants().OfType<TextBox>().First(box => typed[0] == "-" || box.Name == typed[0]).Text = typed[1];
                await Task.Delay(300);
                return typed[0];
            case "size": // width height
                int[] size = [.. argument.Split(' ').Select(int.Parse)];
                (window.WindowState, window.Width, window.Height) = (Avalonia.Controls.WindowState.Normal, size[0], size[1]);
                await Task.Delay(500);
                return $"{window.Bounds.Width}x{window.Bounds.Height}";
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
            case "edition": // Which releases this copy follows from now on.
                return Updates.IsTestCopy ? "test copy" : "finished version";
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
            case "speed": // The readout and its tip.
                return window.FindControl<TextBlock>("SpeedValue")!.Text + " | " + ToolTip.GetTip(window.FindControl<Control>("SpeedRow")!)?.ToString()?.ReplaceLineEndings(" / ");
            case "replies":
                return string.Join(" || ", window.Session.Chats.Current.Messages.Select(m => $"{m.Role}: {m.RichRenderContent.ReplaceLineEndings(" ")}"));
            case "capability": // skills | plugins: opens the flyout.
                window.FindControl<Button>(argument == "plugins" ? "PluginsButton" : "SkillsButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(600);
                return argument;
            case "background": // on | off for both switches | look | hide | back
                string hid = "";
                if (argument is "on" or "off")
                    window.SetBackground(argument == "on", argument == "on");
                else if (argument == "hide") // As closing the window does, except that it never exits.
                    hid = $"hid={await window.HideIfInTrayAsync()} ";
                else if (argument == "back")
                    window.BringBack();
                return $"{hid}runs={window.RunsInBackground} keeps={window.KeepsInTray} tray={window.HasTray} visible={window.IsVisible}";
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
            case "compose": // Into the message box, with the caret after it.
                return await ComposeAsync(window.FindControl<TextBox>("Input")!, argument);
            case "key": // Sent to the message box.
                return await PressKeyAsync(window.FindControl<TextBox>("Input")!, argument);
            case "canvasraw": // mode file: a page straight into a Canvas web view, for the attack test.
                string[] raw = argument.Split(' ', 2);
                return await CanvasAttackAsync(window, raw[0], raw[1]);
            case "env": // Which windowing system, scale and web engine are really in use.
                return Environment_(window);
            case "secrets":
                return window.Session.Platform.Secrets.Status;
            case "host": // Something the test runner does from outside: it reads host.want and removes it when done.
                return await HostAsync(argument);
            case "drop": // A file dragged from another X11 program onto the middle of the message box (the runner does the dragging).
                Control composer = window.FindControl<Control>("Composer")!;
                Avalonia.PixelPoint middle = composer.PointToScreen(new Avalonia.Point(composer.Bounds.Width / 2, composer.Bounds.Height / 2));
                return await HostAsync($"drop {middle.X} {middle.Y} {argument}");
            case "input":
                return window.FindControl<TextBox>("Input")!.Text;
            case "files":
                return window.Session.Chats.Current.AttachedDocuments.Count + " files, tray " + window.FindControl<WrapPanel>("Tray")!.Children.Count
                    + " " + string.Join(" ", window.Session.Chats.Current.AttachedDocuments.Select(file => file.Name));
            case "copy": // Text into the clipboard, as the app's Copy buttons do.
                await window.Clipboard!.SetTextAsync(argument);
                return argument;
            case "clipboard":
                return await window.Clipboard!.TryGetTextAsync() ?? "(no text)";
            case "pick": // Presses the attach button and does not wait: a file dialog stays open.
                window.FindControl<Button>("AttachButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return "pressed";
            case "notify": // Straight to the system's notification service, whether or not the window is in front.
                return "sent=" + await Task.Run(() => window.Session.Platform.Notifier.Notify(argument, "From a test run.", () => Say("notification clicked")));
            case "windowstate": // maximized | fullscreen | minimized | normal
                window.WindowState = Enum.Parse<Avalonia.Controls.WindowState>(argument, ignoreCase: true);
                await Task.Delay(1000);
                return $"{window.WindowState} {window.Bounds.Width:F0}x{window.Bounds.Height:F0}";
            default:
                return "unknown command";
        }
    }

    private static string Environment_(MainWindow window)
    {
        string screens = string.Join(" ", window.Screens.All.Select(screen => $"{screen.Bounds.Width}x{screen.Bounds.Height}@{screen.Scaling:0.###}"));
        return $"window={window.TryGetPlatformHandle()?.HandleDescriptor ?? "none"} scaling={window.RenderScaling:0.###} size={window.ClientSize.Width:F0}x{window.ClientSize.Height:F0} "
            + $"screens=[{screens}] transcript={window.Transcript?.EngineName ?? "none"} ready={window.Transcript?.IsReady}";
    }

    private static async Task<string> HostAsync(string request)
    {
        string file = Path.Combine(AppDataPaths.Root, "host.want");
        await File.WriteAllTextAsync(file, request);
        return request + " -> " + await UntilAsync(() => !File.Exists(file), 60);
    }

    private static async Task<string> ComposeAsync(TextBox input, string text)
    {
        input.Focus();
        input.Text = text;
        input.CaretIndex = text.Length;
        await Task.Delay(300);
        return text;
    }

    private static async Task<string> PressKeyAsync(TextBox input, string key)
    {
        input.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Enum.Parse<Avalonia.Input.Key>(key) });
        await Task.Delay(300);
        return input.Text ?? string.Empty;
    }

    /// <summary>The Workplace: what a user does there, and what it shows.</summary>
    private static async Task<string?> WorkAsync(WorkplacePage page, string argument)
    {
        var agent = page.Workspace;
        string[] parts = argument.Split(' ', 2);
        string rest = parts.Length > 1 ? parts[1] : string.Empty;
        Avalonia.Controls.Window Owner() => (Avalonia.Controls.Window)TopLevel.GetTopLevel(page)!;
        switch (parts[0])
        {
            case "ready":
                return await UntilAsync(() => page.Transcript?.IsReady == true, 20);
            case "folder": // A path, or nothing for the whole computer.
                if (rest.Length > 0)
                    Directory.CreateDirectory(rest);
                page.SetProject(rest);
                return agent.WholeComputer ? "whole computer" : agent.ProjectFolder;
            case "new": // An empty session in the same folder.
                return agent.StartNew(agent.ProjectFolder).ToString();
            case "send":
                page.FindControl<TextBox>("Input")!.Text = rest.Replace("\\n", "\n");
                _ = page.SendAsync();
                return "sent";
            case "paste": // With the clipboard the test filled.
                page.FindControl<TextBox>("Input")!.Paste();
                await Task.Delay(1500);
                return agent.Files.Count + " files, " + string.Join(" | ", agent.SystemLog.Select(entry => entry.Content));
            case "quote":
                page.AttachQuote(rest);
                return page.FindControl<TextBlock>("QuoteText")!.Text;
            case "question":
                return agent.Question is { } asked ? $"page {asked.Page}: {asked.Current.Text}" : "none";
            case "compose":
                return await ComposeAsync(page.FindControl<TextBox>("Input")!, rest);
            case "key":
                return await PressKeyAsync(page.FindControl<TextBox>("Input")!, rest);
            case "attach":
                await page.AttachAsync(rest.Split(' '));
                return agent.Files.Count + " files";
            case "knowledge": // A file to add, if any; then the panel opens (or closes, with "close").
                if (rest == "close")
                {
                    foreach (Avalonia.Controls.Window open in Owner().OwnedWindows.ToList())
                        open.Close();
                    return rest;
                }
                if (rest.Length > 0)
                    await agent.Knowledge.AddAsync(rest.Split(' '));
                _ = KnowledgePanel.ShowAsync(Owner(), agent.Knowledge);
                await Task.Delay(800);
                return string.Join(" | ", agent.Knowledge.Documents.Select(file => file.Name));
            case "until": // idle | approval | question
                return await UntilAsync(() => rest switch { "approval" => agent.Approval != null, "question" => agent.Question != null, _ => !agent.IsRunning }, 60);
            case "mode":
                agent.SetReviewMode(Enum.Parse<Malx_AI.Agent.CommandReviewMode>(rest));
                return rest;
            case "viewer": // Opens the newest screenshot of the agent; then "draw", "undo", "redo", "done" or "shut".
                _viewer = page.OpenScreenshot(agent.Cards.Where(card => card.Role != "user").SelectMany(Axiom.Core.Workplace.WorkplaceTranscript.OpenablePictures).Last());
                _viewer?.Show(Owner());
                await Task.Delay(800);
                return _viewer == null ? "no picture" : "open";
            case "draw": // A zigzag with the chosen pen.
                _viewer!.ToggleDrawing();
                _viewer.Draw([new(40, 40), new(220, 160), new(380, 60), new(520, 200)]);
                return "drawn";
            case "undo":
                _viewer!.Undo();
                return "ok";
            case "redo":
                _viewer!.Redo();
                return "ok";
            case "done":
                _viewer!.Finish();
                await Task.Delay(1000);
                return string.Join(" | ", agent.Files.Where(file => file.IsPending).Select(file => file.Document.Name));
            case "shut":
                _viewer?.Close();
                return "closed";
            case "tap":
                if (page.FindControl<Button>(rest) is Avalonia.Controls.Primitives.ToggleButton toggle)
                    toggle.IsChecked = toggle.IsChecked != true;
                else
                    page.FindControl<Button>(rest)!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(400);
                return rest;
            case "pick": // An option of the open question, by its place.
                page.FindControl<StackPanel>("QuestionOptions")!.Children.OfType<Button>().ElementAt(int.Parse(rest) - 1).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return rest;
            case "cards":
                return $"[{agent.Title}] " + string.Join(" || ", agent.Cards.Select(card => $"{card.Role}: {card.Content.ReplaceLineEndings(" / ")} {(card.HasFileChanges ? $"<{card.FileChangesTitle} {card.AddedLinesLabel} {card.RemovedLinesLabel} undo={card.CanUndoFileChanges}>" : string.Empty)}"));
            case "script": // In the page, as a click there would.
                return await page.Transcript!.RunScriptAsync(rest);
            case "panel": // Diff | Context (again closes it), and its text.
                var side = page.FindControl<WorkplacePanel>("Side")!;
                side.Toggle(Enum.Parse<WorkplacePanelTab>(rest));
                await Task.Delay(800);
                return side.IsVisible ? string.Join(" | ", side.GetVisualDescendants().OfType<TextBlock>().Select(line => line.Text)) : "closed";
            case "canvas": // open FILE | run | toggle | state
                if (rest.StartsWith("open ", StringComparison.Ordinal))
                    await page.OpenInCanvasAsync(rest[5..]);
                else if (rest == "run")
                    page.RunCanvasFile();
                else if (rest == "toggle")
                    await page.ToggleCanvasAsync();
                await Task.Delay(3500);
                ProjectCanvasPanel shown = page.WorkplaceCanvas;
                return $"open:{shown.IsOpen} {shown.Artifact.DisplayTitle} {shown.Artifact.Kind} files:[{shown.FilesLine}] last:{agent.Cards.LastOrDefault()?.Content}";
            case "compact":
                await agent.CompactNowAsync();
                return string.Join(" | ", agent.SystemLog.Select(entry => entry.Role + ": " + entry.Content));
            case "menu": // Presses a button of the page by its name.
                page.FindControl<Button>(rest)!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(500);
                return ToolTip.GetTip(page.FindControl<Button>(rest)!) as string;
            case "goalmenu":
                page.StartGoalText();
                return "ok";
            case "goal":
                return agent.Goal == null ? "none" : $"{agent.Goal.Status} {agent.Goal.RunsUsed}/{agent.Goal.MaxRuns} {agent.Goal.StatusReason} | {page.FindControl<TextBlock>("GoalStatus")!.Text}";
            case "input":
                return page.FindControl<TextBox>("Input")!.Text;
            case "review": // Comments on the first changed line of the last change, and sends it.
                DiffReviewWindow review = page.OpenReview(agent.Cards.Last(card => card.HasFileChanges));
                await Task.Delay(1500);
                var lines = review.FindControl<ListBox>("DiffList")!;
                lines.SelectedItem = lines.Items.OfType<DiffReviewRow>().First(row => row.Kind != DiffReviewRowKind.Context && row.CanComment);
                await Task.Delay(300);
                review.FindControl<TextBox>("CommentBox")!.Text = rest;
                return review.FindControl<TextBlock>("CommentTarget")!.Text;
            case "reviewadd":
                page.FindAncestorOfType<MainWindow>()!.OwnedWindows.OfType<DiffReviewWindow>().Last().AddComment();
                return "added";
            case "reviewsend":
                page.FindAncestorOfType<MainWindow>()!.OwnedWindows.OfType<DiffReviewWindow>().Last().Send();
                return "sent";
            case "list": // The rows of the sidebar.
                return string.Join(" | ", page.FindAncestorOfType<MainWindow>()!.FindControl<StackPanel>("WorkplaceList")!.GetVisualDescendants().OfType<TextBlock>().Select(line => line.Text));
            default:
                return "unknown command";
        }
    }

    private static T OnPage<T>(MainWindow window, string page, string name) where T : Control =>
        window.FindControl<SettingsPanel>("Settings")!.FindControl<UserControl>(page)!.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static string CanvasState(MainWindow window)
    {
        ProjectCanvasPanel canvas = window.ProjectCanvas;
        return $"open={canvas.IsOpen} width={canvas.Bounds.Width:F0} kind={canvas.Artifact.Kind} status={canvas.StatusLine} refusal={canvas.Refusal ?? "none"}";
    }

    /// <summary>AXIOM_DEV_ENGINE=gtk makes Linux use WebKitGTK although WPE WebKit is there; gtkoffscreen also has it draw
    /// into Axiom's own window instead of a child window of its own.</summary>
    internal static void ChooseEngine(Avalonia.Controls.WebViewEnvironmentRequestedEventArgs e)
    {
        string? engine = Environment.GetEnvironmentVariable("AXIOM_DEV_ENGINE");
        if (e is Avalonia.Platform.GtkWebViewEnvironmentRequestedEventArgs gtk && engine == "gtkoffscreen")
            gtk.ExperimentalOffscreen = true;
        if (e is Avalonia.Platform.LinuxWpeWebViewEnvironmentRequestedEventArgs wpe && engine is "gtk" or "gtkoffscreen")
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
