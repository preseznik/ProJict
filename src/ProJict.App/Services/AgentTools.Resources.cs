using System.Globalization;
using System.Text.Json.Nodes;
using ProJict.Core.Agents;
using ProJict.Core.Model;

namespace ProJict.App.Services;

/// <summary>
/// Shared things agents take turns with (#bb95b66d), such as "PC4080S game + GPU": claim_resource takes one for a while
/// (a lease the holder extends by claiming again), release_resource frees it, list_resources says who holds what. Those
/// who wait are in line, first come, first served (#8cc361fe): freed, it's kept a few minutes for the first in line, who
/// alone is told, then for the next. A holder whose time ran out is asked to extend or release, and the first in line may
/// take it over then. Nothing is freed in the middle of a long run just because the agent was quiet; a holder that disconnects
/// and doesn't come back within a couple of minutes lets it go. The user sees who holds what in a bar at the bottom.
/// </summary>
public sealed partial class AgentTools
{
    /// <summary>A shared thing was claimed, extended, released or freed (UI thread).</summary>
    public event Action? ResourcesChanged;

    private void AddResourceTools()
    {
        Add("claim_resource", "Claim a shared resource",
            "Takes a shared thing that only one agent should use at a time (a test PC, a GPU, a game install, a device), by name, for about how long you need " +
            "it; every agent in every project sees who has it. Claim it again to extend it. If another agent has it, or the user reserved it in ProJict " +
            "(maybe until they free it; they may also take it from you, and you're told to stop), you're told who, what for and until when, and " +
            $"you're in line for it: first come, first served. You're told when it's your turn, and it's kept for you for {TurnMinutes} minutes (don't use " +
            "it before you've claimed it, and don't keep asking). The user can also queue for it (it's theirs the moment it's freed, before " +
            "agents in line) or book a slot ahead: then your claim ends when their slot begins (the result says so: be done by then), and " +
            "list_resources shows their bookings. Release it with release_resource as soon as you're done. Use the same name others use: " +
            "list_resources shows them.",
            Schema(("name", "string", $"The shared thing, e.g. \"PC4080S game + GPU\" (up to {ResourceLocks.MaxName} characters).", true),
                ("for", "string", "What you use it for, in a few words, e.g. \"GRID2VR VR test\".", false),
                ("minutes", "integer", $"About how long you need it (default {ResourceLocks.DefaultMinutes}, at most {ResourceLocks.MaxMinutes}).", false)),
            ClaimResource);
        Add("release_resource", "Release a shared resource",
            "Frees a shared thing you claimed with claim_resource, so the next in line can use it (they're told). Only in line for it, and you " +
            "don't need it any more? This gives up your place.",
            Schema(("name", "string", "The shared thing.", true)), ReleaseResource);
        Add("list_resources", "List shared resources",
            "The shared things agents take turns with: who holds each, what for, until when, who's in line for it (in order) and whose turn it is.",
            Schema(), ListResources, readOnly: true);
    }

    /// <summary>How long agents get to come back after ProJict starts (or the PC wakes) before those in line are passed over for being away.</summary>
    private static readonly TimeSpan ComeBack = TimeSpan.FromMinutes(1);
    /// <summary>The lines move on every half minute while anyone is in one: when they didn't for this long, the PC slept.</summary>
    private static readonly TimeSpan Slept = TimeSpan.FromMinutes(2);
    private DateTime _comeBackUntil, _advancedAt;

    private static int TurnMinutes => (int)ResourceLocks.TurnKept.TotalMinutes;

    /// <summary>
    /// The agent would hear now that it's its turn: it hears Chat on its own, or called something moments ago (it's told
    /// with its next call). One that sits idle without a chat watcher, or isn't connected, wouldn't; just after ProJict
    /// starts, one that isn't back yet counts as if it were.
    /// </summary>
    private bool IsReachable(string agent)
    {
        if (HearsChat(agent)) return true;
        var now = DateTime.Now;
        lock (_live)
        {
            var sessions = _live.Where(s => string.Equals(s.AgentName, agent, StringComparison.OrdinalIgnoreCase)).ToList();
            if (sessions.Count == 0) return now < _comeBackUntil;
            return sessions.Any(s => !IsCutOff(s) && s.LastCall is { } at && now - at < ResourceLocks.TurnKept);
        }
    }

