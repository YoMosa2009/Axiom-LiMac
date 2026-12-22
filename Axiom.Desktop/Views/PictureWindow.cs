using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Axiom.Desktop.Views;

/// <summary>A screenshot at full size, or fitted to the window when it is larger.</summary>
internal sealed class PictureWindow : Window
{
    private PictureWindow(Bitmap picture)
    {
        Title = "Picture";
        Width = Math.Clamp(picture.Size.Width, 420, 1200);
        Height = Math.Clamp(picture.Size.Height, 300, 800);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("NotebookBackgroundBrush").ToBinding();
        Content = new Image { Source = picture, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => picture.Dispose();
    }

    public static void Open(Window owner, string source)
    {
        if (Pictures.Full(source) is { } picture)
            new PictureWindow(picture).Show(owner);
    }
}
