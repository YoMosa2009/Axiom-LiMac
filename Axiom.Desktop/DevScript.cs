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
    public static void Start(MainWindow window, IClassicDesktopStyleApplicationLifetime app)
    {
        if (Environment.GetEnvironmentVariable("AXIOM_DEV_SCRIPT") is not { Length: > 0 } file)
            return;
        // A test never reaches a search engine or OpenRouter.
        window.Session.Engine.SearchWeb = (_, _) => Task.FromResult("No web results were found.");
        window.Session.ModelHealth = _ => Task.FromResult(OpenRouterModelHealth.Unknown);
        // Feedback goes nowhere real: to the test's own server, or to a closed port.
        FeedbackDelivery.Web3FormsEndpoint = Environment.GetEnvironmentVariable("AXIOM_FEEDBACK_ENDPOINT") ?? "http://127.0.0.1:9/";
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
            case "notice":
                return window.FindControl<TextBlock>("NoticeText")!.Text;
            case "stop":
                window.StopReply();
                return "stopped";
            case "idle":
                return await UntilAsync(() => !window.IsReplying, 30);
            case "script":
                return await window.Transcript!.RunScriptAsync(argument);
            case "page": // chat, workplace or persona: a tab of the sidebar.
                window.FindControl<Button>(char.ToUpperInvariant(argument[0]) + argument[1..] + "Tab")!
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return argument;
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
            default:
                return "unknown command";
        }
    }

    private static T OnPage<T>(MainWindow window, string page, string name) where T : Control =>
        window.FindControl<SettingsPanel>("Settings")!.FindControl<UserControl>(page)!.FindControl<T>(name)!;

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
