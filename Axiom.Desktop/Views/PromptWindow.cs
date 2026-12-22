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
    private PromptWindow(string title, Control body, string confirm, Func<string?> result, string? refuse = "Cancel", bool refuseByDefault = false)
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

        var cancel = new Button { Content = refuse, IsVisible = refuse != null, Height = 32, MinWidth = 90, IsCancel = true, Theme = Look("QuietButton") };
        var accept = new Button { Content = confirm, Height = 32, MinWidth = 90, IsDefault = !refuseByDefault, Theme = Look("AccentButton") };
        cancel.IsDefault = refuseByDefault;
        if (refuseByDefault)
            Opened += (_, _) => cancel.Focus();
        cancel.Click += (_, _) => Close(null);
        accept.Click += (_, _) => Close(result());
        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 18,
            Children = { body, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, accept } } },
        };
    }

    private static ControlTheme Look(string key) => (ControlTheme)Application.Current!.FindResource(key)!;

    public static async Task<bool> ConfirmAsync(Window owner, string title, string question, string confirm, string refuse = "Cancel") =>
        await new PromptWindow(title, Message(question), confirm, () => "yes", refuse).ShowDialog<string?>(owner) != null;

    /// <summary>A yes-or-no question where Enter means no.</summary>
    public static async Task<bool> AllowAsync(Window owner, string title, string question) =>
        await new PromptWindow(title, Message(question), "Yes", () => "yes", "No", refuseByDefault: true).ShowDialog<string?>(owner) != null;

    /// <summary>A message with one button.</summary>
    public static Task TellAsync(Window owner, string title, string message) =>
        new PromptWindow(title, Message(message), "OK", () => null, refuse: null).ShowDialog(owner);

    /// <summary>Asks for one line under a question. Null when cancelled; the line may be empty.</summary>
    public static Task<string?> AskLineAsync(Window owner, string title, string question, string value)
    {
        var box = new TextBox { Text = value, Classes = { "field" } };
        var window = new PromptWindow(title, new StackPanel { Spacing = 10, Children = { Message(question), box } }, "OK", () => box.Text?.Trim() ?? string.Empty);
        window.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        return window.ShowDialog<string?>(owner);
    }

    private static TextBlock Message(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    /// <summary>Asks for one line, or for a longer text when there is a <paramref name="hint"/> to show above it.</summary>
    public static Task<string?> AskTextAsync(Window owner, string title, string value, string confirm, string? hint = null)
    {
        var box = new TextBox { Text = value, Classes = { "field" } };
        Control body = box;
        if (hint != null)
        {
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.VerticalContentAlignment = VerticalAlignment.Top;
            box.Height = 220;
            body = new StackPanel { Spacing = 10, Children = { new TextBlock { Text = hint, FontSize = 12.5 }, box } };
        }
        var window = new PromptWindow(title, body, confirm, () => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim());
        if (hint != null)
            window.Width = 580;
        window.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        return window.ShowDialog<string?>(owner);
    }
}
