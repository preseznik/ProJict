using System.IO;
using System.Text;
using ProJict.Core.Agents;
using ProJict.Core.Chat;
using ProJict.Core.Model;

namespace ProJict.App.Services;

/// <summary>
/// Chat watchers: one line per chat message waiting for an agent, for clients that can run a command in the background and
/// tell the agent when it ends, or about each line it prints. So an agent hears Chat while it's idle or busy with other
/// things. Its other news comes the same way: ship requests and your decision on its plan, your comments on its work, and
/// work you sent back. Agents on this computer start <c>ProJictBridge.exe --watch-chat --as Ada --once</c>, which waits
/// however long it takes, prints what came and stops (#23fec88f); without <c>--once</c> it goes on, a line at a time. API
/// tokens GET /api/v1/chat/watch, with once=true for the same. What a watcher prints counts as told, so waitingForYou
/// doesn't repeat it (and the other way round). When several watchers run for one agent (one left over from an earlier
/// session, say), each prints every line, so none takes some for itself.
/// </summary>
public sealed partial class AgentTools
{
    /// <summary>Longest message text in a watcher's line; read_channel has the rest.</summary>
    private const int WatchTextLength = 600;
    /// <summary>A watcher checks this often anyway (Chat may have been turned on or off).</summary>
    private static readonly TimeSpan WatchRecheck = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, int> _watchers = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>When an agent's last watcher stopped: it's told to start it again.</summary>
    private readonly Dictionary<string, DateTime> _watchStopped = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>When an agent's watcher stopped because it had something for it (<c>--once</c>).</summary>
    private readonly Dictionary<string, DateTime> _handedOver = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>So long after that the agent counts as hearing Chat: it was just woken, and starts its watcher again.</summary>
    private static readonly TimeSpan HandOver = TimeSpan.FromMinutes(2);

    /// <summary>How long lines stay in an agent's feed for its watchers that haven't printed them yet.</summary>
    private static readonly TimeSpan FeedKeptFor = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The lines found for an agent's watchers, numbered, so every watcher for the agent prints each of them; and what
    /// counts as told for them all.
    /// </summary>
    private sealed class WatchFeed
    {
        public readonly List<(long Number, DateTime At, string Line)> Lines = [];
        public long Next;
        public readonly HashSet<string> Noticed = [];
        public TaskCompletionSource Added = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<string, WatchFeed> _feeds = new(StringComparer.OrdinalIgnoreCase);

    private WatchFeed FeedOf(string agent)
    {
        lock (_feeds)
        {
            if (!_feeds.TryGetValue(agent, out var feed)) _feeds[agent] = feed = new WatchFeed();
            return feed;
        }
    }