    private bool IsConnected(string agent)
    {
        if (HearsChat(agent) || DateTime.Now < _comeBackUntil) return true;
        lock (_live) return _live.Any(s => string.Equals(s.AgentName, agent, StringComparison.OrdinalIgnoreCase));
    }

    private string ClaimResource(McpSession session, Args args, List<Attachment> files)
    {
        RequireOwnName(session, "claim it");
        var name = args.Required("name");
        var purpose = args.String("for");
        if (ResourceLocks.Problem(name, purpose) is { } problem) throw new McpToolException(problem);
        // The user's bookings and place in the queue come first (#68c97287).
        AdvanceResources();
        var now = DateTime.Now;
        var (outcome, r, before) = ResourceLocks.Claim(_state.Settings, name, session.AgentName, purpose, args.Int("minutes") ?? ResourceLocks.DefaultMinutes, now,
            a => !IsAsleep && IsReachable(a));
        ResourcesTouched();
        var inLine = $"You're {Ordinal(ResourceLocks.PlaceInLine(r, session.AgentName))} in line for it: you'll be told when it's your turn, and it's then " +
                     $"kept for you for {TurnMinutes} minutes, so don't keep asking. " +
                     // Without a watcher it hears it only with its next call, and is passed over while it's quiet.
                     (HearsChat(session.AgentName) ? "" : "You don't hear ProJict between your calls now: keep a chat watcher running (get_started says how), or you're " +
                                                          "passed over while you're quiet. ") + "Don't use it meanwhile";
        if (outcome == ClaimOutcome.Busy)
            throw new McpToolException($"{r.HeldBy} has “{r.Name}”" + (r.Person ? " (reserved in ProJict)" : "") + (r.For is { } why ? $" for {why}" : "") +
                                       $" since {Clock(r.Since)}, {ResourceLocks.UntilPhrase(r, now, about: true)}" +
                                       (ResourceLocks.QueuedFor(r) is { } q ? $", and {q.By} is queued for it next" : "") + $". {inLine}; if it's urgent, ask " +
                                       r.HeldBy + " in Chat.", ToolProblem.Conflict);
        if (outcome == ClaimOutcome.NotYourTurn)
            throw new McpToolException((ResourceLocks.IsHeld(r, now) ? $"{r.HeldBy}'s time on “{r.Name}” ran out at {Clock(r.Until)}" : $"“{r.Name}” is free") +
                                       $", but it's {before}'s turn, who asked before you: it's kept for {before} until {Clock(r.TurnUntil ?? now)}. {inLine}.",
                ToolProblem.Conflict);
        if (outcome == ClaimOutcome.Booked)
            throw new McpToolException((ResourceLocks.NextSlot(r, now) is { } slot && slot.From <= now.AddMinutes(ResourceLocks.MinMinutes)
                                           ? $"{before} booked “{r.Name}” from {Clock(slot.From!.Value)} to {Clock(slot.To!.Value)}"
                                           : $"{before} is queued for “{r.Name}”: it's theirs as soon as it's free") +
                                       $". {inLine}.", ToolProblem.Conflict);
        var json = new JsonObject
        {
            ["resource"] = r.Name,
            ["heldBy"] = r.HeldBy,
            ["for"] = r.For,
            ["until"] = Clock(r.Until),
            ["next"] = (outcome == ClaimOutcome.Extended
                           ? $"Extended: it's yours until about {Clock(r.Until)}."
                           : $"It's yours until about {Clock(r.Until)}: claim it again to extend, and release_resource as soon as you're done.") +
                       (r.Waiting.Count > 0
                           ? $" {(r.Waiting.Count == 1 ? $"{r.Waiting[0]} is" : $"{r.Waiting.Count} agents are")} in line for it: release it as soon as you can" +
                             (outcome == ClaimOutcome.Extended ? ", and extend it only for what can't wait." : ".")
                           : ""),
        };
        if (outcome == ClaimOutcome.TakenOver)
            json["note"] = $"{before}'s time on it ran out at {Clock(r.LastUntil ?? now)}, so you took it over; they're told.";
        // Shortened by the user's booking: be done by then.
        if (ResourceLocks.NextSlot(r, now) is { } booked && booked.From == r.Until)
            json["booked"] = $"{booked.By} booked it from {Clock(booked.From!.Value)} to {Clock(booked.To!.Value)}, so it's yours only until then: " +
                             "be done and release it by then (it's theirs at that time anyway).";
        if (r.Waiting.Count > 0) json["waiting"] = new JsonArray(r.Waiting.Select(w => (JsonNode)w).ToArray());
        return Json(json);
    }

