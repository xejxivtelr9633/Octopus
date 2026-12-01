using Octopus.Acp.Protocol;

namespace Octopus.App.Collab;

/// <summary>
/// Recognizes tool calls that target Octopus's own collaboration MCP server. Agents namespace MCP tools with the
/// server name, but the spelling varies: most use the raw server name (<c>octopus-collab</c>), some normalize the
/// dash to an underscore (<c>octopus_collab</c>, as in the canonical MCP <c>mcp__server__tool</c> display form).
/// Matching either form in the tool name or title is safe: the name is distinctive enough that collisions with a
/// user's own servers mean they deliberately named one after the built-in.
/// </summary>
public static class CollabMcpToolMatcher
{
    private const string NormalizedServerName = "octopus_collab";

    public static bool IsCollabToolCall(AcpToolCallUpdate toolCall) =>
        Matches(toolCall.Name) || Matches(toolCall.Title);

    private static bool Matches(string? value) =>
        !string.IsNullOrEmpty(value)
        && (value.Contains(CollabMcpServer.ServerName, StringComparison.Ordinal)
            || value.Contains(NormalizedServerName, StringComparison.Ordinal));
}
