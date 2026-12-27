using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ProJict.Core.Agents;

/// <summary>
/// A tool offered to AI agents; read-only tools are marked so clients can allow them without asking. Its output schema,
/// if it has one, says what its results have (as structured content, for clients on MCP 2025-06-18 and newer).
/// </summary>
public sealed record McpTool(string Name, string Title, string Description, JsonObject InputSchema, bool ReadOnly, JsonObject? OutputSchema = null);

/// <summary>One connected agent.</summary>
public sealed class McpSession
{
    private static int _next;

    public int Id { get; } = Interlocked.Increment(ref _next);
    public string? ClientName { get; set; }
    public string? ClientTitle { get; set; }
    /// <summary>The MCP version agreed with its client at initialize.</summary>
    public string? ProtocolVersion { get; set; }
    /// <summary>Its client takes structured results (structuredContent, outputSchema): MCP 2025-06-18 and newer.</summary>
    public bool TakesStructuredResults => ProtocolVersion is { } version && string.CompareOrdinal(version, McpServer.StructuredSince) >= 0;
    /// <summary>The agent's working directory, passed on by the ProJict bridge.</summary>
    public string? WorkingDirectory { get; set; }
    /// <summary>The program that started its bridge (its Claude Code, or the Codex it shares with others), which its permission requests come from too (AskingAgent); null when not known, or not on this computer.</summary>
    public ProcessEntry? ClientProcess { get; init; }
    /// <summary>The Codex thread it is, which its tool calls say; null for other clients.</summary>
    public string? Thread { get; set; }
    /// <summary>It runs in Codex, which runs commands in PowerShell (<see cref="BridgeCommand"/>).</summary>
    public bool IsCodex => Client.StartsWith("Codex", StringComparison.OrdinalIgnoreCase);
    /// <summary>Connected through the old bridge (ProJict.exe --mcp), which an update of ProJict closes, not ProJictBridge.exe.</summary>
    public bool OldBridge { get; set; }
    /// <summary>Items this agent has checked out (claimed) in this session.</summary>
    public HashSet<Guid> Claimed { get; } = [];
    /// <summary>What the agent says it's working on (set_label), shown on its card; not part of its name.</summary>
    public string? Label { get; set; }
    /// <summary>The short name the agent picked for itself (set_name), e.g. "Ada"; it signs everything with it.</summary>
    public string? Name { get; set; }
    /// <summary>Sessions of the same client without a name of their own are numbered: 2 for "Claude Code 2".</summary>
    public int Number { get; set; } = 1;
    /// <summary>Who renamed it (the user, from the Agents view), so its next tool result tells it its new name.</summary>
    public string? RenamedBy { get; set; }
    /// <summary>Names it had earlier in this session, before it (or the user) picked another.</summary>
    public HashSet<string> FormerNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Its first call looked for the name it had in its folder before (AgentFolderNames).</summary>
    public bool FolderNameChecked { get; set; }
    /// <summary>The name it had in its folder before, given back on its first call; its next tool result tells it.</summary>
    public string? NameGivenBack { get; set; }
    /// <summary>
    /// A subagent's session (start_session, #5ba6f2b2): the connection it shares with its lead agent. Calls that carry its
    /// token act as it; it ends with that connection.
    /// </summary>
    public McpSession? Parent { get; set; }
    /// <summary>A subagent session's token, hashed (the token itself is only ever in the agent's hands).</summary>
    public string? TokenHash { get; set; }
    /// <summary>The bridge's protocol (its hello's "bridge"): 3 and newer leave when ProJict says the user disconnected the agent.</summary>
    public int BridgeProtocol { get; set; }
    /// <summary>The user disconnected this agent (#7559d088): every call is refused with why.</summary>
    public bool CutOff { get; set; }
    /// <summary>Writes a line to the client (or its bridge), between the answers; set while the session runs.</summary>
    public Func<string, Task>? SendLine { get; set; }

