using Avalonia.Input.Platform;
using Avalonia.Threading;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The Axiom Cloud account in the main window: the suggestion above the message box, and coming back from a checkout.</summary>
public sealed partial class MainWindow
{
    private bool _suggestionDismissed;

    private void AttachAccount()
    {
        _session.Account.IsBusy = () => _reply != null || _session.WorkplaceIsRunning;
        _session.Account.CopyText = async text =>
        {
            if (Clipboard is not { } clipboard)
                return false;
            try
            {
                await clipboard.SetTextAsync(text);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException)
            {
                return false;
            }
        };
        _session.Account.Changed += () =>
        {
            if (_session.Account.HasAllowance)
                CloudSuggestion.IsVisible = false;
        };
        Activated += (_, _) => _ = _session.Account.SyncOnReturnAsync();
        SuggestionButton.Click += (_, _) =>
        {
            CloudSuggestion.IsVisible = false;
            ShowSettings(true);
            Settings.ShowPage("Cloud");
        };
        DismissSuggestionButton.Click += (_, _) =>
        {
            _suggestionDismissed = true;
            CloudSuggestion.IsVisible = false;
        };
        _session.Engine.Speed.LiveChanged += () => Dispatcher.UIThread.Post(() =>
        {
            (GenerationStatsSnapshot? stats, string mode, bool live) = _session.Engine.Speed.Read();
            if (!live && mode == "Local")
                Suggest(CloudUpgradeSuggestionPolicy.TryEvaluateSlowLocal(!_session.UsingLocal, _session.Account.HasPaidPlan, _suggestionDismissed, stats));
        });
    }

    /// <summary>Shows a hint about Axiom Cloud, unless the user has a plan or closed one before.</summary>
    internal void Suggest(CloudUpgradeSuggestion? suggestion)
    {
        if (suggestion == null || _suggestionDismissed || _session.Account.HasAllowance)
            return;
        SuggestionTitle.Text = suggestion.Headline;
        SuggestionText.Text = suggestion.Detail;
        SuggestionButton.Content = suggestion.ActionLabel;
        CloudSuggestion.IsVisible = true;
    }

    /// <summary>A picture was sent to a local model that cannot see.</summary>
    private void SuggestVision()
    {
        if (_session.UsingLocal && !_session.Local.UsesCli && _session.Chats.Current.AttachedDocuments.Any(file => file.IsPending && file.IsImage))
            Suggest(CloudUpgradeSuggestionPolicy.TryEvaluateLocalVisionMissing(false, _session.Account.HasPaidPlan, _suggestionDismissed, hasLocalVisionProjector: _session.Local.HasVision));
    }

    private void AfterReply(Exception? failure)
    {
        if (failure is OpenRouterKeyExhaustedException exhausted)
            Suggest(CloudUpgradeSuggestionPolicy.TryEvaluateByokExhausted(exhausted.IsCustomEndpoint, _session.Account.HasPaidPlan, _suggestionDismissed, exhausted.IsDailyLimit));
        else if (!_session.UsingLocal && _session.Cloud.IsManagedEndpointModel(_session.Engine.ModelId))
            _ = _session.Account.RefreshAsync();
    }
}
