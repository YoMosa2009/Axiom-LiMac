using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Axiom.Core.Chat;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The chat page's transcript.</summary>
public sealed class TranscriptView : TranscriptView<ChatMessage>
{
    /// <summary>"edit", "regenerate", "pin" or "branch" was clicked under a message.</summary>
    public event Action<string, ChatMessage>? ActionRequested;

    public void Show(ChatSession chat) => Show(chat.Messages);

    protected override string TextOf(ChatMessage message) => message.Content;

    protected override void OnAction(string action, ChatMessage message, JsonElement request)
    {
        if (action is "edit" or "regenerate" or "pin" or "branch")
            ActionRequested?.Invoke(action, message);
    }

    protected override TranscriptPage.View Describe(int id, ChatMessage message) => TranscriptPage.Describe(id, message,
        message.AttachedImageSources.Count == 0 ? null : message.AttachedImageSources.Select(Pictures.PageSource).Where(source => source.Length > 0).ToList());
}

/// <summary>Shows a list of messages in one web view and keeps it in step with them.</summary>
public abstract class TranscriptView<TMessage> : UserControl where TMessage : class, INotifyPropertyChanged
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(50);

    private readonly ConditionalWeakTable<TMessage, StrongBox<int>> _ids = [];
    private readonly HashSet<TMessage> _changed = [];
    private readonly NativeWebView _web = new();
    private ObservableCollection<TMessage>? _messages;
    private List<TMessage> _shown = [];
    private int _nextId;
    private bool _ready, _loading, _flushQueued, _usesGtk;

    protected TranscriptView()
    {
        Content = _web;
        _web.EnvironmentRequested += (_, e) =>
        {
            if (_usesGtk |= e is GtkWebViewEnvironmentRequestedEventArgs)
                GtkBackground.Apply();
#if DEV_SCRIPT
            DevScript.ChooseEngine(e); // Two engines in one process do not work.
#endif
        };
        _web.WebMessageReceived += (_, e) => OnPageMessage(e.Body);
        // The page itself is the only document this view ever shows.
        _web.NavigationStarted += (_, e) => e.Cancel = !_loading && e.Request?.Scheme is not (null or "about");
        _web.NewWindowRequested += (_, e) => e.Handled = true;
        AppTheme.Changed += (_, _) => Load();
        AttachedToVisualTree += (_, _) => Load();
    }

    /// <summary>A link in a message was clicked.</summary>
    public event Action<string>? LinkClicked;
    public event Action<string>? CopyRequested;
    /// <summary>Text from a message should go with the next one.</summary>
    public event Action<string>? AttachRequested;
    /// <summary>One of the app's shortcuts was pressed while the page had the keyboard.</summary>
    public event Action<string>? ShortcutPressed;

    /// <summary>True once the page has drawn the chat.</summary>
    public bool IsReady => _ready;

    protected abstract TranscriptPage.View Describe(int id, TMessage message);
    /// <summary>What Copy copies.</summary>
    protected abstract string TextOf(TMessage message);
    /// <summary>Something under a message was clicked. The page is not trusted: check what it asks for.</summary>
    protected abstract void OnAction(string action, TMessage message, JsonElement request);

    public void Show(ObservableCollection<TMessage> messages)
    {
        if (_messages != null)
            _messages.CollectionChanged -= OnMessagesChanged;
        _messages = messages;
        messages.CollectionChanged += OnMessagesChanged;
        Reset();
    }

    /// <summary>Draws a message again after a change it does not announce itself.</summary>
    public void Refresh(TMessage message) => Queue(message);

    private TMessage? _reveal;

    /// <summary>Scrolls to a message and outlines it, now or as soon as the page has drawn it.</summary>
    public void Reveal(TMessage message)
    {
        _reveal = message;
        RunReveal();
    }

    private void RunReveal()
    {
        if (!_ready || _reveal is not { } message || !_shown.Contains(message))
            return;
        _reveal = null;
        _ = RunAsync(TranscriptPage.RevealScript(IdOf(message)));
    }

    /// <summary>The text the user selected in the page.</summary>
    public async Task<string> GetSelectionAsync()
    {
        string? result = _ready ? await _web.InvokeScript(TranscriptPage.SelectionScript) : null;
        try
        {
            return result is ['"', ..] ? JsonSerializer.Deserialize<string>(result) ?? string.Empty : result ?? string.Empty;
        }
        catch (JsonException)
        {
            return result!; // The engine returned the text itself.
        }
    }

    internal Task<string?> RunScriptAsync(string script) => _web.InvokeScript(script);