    /// <summary>The name it signs with, whatever the client calls itself, until it picks one: an API token's name.</summary>
    public string? SignAs { get; init; }
    /// <summary>The API token it connected with, which remembers the name it picks.</summary>
    public Guid? TokenId { get; init; }
    /// <summary>Connected over the API rather than the local pipe: files come as uploads, never as paths on this computer.</summary>
    public bool Remote { get; init; }
    /// <summary>A read-only API token: reading only (it can change while connected).</summary>
    public bool ReadOnly { get; set; }
    /// <summary>A frozen API token: nothing works until the user unfreezes it.</summary>
    public bool Frozen { get; set; }
    /// <summary>The projects an API token reaches; null for all.</summary>
    public IReadOnlySet<Guid>? Projects { get; init; }
    /// <summary>Where the API answers ("http://127.0.0.1:47614"), for links to attachments; set per request.</summary>
    public string? BaseUrl { get; set; }

    public DateTime ConnectedAt { get; } = DateTime.Now;
    /// <summary>When it last called a tool.</summary>
    public DateTime? LastActive { get; set; }
    /// <summary>When it last called anything at all, also what was refused.</summary>
    public DateTime? LastCall { get; set; }
    /// <summary>What the agent says it's doing (set_status), and since when.</summary>
    public string? Status { get; set; }
    public DateTime? StatusAt { get; set; }
    /// <summary>What it did lately, oldest first (at most <see cref="KeptActions"/>), for the Agents view.</summary>
    public List<AgentAction> Recent { get; } = [];
    public const int KeptActions = 40;

    /// <summary>
    /// Keeps what it did. The same thing again right after (reading the same channel while it waits for news, say) counts
    /// on the last line instead of adding one: "Read #test", 6 times. Returns the line as kept.
    /// </summary>
    public AgentAction Remember(AgentAction action)
    {
        if (Recent.Count > 0 && Recent[^1] is var last && last.Text == action.Text && last.ProjectId == action.ProjectId &&
            last.ItemId == action.ItemId && last.Tool == action.Tool)
            return Recent[^1] = action with { Times = last.Times + 1, Since = last.Since ?? last.At };
        Recent.Add(action);
        if (Recent.Count > KeptActions) Recent.RemoveRange(0, Recent.Count - KeptActions);
        return action;
    }
    /// <summary>Waiting for chat messages (wait_for_messages) right now.</summary>
    public volatile bool Listening;
    /// <summary>What its tool results already told it is waiting (chat messages, comments, …), so each is mentioned once.</summary>
    public HashSet<string> Noticed { get; } = [];
    /// <summary>The name whose earlier news was added to <see cref="Noticed"/> (told in another session, or before ProJict restarted).</summary>
    public string? RecalledFor { get; set; }
    /// <summary>
    /// The call running now is the bridge repeating one of the agent's earlier calls after ProJict restarted (its name, say):
    /// its answer never reaches the agent, so nothing waiting is put in it (it would count as told).
    /// </summary>
    public bool Replaying { get; set; }

    /// <summary>
    /// How the agent signs its work: the name it picked ("Ada"), else an API token's name, or else its client's name
    /// ("Claude Code" for a client named "claude-code"), numbered when several run at once ("Claude Code 2").
    /// </summary>
    public string AgentName => Name ?? (!string.IsNullOrWhiteSpace(SignAs) ? SignAs.Trim()
        : Number > 1 ? $"{Client} {Number}" : Client);

    /// <summary>What it runs in: "Claude Code", "Codex", …</summary>
    public string Client => !string.IsNullOrWhiteSpace(ClientTitle) ? ClientTitle.Trim()
        : !string.IsNullOrWhiteSpace(ClientName) ? Prettify(ClientName) : "AI agent";

    /// <summary>Its name with its client, for tooltips: "Ada · Claude Code".</summary>
    public string FullName => Name != null ? $"{Name} · {Client}" : AgentName;

