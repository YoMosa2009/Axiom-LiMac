using Axiom.Core.Platform;
using Malx_AI;
using Microsoft.Data.Sqlite;

namespace Axiom.Core;

/// <summary>
/// The Settings table of axiom_data.db, in the Windows app's format. Keys go to <see cref="ISecretStore"/> instead:
/// Windows encrypts them into this table with DPAPI, which other systems do not have.
/// </summary>
public sealed class SettingsStore(string databaseFile, ISecretStore secrets)
{
    // System.Data.SQLite, which the Windows app uses, has no Apple Silicon build. The file format is the same.
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = databaseFile, Pooling = false }.ToString();
    private readonly object _gate = new();

    public const string OpenRouterKeyName = "openrouter_api_key";
    public const string CustomEndpointKeyName = "custom_endpoint_api_key";
    public const string SelectedModelSetting = "openrouter_model_id";
    public const string CustomEndpointUrlSetting = "custom_endpoint_base_url";
    public const string CustomEndpointModelSetting = "custom_endpoint_model_id";
    public const string CustomEndpointWindowSetting = "custom_endpoint_context_window";
    public const string CustomEndpointVisionSetting = "custom_endpoint_supports_vision";
    public const string SidebarHiddenSetting = "port_sidebar_hidden";

    public ISecretStore Secrets => secrets;

    public string Get(string key)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT SettingValue FROM Settings WHERE SettingKey = @key";
            command.Parameters.AddWithValue("@key", key);
            return command.ExecuteScalar()?.ToString() ?? string.Empty;
        }
    }

    public void Set(string key, string value)
    {
        if (key is OpenRouterKeyName or CustomEndpointKeyName or AxiomCloudAccount.SessionSecretName)
            throw new ArgumentException("API keys belong in the secret store, not in the settings file.", nameof(key));
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO Settings (SettingKey, SettingValue, UpdatedAt) VALUES (@key, @value, @now)";
            command.Parameters.AddWithValue("@key", key);
            command.Parameters.AddWithValue("@value", value);
            command.Parameters.AddWithValue("@now", DateTime.Now);
            command.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Settings (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SettingKey TEXT UNIQUE NOT NULL,
                SettingValue TEXT,
                UpdatedAt DATETIME DEFAULT CURRENT_TIMESTAMP
            )
            """;
        command.ExecuteNonQuery();
        return connection;
    }
}
