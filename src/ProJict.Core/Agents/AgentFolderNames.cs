using ProJict.Core.Storage;

namespace ProJict.Core.Agents;

/// <summary>
/// The name an agent picked, by the client it runs in, the folder it works in (#67422d19) and which agent it is there
/// (#8f5249cc). A session that comes back without one (its bridge started afresh, say after an update) is given it back on
/// its first call, so it doesn't post as "Claude Code" meanwhile; another agent in that folder isn't. Kept in the workspace
/// settings; the <see cref="Kept"/> most recently used stay.
/// </summary>
public static class AgentFolderNames
{
    public const int Kept = 200;

    /// <summary>"claude code|f:\coding\game": the same client in the same folder, however the path was written.</summary>
    public static string Key(string client, string folder)
    {
        var path = folder.Trim();
        try { path = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        return client.Trim().ToLowerInvariant() + "|" + path.TrimEnd('\\', '/').ToLowerInvariant();
    }

    /// <summary>The name this same agent last went by in its folder; null when it had none, or it can't be told which agent it is.</summary>
    public static string? NameFor(WorkspaceSettings settings, McpSession session) =>
        KeyOf(session) is { } key && settings.AgentFolders is { } known && known.TryGetValue(key, out var entry) ? entry.Name : null;

    /// <summary>Notes the name the agent goes by in its folder now; the oldest go beyond <see cref="Kept"/>.</summary>
    public static void Remember(WorkspaceSettings settings, McpSession session, DateTime now)
    {
        if (KeyOf(session) is not { } key) return;
        var known = settings.AgentFolders ??= new Dictionary<string, AgentFolder>(StringComparer.OrdinalIgnoreCase);
        known[key] = new AgentFolder { Name = session.AgentName, At = now };
        foreach (var old in known.OrderByDescending(e => e.Value.At).Skip(Kept).Select(e => e.Key).ToList()) known.Remove(old);
    }

    /// <summary>
    /// "claude code|f:\coding\game|process 4711 639…": the agent in its folder. Which one it is, as for permission requests
    /// (<see cref="AskingAgent"/>): Codex runs all its threads in one process, so there it's the thread, which stays the
    /// same when it's resumed later; elsewhere the program that started its bridge, which has a new bridge when that one
    /// restarts. Null when neither is known.
    /// </summary>
    private static string? KeyOf(McpSession session)
    {
        if (string.IsNullOrWhiteSpace(session.WorkingDirectory)) return null;
        var agent = session.Thread is { } thread ? $"thread {thread}"
            : session.Client.StartsWith("Codex", StringComparison.OrdinalIgnoreCase) ? null
            : session.ClientProcess is { } process ? $"process {process.Id} {process.Started.Ticks}" : null;
        return agent == null ? null : $"{Key(session.Client, session.WorkingDirectory)}|{agent}";
    }
}