    private string ReleaseResource(McpSession session, Args args, List<Attachment> files)
    {
        var name = args.Required("name");
        var now = DateTime.Now;
        if (ResourceLocks.Release(_state.Settings, name, session.AgentName, session.AgentName, now) is not { } r)
        {
            // Only in line for it: it gives up its place (#8cc361fe).
            if (ResourceLocks.LeaveLine(_state.Settings, name, session.AgentName) is { } left)
            {
                AdvanceResources();
                ResourcesTouched();
                return Json(new JsonObject { ["leftLine"] = left.Name, ["note"] = "You're no longer in line for it: claim_resource puts you at the end again." });
            }
            throw new McpToolException(ResourceLocks.Find(_state.Settings, name) is { HeldBy: { } holder } held && ResourceLocks.IsHeld(held, now)
                ? $"You don't hold “{held.Name}”: {holder} does."
                : $"Nobody holds “{name.Trim()}”.", ToolProblem.Conflict);
        }
        // The user queued for it: it's theirs now (#68c97287). Else it's the turn of the first in line.
        AdvanceResources();
        ResourcesTouched();
        return Json(new JsonObject
        {
            ["released"] = r.Name,
            ["nextInLine"] = r.TurnOf,
            ["inLine"] = r.Waiting.Count > 0 ? new JsonArray(r.Waiting.Select(w => (JsonNode)w).ToArray()) : null,
            ["nowHeldBy"] = ResourceLocks.IsHeld(r, now) ? r.HeldBy : null,
        });
    }

    private string ListResources(McpSession session, Args args, List<Attachment> files)
    {
        var now = DateTime.Now;
        var all = _state.Settings.SharedResources ?? [];
        return Json(new JsonObject
        {
            ["resources"] = new JsonArray(all.Select(r => (JsonNode)new JsonObject
            {
                ["name"] = r.Name,
                ["heldBy"] = ResourceLocks.IsHeld(r, now) ? r.HeldBy : null,
                ["reservedByUser"] = ResourceLocks.IsHeld(r, now) && r.Person ? true : null,
                ["for"] = ResourceLocks.IsHeld(r, now) ? r.For : null,
                ["since"] = ResourceLocks.IsHeld(r, now) ? Clock(r.Since) : null,
                ["until"] = !ResourceLocks.IsHeld(r, now) ? null : ResourceLocks.OpenEnded(r) ? "they free it" : ResourceLocks.UntilText(r, now),
                ["overdue"] = ResourceLocks.IsOverdue(r, now) ? true : null,
                ["free"] = ResourceLocks.IsHeld(r, now) ? null : true,
                // Kept for them till then; the rest of the line follows in this order.
                ["turnOf"] = r.TurnOf is { } next ? $"{next}, until {Clock(r.TurnUntil ?? now)}" : null,
                ["waiting"] = r.Waiting.Count > 0 ? new JsonArray(r.Waiting.Select(w => (JsonNode)w).ToArray()) : null,
                // The user's place in the queue and booked slots (#68c97287): theirs first; plan around them.
                ["queuedNext"] = ResourceLocks.QueuedFor(r)?.By,
                ["booked"] = r.Bookings.Any(b => !b.Queued)
                    ? new JsonArray(r.Bookings.Where(b => !b.Queued).OrderBy(b => b.From)
                        .Select(b => (JsonNode)$"{b.By}: {Clock(b.From!.Value)} to {Clock(b.To!.Value)}").ToArray())
                    : null,
            }).ToArray()),
            ["note"] = all.Count == 0 ? "No shared things yet: claim_resource names one the first time it's claimed." : null,
        });
    }