#if DEV_SCRIPT
    /// <summary>For test logs: which web engine adapter drew this view.</summary>
    internal string? EngineName => _web.TryGetPlatformHandle() is { } handle ? handle.GetType().Name : null;
#endif

    private void Load()
    {
        if (TopLevel.GetTopLevel(this) == null)
            return;
        _ready = false;
        _web.Background = new SolidColorBrush(Color.Parse(AppTheme.Current.Background));
        if (_usesGtk)
            GtkBackground.Apply();
        _loading = true;
        _web.NavigateToString(TranscriptPage.Build(AppContext.BaseDirectory));
    }

    private void OnPageMessage(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "ready":
                    _loading = false;
                    _ready = true;
                    Reset();
                    break;
                case "copyText":
                    CopyRequested?.Invoke(root.GetProperty("text").GetString() ?? string.Empty);
                    break;
                case "attachText":
                    AttachRequested?.Invoke(root.GetProperty("text").GetString() ?? string.Empty);
                    break;
                case "shortcut":
                    ShortcutPressed?.Invoke(root.GetProperty("key").GetString() ?? string.Empty);
                    break;
                case "link":
                    LinkClicked?.Invoke(root.GetProperty("url").GetString() ?? string.Empty);
                    break;
                case { } action:
                    int id = root.GetProperty("id").GetInt32();
                    if (_shown.FirstOrDefault(shown => IdOf(shown) == id) is not { } message)
                        break;
                    if (action == "copy")
                        CopyRequested?.Invoke(TextOf(message));
                    else if (action == "attach")
                        AttachRequested?.Invoke(TextOf(message));
                    else
                        OnAction(action, message, root);
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Not one of the page's own messages.
        }
    }

    private int IdOf(TMessage message) => _ids.GetValue(message, _ => new StrongBox<int>(++_nextId)).Value;

    private void Reset()
    {
        foreach (TMessage message in _shown)
            message.PropertyChanged -= OnMessageChanged;
        _shown = _messages?.ToList() ?? [];
        foreach (TMessage message in _shown)
            message.PropertyChanged += OnMessageChanged;
        _changed.Clear();
        if (_ready)
            _ = RunAsync(TranscriptPage.ResetScript(_shown.Select(Describe)));
        RunReveal();
    }

    private TranscriptPage.View Describe(TMessage message) => Describe(IdOf(message), message);

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex == _shown.Count)
        {
            foreach (TMessage message in e.NewItems!)
            {
                _shown.Add(message);
                message.PropertyChanged += OnMessageChanged;
                Queue(message);
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Remove)
        {
            foreach (TMessage message in e.OldItems!)
            {
                message.PropertyChanged -= OnMessageChanged;
                _shown.Remove(message);
                _changed.Remove(message);
                if (_ready)
                    _ = RunAsync(TranscriptPage.RemoveScript(IdOf(message)));
            }
        }
        else
            Reset();
    }

    private void OnMessageChanged(object? sender, PropertyChangedEventArgs e) => Queue((TMessage)sender!);

    /// <summary>Collects the many small changes of a streaming reply into one page update per interval.</summary>
    private void Queue(TMessage message)
    {
        _changed.Add(message);
        if (_flushQueued)
            return;
        _flushQueued = true;
        DispatcherTimer.RunOnce(async () =>
        {
            if (_ready && _changed.Count > 0)
            {
                List<TranscriptPage.View> views = _shown.Where(_changed.Contains).Select(Describe).ToList();
                _changed.Clear();
                await RunAsync(TranscriptPage.UpdateScript(views));
            }
            _flushQueued = false;
            if (_ready && _changed.Count > 0)
                Queue(_changed.First());
        }, UpdateInterval);
    }

    private async Task RunAsync(string script)
    {
        try
        {
            await _web.InvokeScript(script);
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("TranscriptView", ex);
        }
    }
}
