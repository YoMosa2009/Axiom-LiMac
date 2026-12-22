using System.Text.Json;
using Malx_AI;
using Malx_AI.Mcp;

namespace Axiom.Core.Chat;

/// <summary>Connector tools in a cloud turn, with the rules of the Windows app's tool loop.</summary>
public sealed partial class CloudChatEngine
{
    internal McpConnectorService? Connectors { get; set; }

    /// <summary>Asks before a connector changes something. Without a yes, the change does not happen.</summary>
    public Func<string, Task<bool>>? ConfirmWrite { get; set; }

    private void AddConnectorTools(Turn turn)
    {
        if (Connectors == null)
            return;
        // Sorted, so the same connectors always give the same request (prompt cache).
        List<McpToolDefinition> tools = Connectors.GetActiveTools(mentionedHandles: null)
            .OrderBy(tool => tool.ConnectorId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        List<ConnectorToolCatalog.Tool> catalog = tools
            .Select(tool => new ConnectorToolCatalog.Tool(tool.Name, tool.Description, tool.ParametersSchema.ToJsonString(),
                Connectors.TryResolveTool(tool.Name, out McpConnectorInfo? info) && info != null ? info.DisplayName : tool.ConnectorId))
            .ToList();
        if (ConnectorToolCatalog.ShouldDefer(catalog, service.GetApproximateContextWindowTokens(ModelId)))
        {
            turn.DeferredConnectorTools = catalog;
            turn.Tools.Add(McpConnectorTexts.SearchToolDefinition);
            turn.Tools.Add(McpConnectorTexts.CallToolDefinition);
        }
        else
        {
            turn.Tools.AddRange(tools.Select(tool => new OpenRouterToolDefinition(tool.Name, tool.Description, tool.ParametersSchema)));
        }
    }

    private bool IsReadOnlyConnectorTool(string name) =>
        Connectors?.TryResolveTool(name, out _) == true && !NormalChatToolHarness.IsMutatingConnectorTool(name);

    private string? BuildConnectorInstruction(string userMessage) => Connectors?.BuildSystemInstruction(
        McpMentionHelper.GetCompleteMentionHandles(userMessage, Connectors.GetKnownHandles()), cloudModeActive: true);

    /// <summary>connector_tool_search and connector_call. A call becomes an ordinary tool call, with the same checks.</summary>
    private async Task<string?> ExecuteDeferredToolAsync(Turn turn, string name, JsonElement root, OpenRouterToolCall call,
        IReadOnlyList<OpenRouterMessage> conversation, CancellationToken token)
    {
        if (turn.DeferredConnectorTools is not { } catalog)
            return null;
        if (string.Equals(name, ConnectorToolCatalog.SearchToolName, StringComparison.OrdinalIgnoreCase))
        {
            return NormalChatToolHarness.TryReadStringArgument(root, "query", out string query)
                ? ConnectorToolCatalog.FormatSearchResult(ConnectorToolCatalog.Search(catalog, query), query)
                : NormalChatToolHarness.MissingArgumentError(name, "query");
        }
        if (!string.Equals(name, ConnectorToolCatalog.CallToolName, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!NormalChatToolHarness.TryReadStringArgument(root, "name", out string target))
            return NormalChatToolHarness.MissingArgumentError(name, "name");
        target = target.Trim();
        if (!catalog.Any(tool => string.Equals(tool.Name, target, StringComparison.OrdinalIgnoreCase)))
            return $"ERROR: there is no tool named '{target}' among the connector tools. Call {ConnectorToolCatalog.SearchToolName} first and use a name it returns.";

        string arguments = !root.TryGetProperty("arguments", out JsonElement args) ? "{}"
            : args.ValueKind switch
            {
                JsonValueKind.Object => args.GetRawText(),
                JsonValueKind.String => args.GetString() ?? "{}",
                _ => "{}"
            };
        return await ExecuteToolAsync(turn, new OpenRouterToolCall(call.Id, target, arguments), conversation, token).ConfigureAwait(false);
    }

    /// <summary>Null when <paramref name="name"/> is not a connected connector's tool.</summary>
    private async Task<string?> ExecuteConnectorToolAsync(Turn turn, string name, string argumentsJson, CancellationToken token)
    {
        if (Connectors == null || !Connectors.TryResolveTool(name, out McpConnectorInfo? connector) || connector == null)
            return null;

        // Its result would put the GitHub token into the chat's saved evidence and send it to the model.
        if (string.Equals(name, "github_get_authenticated_clone_url", StringComparison.OrdinalIgnoreCase))
            return "This build does not give the GitHub token to the model. Ask the user to clone the repository themselves.";

        string arguments = NormalChatToolHarness.EnforcePrivateByDefault(name, argumentsJson, turn.UserMessage);
        if (NormalChatToolHarness.IsMutatingConnectorTool(name)
            && !(ConfirmWrite != null && await ConfirmWrite(McpConnectorTexts.WriteQuestion(connector.DisplayName,
                NormalChatToolHarness.DescribeToolCallForConfirmation(name, arguments))).ConfigureAwait(false)))
        {
            await BackendLogService.LogEventAsync("MainWindow.ConnectorWriteDeclined", name).ConfigureAwait(false);
            return NormalChatToolHarness.DeclinedToolResult;
        }

        token.ThrowIfCancellationRequested();
        ShowActivity(McpConnectorTexts.Activity(name, connector.DisplayName));
        return (await Connectors.ExecuteToolAsync(name, arguments, token).ConfigureAwait(false)).Result;
    }
}
