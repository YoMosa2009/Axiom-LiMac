using System;
using System.Collections.Generic;
using System.IO;

namespace Malx_AI
{
    /// <summary>Small key/value store for the agent's own switches, kept out of session state.</summary>
    internal static class AgentSettings
    {
        private static readonly string SettingsPath =
            Path.Combine(AppDataPaths.ChatHistory, "agent_settings.json");

        private static Dictionary<string, string> Load()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SettingsPath))
                       ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        public static string? Read(string key) => Load().TryGetValue(key, out string? value) ? value : null;

        public static void Write(string key, string value)
        {
            try
            {
                Dictionary<string, string> all = Load();
                all[key] = value;
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath) ?? AppDataPaths.ChatHistory);
                AtomicFileWriter.WriteAllText(SettingsPath, System.Text.Json.JsonSerializer.Serialize(all));
            }
            catch
            {
                // A settings write failure must never take down a run in progress.
            }
        }
    }
}
