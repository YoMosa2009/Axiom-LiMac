using Avalonia.Controls;
using Axiom.Core;
using Axiom.Core.Updates;
using Malx_AI;

namespace Axiom.Desktop.Views;

public sealed partial class SettingsPanel : UserControl
{
    private AppSession? _session;

    internal void FocusOpenRouterKey() => BringTo(KeyBox);
    internal void FocusServerAddress() => BringTo(UrlBox);

    private static void BringTo(Control box) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        box.Focus();
        box.BringIntoView();
    }, Avalonia.Threading.DispatcherPriority.Background);

    public SettingsPanel() => InitializeComponent();

    public event Action? Closed;

    internal void Attach(AppSession session, UpdateController updates)
    {
        _session = session;
        Inference.Attach(session);
        VersionLabel.Text = "Version " + updates.VersionText;
        UpdateStatus.Text = updates.Status;
        updates.Changed += () =>
        {
            UpdateStatus.Text = updates.Status;
            CheckUpdatesButton.IsEnabled = !updates.IsChecking && !updates.IsBusy;
        };
        CheckUpdatesButton.Click += (_, _) => _ = updates.CheckAsync();
        ThemeBox.ItemsSource = AppTheme.Palettes.Select(palette => palette.DisplayName).ToList();
        ThemeBox.SelectionChanged += (_, _) =>
        {
            if (ThemeBox.SelectedIndex < 0 || AppTheme.Palettes[ThemeBox.SelectedIndex].Id == AppTheme.Current.Id)
                return;
            string id = AppTheme.Palettes[ThemeBox.SelectedIndex].Id;
            session.Settings.Set(AppTheme.ThemeSettingKey, id);
            AppTheme.Apply(id);
        };
        CompactionBox.IsChecked = session.Engine.CompactionEnabled;
        CompactionBox.IsCheckedChanged += (_, _) => session.Engine.CompactionEnabled = CompactionBox.IsChecked == true;
        CloseButton.Click += (_, _) => Closed?.Invoke();
        SaveKeyButton.Click += (_, _) => _ = TestAsync(SaveKeyButton, KeyStatus, () => session.SaveOpenRouterKeyAsync(KeyBox.Text ?? string.Empty));
        ClearKeyButton.Click += async (_, _) =>
        {
            KeyBox.Text = KeyStatus.Text = string.Empty;
            await session.SaveOpenRouterKeyAsync(string.Empty);
            ShowStorage();
        };
        SaveServerButton.Click += (_, _) => _ = TestAsync(SaveServerButton, ServerStatus,
            () => session.SaveCustomEndpointAsync(UrlBox.Text ?? string.Empty, ModelBox.Text ?? string.Empty, ServerKeyBox.Text ?? string.Empty));
        ClearServerButton.Click += async (_, _) =>
        {
            UrlBox.Text = ModelBox.Text = ServerKeyBox.Text = ServerStatus.Text = string.Empty;
            await session.SaveCustomEndpointAsync(string.Empty, string.Empty, string.Empty);
            ShowStorage();
        };
    }

    public void Load()
    {
        if (_session == null)
            return;
        Inference.Load();
        KeyBox.Text = _session.OpenRouterKey;
        UrlBox.Text = _session.Settings.Get(SettingsStore.CustomEndpointUrlSetting);
        ModelBox.Text = _session.Settings.Get(SettingsStore.CustomEndpointModelSetting);
        ServerKeyBox.Text = _session.ServerKey;
        ThemeBox.SelectedIndex = AppTheme.Palettes.ToList().FindIndex(palette => palette.Id == AppTheme.Current.Id);
        KeyStatus.Text = ServerStatus.Text = string.Empty;
        ShowStorage();
    }

    private void ShowStorage() => KeyStorageNote.Text = _session!.Platform.Secrets.Status + " Cloud conversations are subject to the selected model's provider.";

    private async Task TestAsync(Button button, TextBlock status, Func<Task<bool>> save)
    {
        button.IsEnabled = false;
        status.Text = "Testing";
        try
        {
            status.Text = await save() ? "Connected" : "Saved, but the connection test failed. Check the values.";
        }
        catch (Exception ex)
        {
            status.Text = ex.Message;
        }
        finally
        {
            button.IsEnabled = true;
            ShowStorage();
        }
    }
}