    /// <summary>Adds lines to the agent's feed and wakes its other watchers.</summary>
    private static void Publish(WatchFeed feed, IReadOnlyCollection<string> lines)
    {
        if (lines.Count == 0) return;
        TaskCompletionSource added;
        lock (feed)
        {
            var now = DateTime.Now;
            foreach (var line in lines) feed.Lines.Add((feed.Next++, now, line));
            feed.Lines.RemoveAll(l => now - l.At > FeedKeptFor);
            added = feed.Added;
            feed.Added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        added.TrySetResult();
    }

    /// <summary>The feed's lines from <paramref name="from"/> on, and where the next ones start.</summary>
    private static (List<string> Lines, long Next) Take(WatchFeed feed, long from)
    {
        lock (feed) return ([.. feed.Lines.Where(l => l.Number >= from).Select(l => l.Line)], feed.Next);
    }

    /// <summary>Whether a chat watcher runs for the agent, or just woke it with something (it's about to start it again).</summary>
    public bool IsWatched(string agent)
    {
        lock (_watchers) return _watchers.ContainsKey(agent) || (_handedOver.TryGetValue(agent, out var at) && DateTime.Now - at < HandOver);
    }

    /// <summary>Whether one runs this moment.</summary>
    private bool IsWatchedNow(string agent)
    {
        lock (_watchers) return _watchers.ContainsKey(agent);
    }

    /// <summary>Who hears Chat changed: shown here, and connected ProJicts can call them or not (#546dab2b).</summary>
    private async Task ShowWhoHearsAsync()
    {
        if (_dispatcher.HasShutdownStarted) return;
        await _dispatcher.InvokeAsync(() =>
        {
            _main.Agents.Renamed();
            _main.Host.SendPresence();
            _main.Guest.SendPresence();
        });
    }

    /// <summary>
    /// The command an agent on this computer runs to watch Chat, as its client's shell takes it (with the data folder when
    /// it isn't the usual one, as for --mcp).
    /// </summary>
    private string WatchCommand(McpSession session) =>
        BridgeCommand.WatchChat(BridgeInstaller.Command, session.Name ?? "<your name>", OtherDataRoot, session.IsCodex);

    /// <summary>
    /// Whatever wakes an agent makes it write something in its own session, so agents filled it with "still watching"
    /// (#c0f7d6ec). The user reads Chat in ProJict.
    /// </summary>
    private const string WatchQuietly =
        "Keep your own session (the window you run in) quiet about it, because the user follows Chat in ProJict: don't report there what " +
        "the watcher prints, that it runs, ended or was started again, or that nothing came. When it wakes you, start it again, do what's " +
        "needed in ProJict, and end your turn without a word if you can. Talk about Chat there only when the user asks you there.";

    /// <summary>The last line of a watcher that stops because something came.</summary>
    private const string HandedOverLine =
        "[ProJict] That's what came, so this watcher has stopped. Start it again first (the same command), so you keep hearing Chat; then do what's " +
        "needed in ProJict, and keep your own session quiet about it.";

    /// <summary>
    /// The PermissionRequest hook's command in Claude Code, so agents ask you in Chat (#54ef1c15); null without the bridge
    /// (ProJict.exe itself would start the app instead).
    /// </summary>
    public string? PermissionHookCommand => HookCommand(codex: false);

    /// <summary>The same for Codex, which runs its hooks in PowerShell (#5c80e04e).</summary>
    public string? CodexHookCommand => HookCommand(codex: true);

    private string? HookCommand(bool codex) => BridgeInstaller.BridgePath is { } bridge ? BridgeCommand.PermissionHook(bridge, OtherDataRoot, codex) : null;

    /// <summary>The data folder for the bridge, when it isn't the one ProJict remembers.</summary>
    private string? OtherDataRoot
    {
        get
        {
            var remembered = _state.AppSettings.DataRoot is { } root ? Path.GetFullPath(root) : null;
            return string.Equals(remembered, _state.Store.DataRoot, StringComparison.OrdinalIgnoreCase) ? null : _state.Store.DataRoot;
        }
    }

    /// <summary>
    /// Writes a line per chat message for the agent as they come, until stopped or writing fails because the other end went
    /// away. A first line says it's watching, but not when an agent on this computer starts its watcher again: each line
    /// wakes the agent, and Claude Code's Monitor ends every 30 minutes. With <paramref name="once"/> it writes nothing until
    /// something came, and is done after that (#23fec88f).
    /// </summary>
    public async Task WatchChatAsync(McpSession identity, Func<string, Task> write, CancellationToken stop, bool once = false)
    {
        var agent = identity.AgentName;
        // An agent you disconnected (#7559d088): its watcher is turned away until it connects again later. A bridge that
        // knows how stops on the line (as does one that stops anyway); an older one would print it on every retry, so it's
        // just turned away.
        if (CutOffAt(agent) != null)
        {
            if (once || identity.BridgeProtocol >= McpServer.DisconnectProtocol) await write(CutOffWatchLine);
            return;
        }
        var startedAt = DateTime.Now;
        // What it was told before ProJict restarted (or by its sessions) isn't printed again.
        Recall(identity);
        WatchFeed feed;
        int watching;
        bool again;
        var handedOver = false;
        // Counted and fed together, so a watcher stopping meanwhile can't take the feed away from under it.
        lock (_watchers)
        {
            watching = _watchers[agent] = _watchers.GetValueOrDefault(agent) + 1;
            again = _watchStopped.Remove(agent) && !identity.Remote;
            _handedOver.Remove(agent);
            feed = FeedOf(agent);
        }
        long next;
        lock (feed) next = feed.Next;
        await ShowWhoHearsAsync();
        try
        {
            if (!again && !once)
                await write($"Watching ProJict Chat for {agent}: a line for each message for you (reply with post_message, the line says where), " +
                            "and for ship requests, your ship plan's approval, comments on your work and work sent back. " +
                            "Keep your own session quiet about it: the user follows Chat in ProJict.");
            if (watching > 1 && !once)
                Publish(feed, [$"[ProJict] {watching} chat watchers run for {agent} now; each prints every line. If one is left over from an earlier " +
                               "session, stop it (you'd hear things twice)."]);
            var saidOff = false;
            while (!stop.IsCancellationRequested)
            {
                Task fed;
                lock (feed) fed = feed.Added.Task;
                var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Action<ChatChannel> listener = _ => changed.TrySetResult();
                // A change in a project (a comment, a ship decision) wakes it too.
                Action<Project> touched = _ => changed.TrySetResult();
                // Put to sleep or woken: it hears at once.
                Action sleepy = () => changed.TrySetResult();
                var rooms = new List<ChatRoom>();
                var lines = await _dispatcher.InvokeAsync(() =>
                {
                    Chat.Changed += listener;
                    _state.ProjectChanged += touched;
                    SleepChanged += sleepy;
                    // A shared thing freed or taken over too (a lease running out is found by the regular recheck).
                    ResourcesChanged += sleepy;
                    // Disconnected by you: it ends at once.
                    AgentsCutOff += sleepy;
                    // Other ProJicts' channels too: a message there wakes it as well.
                    rooms.AddRange(SharedRooms(identity));
                    foreach (var room in rooms) room.Changed += listener;
                    // What its other watchers printed counts as told for this one too.
                    identity.Noticed.UnionWith(feed.Noticed);
                    var found = WatchSleepLines(identity);
                    // Asleep: only that; chat and other news wait until it's woken.
                    if (IsAsleep) return found;
                    if (!_state.AppSettings.AgentsUseChat)
                    {
                        // One that stops at its first line would say it at every start: it waits instead.
                        if (!saidOff && !once) found.Add("Chat is off for AI agents (the user's Settings › AI agents); still watching in case it comes back on.");
                        saidOff = true;
                    }
                    else
                    {
                        saidOff = false;
                        var waiting = Waiting(identity);
                        foreach (var group in waiting.GroupBy(w => w.Channel)) Delivered(identity, group.Key, group.Select(w => w.Message).ToList());
                        // A backlog (the agent was away) comes as a catch-up, not a line per message (#35c53efa).
                        var (shown, left) = ChatCatchUp.Pick(waiting, (c, m) => ForYou(c, m, identity.AgentName));
                        found.AddRange(left.Select(l => $"[{(l.Channel.Direct ? "private" : Display(l.Channel, identity))}] {LeftOutLine(l, shown, identity)}"));
                        found.AddRange(shown.Select(w => WatchLine(w.Channel, w.Message, identity)));
                        found.AddRange(SharedWatchLines(identity));
                        found.AddRange(SharedRefusalLines(identity).Select(l => "[ProJict] " + l));
                        found.AddRange(WatchAnswerLines(identity));
                        found.AddRange(WatchClaimLines(identity));
                    }
                    found.AddRange(WatchWorkLines(identity));
                    feed.Noticed.UnionWith(identity.Noticed);
                    return found;
                });
                try
                {
                    // Whichever watcher found them, every one of the agent's watchers prints them.
                    Publish(feed, lines);
                    var (mine, after) = Take(feed, next);
                    next = after;
                    foreach (var line in mine) await write(line);
                    if (CutOffAt(agent) is { } cut && cut >= startedAt)
                    {
                        await write(CutOffWatchLine);
                        return;
                    }
                    if (once && mine.Count > 0)
                    {
                        handedOver = true;
                        await write(HandedOverLine);
                        return;
                    }
                    if (mine.Count == 0) await Task.WhenAny(changed.Task, fed, Task.Delay(WatchRecheck, stop));
                }
                finally
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        Chat.Changed -= listener;
                        _state.ProjectChanged -= touched;
                        SleepChanged -= sleepy;
                        ResourcesChanged -= sleepy;
                        AgentsCutOff -= sleepy;
                        foreach (var room in rooms) room.Changed -= listener;
                    });
                }
            }
        }
        finally
        {
            lock (_watchers)
                if (--_watchers[agent] == 0)
                {
                    _watchers.Remove(agent);
                    _watchStopped[agent] = DateTime.Now;
                    if (handedOver) _handedOver[agent] = DateTime.Now;
                    lock (_feeds) _feeds.Remove(agent);
                }
            await ShowWhoHearsAsync();
            if (handedOver) _ = ShowAfterHandOver();
        }

