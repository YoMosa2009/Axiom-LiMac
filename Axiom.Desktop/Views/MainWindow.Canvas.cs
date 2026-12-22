using Avalonia.Threading;

namespace Axiom.Desktop.Views;

/// <summary>Joins the Project Canvas to the window and to the chat engine.</summary>
public sealed partial class MainWindow
{
    internal ProjectCanvasPanel ProjectCanvas => Canvas;

    private void SetUpCanvas()
    {
        Canvas.Attach(ChatPage);
        _session.Engine.Canvas = Canvas;
        _session.Local.Canvas = Canvas;
        _session.Engine.Status += text => Dispatcher.UIThread.Post(() => ShowStatus(text));
        Canvas.Status += ShowStatus;
        Canvas.Probed += async (artifact, report) =>
        {
            var chat = _session.Chats.Current;
            if (await _session.Engine.HandleCanvasProbeAsync(artifact, report))
                _session.Chats.Save(chat);
        };
        Canvas.OpenChanged += open =>
        {
            CanvasToggle.IsChecked = open;
            CanvasToggleColumn.Opacity = open ? 1 : 0.35;
            Avalonia.Controls.ToolTip.SetTip(CanvasToggle, open ? "Hide Project Canvas" : "Show Project Canvas");
        };
        CanvasToggle.IsCheckedChanged += (_, _) =>
        {
            if (CanvasToggle.IsChecked == true != Canvas.IsOpen)
                Canvas.SetOpen(CanvasToggle.IsChecked == true);
        };
    }
}
