using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Axiom.Core.Chat;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>
/// The Canvas's own web view, apart from the chat's: what runs in it was written by a model. Nothing loads before
/// <see cref="CanvasGuard"/> has locked it down, and the app takes no messages from it.
/// </summary>
public sealed class CanvasView : UserControl
{
    private NativeWebView? _web;
    private Task<string?>? _guard;
    private TaskCompletionSource<IPlatformHandle?> _adapter = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _loading;
    private TaskCompletionSource<bool>? _loaded;

    /// <summary>Why nothing can be rendered, or null when it can or has not been tried.</summary>
    public string? Refusal { get; private set; }

    private NativeWebView Create()
    {
        var web = new NativeWebView { Background = new SolidColorBrush(Color.Parse(AppTheme.Current.Background)) };
        web.EnvironmentRequested += (_, e) =>
        {
            e.EnableDevTools = false;
            switch (e)
            {
                case GtkWebViewEnvironmentRequestedEventArgs gtk:
                    gtk.EphemeralDataManager = true;
                    GtkBackground.Apply();
                    break;
                case AppleWKWebViewEnvironmentRequestedEventArgs apple:
                    apple.NonPersistentDataStore = true;
                    break;
            }
#if DEV_SCRIPT
            DevScript.ChooseEngine(e);
#endif
        };
        web.AdapterCreated += (_, e) => _adapter.TrySetResult(e.TryGetPlatformHandle());
        web.AdapterDestroyed += (_, _) =>
        {
            _adapter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guard = null;
        };
        // The one page the app puts here, and the frame inside it, are all this view ever shows. The engine asks about
        // the frame too, on WebKitGTK after the page is already there; refusing it then leaves the canvas blank.
        web.NavigationStarted += (_, e) =>
            e.Cancel = !(e.Request is { AbsoluteUri: "about:srcdoc" } || _loading && e.Request is null or { Scheme: "about" });
        web.NavigationCompleted += (_, e) =>
        {
            _loading = false;
            _loaded?.TrySetResult(e.IsSuccess);
        };
        web.NewWindowRequested += (_, e) => e.Handled = true;
        return web;
    }

    /// <summary>Locks the web view down (once) and shows the page. Returns why it will not, or null.</summary>
    public async Task<string?> ShowAsync(string page)
    {
        if (_web == null)
            Content = _web = Create();
        _guard ??= GuardAsync();
        if (await _guard is { } refusal)
        {
            Content = null; // A view that is not locked down is not kept either.
            _web = null;
            _guard = null;
            return Refusal = refusal;
        }
        Refusal = null;
        _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _loading = true;
        // On a Mac the page would get http://localhost:12345/ as its address, which this view refuses and the rules block.
        if (OperatingSystem.IsMacOS())
            _web!.NavigateToString(page, new Uri("about:blank"));
        else
            _web!.NavigateToString(page);
        return null;
    }

    private async Task<string?> GuardAsync()
    {
        try
        {
            IPlatformHandle? handle = await _adapter.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return await CanvasGuard.InstallAsync(handle);
        }
        catch (TimeoutException)
        {
            return "the web view did not start";
        }
    }

    /// <summary>Takes the page away, so that nothing of it keeps running.</summary>
    public void Clear()
    {
        _loaded = null;
        if (_web == null)
            return;
        Content = null;
        _web = null;
        _guard = null;
        _adapter = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Waits for the page shown last to be there.</summary>
    public Task LoadedAsync() => _loaded is { } loaded ? Task.WhenAny(loaded.Task, Task.Delay(10_000)) : Task.CompletedTask;

    /// <summary>What the page reported once it had run, or null when it said nothing in time.</summary>
    public async Task<string?> ReadProbeAsync()
    {
        if (_loaded is not { } loaded || await Task.WhenAny(loaded.Task, Task.Delay(10_000)) != loaded.Task)
            return null;
        return await PollAsync(CanvasPage.ReadProbeScript, loaded, tries: 40);
    }

    /// <summary>The page as it looks now, without its scripts.</summary>
    public async Task<string?> SnapshotAsync()
    {
        if (_web == null || _loaded is not { } loaded)
            return null;
        await _web.InvokeScript(CanvasPage.AskForSnapshotScript);
        return await PollAsync(CanvasPage.ReadSnapshotScript, loaded, tries: 20);
    }

    private async Task<string?> PollAsync(string script, TaskCompletionSource<bool> page, int tries)
    {
        for (int i = 0; i < tries && _web != null && ReferenceEquals(page, _loaded); i++)
        {
            string value = Unquote(await _web.InvokeScript(script));
            if (value.Length > 0)
                return value;
            await Task.Delay(200);
        }
        return null;
    }

    /// <summary>Some engines return a string as it is, others as JSON.</summary>
    internal static string Unquote(string? result)
    {
        try
        {
            return result is ['"', ..] ? JsonSerializer.Deserialize<string>(result) ?? string.Empty : result is null or "null" ? string.Empty : result;
        }
        catch (JsonException)
        {
            return result!;
        }
    }

    internal NativeWebView? Web => _web;
}