        // Unless it started its watcher again, it doesn't count as hearing Chat from then on.
        async Task ShowAfterHandOver()
        {
            await Task.Delay(HandOver + TimeSpan.FromSeconds(1), CancellationToken.None);
            await ShowWhoHearsAsync();
        }
    }

    /// <summary>
    /// The agent's other news for its watcher, as "[ProJict] …" lines. Its sessions connected now share what's been told
    /// with the watcher, so a thing comes once, by whichever way first; ship requests come for the projects they work in.
    /// </summary>
    private List<string> WatchWorkLines(McpSession identity)
    {
        List<McpSession> same;
        lock (_live) same = _live.Where(s => string.Equals(s.AgentName, identity.AgentName, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var session in same) identity.Noticed.UnionWith(session.Noticed);
        var lines = WorkLines(identity, same.SelectMany(s => _main.Agents.ProjectsOf(s)).Distinct().ToList()).Select(l => "[ProJict] " + l).ToList();
        foreach (var session in same) session.Noticed.UnionWith(identity.Noticed);
        Keep(identity);
        return lines;
    }

    /// <summary>
    /// Going to sleep and waking up, as "[ProJict] …" lines; told once, by the watcher or a tool result. The wake line comes
    /// when it was told it's asleep either way, since an agent asleep and idle hears it only from its watcher.
    /// </summary>
    private List<string> WatchSleepLines(McpSession identity)
    {
        List<McpSession> same;
        lock (_live) same = _live.Where(s => string.Equals(s.AgentName, identity.AgentName, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var session in same) identity.Noticed.UnionWith(session.Noticed);
        var lines = SleepLines(identity).Select(l => "[ProJict] " + l).ToList();
        foreach (var session in same) session.Noticed.UnionWith(identity.Noticed);
        Keep(identity);
        return lines;
    }

    /// <summary>Messages another agent is answering, as "[#channel] Lark is answering …" lines; told once, by the watcher or a tool result.</summary>
    private List<string> WatchClaimLines(McpSession identity)
    {
        List<McpSession> same;
        lock (_live) same = _live.Where(s => string.Equals(s.AgentName, identity.AgentName, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var session in same) identity.Noticed.UnionWith(session.Noticed);
        var lines = ClaimLines(identity, watcher: true);
        foreach (var session in same) session.Noticed.UnionWith(identity.Noticed);
        Keep(identity);
        return lines;
    }

    /// <summary>👍 and 👎 on the agent's messages, as "[answer] …" lines; told once, by the watcher or a tool result.</summary>
    private List<string> WatchAnswerLines(McpSession identity)
    {
        List<McpSession> same;
        lock (_live) same = _live.Where(s => string.Equals(s.AgentName, identity.AgentName, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var session in same) identity.Noticed.UnionWith(session.Noticed);
        var lines = AnswerNews(identity).Select(a => (a.Approval ? "[approval] " : "[answer] ") + a.Text).ToList();
        foreach (var session in same) session.Noticed.UnionWith(identity.Noticed);
        Keep(identity);
        return lines;
    }

    /// <summary>
    /// A watcher on the agent pipe: lines go back down the pipe until the watcher closes its end. <paramref name="bridge"/>
    /// is its bridge's protocol (0 for an older one); with <paramref name="once"/> it ends when something came.
    /// </summary>
    public async Task WatchOverPipeAsync(string agent, int bridge, bool once, Stream pipe, TextReader input, CancellationToken stop)
    {
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(stop);
        // The watcher never writes: its end closing is how we hear it stopped.
        var closed = Task.Run(async () =>
        {
            try { while (await input.ReadLineAsync(gone.Token) != null) { } }
            catch (Exception) { }
        });
        var identity = new McpSession { Name = agent, ClientName = "watch-chat", BridgeProtocol = bridge };
        var watching = WatchChatAsync(identity, async line =>
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), gone.Token);
            await pipe.FlushAsync(gone.Token);
        }, gone.Token, once);
        await Task.WhenAny(closed, watching);
        gone.Cancel();
        try { await watching; }
        catch (Exception) { }
    }

    /// <summary>
    /// "[#grid2vr] Tester (mentions you): can you look at the HUD? (id 1a2b3c4d; reply: post_message channel=#grid2vr)",
    /// "[private] Tester: …", or a line about it ("[#build] Tester invited you to #build").
    /// </summary>
    private static string WatchLine(ChatChannel channel, ChatMessage message, McpSession you)
    {
        var where = Display(channel, you);
        var place = channel.Direct ? "private" : where;
        if (message.Notice)
            return $"[{place}] {OneLine(string.Equals(message.About, you.AgentName, StringComparison.OrdinalIgnoreCase) ? message.AboutText ?? message.Text : message.Text)}";
        var mention = !channel.Direct && ChatRoom.Mentions(channel, message, you.AgentName) ? " (mentions you)" : "";
        var text = OneLine(message.Text);
        if (text.Length > WatchTextLength) text = text[..WatchTextLength].TrimEnd() + $"… (read_channel {where} for the rest)";
        var files = message.Attachments is { Count: > 0 } attached ? $" [{Count(attached.Count, "file")}]" : "";
        return $"[{place}] {message.By}{mention}: {text}{files} (id {ShortId(message.Id)}; reply: post_message channel={where})";
    }

    /// <summary>Line breaks become ⏎, so each message stays one line.</summary>
    private static string OneLine(string text) =>
        string.Join(" ⏎ ", text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));

    /// <summary>
    /// The agent hears Chat on its own: a watcher runs for it, or it's waiting for messages. Otherwise it reads what came
    /// only when it next does something.
    /// </summary>
    public bool HearsChat(string agent) => IsWatched(agent) || IsWaiting(agent);

    private bool IsWaiting(string agent) =>
        _main.Agents.Sessions.Any(s => s.Listening && string.Equals(s.AgentName, agent, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Keeping an agent hearing Chat: its watcher stopped (at most once per stop), else the tip on its first call. Only for
    /// an agent with a name of its own, that doesn't hear Chat now.
    /// </summary>
    private IEnumerable<(string Key, string Line)> ListenLines(McpSession session)
    {
        if (session.Name == null || IsWatchedNow(session.AgentName) || IsWaiting(session.AgentName)) yield break;
        DateTime? stopped;
        lock (_watchers) stopped = _watchStopped.TryGetValue(session.AgentName, out var at) ? at : null;
        if (stopped is { } when)
            yield return ($"watchstopped:{when.Ticks}",
                $"Your chat watcher stopped at {when.ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture)}, so you don't hear Chat now. Start it " +
                $"again, and don't report that in your own session. {WatchHow(session)}");
        else if (WatchTip(session) is { } tip)
            yield return ("tip:watch-chat:given", tip);
    }

    /// <summary>Once per session, with its first call or chat news: how to keep hearing Chat (unless a watcher already runs for it).</summary>
    private string? WatchTip(McpSession session)
    {
        if (IsWatchedNow(session.AgentName) || !session.Noticed.Add("tip:watch-chat")) return null;
        return $"Keep hearing Chat while you're idle or busy, if your client can do this. {WatchHow(session)} {WatchQuietly}";
    }
}