    private static string Prettify(string name) => name.Contains(' ') ? name.Trim() :
        string.Join(" ", name.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
}

/// <summary>
/// One thing an agent did, in a few words ("Checked out “Fix the launcher”"), and the project and item it was about; done
/// <paramref name="Times"/> times in a row, the first <paramref name="Since"/>, the last <paramref name="At"/>.
/// </summary>
public sealed record AgentAction(DateTime At, string Text, Guid? ProjectId, Guid? ItemId, string? Tool = null, int Times = 1, DateTime? Since = null);

public interface IMcpToolHost
{
    IReadOnlyList<McpTool> Tools { get; }
    /// <summary>Sent to the agent when it connects: what ProJict is and how to use the tools.</summary>
    string Instructions { get; }
    void SessionStarted(McpSession session);
    /// <summary>The agent disconnected (also called when it never got as far as initializing).</summary>
    void SessionEnded(McpSession session);
    /// <summary>Runs a tool; throws <see cref="McpToolException"/> for problems the agent should read and fix.</summary>
    Task<string> CallAsync(McpSession session, string name, JsonElement arguments);
}

/// <summary>What kind of problem a tool reports; the API answers with the matching HTTP status.</summary>
public enum ToolProblem { Invalid, NotFound, Forbidden, Conflict }

/// <summary>A tool failed in a way the agent can act on (unknown item, missing argument, …).</summary>
public sealed class McpToolException(string message, ToolProblem problem = ToolProblem.Invalid) : Exception(message)
{
    public ToolProblem Problem { get; } = problem;
}

/// <summary>
/// The part of the Model Context Protocol ProJict needs: JSON-RPC 2.0 messages, one per line (the stdio transport),
/// with initialize, ping, tools/list and tools/call. Requests are answered in order.
/// </summary>
public static class McpServer
{
    /// <summary>Protocol versions this server can speak; it answers with the client's if listed, else the first stable one below.</summary>
    public static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private const string FallbackVersion = "2025-06-18";
    /// <summary>The version that brought structured tool results.</summary>
    public const string StructuredSince = "2025-06-18";

    /// <summary>
    /// First line the bridge sends (not JSON-RPC): <c>{"projictBridge":2,"bridge":"2","cwd":"…"}</c> from ProJictBridge.exe,
    /// <c>{"projictBridge":1,"cwd":"…"}</c> from the old ProJict.exe --mcp.
    /// </summary>
    public const string BridgeHelloKey = "projictBridge";

    /// <summary>Bridges that leave when told the user disconnected their agent (and don't reconnect).</summary>
    public const int DisconnectProtocol = 3;

    /// <summary>The line telling a bridge its agent was disconnected: it tells the client why, and leaves.</summary>
    public static string DisconnectLine(string why) => new JsonObject { [BridgeHelloKey] = "disconnect", ["message"] = why }.ToJsonString();

    /// <summary>
    /// First line a chat watcher (<c>ProJict.exe --watch-chat --as Ada</c>) sends instead: <c>{"projictWatch":1,"as":"Ada"}</c>.
    /// No MCP follows; ProJict writes a line per chat message for that agent.
    /// </summary>
    public const string WatchHelloKey = "projictWatch";

