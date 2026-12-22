using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Malx_AI;

namespace Axiom.Desktop.Views;

internal enum FirstRunGuideOutcome { Skipped, ModelDownloaded, ImportExistingModel, SetUpAxiomCloud, SetUpCloud, SetUpServer }

/// <summary>
/// The Windows first-run guide: how to run AI and, for this computer, its hardware, which models fit it, and the
/// download. The sidebar's "Download a model" opens it on the model page.
/// </summary>
internal sealed partial class FirstRunGuideWindow : Window
{
    // Plain-language blurbs, keyed by GGUF file name so a reordered list keeps them right.
    private static readonly Dictionary<string, string> Blurbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Qwen3-0.6B-Q4_0.gguf"] = "Tiny and quick. Fine for short questions; struggles with longer tasks.",
        ["Qwen3-1.7B-Q4_K_M.gguf"] = "Small. Good for everyday chat on modest hardware.",
        ["Qwen3-4B-Q4_K_M.gguf"] = "Balanced. Good answers, coding help and tool use.",
        ["Qwen3-8B-Q4_K_M.gguf"] = "The strongest of these. Best answers; wants a graphics card or plenty of memory.",
    };

    /// <summary>What can be downloaded. Test builds put a small file from a local server here.</summary>
    internal static IReadOnlyList<ModelDownloadRecommendation> Models { get; set; } = DefaultModelDownloadService.AvailableModels;

    private readonly List<(Button Card, Ellipse Dot, ModelDownloadRecommendation Model)> _cards = [];
    private ModelDownloadRecommendation? _selected;
    private CancellationTokenSource? _download;
    private bool _hardwareRequested, _closeAfterCancel;

    public FirstRunGuideOutcome Outcome { get; private set; }
    public string DownloadedModelPath { get; private set; } = string.Empty;

    public FirstRunGuideWindow() : this(false) { }

    public FirstRunGuideWindow(bool startOnModelPage)
    {
        InitializeComponent();
        ChooseLocalButton.Click += (_, _) => ShowLocalPage();
        ChooseAxiomCloudButton.Click += (_, _) => Finish(FirstRunGuideOutcome.SetUpAxiomCloud);
        ChooseCloudButton.Click += (_, _) => Finish(FirstRunGuideOutcome.SetUpCloud);
        ChooseServerButton.Click += (_, _) => Finish(FirstRunGuideOutcome.SetUpServer);
        SkipButton.Click += (_, _) => Close();
        BackButton.Click += (_, _) =>
        {
            LocalPage.IsVisible = false;
            WelcomePage.IsVisible = true;
        };
        ImportButton.Click += (_, _) => Finish(FirstRunGuideOutcome.ImportExistingModel);
        DownloadButton.Click += (_, _) => _ = DownloadAsync();
        CancelButton.Click += (_, _) =>
        {
            if (_download == null)
                Close();
            else
                CancelDownload();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape)
                Close();
        };
        Closing += (_, e) =>
        {
            if (_download == null)
                return;
            e.Cancel = _closeAfterCancel = true; // close once the partial file is gone
            CancelDownload();
        };
        if (startOnModelPage)
        {
            Title = "Download a model";
            BackButton.IsVisible = false;
            ShowLocalPage();
        }
    }

    private void Finish(FirstRunGuideOutcome outcome)
    {
        Outcome = outcome;
        Close();
    }

    private void ShowLocalPage()
    {
        WelcomePage.IsVisible = false;
        LocalPage.IsVisible = true;
        if (_hardwareRequested)
            return;
        _hardwareRequested = true;
        _ = LoadHardwareAsync();
    }

    private async Task LoadHardwareAsync()
    {
        HardwareProfile? hardware = null;
        try
        {
            hardware = await Task.Run(HardwareProfiler.Capture);
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("FirstRunGuide", ex);
        }

        if (hardware == null)
        {
            CpuText.Text = RamText.Text = "Unknown";
            GpuText.Text = "Couldn't check";
            BuildCards(null);
            return;
        }

        CpuText.Text = $"{hardware.LogicalProcessorCount} threads";
        RamText.Text = $"{Math.Round(hardware.AvailableRamGb):0} GB";
        double vramGb = hardware.TotalVramGb > 0 ? hardware.TotalVramGb : hardware.AvailableVramGb;
        bool known = hardware.PrimaryGpuName is { Length: > 0 } name && !name.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
        (string text, string tip) = hardware switch
        {
            { UnifiedMemory: true } => ($"{hardware.PrimaryGpuName} · {Math.Round(vramGb):0} GB", "The graphics part shares the computer's memory. Models that fit in its share run fastest."),
            { HasUsableGpu: true } when vramGb > 0 => ($"{hardware.PrimaryGpuName} · {Math.Round(vramGb):0} GB", "Models that fit in this card's memory run fastest."),
            { HasUsableGpu: true } => (hardware.PrimaryGpuName, "Axiom couldn't read this card's memory size."),
            _ when known => ($"{hardware.PrimaryGpuName} (not used)", "Axiom speeds up NVIDIA and AMD graphics cards with Vulkan installed, so models run on the processor."),
            _ => ("None that Axiom can use", "Models will run on the processor."),
        };
        GpuText.Text = text;
        ToolTip.SetTip(GpuText, tip);
        BuildCards(DefaultModelDownloadService.ToFitHardware(hardware));
    }

    private void BuildCards(LocalModelFitHardware? hardware)
    {
        LocalModelFitCandidate[] candidates = Models.Select(DefaultModelDownloadService.ToFitCandidate).ToArray();
        int recommended = hardware == null ? -1 : LocalModelFitAdvisor.ChooseRecommendedIndex(candidates, hardware);
        for (int i = 0; i < Models.Count; i++)
            AddCard(Models[i], candidates[i].FileSizeGb, hardware == null ? null : LocalModelFitAdvisor.Assess(candidates[i], hardware), i == recommended);
        if (Models.Count > 0)
            Select(Models[recommended >= 0 ? recommended : Math.Min(1, Models.Count - 1)]);
    }

    private void AddCard(ModelDownloadRecommendation model, double sizeGb, LocalModelFitResult? fit, bool recommended)
    {
        var dot = new Ellipse { Width = 14, Height = 14, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new TextBlock { Text = ShortName(model), FontSize = 14, FontWeight = FontWeight.SemiBold });
        if (recommended)
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 1, 7, 2),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "Recommended", FontSize = 10, FontWeight = FontWeight.SemiBold },
            };
            badge[!Border.BackgroundProperty] = badge.GetResourceObservable("AccentSoftBrush").ToBinding();
            title.Children.Add(badge);
        }

        string fileName = System.IO.Path.GetFileName(model.Manifest.DestinationPath);
        var blurb = new TextBlock { Text = Blurbs.GetValueOrDefault(fileName, fileName), Classes = { "cardText" } };
        var fitLine = new TextBlock { Text = $"{sizeGb:0.0} GB download" + (fit == null ? string.Empty : " · " + fit.Summary), FontSize = 11, Margin = new Thickness(0, 4, 0, 0) };
        string colour = fit?.Fit switch
        {
            LocalModelFit.RunsOnGpu => "SuccessBrush",
            LocalModelFit.Tight => "WarningBrush",
            LocalModelFit.TooLarge => "DangerBrush",
            _ => "MutedTextBrush",
        };
        fitLine[!TextBlock.ForegroundProperty] = fitLine.GetResourceObservable(colour).ToBinding();

        var text = new StackPanel { Children = { title, blurb, fitLine } };
        Grid.SetColumn(text, 1);
        var card = new Button
        {
            Content = new Grid { ColumnDefinitions = new ColumnDefinitions("32,*"), Children = { dot, text } },
            Classes = { "guideCard" },
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 0, 0, 8),
            IsEnabled = fit?.Fit != LocalModelFit.TooLarge,
        };
        Avalonia.Automation.AutomationProperties.SetName(card, model.DisplayName);
        card.Click += (_, _) => Select(model);
        _cards.Add((card, dot, model));
        ModelList.Children.Add(card);
        Paint(card, dot, false);
    }

    private static void Paint(Button card, Ellipse dot, bool selected)
    {
        card[!BorderBrushProperty] = card.GetResourceObservable(selected ? "PrimaryAccentBrush" : "NotebookBorderBrush").ToBinding();
        dot[!Shape.StrokeProperty] = dot.GetResourceObservable(selected ? "PrimaryAccentBrush" : "BorderStrongBrush").ToBinding();
        if (selected)
            dot[!Shape.FillProperty] = dot.GetResourceObservable("PrimaryAccentBrush").ToBinding();
        else
            dot.Fill = Brushes.Transparent;
    }

    private static string ShortName(ModelDownloadRecommendation model) => model.DisplayName.Replace("Axiom ", string.Empty);

    private void Select(ModelDownloadRecommendation model)
    {
        if (_download != null)
            return;
        _selected = model;
        foreach (var (card, dot, other) in _cards)
            Paint(card, dot, ReferenceEquals(other, model));
        DownloadButton.Content = $"Download {ShortName(model)} ({model.Manifest.ExpectedSizeBytes / 1024d / 1024d / 1024d:0.0} GB)";
        DownloadButton.IsEnabled = true;
    }

    private async Task DownloadAsync()
    {
        if (_download != null || _selected == null)
            return;
        using var cancellation = _download = new CancellationTokenSource();
        SetDownloading(true);
        CancelButton.Content = "Cancel download";
        ErrorLine.IsVisible = false;
        ProgressPanel.IsVisible = true;
        ProgressLine.Text = "Starting the download…";
        var progress = new Progress<ModelDownloadProgress>(ShowProgress);
        try
        {
            var service = new DefaultModelDownloadService(_selected);
            DownloadedModelPath = await Task.Run(() => service.DownloadAsync(progress, cancellation.Token));
            _download = null;
            Finish(FirstRunGuideOutcome.ModelDownloaded);
        }
        catch (OperationCanceledException)
        {
            _download = null;
            Progress.IsIndeterminate = false;
            ProgressLine.Text = "Download cancelled. The partial file was removed.";
            SetDownloading(false);
            if (_closeAfterCancel)
                Close();
        }
        catch (Exception ex)
        {
            _download = null;
            Progress.IsIndeterminate = false;
            ProgressPanel.IsVisible = false;
            ErrorLine.Text = ex is HttpRequestException ? "Network error. Check your internet connection and try again. " + ex.Message : ex.Message;
            ErrorLine.IsVisible = true;
            SetDownloading(false);
            DownloadButton.Content = "Try again";
        }
    }

    private void SetDownloading(bool downloading)
    {
        DownloadButton.IsEnabled = !downloading && _selected != null;
        ImportButton.IsEnabled = BackButton.IsEnabled = !downloading;
        CancelButton.IsEnabled = true;
        if (!downloading)
            CancelButton.Content = "Not now";
        foreach (var (card, _, _) in _cards)
            card.IsHitTestVisible = !downloading;
    }

    private void CancelDownload()
    {
        CancelButton.IsEnabled = false;
        ProgressLine.Text = "Cancelling and removing the partial file…";
        _download?.Cancel();
    }

    private void ShowProgress(ModelDownloadProgress progress)
    {
        if (_download == null || _download.IsCancellationRequested)
            return; // a report that was still on its way
        Progress.IsIndeterminate = progress.Stage is ModelDownloadStage.CheckingExistingFile or ModelDownloadStage.Verifying;
        switch (progress.Stage)
        {
            case ModelDownloadStage.CheckingExistingFile:
                ProgressLine.Text = "Found an earlier download. Checking it…";
                break;
            case ModelDownloadStage.Verifying:
                ProgressLine.Text = "Checking the file is complete and untouched…";
                break;
            case ModelDownloadStage.Complete:
                Progress.Value = 100;
                ProgressLine.Text = "Done. Loading the model…";
                break;
            default:
                double percent = progress.TotalBytes <= 0 ? 0 : Math.Clamp(progress.BytesDownloaded * 100d / progress.TotalBytes, 0, 100);
                Progress.Value = percent;
                ProgressLine.Text = $"{percent:F0}%  ·  {progress.BytesDownloaded / 1024d / 1024d:N0} of {progress.TotalBytes / 1024d / 1024d:N0} MB";
                break;
        }
    }
}
