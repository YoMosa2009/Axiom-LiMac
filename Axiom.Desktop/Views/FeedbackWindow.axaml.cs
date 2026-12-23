using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>
/// "Send feedback / report a problem" from Settings › General, as FeedbackDialog on Windows: it sends directly, and
/// opens a ready email when that fails.
/// </summary>
public sealed partial class FeedbackWindow : Window
{
    // GitHub fills issue forms from the URL; this keeps the whole link well under browsers' limits.
    private const int GitHubFieldLimit = 2500;

    private readonly FeedbackContext _context = null!;
    private readonly ILinkOpener _links = null!;
    private CancellationTokenSource? _sending;

    private const int TitleBar = 32; // Comes on top of the height of the window.

    public FeedbackWindow() => InitializeComponent();

    internal FeedbackWindow(FeedbackContext context, ILinkOpener links) : this()
    {
        _context = context;
        _links = links;
        foreach (RadioButton kind in new[] { KindProblem, KindIdea, KindOther })
            kind.IsCheckedChanged += (_, _) => ShowKind();
        MessageInput.TextChanged += (_, _) =>
        {
            bool hasText = !string.IsNullOrWhiteSpace(MessageInput.Text);
            SendButton.IsEnabled = hasText && _sending == null;
            IssueButton.IsEnabled = hasText;
            ShowPreview();
        };
        DetailsBox.IsCheckedChanged += (_, _) => ShowPreview();
        PreviewButton.Click += (_, _) =>
        {
            PreviewBox.IsVisible = !PreviewBox.IsVisible;
            ShowPreview();
        };
        SendButton.Click += (_, _) => _ = SendAsync();
        IssueButton.Click += (_, _) => OpenIssue();
        CancelButton.Click += (_, _) => Close();
        Closed += (_, _) => _sending?.Cancel();
        Opened += (_, _) =>
        {
            // On a small screen the form scrolls, so that the buttons are always in sight.
            if (Screens.ScreenFromWindow(this) is { } screen)
                MaxHeight = screen.WorkingArea.Height / screen.Scaling - TitleBar;
            MessageInput.Focus();
        };
        SizeChanged += (_, _) =>
        {
            if (Screens.ScreenFromWindow(this) is not { } screen)
                return;
            int below = Position.Y + (int)((Bounds.Height + TitleBar) * screen.Scaling) - screen.WorkingArea.Bottom;
            if (below > 0)
                Position = Position.WithY(Math.Max(screen.WorkingArea.Y, Position.Y - below));
        };
    }

    private FeedbackSubmission Submission => new(
        KindIdea.IsChecked == true ? FeedbackKind.Idea : KindOther.IsChecked == true ? FeedbackKind.Other : FeedbackKind.Problem,
        MessageInput.Text ?? string.Empty,
        ReplyEmailBox.Text,
        DetailsBox.IsChecked == true,
        _context.AppVersion,
        _context.WindowsVersion,
        _context.HardwareSummary,
        _context.InferenceMode,
        _context.RecentErrorLog);

    private void ShowKind()
    {
        (MessageLabel.Text, MessageInput.PlaceholderText) = Submission.Kind switch
        {
            FeedbackKind.Idea => ("What would make Axiom better?", "Describe the feature or change, and what it would help you do."),
            FeedbackKind.Other => ("Your message", "Questions, praise, anything else."),
            _ => ("What happened?", "Describe what you were doing and what went wrong. Steps to repeat it help a lot.")
        };
        ShowPreview();
    }

    private void ShowPreview()
    {
        if (!PreviewBox.IsVisible)
            return;
        FeedbackReport report = FeedbackReportBuilder.Build(Submission);
        PreviewBox.Text = "Subject: " + report.Subject + "\n\n" + report.Body;
    }

    private async Task SendAsync()
    {
        if (_sending != null || string.IsNullOrWhiteSpace(MessageInput.Text))
            return;

        FeedbackReport report = FeedbackReportBuilder.Build(Submission);
        _sending = new CancellationTokenSource();
        SendButton.IsEnabled = false;
        SendButton.Content = "Sending…";
        ShowStatus("Sending…", "MutedTextBrush");

        string? failure;
        try
        {
            failure = await FeedbackDelivery.TrySendAsync(report, ReplyEmailBox.Text, _sending.Token);
        }
        catch (OperationCanceledException)
        {
            return; // The window was closed.
        }
        finally
        {
            _sending.Dispose();
            _sending = null;
        }

        if (failure == null)
        {
            ShowStatus("Sent. Thank you!", "SuccessBrush");
            SendButton.Content = "Sent";
            CancelButton.Content = "Close";
            await Task.Delay(1200);
            Close();
            return;
        }

        SendButton.Content = "Send";
        SendButton.IsEnabled = true;
        await OpenEmailFallbackAsync(report, failure);
    }

    private async Task OpenEmailFallbackAsync(FeedbackReport report, string reason)
    {
        // The mailto link has to be trimmed, so the full report also goes on the clipboard.
        bool copied = false;
        try
        {
            if (Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync("Subject: " + report.Subject + "\n\n" + report.Body);
                copied = true;
            }
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Feedback.Copy", ex);
        }

        if (_links.Open(FeedbackDelivery.MailtoUri(report)))
        {
            ShowStatus(reason + " Your email app should now be open with the report filled in. Press send there."
                + (copied ? " The full report is also on your clipboard if anything was cut off." : string.Empty), "DarkSecondaryBrush");
            CancelButton.Content = "Close";
        }
        else
        {
            ShowStatus(reason + $" No email app opened. {(copied ? "The report is on your clipboard; " : string.Empty)}please email it to {FeedbackDelivery.FeedbackEmail}.",
                "WarningBrush");
        }
    }

    private void OpenIssue()
    {
        if (string.IsNullOrWhiteSpace(MessageInput.Text))
            return;
        if (_links.Open(FeedbackReportBuilder.BuildGitHubIssueUri(Submission, GitHubFieldLimit)))
        {
            ShowStatus("GitHub's issue form should now be open in your browser with your report filled in. Sign in and press Submit there.", "DarkSecondaryBrush");
            CancelButton.Content = "Close";
        }
        else
        {
            ShowStatus("Couldn't open the browser.", "WarningBrush");
        }
    }

    private void ShowStatus(string text, string brush)
    {
        StatusText.Text = text;
        StatusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable(brush).ToBinding();
        StatusText.IsVisible = true;
    }
}