    /// <summary>The agent a chat watcher's first line asks for, or null when the line is something else.</summary>
    public static string? WatchRequest(string line)
    {
        if (!line.Contains(WatchHelloKey, StringComparison.Ordinal)) return null;
        try
        {
            return JsonNode.Parse(line.TrimStart('\uFEFF')) is JsonObject hello && hello.ContainsKey(WatchHelloKey) && Text(hello["as"]) is { } name &&
                   name.Trim().Length > 0 ? name.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Whether the watcher stops once something came (its "once", #23fec88f), instead of going on.</summary>
    public static bool WatchOnce(string line)
    {
        try { return JsonNode.Parse(line.TrimStart('\uFEFF')) is JsonObject hello && hello["once"] is JsonValue once && once.TryGetValue<int>(out var yes) && yes == 1; }
        catch (JsonException) { return false; }
    }

    /// <summary>The protocol of the bridge a chat watcher's first line comes from (its "bridge"), 0 for an older one.</summary>
    public static int WatchBridgeProtocol(string line)
    {
        try
        {
            return JsonNode.Parse(line.TrimStart('﻿')) is JsonObject hello && int.TryParse(Text(hello["bridge"]), out var protocol) ? protocol : 0;
        }
        catch (JsonException) { return 0; }
    }

    public static async Task RunAsync(Stream input, Stream output, IMcpToolHost host, McpSession session, string serverVersion,
        CancellationToken cancellation = default)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        await RunAsync(reader, null, output, host, session, serverVersion, cancellation);
    }

    /// <summary>The same, starting with a line already read (the pipe looks at the first line to tell agents from watchers).</summary>
    public static async Task RunAsync(TextReader reader, string? firstLine, Stream output, IMcpToolHost host, McpSession session, string serverVersion,
        CancellationToken cancellation = default)
    {
        // Answers and lines ProJict sends on its own (a disconnect) never interleave.
        var writing = new SemaphoreSlim(1, 1);
        async Task Write(string text)
        {
            await writing.WaitAsync(cancellation);
            try
            {
                await output.WriteAsync(Encoding.UTF8.GetBytes(text + "\n"), cancellation);
                await output.FlushAsync(cancellation);
            }
            finally { writing.Release(); }
        }
        session.SendLine = Write;
        try
        {
            var pending = firstLine;
            while ((pending ?? await reader.ReadLineAsync(cancellation)) is { } read)
            {
                pending = null;
                // Some clients start their stream with a byte order mark.
                var line = read.TrimStart('\uFEFF');
                if (string.IsNullOrWhiteSpace(line)) continue;
                var response = await HandleAsync(line, host, session, serverVersion);
                if (response == null) continue;
                await Write(response.ToJsonString());
            }
        }
        finally
        {
            session.SendLine = null;
            host.SessionEnded(session);
        }
    }

    /// <summary>Handles one message; null when nothing is sent back (notifications, the bridge's hello).</summary>
    public static async Task<JsonObject?> HandleAsync(string line, IMcpToolHost host, McpSession session, string serverVersion)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(line); }
        catch (JsonException) { return Error(null, -32700, "Parse error"); }
        if (node is not JsonObject message) return Error(null, -32600, "Invalid request: expected a JSON object");

        if (message.ContainsKey(BridgeHelloKey))
        {
            session.WorkingDirectory = Text(message["cwd"]);
            session.OldBridge = !message.ContainsKey("bridge");
            session.BridgeProtocol = int.TryParse(Text(message["bridge"]), out var protocol) ? protocol : 0;
            return null;
        }

        var isNotification = !message.ContainsKey("id");
        var id = message["id"]?.DeepClone();
        var method = Text(message["method"]);
        // ProJict never sends requests, so a message without a method is a stray response; ignore it.
        if (method == null) return null;

        try
        {
            var parameters = message["params"] as JsonObject;
            JsonNode? result = method switch
            {
                "initialize" => Initialize(parameters, host, session, serverVersion),
                "ping" => new JsonObject(),
                "tools/list" => ListTools(host, session),
                "tools/call" => await CallToolAsync(parameters, host, session, replay: Text(id) is { } replayed && replayed.StartsWith(ReplayIdPrefix, StringComparison.Ordinal)),
                _ when method.StartsWith("notifications/", StringComparison.Ordinal) => null,
                _ => throw new ProtocolError(-32601, $"Method not found: {method}"),
            };
            return isNotification ? null : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result ?? new JsonObject() };
        }
        catch (ProtocolError error)
        {
            return isNotification ? null : Error(id, error.Code, error.Message);
        }
    }

