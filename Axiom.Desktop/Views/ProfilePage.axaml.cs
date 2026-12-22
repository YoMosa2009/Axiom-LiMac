using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>Settings › General › Your Profile: the name, the streaks and a year of token activity.</summary>
public sealed partial class ProfilePage : UserControl
{
    private TokenActivityViewMode _mode = TokenActivityViewMode.Daily;

    public ProfilePage()
    {
        InitializeComponent();
        BackButton.Click += (_, _) => BackRequested?.Invoke();
        NameButton.Click += (_, _) => _ = EditNameAsync();
        foreach (Button button in Modes.Children.OfType<Button>())
        {
            button.Click += (_, _) =>
            {
                _mode = Enum.Parse<TokenActivityViewMode>((string)button.Tag!);
                Load();
            };
        }
        UserProfileStatsService.Shared.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (IsEffectivelyVisible)
                Load();
        });
        AppTheme.Changed += (_, _) =>
        {
            if (IsEffectivelyVisible)
                Load();
        };
    }

    public event Action? BackRequested;

    public void Load()
    {
        UserProfileSummary summary = UserProfileStatsService.Shared.GetSummary(DateTime.Now);
        NameText.Text = summary.DisplayName;
        LifetimeText.Text = summary.FormattedLifetimeTokens;
        LongestText.Text = $"{summary.LongestStreakDays} days";
        CurrentText.Text = $"{summary.CurrentStreakDays} days";
        foreach (Button button in Modes.Children.OfType<Button>())
            button.Classes.Set("on", (string)button.Tag! == _mode.ToString());

        AppThemePalette palette = AppTheme.Current;
        Color empty = Color.Parse(palette.Surface), accent = Color.Parse(palette.Accent);
        IBrush[] levels = [.. new[] { Blend(empty, Colors.White, 0.04), Blend(empty, accent, 0.30), Blend(empty, accent, 0.52), Blend(empty, accent, 0.76), accent }
            .Select(colour => new SolidColorBrush(colour))];

        TokenHeatmapGrid grid = UserProfileStatsService.Shared.BuildHeatmap(_mode, DateTime.Now, 52);
        Heatmap.Columns = grid.Weeks;
        Heatmap.Rows = grid.DaysPerWeek;
        Heatmap.Children.Clear();
        for (int day = 0; day < grid.DaysPerWeek; day++)
        {
            for (int week = 0; week < grid.Weeks; week++)
            {
                int index = week * grid.DaysPerWeek + day;
                TokenHeatmapCell cell = index < grid.Cells.Count ? grid.Cells[index] : new TokenHeatmapCell(DateTime.Today, 0, 0, string.Empty);
                var square = new Border { Width = 10, Height = 10, Margin = new Thickness(1.5), CornerRadius = new CornerRadius(2.5), Background = levels[Math.Clamp(cell.IntensityLevel, 0, 4)] };
                ToolTip.SetTip(square, string.IsNullOrWhiteSpace(cell.TooltipText) ? null : cell.TooltipText);
                Heatmap.Children.Add(square);
            }
        }

        Months.Children.Clear();
        Months.ColumnDefinitions.Clear();
        for (int week = 0; week < grid.Weeks; week++)
            Months.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (int week = 0; week < grid.MonthLabels.Count && week < grid.Weeks; week++)
        {
            if (string.IsNullOrEmpty(grid.MonthLabels[week]))
                continue;
            var label = new TextBlock { Text = grid.MonthLabels[week], FontSize = 9.5, Foreground = new SolidColorBrush(Color.Parse(palette.TextMuted)) };
            Grid.SetColumn(label, week);
            Grid.SetColumnSpan(label, Math.Min(4, grid.Weeks - week));
            Months.Children.Add(label);
        }
    }

    private static Color Blend(Color a, Color b, double amount) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * amount),
        (byte)Math.Round(a.G + (b.G - a.G) * amount),
        (byte)Math.Round(a.B + (b.B - a.B) * amount));

    private async Task EditNameAsync()
    {
        string? name = await PromptWindow.AskLineAsync((Window)TopLevel.GetTopLevel(this)!, "Your Name",
            "Enter your display name for Axiom Profile:", UserProfileStatsService.Shared.GetSummary().DisplayName);
        if (name == null)
            return;
        UserProfileStatsService.Shared.SetDisplayName(name);
        Load();
    }
}
