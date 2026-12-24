using Avalonia.Controls;
using Axiom.Core;

namespace Axiom.Desktop.Views;

/// <summary>Settings › Cloud AI: signing in to Axiom Cloud, the free trial and the subscription.</summary>
public sealed partial class AxiomCloudCard : UserControl
{
    private const string Terms = "https://github.com/YoMosa2009/Axiom-Harness/blob/main/TERMS.md";
    private const string Privacy = "https://github.com/YoMosa2009/Axiom-Harness/blob/main/PRIVACY.md";

    private AxiomCloudAccount? _account;

    public AxiomCloudCard() => InitializeComponent();

    public event Action? UsageRequested;

    internal void Attach(AppSession session)
    {
        AxiomCloudAccount account = _account = session.Account;
        TermsButton.Click += (_, _) => session.Platform.Links.Open(Terms);
        PrivacyButton.Click += (_, _) => session.Platform.Links.Open(Privacy);
        ViewUsageButton.Click += (_, _) => UsageRequested?.Invoke();
        SendCodeButton.Click += (_, _) => _ = account.SendCodeAsync(EmailBox.Text ?? string.Empty);
        ConfirmButton.Click += async (_, _) =>
        {
            string code = CodeBox.Text ?? string.Empty;
            CodeBox.Text = string.Empty;
            await account.ConfirmAsync(EmailBox.Text ?? string.Empty, code, RecoveryBox.Text ?? string.Empty);
            if (account.SignedIn)
                RecoveryBox.Text = string.Empty;
        };
        RecoverButton.Click += (_, _) =>
        {
            CodeBox.Text = RecoveryBox.Text = string.Empty;
            account.ToggleRecovery();
        };
        SignOutButton.Click += (_, _) => _ = account.SignOutAsync();
        TrialButton.Click += (_, _) => _ = account.StartTrialAsync();
        SubscribeButton.Click += (_, _) => _ = account.OpenBillingAsync(portal: false);
        ManageButton.Click += (_, _) => _ = account.OpenBillingAsync(portal: true);
        RefreshButton.Click += (_, _) => _ = account.RefreshBillingAsync();
        UseButton.Click += (_, _) => account.ToggleUse();
        RecoveryKeyButton.Click += async (_, _) =>
        {
            if (account.HasUncopiedRecoveryKey || await PromptWindow.ConfirmAsync((Window)TopLevel.GetTopLevel(this)!, "New Axiom recovery key",
                "A new recovery key replaces any previous one. Save it privately in a password manager.", "OK"))
                await account.CopyRecoveryKeyAsync();
        };
        account.Changed += Show;
        Show();
    }

    private void Show()
    {
        AxiomCloudAccount account = _account!;
        Unconfigured.IsVisible = !account.IsAvailable;
        AccountPanel.IsVisible = account.IsAvailable;
        AccountPanel.IsEnabled = !account.IsWorking;
        Message.Text = account.Message;
        SignInForm.IsVisible = !account.SignedIn;
        SignOutPart.IsVisible = account.SignedIn;
        RecoveryPart.IsVisible = account.IsRecovering;
        ConfirmButton.Content = account.IsRecovering ? "Recover account" : "Create account or sign in";
        RecoverButton.Content = account.IsRecovering ? "Back to sign-in" : "Recover with key";

        bool sandbox = account.Status?.Sandbox == true;
        SubscriptionPanel.IsVisible = account.Status != null;
        SandboxTitle.IsVisible = sandbox;
        SubscriptionText.Text = account.SubscriptionText;
        TrialButton.IsVisible = account.ShowsTrial;
        TrialButton.Content = account.TrialText;
        SubscribeButton.IsVisible = !account.HasPaidPlan;
        SubscribeButton.Content = sandbox ? "Test checkout" : "Subscribe — $9/mo";
        UseButton.IsVisible = account.ShowsEndpointToggle;
        UseButton.Content = account.EndpointToggleText;
        ManageButton.IsVisible = account.ShowsManage;
        ManageButton.Content = sandbox ? "Manage test subscription" : "Manage billing";
        RefreshButton.IsVisible = account.ShowsRefresh;

        ViewUsageButton.IsVisible = account.SignedIn && account.HasAllowance;
        RecoveryKeyButton.IsVisible = account.ShowsRecoveryKey;
        RecoveryKeyButton.Content = account.RecoveryKeyText;
    }
}
