using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>"Create custom Skill", with the fields and wording of the Windows dialog.</summary>
internal sealed class CustomSkillWindow : Window
{
    private readonly TextBox _name = Field("Example: Product brief writer", 40, lines: false);
    private readonly TextBox _description = Field("What this Skill helps the model do", 64, lines: true);
    private readonly ComboBox _delivery = new() { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12, SelectedIndex = 0 };
    private readonly TextBox _instructions = Field("Write the repeatable procedure the model should follow...", 160, lines: true);
    private readonly TextBox _terms = Field("Comma-separated words or phrases, e.g. product brief, PRD, requirements", 58, lines: true);

    public CustomSkillWindow()
    {
        Title = "Create custom Skill";
        Width = 560;
        Height = 740;
        MinWidth = 480;
        MinHeight = 620;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("NotebookSurfaceBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("NotebookTextBrush").ToBinding();
        this[!FontFamilyProperty] = this.GetResourceObservable("AppUiFont").ToBinding();

        foreach ((string label, _) in CapabilityPanelText.Deliveries)
            _delivery.Items.Add(label);
        _delivery.SelectedIndex = 0;
        ToolTip.SetTip(_delivery, "Chat answers stay in the transcript. Canvas Skills return a rendered artifact instead.");
        Avalonia.Automation.AutomationProperties.SetName(_delivery, "Delivers");

        var cancel = new Button { Content = "Cancel", Width = 88, Height = 36, IsCancel = true, Theme = Look("QuietButton"), BorderThickness = new Thickness(1) };
        cancel[!BorderBrushProperty] = this.GetResourceObservable("NotebookBorderBrush").ToBinding();
        var create = new Button { Content = "Create & attach", Width = 126, Height = 36, IsDefault = true, Theme = Look("AccentButton") };
        cancel.Click += (_, _) => Close(null);
        create.Click += (_, _) => _ = SubmitAsync();
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 14, 0, 0), Children = { cancel, create } };
        DockPanel.SetDock(footer, Dock.Bottom);

        var fields = new Grid { RowDefinitions = new("Auto,Auto,Auto,Auto,*,Auto") };
        Control[] rows =
        [
            new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "Create custom Skill", FontSize = 22, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = CapabilityPanelText.CustomSkillIntro, FontSize = 11, LineHeight = 16, TextWrapping = TextWrapping.Wrap, Classes = { "muted" }, Margin = new Thickness(0, 4, 0, 4) },
                },
            },
            Labelled("Name", _name),
            Labelled("Description", _description),
            Labelled("Delivers", _delivery),
            Labelled("Instructions", _instructions),
            Labelled("Activation terms", _terms),
        ];
        for (int row = 0; row < rows.Length; row++)
        {
            Grid.SetRow(rows[row], row);
            fields.Children.Add(rows[row]);
        }
        Content = new DockPanel { Margin = new Thickness(22), Children = { footer, fields } };
        Opened += (_, _) => _name.Focus();
    }

    internal void Fill(string name, string instructions, int delivery)
    {
        _name.Text = name;
        _instructions.Text = instructions;
        _delivery.SelectedIndex = delivery;
    }

    internal async Task SubmitAsync()
    {
        if (string.IsNullOrWhiteSpace(_name.Text) || string.IsNullOrWhiteSpace(_instructions.Text))
        {
            await PromptWindow.ConfirmAsync(this, "Create Skill", CapabilityPanelText.CustomSkillIncomplete, "OK");
            return;
        }
        Close(new CustomSkillDraft(_name.Text.Trim(), _description.Text?.Trim() ?? string.Empty, _instructions.Text.Trim(), _terms.Text?.Trim() ?? string.Empty,
            CapabilityPanelText.Deliveries[Math.Max(0, _delivery.SelectedIndex)].Format));
    }

    /// <summary>The hint is a tooltip, as on Windows.</summary>
    private static TextBox Field(string hint, double height, bool lines)
    {
        var box = new TextBox { MinHeight = height, AcceptsReturn = lines, TextWrapping = lines ? TextWrapping.Wrap : TextWrapping.NoWrap, FontSize = 12, Classes = { "field" } };
        if (lines)
            box.VerticalContentAlignment = VerticalAlignment.Top;
        ToolTip.SetTip(box, hint);
        return box;
    }

    private static Control Labelled(string label, Control field)
    {
        Avalonia.Automation.AutomationProperties.SetName(field, label);
        var text = new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 5) };
        DockPanel.SetDock(text, Dock.Top);
        return new DockPanel { Children = { text, field } };
    }

    private static ControlTheme Look(string key) => (ControlTheme)Application.Current!.FindResource(key)!;
}
