using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Axiom.Core;
using Axiom.Core.Updates;

namespace Axiom.Desktop.Views;

public sealed partial class SettingsPanel : UserControl
{
    public SettingsPanel()
    {
        InitializeComponent();
        foreach (Button button in Nav.Children.OfType<Button>())
            button.Click += (_, _) => ShowPage((string)button.Tag!);
    }

    public event Action? Closed;

    private AxiomCloudAccount? _account;

    internal void Attach(AppSession session, UpdateController updates)
    {
        _account = session.Account;
        Inference.Attach(session);
        Cloud.Attach(session);
        Connectors.Attach(session);
        General.Attach(session, updates);
        General.ProfileRequested += () => ShowPage("Profile");
        Profile.BackRequested += () => ShowPage("General");
        Usage.Attach(session);
        Usage.CloudRequested += () => ShowPage("Cloud");
        Cloud.UsageRequested += () => ShowPage("Usage");
        VersionLabel.Text = "Version " + updates.VersionText;
        CloseButton.Click += (_, _) => Closed?.Invoke();
    }

    /// <summary>Settings always opens on Inference, as on Windows.</summary>
    public void Load()
    {
        ShowPage("Inference");
        Motion.Appear(this);
        Motion.Appear(Card, fromX: 28);
    }

    internal void SetCompact(bool compact)
    {
        Card.Margin = compact ? new Avalonia.Thickness(16) : new Avalonia.Thickness(28, 26);
        Card.Padding = compact ? new Avalonia.Thickness(18, 14) : new Avalonia.Thickness(24, 18);
    }

    internal void ShowPage(string page)
    {
        (string Name, Control View)[] pages = [("Inference", Inference), ("Cloud", Cloud), ("Connectors", Connectors), ("General", General), ("Profile", Profile), ("Usage", Usage)];
        foreach ((string name, Control view) in pages)
            view.IsVisible = name == page;
        foreach (Button button in Nav.Children.OfType<Button>())
            button.Classes.Set("on", (string)button.Tag! == (page == "Profile" ? "General" : page));
        Scroll.Offset = default;
        if (page is "Cloud" or "Usage" && _account is { SignedIn: true } account)
            _ = account.RefreshAsync();
        if (page == "Inference")
            Inference.Load();
        else if (page == "Cloud")
            Cloud.Load();
        else if (page == "Connectors")
            Connectors.Load();
        else if (page == "General")
            General.Load();
        else if (page == "Profile")
            Profile.Load();
        else if (page == "Usage")
            Usage.Load();
    }

    internal void FocusAccountEmail() => BringTo(Cloud.EmailInput);
    internal void FocusOpenRouterKey() => BringTo(Cloud.KeyInput);
    internal void FocusServerAddress() => BringTo(Cloud.AddressInput);

    private void BringTo(Control box)
    {
        ShowPage("Cloud");
        Dispatcher.UIThread.Post(() =>
        {
            box.Focus();
            box.BringIntoView();
        }, DispatcherPriority.Background);
    }
}
