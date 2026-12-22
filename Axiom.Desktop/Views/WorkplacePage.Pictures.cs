using Malx_AI;

namespace Axiom.Desktop.Views;

public sealed partial class WorkplacePage
{
    /// <summary>
    /// A click on a picture in the conversation: a screenshot of the agent opens with the pens, and a marked-up copy is
    /// attached to the message being written. The user's own pictures only open.
    /// </summary>
    private void OpenPicture(string source)
    {
        if (_workspace.Cards.Any(card => card.AttachedImagePaths.Contains(source)))
        {
            PictureWindow.Open(Owner, source);
            return;
        }
        OpenScreenshot(source)?.Show(Owner);
    }

    internal ScreenshotViewerWindow? OpenScreenshot(string source)
    {
        ScreenshotViewerWindow? viewer = ScreenshotViewerWindow.TryCreate(source, Owner);
        if (viewer == null)
        {
            _workspace.ShowNotice("That screenshot is no longer available.");
            return null;
        }
        viewer.SaveFolder = Path.Combine(AppDataPaths.ChatHistory, "PastedAttachments");
        viewer.Attach = async path =>
        {
            await _workspace.AttachMarkedScreenshotAsync(path);
            Input.Focus();
        };
        return viewer;
    }
}