    private static JsonObject Initialize(JsonObject? parameters, IMcpToolHost host, McpSession session, string serverVersion)
    {
        var requested = Text(parameters?["protocolVersion"]);
        if (parameters?["clientInfo"] is JsonObject client)
        {
            session.ClientName = Text(client["name"]);
            session.ClientTitle = Text(client["title"]);
        }
        session.ProtocolVersion = requested != null && SupportedVersions.Contains(requested) ? requested : FallbackVersion;
        host.SessionStarted(session);
        return new JsonObject
        {
            ["protocolVersion"] = session.ProtocolVersion,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
            ["serverInfo"] = new JsonObject { ["name"] = "projict", ["title"] = "ProJict", ["version"] = serverVersion },
            ["instructions"] = host.Instructions,
        };
    }

    private static JsonObject ListTools(IMcpToolHost host, McpSession session) => new()
    {
        ["tools"] = new JsonArray(host.Tools.Select(t =>
        {
            var tool = new JsonObject
            {
                ["name"] = t.Name,
                ["title"] = t.Title,
                ["description"] = t.Description,
                ["inputSchema"] = t.InputSchema.DeepClone(),
                ["annotations"] = new JsonObject
                {
                    ["title"] = t.Title,
                    ["readOnlyHint"] = t.ReadOnly,
                    ["destructiveHint"] = false,
                    ["openWorldHint"] = false,
                },
            };
            if (t.OutputSchema != null && session.TakesStructuredResults) tool["outputSchema"] = t.OutputSchema.DeepClone();
            return (JsonNode)tool;
        }).ToArray()),
    };

    /// <summary>How the bridge numbers the calls it repeats after ProJict restarted ("projict-bridge-1").</summary>
    public const string ReplayIdPrefix = "projict-bridge-";

    private static async Task<JsonObject> CallToolAsync(JsonObject? parameters, IMcpToolHost host, McpSession session, bool replay = false)
    {
        // Codex says which of its threads calls, as its permission requests do.
        if (Text((parameters?["_meta"] as JsonObject)?["threadId"]) is { } thread) session.Thread = thread;
        var name = Text(parameters?["name"]) ?? throw new ProtocolError(-32602, "Missing tool name");
        var tool = host.Tools.FirstOrDefault(t => t.Name == name) ?? throw new ProtocolError(-32602, $"Unknown tool: {name}");
        var arguments = parameters?["arguments"] is JsonObject args
            ? JsonSerializer.SerializeToElement(args)
            : JsonSerializer.SerializeToElement(new JsonObject());
        string text;
        var isError = false;
        try
        {
            session.Replaying = replay;
            text = await host.CallAsync(session, name, arguments);
        }
        catch (McpToolException ex)
        {
            (text, isError) = (ex.Message, true);
        }
        catch (Exception ex)
        {
            (text, isError) = ($"ProJict could not run {name}: {ex.Message}", true);
        }
        finally
        {
            session.Replaying = false;
        }
        var images = McpImages.Take(ref text);
        var result = new JsonObject { ["content"] = new JsonArray([new JsonObject { ["type"] = "text", ["text"] = text }, .. images]) };
        // The same JSON as structured content too, so clients needn't parse the text; the text stays for those that don't read it.
        if (!isError && session.TakesStructuredResults && Structured(text, tool) is { } structured) result["structuredContent"] = structured;
        result["isError"] = isError;
        return result;
    }

    /// <summary>
    /// A result as structured content: the JSON object it is, or for a tool that promised structured results (it has an
    /// output schema) its text as {"text": …}; null for a plain text result of any other tool.
    /// </summary>
    private static JsonObject? Structured(string text, McpTool tool)
    {
        if (text.AsSpan().TrimStart().StartsWith("{"))
        {
            try
            {
                if (JsonNode.Parse(text) is JsonObject json) return json;
            }
            catch (JsonException) { }
        }
        return tool.OutputSchema != null ? new JsonObject { ["text"] = text } : null;
    }

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    private sealed class ProtocolError(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
