using Malx_AI.Mcp;

namespace Axiom.Desktop.Views;

/// <summary>
/// What the Connectors page says about a service whose app ID is not built in. The Linux and macOS packages bring only
/// GitHub's: Google and Todoist also want a secret, which every copy would give away.
/// </summary>
internal static class ConnectorSetup
{
    public const string GoogleNeeded = "Needs your own Google app ID. This version of Axiom does not include one.";
    public const string TodoistNeeded = "Needs your own Todoist app ID. This version of Axiom does not include one.";
    public const string GitHubMissing = "OAuth app credentials missing — open OAuth app folder above";

    public static string Status(bool google, bool github, bool todoist)
    {
        static string Own(bool ready) => ready ? "ready" : "needs your own app ID";
        return $"Google: {Own(google)} · GitHub: {(github ? "ready" : "missing client id")} · Todoist: {Own(todoist)}\nFolder for your own app IDs: {McpOAuthConfig.SharedOAuthRoot}";
    }

    public static string Google =>
        "Axiom for Linux and macOS does not include a Google app ID, so signing in needs one of your own. It is free.\n\n"
        + "1. On console.cloud.google.com, make a project and turn on the Gmail API and the Google Drive API.\n"
        + "2. Set up the consent screen for external users and add your own address as a test user.\n"
        + "3. Under Credentials, make an OAuth client ID of the type Desktop app.\n"
        + "4. Save its two values as text files in Axiom's folder:\n"
        + Files(McpOAuthConfig.SharedGoogleClientIdPath, McpOAuthConfig.SharedGoogleClientSecretPath)
        + "\nThen come back to this page and choose Connect.";

    public static string Todoist =>
        "Axiom for Linux and macOS does not include a Todoist app ID, so signing in needs one of your own. It is free.\n\n"
        + "1. On app.todoist.com/app/settings/integrations/app-management, make an app.\n"
        + $"2. Set its redirect address to exactly {TodoistOAuthService.RedirectUri}\n"
        + "3. Save its two values as text files in Axiom's folder:\n"
        + Files(McpOAuthConfig.SharedTodoistClientIdPath, McpOAuthConfig.SharedTodoistClientSecretPath)
        + "\nThen come back to this page and choose Connect.";

    private static string Files(string id, string secret) =>
        $"    {Path.GetFileName(id)}  (client ID)\n    {Path.GetFileName(secret)}  (client secret)\n";
}
