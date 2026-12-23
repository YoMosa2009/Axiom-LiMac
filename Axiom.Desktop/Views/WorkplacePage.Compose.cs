using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>What goes with a message besides its words: a quote of a reply, and pasted pictures and files.</summary>
public sealed partial class WorkplacePage
{
    private string? _quote;
    private bool _pastingText;

    private void SetUpCompose()
    {
        RemoveQuoteButton.Click += (_, _) => AttachQuote(null);
        Input.PastingFromClipboard += OnPaste;
        // The window takes this shortcut for Chat first, so it is taken here although it is marked as handled.
        AddHandler(KeyDownEvent, OnQuoteShortcut, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    // ── A quote from a reply, sent with the next message ───────────────────

    internal void AttachQuote(string? text)
    {
        _quote = ReplyContextAttachment.IsUsable(text) ? text!.Trim() : null;
        Quote.IsVisible = _quote != null;
        if (_quote == null)
            return;
        QuoteText.Text = ReplyContextAttachment.Preview(_quote);
        ToolTip.SetTip(Quote, _quote.Length > 600 ? _quote[..600] + "…" : _quote);
        Input.Focus();
        Input.CaretIndex = Input.Text?.Length ?? 0;
    }

    private void OnQuoteShortcut(object? sender, KeyEventArgs e)
    {
        KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key != Key.L || e.KeyModifiers != (command | KeyModifiers.Shift))
            return;
        e.Handled = true;
        _ = AttachSelectionAsync();
    }

    private async Task AttachSelectionAsync()
    {
        if (_transcript != null && await _transcript.GetSelectionAsync() is { } selection && !string.IsNullOrWhiteSpace(selection))
            AttachQuote(selection);
    }

    // ── Paste ──────────────────────────────────────────────────────────────

    private void OnPaste(object? sender, RoutedEventArgs e)
    {
        if (_pastingText)
            return;
        e.Handled = true;
        _ = PasteAsync();
    }

    /// <summary>A copied picture or copied files are attached; anything else is pasted as text.</summary>
    private async Task PasteAsync()
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                // Folders too: every readable file in them is added.
                List<string> files = (await clipboard.TryGetFilesAsync() ?? []).Select(item => item.TryGetLocalPath()).OfType<string>().ToList();
                if (files.Count > 0)
                {
                    await AttachAsync(files);
                    _workspace.AddLog("system", $"Pasted {files.Count} file/folder(s) attached.");
                    return;
                }
                if (await clipboard.TryGetBitmapAsync() is { } picture)
                {
                    using (picture)
                    {
                        string folder = Path.Combine(AppDataPaths.ChatHistory, "PastedAttachments");
                        Directory.CreateDirectory(folder);
                        string name = $"pasted_image_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.png";
                        string path = Path.Combine(folder, name);
                        picture.Save(path, PngBitmapEncoderOptions.Default);
                        await AttachAsync([path]);
                        _workspace.AddLog("system", $"Pasted image attached: {name}");
                    }
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _workspace.AddLog("warning", $"Clipboard attachment paste failed: {ex.Message}");
        }
        _pastingText = true;
        try { Input.Paste(); }
        finally { _pastingText = false; }
    }
}
