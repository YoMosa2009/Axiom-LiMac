using System;

namespace Malx_AI
{
    /// <summary>Where the Windows app keeps the diagnostics preference.</summary>
    internal static partial class DiagnosticsService
    {
        private static void WithSettings(Action<Func<string, string>, Action<string, string>> use)
        {
            using var db = new DatabaseService();
            use(db.GetSetting, (key, value) => db.SaveSetting(key, value));
        }
    }
}