    /// <summary>The user frees a shared thing from the bar; its holder is told (unless it was the user's own).</summary>
    public void FreeResource(string name)
    {
        if (ResourceLocks.Release(_state.Settings, name, null, _state.UserName, DateTime.Now) is { } r)
        {
            var holder = r.LastHolder;
            AdvanceResources();
            ResourcesTouched();
            var next = r.TurnOf is { } turn ? $" It's {turn}'s turn now, who is told." : "";
            _state.StatusText = string.Equals(holder, _state.UserName, StringComparison.OrdinalIgnoreCase)
                ? $"Freed “{r.Name}”.{next}"
                : $"Freed “{r.Name}”: {holder} is told.{next}";
        }
    }

    /// <summary>
    /// The user reserves a shared thing themselves (#6f04e17e), for <paramref name="minutes"/> or until they free it (null):
    /// agents wait for it, and one using it now is told to stop (and waits for it). Null when it went, else why not.
    /// </summary>
    public string? ReserveResource(string name, int? minutes)
    {
        if (ResourceLocks.Problem(name, null) is { } problem) return problem;
        var now = DateTime.Now;
        var (outcome, r, before) = ResourceLocks.Reserve(_state.Settings, name, _state.UserName, null, minutes, now);
        ResourcesTouched();
        _state.StatusText = $"“{r.Name}” is yours {(ResourceLocks.OpenEnded(r) ? "until you free it" : "until " + Clock(r.Until))}" +
                            (outcome == ClaimOutcome.TakenOver ? $": {before} is told to stop using it, and waits for it." : ": agents wait for it.");
        return null;
    }

    /// <summary>
    /// The user queues for a shared thing (#68c97287): it's theirs the moment it's freed, ahead of agents just waiting, for
    /// <paramref name="minutes"/> or until they free it. Free now, it's theirs now. Null when it went, else why not.
    /// </summary>
    public string? QueueForResource(string name, int? minutes)
    {
        if (ResourceLocks.Problem(name, null) is { } problem) return problem;
        var now = DateTime.Now;
        var (yoursNow, r) = ResourceLocks.Queue(_state.Settings, name, _state.UserName, minutes, now);
        ResourcesTouched();
        _state.StatusText = yoursNow
            ? $"“{r.Name}” was free: it's yours {(ResourceLocks.OpenEnded(r) ? "until you free it" : "until " + Clock(r.Until))}."
            : $"You're next for “{r.Name}”: it's yours as soon as {r.HeldBy} is done ({ResourceLocks.UntilPhrase(r, now, about: true)}).";
        return null;
    }

    /// <summary>The user leaves the queue for a shared thing, or cancels a booked slot (#68c97287).</summary>
    public void CancelBooking(string name, Guid booking)
    {
        if (!ResourceLocks.Cancel(_state.Settings, name, booking)) return;
        ResourcesTouched();
        _state.StatusText = $"Cancelled your booking of “{name}”.";
    }

