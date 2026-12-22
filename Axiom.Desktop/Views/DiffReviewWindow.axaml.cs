using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Axiom.Core.Workplace;
using Malx_AI;

namespace Axiom.Desktop.Views;

public sealed record ReviewFile(WorkplaceFileChange Change)
{
    public string Summary => Change.Kind + " · " + (Change.UnavailableReason != null ? "diff not available" : Change.CountsDescription);
}

/// <summary>A comment shown in the diff under the lines it is about.</summary>
public sealed record ReviewComment(DiffLineComment Comment, int Number)
{
    public string Tag => $"C{Number}";
}

/// <summary>
/// Reviews a run's recorded changes with line comments: click a line, or Shift+click a range, write a comment, and send
/// them all to Axiom in one message. DiffReviewWindow of the Windows app.
/// </summary>
public sealed partial class DiffReviewWindow : Window
{
    public static readonly IValueConverter IsAdded = new FuncValueConverter<string?, bool>(marker => marker == "+");

    private readonly Dictionary<WorkplaceFileChange, IReadOnlyList<DiffReviewRow>> _rows = new(ReferenceEqualityComparer.Instance);
    private readonly List<DiffLineComment> _comments = [];
    private readonly ObservableCollection<object> _items = [];
    private readonly Action<IReadOnlyList<DiffLineComment>> _send;
    private WorkplaceFileChange? _current;
    private (int First, int Last)? _pick;
    private int _loads;
    private bool _mayClose;

    public DiffReviewWindow() : this([], _ => { }) { }

    public DiffReviewWindow(IReadOnlyList<WorkplaceFileChange> changes, Action<IReadOnlyList<DiffLineComment>> send)
    {
        InitializeComponent();
        _send = send;
        DiffList.ItemsSource = _items;
        FileList.ItemsSource = changes.Select(change => new ReviewFile(change)).ToList();
        FileList.SelectionChanged += (_, _) => _ = ShowFileAsync();
        DiffList.SelectionChanged += (_, _) => ShowPicked();
        CommentBox.AddHandler(KeyDownEvent, OnCommentKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddCommentButton.Click += (_, _) => AddComment();
        CancelCommentButton.Click += (_, _) => CancelComment();
        SendCommentsButton.Click += (_, _) => Send();
        CloseButton.Click += (_, _) => Close();
        Closing += OnClosing;
        ShowCount();
        FileList.SelectedIndex = changes.Count > 0 ? 0 : -1;
    }

    private async Task ShowFileAsync()
    {
        if (FileList.SelectedItem is not ReviewFile { Change: var change })
            return;
        HideComposer();
        _current = change;
        int load = ++_loads;
        _items.Clear();
        if (change.UnavailableReason != null || (change.BeforeText == null && change.AfterText == null))
        {
            ShowStatus(change.UnavailableReason ?? "This change was recorded without its text, so there is no diff to review.");
            return;
        }
        ShowStatus("Preparing the diff…");
        if (!_rows.TryGetValue(change, out IReadOnlyList<DiffReviewRow>? rows))
            _rows[change] = rows = await Task.Run(() => DiffReview.BuildRows(change.BeforeText, change.AfterText));
        if (load != _loads)
            return;
        ShowStatus(rows.Count == 0 ? "No line changes in this file." : null);
        Fill();
        if (rows.FirstOrDefault(row => row.Kind != DiffReviewRowKind.Context) is { } first)
            DiffList.ScrollIntoView(first);
    }

    private void ShowStatus(string? text)
    {
        DiffStatus.Text = text;
        DiffStatus.IsVisible = text != null;
    }

    /// <summary>The rows of the current file with each comment under its last line.</summary>
    private void Fill()
    {
        if (_current == null || !_rows.TryGetValue(_current, out IReadOnlyList<DiffReviewRow>? rows))
            return;
        _items.Clear();
        List<ReviewComment> bubbles = _comments.Select((comment, i) => new ReviewComment(comment, i + 1)).Where(bubble => WorkplaceSessions.PathNames.Equals(bubble.Comment.Path, _current.Path)).ToList();
        foreach (DiffReviewRow row in rows)
        {
            _items.Add(row);
            foreach (ReviewComment bubble in bubbles.Where(bubble => bubble.Comment.OldSide == row.IsOldSide && row.CanComment && row.AnchorLine == bubble.Comment.EndLine))
                _items.Add(bubble);
        }
    }

    private void ShowPicked()
    {
        if (_current == null || !_rows.TryGetValue(_current, out IReadOnlyList<DiffReviewRow>? rows))
            return;
        // Clicking a comment picks nothing to comment on.
        List<int> picked = DiffList.SelectedItems!.OfType<DiffReviewRow>().Select(row => row.Index).Order().ToList();
        if (picked.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(CommentBox.Text))
                HideComposer();
            return;
        }
        (int first, int last) = (picked[0], picked[^1]);
        DiffLineComment? probe = DiffReview.CreateComment(_current.Path, _current.DisplayPath, rows, first, last, "x");
        CommentPanel.IsVisible = true;
        CommentBox.IsEnabled = AddCommentButton.IsEnabled = probe != null;
        _pick = probe == null ? null : (first, last);
        CommentTarget.Text = probe != null ? $"Comment on {probe.Label}"
            : rows.Skip(first).Take(last - first + 1).Any(row => row.Kind == DiffReviewRowKind.Gap) ? "Pick lines inside one block of changes. The folded lines between blocks can't be commented on."
            : "Pick a line to comment on.";
        if (probe != null)
            Dispatcher.UIThread.Post(() => CommentBox.Focus(), DispatcherPriority.Input);
    }

