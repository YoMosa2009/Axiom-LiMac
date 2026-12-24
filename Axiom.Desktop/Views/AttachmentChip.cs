using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>One staged file above the message box: a thumbnail for a picture, a tile with the name for anything else.</summary>
internal sealed class AttachmentChip : Border
{
    private const double TileSize = 52;

    public string FileName { get; }

    /// <summary>The files a tray shows, so that only a new one is animated when it is filled again.</summary>
    public static HashSet<string> NamesIn(Panel tray) => tray.Children.OfType<AttachmentChip>().Select(chip => chip.FileName).ToHashSet();

    public AttachmentChip(AttachmentPreviewItem item, ChatDocumentAttachment file, Avalonia.Styling.ControlTheme quiet, Action onRemove)
    {
        FileName = item.Name;
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(4);
        Margin = new Thickness(0, 0, 8, 8);
        this[!BackgroundProperty] = Brush("SurfaceRaisedBrush");
        this[!BorderBrushProperty] = Brush("NotebookBorderBrush");
        ToolTip.SetTip(this, item.BuildTooltip());
        AutomationProperties.SetName(this, $"Attachment {item.Number}: {item.Name}");

        var layout = new StackPanel { Orientation = Orientation.Horizontal, Children = { Tile(item, file) } };
        if (!item.IsImage)
            layout.Children.Add(new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(9, 0, 22, 0),
                Children =
                {
                    new TextBlock { Text = item.Name, FontSize = 12, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 },
                    new TextBlock { Text = $"{item.KindLabel} • {item.SizeLabel}", Classes = { "muted" }, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 },
                },
            });

        var button = new Button
        {
            Theme = quiet,
            Width = 18, Height = 18, Padding = new Thickness(0), CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            [!BackgroundProperty] = Brush("NotebookBackgroundBrush"),
            [!BorderBrushProperty] = Brush("NotebookBorderBrush"),
            Content = new Avalonia.Controls.Shapes.Path
            {
                Width = 7, Height = 7, Stretch = Stretch.Uniform, StrokeThickness = 1.3,
                Data = Geometry.Parse("M0,0 L7,7 M7,0 L0,7"),
                [!Avalonia.Controls.Shapes.Shape.StrokeProperty] = Brush("NotebookTextBrush"),
            },
        };
        ToolTip.SetTip(button, $"Remove {item.Name}");
        AutomationProperties.SetName(button, $"Remove {item.Name}");
        button.Click += (_, _) => onRemove();
        Child = new Panel { Children = { layout, button } };
    }

    private Control Tile(AttachmentPreviewItem item, ChatDocumentAttachment file)
    {
        var tile = new Border { Width = TileSize, Height = TileSize, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), ClipToBounds = true };
        tile[!BackgroundProperty] = Brush("NotebookBackgroundBrush");
        tile[!BorderBrushProperty] = Brush("NotebookBorderBrush");
        if (item.IsImage && Pictures.Thumbnail(file.Base64Data) is { } picture)
        {
            tile.Child = new Image { Source = picture, Stretch = Stretch.UniformToFill };
            return tile;
        }
        tile.Child = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 3,
            Children =
            {
                // Drawn, because not every Linux desktop has a font with the emoji that Windows shows here.
                new Avalonia.Controls.Shapes.Path
                {
                    Width = 15, Height = 18, Stretch = Stretch.Uniform, StrokeThickness = 1.3, HorizontalAlignment = HorizontalAlignment.Center,
                    Data = Geometry.Parse("M1,1 L9,1 L14,6 L14,17 L1,17 Z M9,1 L9,6 L14,6 M4,10 L11,10 M4,13 L11,13"),
                    [!Avalonia.Controls.Shapes.Shape.StrokeProperty] = Brush("NotebookTextBrush"),
                },
                new TextBlock { Text = item.GetExtensionLabel(), Classes = { "muted" }, FontSize = 8, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
            },
        };
        return tile;
    }

    private Avalonia.Data.BindingBase Brush(string key) => this.GetResourceObservable(key).ToBinding();
}

/// <summary>Small copies of attached pictures.</summary>
internal static class Pictures
{
    private const int DecodeWidth = 440;
    private static readonly ConditionalWeakTable<string, string> PageSources = [];

    /// <summary>Null when the data is not a picture.</summary>
    public static Bitmap? Thumbnail(string base64)
    {
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(base64));
            var full = new Bitmap(stream);
            if (full.PixelSize.Width <= DecodeWidth)
                return full;
            using (full)
                return full.CreateScaledBitmap(new PixelSize(DecodeWidth, Math.Max(1, (int)((long)full.PixelSize.Height * DecodeWidth / full.PixelSize.Width))));
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogEventAsync("AttachmentPreview", $"Thumbnail failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// A picture for the transcript page, always decoded and written again as a small PNG, so the page never gets the
    /// original file. Empty when the source is not a picture.
    /// </summary>
    public static string PageSource(string source) => PageSources.GetValue(source, static key =>
    {
        using Bitmap? picture = Data(key) is { } data ? Thumbnail(data) : null;
        if (picture == null)
            return string.Empty;
        using var png = new MemoryStream();
        picture.Save(png, PngBitmapEncoderOptions.Default);
        return "data:image/png;base64," + Convert.ToBase64String(png.ToArray());
    });

    /// <summary>The Base64 data of a data: address or a picture file on this computer.</summary>
    private static string? Data(string source)
    {
        if (source.StartsWith("data:image/", StringComparison.Ordinal))
            return source.IndexOf(',') is > 0 and int comma ? source[(comma + 1)..] : null;
        try
        {
            return Path.IsPathFullyQualified(source) && new FileInfo(source) is { Exists: true, Length: < 40_000_000 } ? Convert.ToBase64String(File.ReadAllBytes(source)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A screenshot as a smaller JPEG for the model; unchanged when it cannot be read.</summary>
    public static (byte[] Bytes, string Mime) ForModel(byte[] png)
    {
        try
        {
            using var picture = new Bitmap(new MemoryStream(png));
            using var jpeg = new MemoryStream();
            picture.Save(jpeg, new JpegBitmapEncoderOptions { Quality = 85 });
            return (jpeg.ToArray(), "image/jpeg");
        }
        catch (Exception)
        {
            return (png, "image/png");
        }
    }

    /// <summary>The picture at full size, or null when it cannot be read.</summary>
    public static Bitmap? Full(string source)
    {
        try
        {
            return Data(source) is { } data ? new Bitmap(new MemoryStream(Convert.FromBase64String(data))) : null;
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogEventAsync("Pictures", $"Picture not opened: {ex.Message}");
            return null;
        }
    }
}
