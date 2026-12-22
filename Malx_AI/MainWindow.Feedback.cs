using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;

namespace Malx_AI
{
    /// <summary>Settings › General › "Send feedback or report a problem".</summary>
    public partial class MainWindow
    {
        private async void SendFeedbackButton_Click(object sender, RoutedEventArgs e)
        {
            SendFeedbackButton.IsEnabled = false;
            try
            {
                FeedbackContext context = await BuildFeedbackContextAsync();
                new FeedbackDialog(context) { Owner = this }.ShowDialog();
            }
            finally
            {
                SendFeedbackButton.IsEnabled = true;
            }
        }

        private async Task<FeedbackContext> BuildFeedbackContextAsync()
        {
            HardwareProfile? hardware = _detectedHardware;
            if (hardware == null)
            {
                try
                {
                    hardware = await Task.Run(HardwareProfiler.Capture);
                }
                catch (Exception ex)
                {
                    _ = BackendLogService.LogErrorAsync("Feedback", ex);
                }
            }

            string mode = !_cloudModeActive ? "Local" : IsCustomEndpointModelSelected() ? "Hybrid Local" : "Cloud";
            string errorLog = await Task.Run(() => FeedbackFacts.ReadLogTail(Path.Combine(AppDataPaths.Logs, "backend-errors.log"), FeedbackFacts.ErrorLogTailBytes));

            return new FeedbackContext(
                UpdateCheckService.GetCurrentVersionText(),
                RuntimeInformation.OSDescription + (Environment.Is64BitOperatingSystem ? " (64-bit)" : string.Empty),
                FeedbackFacts.DescribeHardware(hardware),
                $"{mode}, model: {GetActiveModelDisplayName()}",
                errorLog);
        }

    }
}
