using System;
using System.IO;
using System.Text;

namespace Malx_AI
{
    /// <summary>What a feedback report says about this computer and its recent errors.</summary>
    internal static class FeedbackFacts
    {
        public const int ErrorLogTailBytes = 64 * 1024;

        public static string DescribeHardware(HardwareProfile? hardware)
        {
            if (hardware == null)
                return "unknown";

            double vramGb = hardware.TotalVramGb > 0 ? hardware.TotalVramGb : hardware.AvailableVramGb;
            string gpu = hardware.HasNvidiaGpu
                ? $"{hardware.PrimaryGpuName}{(vramGb > 0 ? $" {vramGb:0} GB" : string.Empty)}"
                : hardware.PrimaryGpuName is { Length: > 0 } name && name != "Unknown" ? $"{name} (not used)" : "no supported GPU";
            return $"{hardware.LogicalProcessorCount} threads, {hardware.AvailableRamGb:0} GB RAM, {gpu}";
        }

        /// <summary>The last part of a log file, without loading a large file into memory.</summary>
        public static string ReadLogTail(string path, int maxBytes)
        {
            try
            {
                if (!File.Exists(path))
                    return string.Empty;

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long start = Math.Max(0, stream.Length - maxBytes);
                stream.Seek(start, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string text = reader.ReadToEnd();

                // Starting mid-file usually lands mid-line; drop the partial first line.
                if (start > 0)
                {
                    int firstBreak = text.IndexOf('\n');
                    if (firstBreak >= 0)
                        text = text[(firstBreak + 1)..];
                }

                return text;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }
}
