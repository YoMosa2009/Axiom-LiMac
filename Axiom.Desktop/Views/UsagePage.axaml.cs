using Avalonia.Controls;

namespace Axiom.Desktop.Views;

public sealed partial class UsagePage : UserControl
{
    public UsagePage()
    {
        InitializeComponent();
        OpenCloudButton.Click += (_, _) => CloudRequested?.Invoke();
    }

    public event Action? CloudRequested;
}
