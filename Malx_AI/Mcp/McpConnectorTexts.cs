using System;
using System.Text.Json.Nodes;

namespace Malx_AI.Mcp
{
    /// <summary>What both apps say and declare about connectors.</summary>
    internal static class McpConnectorTexts
    {
        public static string OAuthAppStatus(bool google, bool github, bool todoist) =>
            $"Google: {(google ? "ready" : "missing client id/secret")} · " +
            $"GitHub: {(github ? "ready" : "missing client id")} · " +
            $"Todoist: {(todoist ? "ready" : "missing client id/secret")}\n" +
            $"Shared folder: {McpOAuthConfig.SharedOAuthRoot}";

        public static string GitHubDeviceCode(string userCode, string verifyUri) =>
            "Enter this code on the GitHub page:\n\n" +
            "        " + userCode + "\n\n" +
            $"(It is also copied to your clipboard — {(OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl")}+V on the GitHub page.)\n\n" +
            "1. Paste/type the code on GitHub\n" +
            "2. Click Continue and Authorize Axiom\n" +
            "3. Return here — Axiom finishes automatically\n\n" +
            "Page: " + verifyUri;

        public static string WriteQuestion(string connectorName, string summary) =>
            $"The model wants to use {connectorName} to make a change:\n\n{summary}\n\nAllow it?";

        /// <summary>The line shown while a connector tool runs.</summary>
        public static string Activity(string toolName, string displayName) =>
            string.Equals(toolName, "gmail_send", StringComparison.OrdinalIgnoreCase) ? "Sending email"
            : string.Equals(toolName, "gmail_create_draft", StringComparison.OrdinalIgnoreCase) ? "Creating Gmail draft"
            : toolName.StartsWith("github_", StringComparison.OrdinalIgnoreCase) ? "GitHub"
            : toolName.StartsWith("todoist_", StringComparison.OrdinalIgnoreCase) ? "Todoist"
            : displayName;

        public static readonly OpenRouterToolDefinition SearchToolDefinition = new(
            ConnectorToolCatalog.SearchToolName,
            "Find the connector tool (Gmail, Google Drive, GitHub, Todoist and other connected apps) for what you want to do. Returns the best matching tools with their exact parameters.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["query"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "The app and the action, in a few words, e.g. 'gmail search inbox' or 'github create issue'."
                    }
                },
                ["required"] = new JsonArray("query"),
                ["additionalProperties"] = false
            });

        public static readonly OpenRouterToolDefinition CallToolDefinition = new(
            ConnectorToolCatalog.CallToolName,
            "Run a connector tool found with connector_tool_search.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "The tool's exact name from connector_tool_search."
                    },
                    ["arguments"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "The tool's arguments, following the parameters connector_tool_search returned."
                    }
                },
                ["required"] = new JsonArray("name", "arguments"),
                ["additionalProperties"] = false
            });
    }
}
