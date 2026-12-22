using System.Text.Json.Nodes;

namespace ProJict.Core.Agents;

/// <summary>A running process: its parent's id, its program ("claude.exe") and when it started (ids are used again).</summary>
public sealed record ProcessEntry(int Id, int ParentId, string Program, DateTime Started);

/// <summary>
/// Which agent a permission request comes from (#4d3a209a), so it's never signed with another agent's name: your 👍 goes
/// to whoever asked. The folder can't tell, as several agents work in one, some of them never in ProJict. The program an
/// agent runs in can: it starts both the agent's bridge and its hooks. Claude Code is one process per session; Codex runs
/// all its threads in one, and says with each request and each tool call which thread it is.
/// </summary>
/// <param name="Name">Who signs the request: the agent, or its program ("Claude Code") when it isn't certain which one asks.</param>
/// <param name="Client">The program it runs in.</param>
/// <param name="Session">The connected agent asking; null when the hook named it (--as), or it isn't certain.</param>
/// <param name="Certain">False when ProJict can't tell which agent asks.</param>
/// <param name="Folder">Where it asks from.</param>
public sealed record AskingAgent(string Name, string Client, McpSession? Session, bool Certain, string? Folder)
{
    // What runs a command for a client: Claude Code's hooks go through bash, Codex's through PowerShell.
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "bash", "sh", "cmd", "powershell", "pwsh" };

    /// <summary>
    /// The program that started a bridge or a hook: the nearest process above it that isn't a shell. Only the nearest, as
    /// an agent may start another from its own shell, and the desktop apps run all their agents under one process. Null
    /// when it's gone, or its id is another process's by now (one that started later than its child); and from WSL, whose
    /// processes Windows only sees through wsl.exe.
    /// </summary>
    public static ProcessEntry? ClientOf(int processId, Func<int, ProcessEntry?> find)
    {
        var process = find(processId);
        while (process != null)
        {
            var parent = process.ParentId > 0 ? find(process.ParentId) : null;
            if (parent == null || parent.Id == process.Id || parent.Started > process.Started) return null;
            var program = Path.GetFileNameWithoutExtension(parent.Program);
            if (program.StartsWith("wsl", StringComparison.OrdinalIgnoreCase)) return null;
            if (!Shells.Contains(program)) return parent;
            process = parent;
        }
        return null;
    }

    /// <summary>
    /// Who asks: the agent <paramref name="named"/> in the hook's command (--as), else the one agent connected from the
    /// program the hook came from (<paramref name="client"/>), in Codex also from the same thread. None, or more than one:
    /// it isn't certain, so the program signs.
    /// </summary>
    public static AskingAgent Of(JsonObject hook, string? named, ProcessEntry? client, IEnumerable<McpSession> sessions)
    {
        // Codex's requests have a turn; a subagent's say its own thread as the agent, and its lead's as the session.
        var codex = hook.ContainsKey("turn_id");
        var program = codex ? "Codex" : "Claude Code";
        var folder = Text(hook["cwd"]);
        if (named != null) return new AskingAgent(named, program, null, true, folder);
        var thread = codex ? Text(hook["agent_id"]) ?? Text(hook["session_id"]) : null;
        // Subagents with a name of their own (start_session) ask through their lead's connection: it's the lead's session.
        var asking = client == null || (codex && thread == null) ? []
            : sessions.Where(s => s.Parent == null && s.ClientProcess is { } own && own.Id == client.Id && own.Started == client.Started &&
                                  (!codex || s.Thread == thread)).Take(2).ToList();
        return asking is [var one]
            ? new AskingAgent(one.AgentName, codex ? program : one.Client, one, true, folder)
            : new AskingAgent(program, program, null, false, folder);
    }

    /// <summary>
    /// Who asked, for the end of its message: "Claude Code"; and where, when the name it signs with is only its program's
    /// ("Claude Code in F:\Coding\X").
    /// </summary>
    public string Described =>
        Certain && (Session == null || Session.Name != null) ? Client
            : Client + (Folder != null ? $" in {Folder}" : "") + (Certain ? "" : " (ProJict can't tell which agent)");

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;
}
