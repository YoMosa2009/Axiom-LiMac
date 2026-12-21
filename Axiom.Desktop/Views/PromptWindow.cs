using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Axiom.Desktop.Views;

/// <summary>A small dialog in the app's look: a question, or one line of text.</summary>
internal sealed class PromptWindow : Window
{
    private PromptWindow(string title, Control body, string confirm, Func<string?> result)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("NotebookSurfaceBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("NotebookTextBrush").ToBinding();
        this[!FontFamilyProperty] = this.GetResourceObservable("AppUiFont").ToBinding();

        var cancel = new Button { Content = "Cancel", Height = 32, MinWidth = 90, IsCancel = true, Theme = Look("QuietButton") };
        var accept = new Button { Content = confirm, Height = 32, MinWidth = 90, IsDefault = true, Theme = Look("AccentButton") };
        cancel.Click += (_, _) => Close(null);
        accept.Click += (_, _) => Close(result());
        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 18,
            Children = { body, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, accept } } },
        };
        if (body is TextBox box)
            Opened += (_, _) => { box.Focus(); box.SelectAll(); };
    }

    private static ControlTheme Look(string key) => (ControlTheme)Application.Current!.FindResource(key)!;

    public static async Task<bool> ConfirmAsync(Window owner, string title, string question, string confirm) =>
        await new PromptWindow(title, new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap }, confirm, () => "yes").ShowDialog<string?>(owner) != null;

    public static Task<string?> AskTextAsync(Window owner, string title, string value, string confirm)
    {
        var box = new TextBox { Text = value, Classes = { "field" } };
        return new PromptWindow(title, box, confirm, () => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim()).ShowDialog<string?>(owner);
    }
}