    /// <summary>
    /// The user books a slot on a shared thing ahead of time (#68c97287): it's theirs then (an agent on it is told to
    /// stop), and agents' claims before it end when it begins. Null when it's booked, else why not.
    /// </summary>
    public string? BookResource(string name, DateTime from, DateTime to, string? purpose = null)
    {
        try
        {
            var booking = ResourceLocks.Book(_state.Settings, name, _state.UserName, from, to, purpose, DateTime.Now);
            if (booking == null) AdvanceResources();
            ResourcesTouched();
            _state.StatusText = booking != null
                ? $"Booked “{name}” from {Clock(from)} to {Clock(to)}: agents' claims before it end when it begins."
                : $"“{name}” is yours until {Clock(to)}.";
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The user edits a booked slot (#d27b8c7b): new times and note, on the same machine or another (booked there, then
    /// let go here). Null when it's done, else why not (nothing changed then).
    /// </summary>
    public string? RebookResource(string name, Guid booking, string newName, DateTime from, DateTime to, string? purpose)
    {
        try
        {
            var now = DateTime.Now;
            if (string.Equals(name.Trim(), newName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                if (!ResourceLocks.Rebook(_state.Settings, name, booking, from, to, purpose, now)) return "That booking isn't there any more.";
            }
            else
            {
                ResourceLocks.Book(_state.Settings, newName, _state.UserName, from, to, purpose, now);
                ResourceLocks.Cancel(_state.Settings, name, booking);
            }
            AdvanceResources();
            ResourcesTouched();
            _state.StatusText = $"“{newName.Trim()}” is booked for you from {Clock(from)} to {Clock(to)}.";
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>The user changes when their hold ends (#d27b8c7b): a time ahead, or until they free it (null). Null when done, else why not.</summary>
    public string? SetHoldEnd(string name, DateTime? until, string? purpose)
    {
        try
        {
            if (!ResourceLocks.SetHoldEnd(_state.Settings, name, _state.UserName, until, purpose, DateTime.Now)) return $"“{name}” isn't yours now.";
            ResourcesTouched();
            _state.StatusText = $"“{name}” is yours {(until is { } end ? "until " + Clock(end) : "until you free it")}.";
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>The user's reservation began: their booked slot came, or what they queued for was freed (title, text).</summary>
    public event Action<string, string>? ReservationStarted;

    /// <summary>
    /// (UI thread.) ProJict starts, or the PC woke: the time nobody could be told anything doesn't count for turns and places
    /// in line, and agents get a moment to come back before they're passed over. True when anything changed.
    /// </summary>
    public bool ResumeResources()
    {
        _advancedAt = DateTime.Now;
        _comeBackUntil = _advancedAt + ComeBack;
        if (!ResourceLocks.Resumed(_state.Settings, _advancedAt)) return false;
        _state.MarkSettingsDirty();
        return true;
    }

    /// <summary>
    /// (UI thread.) What's due (#68c97287): booked slots that began and queued reservations whose thing was freed become the
    /// user's; agents taken off are told (resource lines). Then the lines move on: what's free is the turn of the first agent
    /// in line that can be told (#8cc361fe), unless agents are asleep. On every change and every half minute.
    /// </summary>
    public void AdvanceResources()
    {
        var resumed = DateTime.Now - _advancedAt > Slept && ResumeResources();
        _advancedAt = DateTime.Now;
        var started = ResourceLocks.Advance(_state.Settings, DateTime.Now);
        var moved = resumed | (IsAsleep ? ResourceLocks.HoldTurns(_state.Settings) : ResourceLocks.PassTurns(_state.Settings, DateTime.Now, IsReachable, IsConnected));
        if (started.Count == 0)
        {
            if (moved) ResourcesTouched();
            return;
        }
        foreach (var s in started)
        {
            var until = ResourceLocks.OpenEnded(s.Resource) ? "until you free it" : "until " + Clock(s.Resource.Until);
            var text = $"“{s.Resource.Name}” is yours now, {until}" + (s.TakenFrom != null ? $": {s.TakenFrom} is told to stop using it." : ".");
            _state.StatusText = text;
            ReservationStarted?.Invoke(s.Booking.Queued ? "Your turn" : "Your booking began", text);
        }
        ResourcesTouched();
    }

    private void ResourcesTouched()
    {
        _state.MarkSettingsDirty();
        ResourcesChanged?.Invoke();
    }

    /// <summary>(UI thread.) The agent's last session ended while ProJict runs: what it holds goes after the grace time unless it's back.</summary>
    private void ResourceHolderLeft(string agent)
    {
        lock (_live)
            if (_live.Any(s => string.Equals(s.AgentName, agent, StringComparison.OrdinalIgnoreCase))) return;
        if (_state.Settings.SharedResources?.Any(r => string.Equals(r.HeldBy, agent, StringComparison.OrdinalIgnoreCase)) != true) return;
        ResourceLocks.Left(_state.Settings, agent, DateTime.Now);
        ResourcesTouched();
    }

    /// <summary>(UI thread.) The agent is here under its name: what it held is still its own (or went, if it was gone too long).</summary>
    private void ResourceHolderBack(McpSession session)
    {
        if (HasOwnName(session) && ResourceLocks.Back(_state.Settings, session.AgentName, DateTime.Now)) ResourcesTouched();
    }

    /// <summary>
    /// What the agent hears about shared things, each once: its time ran out, someone took it over or the user freed it,
    /// it's its turn for what it's in line for (nobody else in line is told, #8cc361fe), or it missed its turn.
    /// </summary>
    private IEnumerable<(string Key, string Line)> ResourceLines(McpSession session)
    {
        var me = session.AgentName;
        var now = DateTime.Now;
        bool Is(string? name) => string.Equals(name, me, StringComparison.OrdinalIgnoreCase);
        foreach (var r in (_state.Settings.SharedResources ?? []).ToList())
        {
            if (Is(r.HeldBy) && ResourceLocks.IsOverdue(r, now))
                yield return ($"resource-overdue:{r.Name}:{r.Until.Ticks}",
                    $"Your time on “{r.Name}” ran out at {Clock(r.Until)}: claim_resource it again to keep it, or release_resource it if you're done. " +
                    (r.Waiting.Count > 0 ? $"{(r.Waiting.Count == 1 ? $"{r.Waiting[0]} is" : $"{r.Waiting.Count} agents are")} in line for it, and the first may take it over now."
                        : "Others may take it over now."));
            if (r.TakenOver && Is(r.LastHolder) && r.HeldBy != null && r.Person)
                yield return ($"resource-taken:{r.Name}:{r.Since.Ticks}",
                    $"{r.HeldBy} reserved “{r.Name}” for themselves at {Clock(r.Since)}, {ResourceLocks.UntilPhrase(r, now)}: stop using it now (finish " +
                    "or stop what runs on it). You're first in line for it and will be told when it's your turn.");
            else if (r.TakenOver && Is(r.LastHolder) && r.HeldBy != null && r.LastUntil is { } until)
                yield return ($"resource-taken:{r.Name}:{r.Since.Ticks}",
                    $"{r.HeldBy} took over “{r.Name}” at {Clock(r.Since)}: your time on it had run out at {Clock(until)}. Don't use it any more; claim it again to get in line for it.");
            if (!r.TakenOver && Is(r.LastHolder) && r.FreedAt is { } freed && r.FreedBy is { } freer && !Is(freer))
                yield return ($"resource-freed:{r.Name}:{freed.Ticks}",
                    $"{freer} freed “{r.Name}”, which you held, at {Clock(freed)}. Don't use it any more; claim it again if you still need it.");
            // The latest turn it missed, unless it has it (back) by now.
            if (r.Missed?.LastOrDefault(m => Is(m.By)) is { } missed && !Is(r.HeldBy))
            {
                var place = ResourceLocks.PlaceInLine(r, me);
                yield return ($"resource-missed:{r.Name}:{missed.At.Ticks}",
                    (missed.Away ? $"You weren't connected to ProJict for {(int)ResourceLocks.GoneAfter.TotalMinutes} minutes, so you lost your place in line for “{r.Name}”"
                        : $"Your turn for “{r.Name}” went by: you didn't claim it by {Clock(missed.At)}" + (missed.OutOfLine ? ", the second time" : "")) +
                    (place > 0 ? $". You're {Ordinal(place)} in line now; miss the next turn too and you're out of it. Don't need it any more? release_resource gives up your place."
                        : ". You're out of the line: claim_resource puts you at the end again, if you still need it."));
            }
            if (!Is(r.TurnOf) || r.TurnUntil is not { } by || by <= now) continue;
            var why = ResourceLocks.IsHeld(r, now) ? $"{r.HeldBy}'s time on it ran out at {Clock(r.Until)}, so you may take it over"
                : r.FreedBy == null ? "it's free"
                : r.FreedBy == r.LastHolder ? $"{r.FreedBy} is done with it" : $"{r.FreedBy} freed it";
            yield return ($"resource-turn:{r.Name}:{by.Ticks}",
                $"It's your turn for “{r.Name}” ({why}): claim_resource it by {Clock(by)}, or it goes to the next in line. " +
                "Don't need it any more? release_resource gives up your place.");
        }
    }

    private static string Clock(DateTime at) => at.ToString(at.Date == DateTime.Today ? "HH:mm" : "d MMM HH:mm", CultureInfo.InvariantCulture);

    private static string Ordinal(int n) => n switch
    {
        1 => "first", 2 => "second", 3 => "third",
        _ => n + ((n % 100) is >= 11 and <= 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" }),
    };
}
