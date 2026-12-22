using Avalonia.Controls;
using Avalonia.Media;
using Axiom.Core;

namespace Axiom.Desktop.Views;

/// <summary>Settings › Usage: how much of the Axiom subscription's session and weekly allowance is used.</summary>
public sealed partial class UsagePage : UserControl
{
    private AxiomCloudAccount? _account;

    public UsagePage()
    {
        InitializeComponent();
        OpenCloudButton.Click += (_, _) => CloudRequested?.Invoke();
        SessionTrack.SizeChanged += (_, _) => Load();
        WeekTrack.SizeChanged += (_, _) => Load();
    }

    public event Action? CloudRequested;

    internal void Attach(AppSession session)
    {
        _account = session.Account;
        _account.Changed += Load;
        RefreshButton.Click += async (_, _) =>
        {
            RefreshButton.IsEnabled = false;
            try { await _account.RefreshAsync(); }
            finally { RefreshButton.IsEnabled = true; }
        };
        Load();
    }

    public void Load()
    {
        if (_account == null)
            return;
        AxiomUsageView usage = _account.Usage;
        Notice.IsVisible = usage.Notice != null;
        NoticeText.Text = usage.Notice;
        SessionReset.Text = usage.SessionReset;
        SessionPercent.Text = usage.SessionPercent;
        WeekReset.Text = usage.WeekReset;
        WeekPercent.Text = usage.WeekPercent;
        Footer.Text = usage.Footer;
        Fill(SessionTrack, SessionFill, usage.SessionFill);
        Fill(WeekTrack, WeekFill, usage.WeekFill);
    }

    private static void Fill(Border track, Border fill, double percent)
    {
        double width = track.Bounds.Width;
        fill.Width = percent <= 0 || width <= 0 ? 0 : Math.Min(width, Math.Max(4, width * percent / 100));
        fill.Background = Brush.Parse(percent >= 100 ? "#EF4444" : percent >= 85 ? "#E0A030" : "#3B82F6");
    }
}
