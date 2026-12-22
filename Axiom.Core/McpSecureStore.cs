using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axiom.Core.Platform;

namespace Malx_AI.Mcp
{
    /// <summary>
    /// Connector tokens in the system's key store, never in a file. Stands in for the Windows class of the same name,
    /// which uses DPAPI. The state is cut into parts because the Mac keychain takes only short values.
    /// </summary>
    internal sealed class McpSecureStore(ISecretStore secrets)
    {
        private const int PartLength = 2000;
        private readonly object _gate = new();
        private Task<bool> _pending = Task.FromResult(true);

        // One set of tokens per data folder, as on Windows.
        private readonly string _name = "mcp_state_" + (AppDataPaths.ProfileLabel == "custom"
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppDataPaths.Root)))[..12]
            : AppDataPaths.ProfileLabel);

        public bool CanSave => secrets.IsPersistent;
        public string Status => secrets.Status;

        /// <summary>The last write: false when the key store did not take it.</summary>
        public Task<bool> Pending
        {
            get { lock (_gate) return _pending; }
        }

        /// <summary>Reads the saved tokens. Call it off the UI thread.</summary>
        public McpConnectorStateFile Load()
        {
            var json = new StringBuilder();
            for (int part = 0; part < Count(); part++)
                json.Append(secrets.Load($"{_name}.{part}"));
            McpConnectorStateFile? state = null;
            try
            {
                if (json.Length > 0)
                    state = JsonSerializer.Deserialize<McpConnectorStateFile>(json.ToString());
            }
            catch (JsonException)
            {
                // A half-written state counts as signed out.
            }
            state ??= new McpConnectorStateFile();
            state.Tokens = new Dictionary<string, McpTokenBundle>(state.Tokens ?? new(), StringComparer.OrdinalIgnoreCase);
            return state;
        }

        /// <summary>Writes in the background, in order, so that no caller waits for a locked key store.</summary>
        public void Save(McpConnectorStateFile state)
        {
            bool empty = state.Tokens.Count == 0 && string.IsNullOrEmpty(state.GoogleOAuthClientId);
            string json = empty ? string.Empty : JsonSerializer.Serialize(state);
            lock (_gate)
                _pending = _pending.ContinueWith(_ => Write(json), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        private int Count() => int.TryParse(secrets.Load(_name + ".count"), out int count) ? Math.Clamp(count, 0, 64) : 0;

        private bool Write(string json)
        {
            int old = Count();
            string[] parts = json.Chunk(PartLength).Select(chunk => new string(chunk)).ToArray();
            bool saved = true;
            for (int part = 0; part < parts.Length; part++)
                // A keyring rewrites its file on every save, so unchanged parts are left alone.
                saved &= secrets.Load($"{_name}.{part}") == parts[part] || secrets.Save($"{_name}.{part}", parts[part]);
            // A part that was not kept leaves nothing usable, so all of it goes.
            int keep = saved ? parts.Length : 0;
            for (int part = keep; part < Math.Max(old, parts.Length); part++)
                saved &= Remove($"{_name}.{part}");
            if (keep > 0)
                saved &= secrets.Save(_name + ".count", keep.ToString());
            else
                saved &= Remove(_name + ".count");
            return saved;
        }

        private bool Remove(string name) => secrets.Save(name, string.Empty) || secrets.Load(name) == null;
    }
}