    private void HideComposer()
    {
        _pick = null;
        CommentPanel.IsVisible = false;
        CommentBox.Text = string.Empty;
    }

    private void CancelComment()
    {
        HideComposer();
        DiffList.UnselectAll();
        DiffList.Focus();
    }

    internal void AddComment()
    {
        if (_current == null || _pick is not { } pick || DiffReview.CreateComment(_current.Path, _current.DisplayPath, _rows[_current], pick.First, pick.Last, CommentBox.Text ?? string.Empty) is not { } comment)
        {
            CommentBox.Focus();
            return;
        }
        _comments.Add(comment);
        DiffReviewRow anchor = _rows[_current][pick.Last];
        HideComposer();
        DiffList.UnselectAll();
        Fill();
        ShowCount();
        DiffList.ScrollIntoView(anchor);
    }

    private void RemoveComment(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ReviewComment bubble)
            return;
        _comments.Remove(bubble.Comment);
        Fill();
        ShowCount();
    }

    private void ShowCount()
    {
        int count = _comments.Count, files = _comments.Select(comment => comment.Path).Distinct(WorkplaceSessions.PathNames).Count();
        string comments = $"{count} comment{(count == 1 ? "" : "s")}";
        CommentCount.Text = count == 0 ? "No comments yet" : $"{comments} on {files} file{(files == 1 ? "" : "s")}";
        SendCommentsButton.IsEnabled = count > 0;
        SendCommentsButton.Content = count == 0 ? "Send comments to Axiom" : $"Send {comments} to Axiom";
    }

    private void OnCommentKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            AddComment();
        else if (e.Key == Key.Escape)
            CancelComment();
        else
            return;
        e.Handled = true;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
            return;
        e.Handled = true;
        // A comment still being written goes with the others.
        if (_pick != null && !string.IsNullOrWhiteSpace(CommentBox.Text))
            AddComment();
        Send();
    }

    internal void Send()
    {
        if (_comments.Count == 0)
            return;
        _mayClose = true;
        _send(_comments.ToList());
        Close();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_mayClose || _comments.Count == 0 || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
            return;
        e.Cancel = true;
        bool one = _comments.Count == 1;
        if (!await PromptWindow.AllowAsync(this, "Discard comments?", $"You have {_comments.Count} unsent comment{(one ? "" : "s")}. Close and discard {(one ? "it" : "them")}?"))
            return;
        _mayClose = true;
        Close();
    }
}
