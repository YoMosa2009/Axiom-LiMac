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

/// <summary>Shows the open chat in one web view and keeps it in step with the messages.</summary>
public sealed class TranscriptView : UserControl
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(50);

    private readonly ConditionalWeakTable<ChatMessage, StrongBox<int>> _ids = [];
    private readonly HashSet<ChatMessage> _changed = [];
    private readonly NativeWebView _web = new();
    private ChatSession? _chat;
    private List<ChatMessage> _shown = [];
    private int _nextId;
    private bool _ready, _loading, _flushQueued, _usesGtk;

    public TranscriptView()
    {
        Content = _web;
        _web.EnvironmentRequested += (_, e) =>
        {
            if (_usesGtk |= e is GtkWebViewEnvironmentRequestedEventArgs)
                GtkBackground.Apply();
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

    /// <summary>True once the page has drawn the chat.</summary>
    public bool IsReady => _ready;

    public void Show(ChatSession chat)
    {
        if (_chat != null)
            _chat.Messages.CollectionChanged -= OnMessagesChanged;
        _chat = chat;
        chat.Messages.CollectionChanged += OnMessagesChanged;
        Reset();
    }

    internal Task<string?> RunScriptAsync(string script) => _web.InvokeScript(script);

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
            using JsonDocument message = JsonDocument.Parse(body);
            JsonElement root = message.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "ready":
                    _loading = false;
                    _ready = true;
                    Reset();
                    break;
                case "copy":
                    CopyRequested?.Invoke(root.GetProperty("text").GetString() ?? string.Empty);
                    break;
                case "copyMessage":
                    int id = root.GetProperty("id").GetInt32();
                    if (_shown.FirstOrDefault(shown => IdOf(shown) == id) is { } copied)
                        CopyRequested?.Invoke(copied.Content);
                    break;
                case "link":
                    LinkClicked?.Invoke(root.GetProperty("url").GetString() ?? string.Empty);
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Not one of the page's own messages.
        }
    }

    private int IdOf(ChatMessage message) => _ids.GetValue(message, _ => new StrongBox<int>(++_nextId)).Value;

    private void Reset()
    {
        foreach (ChatMessage message in _shown)
            message.PropertyChanged -= OnMessageChanged;
        _shown = _chat?.Messages.ToList() ?? [];
        foreach (ChatMessage message in _shown)
            message.PropertyChanged += OnMessageChanged;
        _changed.Clear();
        if (_ready)
            _ = RunAsync(TranscriptPage.ResetScript(_shown.Select(Describe)));
    }

    private TranscriptPage.View Describe(ChatMessage message) => TranscriptPage.Describe(IdOf(message), message);

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex == _shown.Count)
        {
            foreach (ChatMessage message in e.NewItems!)
            {
                _shown.Add(message);
                message.PropertyChanged += OnMessageChanged;
                Queue(message);
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Remove)
        {
            foreach (ChatMessage message in e.OldItems!)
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

    private void OnMessageChanged(object? sender, PropertyChangedEventArgs e) => Queue((ChatMessage)sender!);

    /// <summary>Collects the many small changes of a streaming reply into one page update per interval.</summary>
    private void Queue(ChatMessage message)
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
