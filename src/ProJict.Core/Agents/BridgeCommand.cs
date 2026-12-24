namespace ProJict.Core.Agents;

/// <summary>
/// The commands an agent or its client runs ProJict's bridge with, as the shell it uses takes them, with the data folder
/// when it isn't the usual one. Claude Code runs them in bash, where the quoted path is enough. Codex runs them in
/// PowerShell (#5c80e04e, #ef03a05e), where a line that starts with a quote is a text rather than a command unless &amp;
/// comes first, and where $ and ` mean something inside the quotes.
/// </summary>
public static class BridgeCommand
{
    /// <summary>The PermissionRequest hook's command (<see cref="PermissionAsk"/>).</summary>
    public static string PermissionHook(string bridge, string? dataRoot, bool codex) => Line(bridge, "--permission-hook", dataRoot, codex);

    /// <summary>
    /// The chat watcher's command for the agent: it waits, prints what came and stops (#23fec88f). <c>--once</c> comes last, so
    /// a permission given for the command as it was before still covers it.
    /// </summary>
    public static string WatchChat(string bridge, string agent, string? dataRoot, bool codex) =>
        Line(bridge, $"--watch-chat --as {Quoted(agent, codex)}", dataRoot, codex) + " --once";

    private static string Line(string bridge, string arguments, string? dataRoot, bool codex) =>
        $"{(codex ? "& " : "")}{Quoted(bridge, codex)} {arguments}{(dataRoot != null ? $" --data {Quoted(dataRoot, codex)}" : "")}";

    private static string Quoted(string text, bool codex) => $"\"{(codex ? text.Replace("`", "``").Replace("$", "`$") : text)}\"";
}
