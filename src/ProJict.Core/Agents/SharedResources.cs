using ProJict.Core.Storage;

namespace ProJict.Core.Agents;

/// <summary>
/// A shared thing agents take turns with (#bb95b66d), such as "PC4080S game + GPU": who holds it, what for, since when
/// and until about when (a lease the holder sets and extends), and who waits for it. Kept in the workspace settings, so
/// every project's agents see it.
/// </summary>
public sealed class SharedResource
{
    public string Name { get; set; } = "";
    /// <summary>The agent holding it; null while it's free.</summary>
    public string? HeldBy { get; set; }
    /// <summary>What for, in a few words ("GRID2VR VR test").</summary>
    public string? For { get; set; }
    public DateTime Since { get; set; }
    /// <summary>Until about when the holder needs it; after that it's overdue and others may take it over.</summary>
    public DateTime Until { get; set; }
    /// <summary>The holder disconnected with no other session left; after <see cref="ResourceLocks.Grace"/> it counts as free.</summary>
    public DateTime? HolderLeftAt { get; set; }
    /// <summary>Who asked for it while someone else held it, first come first: the line (#8cc361fe). Each is told when it's their turn.</summary>
    public List<string> Waiting { get; set; } = [];
    /// <summary>
    /// Whose turn it is to take it, now that it's free or its holder's time ran out (#8cc361fe): until <see cref="TurnUntil"/>
    /// it's kept for them. Null while it's held, or nobody in line can be reached.
    /// </summary>
    public string? TurnOf { get; set; }
    public DateTime? TurnUntil { get; set; }
    /// <summary>What's to remember about some in line: a turn they missed, since when they can't be reached.</summary>
    public List<WaiterNote>? Notes { get; set; }
    /// <summary>Turns missed and places lost lately, for telling whose they were.</summary>
    public List<MissedTurn>? Missed { get; set; }
    /// <summary>When it was last freed (released, or its holder left), and by whom, for telling those who wait.</summary>
    public DateTime? FreedAt { get; set; }
    public string? FreedBy { get; set; }
    /// <summary>Who held it before it was freed or taken over, and until when they'd said, for telling them.</summary>
    public string? LastHolder { get; set; }
    public DateTime? LastUntil { get; set; }
    /// <summary>The holder now took it over from <see cref="LastHolder"/>, whose time had run out (or the user took it, #6f04e17e).</summary>
    public bool TakenOver { get; set; }
    /// <summary>
    /// Reserved by the user in ProJict, not by an agent (#6f04e17e): agents wait for it like for any other holder, and it
    /// isn't let go when an agent disconnects. With no end time (<see cref="ResourceLocks.OpenEnded"/>) it's never overdue.
    /// </summary>
    public bool Person { get; set; }
    /// <summary>The user's reservations ahead of time (#68c97287): booked slots, and a place in the queue.</summary>
    public List<Booking> Bookings { get; set; } = [];
    /// <summary>Who held it when, for the calendar (#68c97287); the last <see cref="ResourceLocks.HistoryKept"/>.</summary>
    public List<HeldSpan> History { get; set; } = [];
}

/// <summary>About someone in line for a shared thing (#8cc361fe).</summary>
public sealed class WaiterNote
{
    public string Name { get; set; } = "";
    /// <summary>They missed a turn; missing the next one too costs them their place.</summary>
    public bool MissedOne { get; set; }
    /// <summary>Since when they aren't connected; after <see cref="ResourceLocks.GoneAfter"/> they lose their place.</summary>
    public DateTime? AwaySince { get; set; }
}

/// <summary>A turn someone in line didn't take (<see cref="OutOfLine"/>: that cost them their place), or a place lost for being away.</summary>
public sealed class MissedTurn
{
    public string By { get; set; } = "";
    public DateTime At { get; set; }
    public bool OutOfLine { get; set; }
    /// <summary>They weren't connected for a long time, so they're out of the line without having had a turn.</summary>
    public bool Away { get; set; }
}

/// <summary>
/// The user's reservation ahead of time (#68c97287): a booked slot (from, to), or a place in the queue that becomes theirs
/// the moment the thing is freed, for <see cref="Minutes"/> (or until they free it).
/// </summary>
public sealed class Booking
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string By { get; set; } = "";
    /// <summary>When the booked slot starts; null for a place in the queue.</summary>
    public DateTime? From { get; set; }
    /// <summary>When the booked slot ends; null for a place in the queue.</summary>
    public DateTime? To { get; set; }
    /// <summary>In the queue: for how long once it's theirs; null until they free it.</summary>
    public int? Minutes { get; set; }
    public string? For { get; set; }
    public DateTime BookedAt { get; set; }
    public bool Queued => From == null;
}

/// <summary>A stretch someone held a shared thing, for the calendar (#68c97287).</summary>
public sealed class HeldSpan
{
    public string By { get; set; } = "";
    public bool Person { get; set; }
    public string? For { get; set; }
    public DateTime From { get; set; }
    public DateTime To { get; set; }
}

/// <summary>
/// What became of a claim: Booked when the user's booking (or their place in the queue) comes first, NotYourTurn when it's
/// up for grabs but kept for someone ahead in line (#8cc361fe).
/// </summary>
public enum ClaimOutcome { Taken, Extended, TakenOver, Busy, Booked, NotYourTurn }

/// <summary>A reservation of the user's that began (#68c97287): their booked slot came, or what they queued for was freed.</summary>
public sealed record BookingStarted(SharedResource Resource, Booking Booking, string? TakenFrom);

/// <summary>
/// The rules for taking turns with shared things: claim with a lease, extend, release, and a line that's first come, first
/// served (#8cc361fe): when it's free or its holder's time ran out, it's kept a few minutes for the first in line who can
/// be reached, then for the next.
/// </summary>
public static class ResourceLocks
{
    /// <summary>How long a holder that disconnected has to come back before the thing counts as free.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);
    /// <summary>How long it's kept for the one whose turn it is.</summary>
    public static readonly TimeSpan TurnKept = TimeSpan.FromMinutes(3);
    /// <summary>Someone in line who isn't connected for this long loses their place.</summary>
    public static readonly TimeSpan GoneAfter = TimeSpan.FromMinutes(30);
    /// <summary>Turns missed are remembered this long, for telling whose they were.</summary>
    private static readonly TimeSpan MissedKept = TimeSpan.FromDays(1);
    public const int MinMinutes = 1, MaxMinutes = 8 * 60, DefaultMinutes = 30, MaxName = 60, MaxPurpose = 120;
    /// <summary>Free things nobody waits for go after this long.</summary>
    public static readonly TimeSpan ForgottenAfter = TimeSpan.FromDays(14);
    /// <summary>The calendar's past: this far back, and at most this many stretches per thing.</summary>
    public static readonly TimeSpan HistoryKept = TimeSpan.FromDays(60);
    public const int MaxHistory = 400;
    /// <summary>A slot can be booked this far ahead, and this long.</summary>
    public static readonly TimeSpan BookAhead = TimeSpan.FromDays(60), LongestBooking = TimeSpan.FromDays(7);

    public static List<SharedResource> Of(WorkspaceSettings settings) => settings.SharedResources ??= [];

    public static SharedResource? Find(WorkspaceSettings settings, string name) =>
        settings.SharedResources?.FirstOrDefault(r => string.Equals(r.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Held, and its holder still counts (it hasn't been gone past the grace time).</summary>
    public static bool IsHeld(SharedResource r, DateTime now) => r.HeldBy != null && !HasLeft(r, now);

    public static bool HasLeft(SharedResource r, DateTime now) => r.HolderLeftAt is { } left && now - left >= Grace;

    /// <summary>Held past the time its holder said: others may take it over.</summary>
    public static bool IsOverdue(SharedResource r, DateTime now) => IsHeld(r, now) && now > r.Until;

    /// <summary>Why the name or purpose can't be used, or null.</summary>
    public static string? Problem(string name, string? purpose)
    {
        if (name.Trim().Length < 2) return "Name the shared thing, e.g. \"PC4080S game + GPU\".";
        if (name.Trim().Length > MaxName) return $"Keep the name to {MaxName} characters.";
        if (purpose?.Trim().Length > MaxPurpose) return $"Say what for in {MaxPurpose} characters at most.";
        return null;
    }

    private static SharedResource FindOrAdd(WorkspaceSettings settings, string name, DateTime now)
    {
        var all = Of(settings);
        Forget(all, now);
        var r = Find(settings, name);
        if (r == null) all.Add(r = new SharedResource { Name = name.Trim() });
        Settle(r, now);
        return r;
    }

    /// <summary>The user's next booked slot (from now on), if any.</summary>
    public static Booking? NextSlot(SharedResource r, DateTime now) =>
        r.Bookings.Where(b => !b.Queued && b.To > now).OrderBy(b => b.From).FirstOrDefault();

    /// <summary>The user's place in the queue, if they have one.</summary>
    public static Booking? QueuedFor(SharedResource r) => r.Bookings.FirstOrDefault(b => b.Queued);

    /// <summary>
    /// The agent claims it for <paramref name="minutes"/>: taken when free (or its holder left), extended when it's the
    /// agent's already, taken over when overdue, else busy (and the agent waits in line for it). Free or overdue, it's the
    /// turn of the first in line who can be reached (<paramref name="reachable"/>; null: everyone); anyone else gets
    /// NotYourTurn and joins the line at the end, or keeps their place in it. The user's bookings come first (#68c97287): a
    /// claim ends when their next slot begins, and when it begins now (or they're queued for it while it's free) the claim
    /// is Booked. Returns the outcome and who held it before (or booked it, or whose turn it is).
    /// </summary>
    public static (ClaimOutcome Outcome, SharedResource Resource, string? Before) Claim(WorkspaceSettings settings, string name, string agent, string? purpose, int minutes, DateTime now,
        Func<string, bool>? reachable = null)
    {
        if (Problem(name, purpose) is { } problem) throw new ArgumentException(problem);
        minutes = Math.Clamp(minutes, MinMinutes, MaxMinutes);
        var r = FindOrAdd(settings, name, now);
        var until = now.AddMinutes(minutes);
        var slot = NextSlot(r, now);
        if (slot != null && slot.From < until) until = slot.From!.Value;
        var mine = string.Equals(r.HeldBy, agent, StringComparison.OrdinalIgnoreCase);
        if (mine && until - now >= TimeSpan.FromMinutes(MinMinutes))
        {
            r.Until = until;
            if (!string.IsNullOrWhiteSpace(purpose)) r.For = purpose.Trim();
            r.HolderLeftAt = null;
            EndTurn(r);
            return (ClaimOutcome.Extended, r, null);
        }
        if (!mine && IsHeld(r, now) && !IsOverdue(r, now))
        {
            Wait(r, agent);
            return (ClaimOutcome.Busy, r, r.HeldBy);
        }
        // The user's booking begins (about) now, or they're next in the queue: it's theirs, the agent waits.
        var first = slot != null && until - now < TimeSpan.FromMinutes(MinMinutes) ? slot : !IsHeld(r, now) || IsOverdue(r, now) ? QueuedFor(r) : null;
        if (first != null)
        {
            Wait(r, agent);
            return (ClaimOutcome.Booked, r, first.By);
        }
        if (mine) return (ClaimOutcome.Extended, r, null);
        // First come, first served: whoever is ahead in line and can be reached goes first. The one claiming can.
        Wait(r, agent);
        PassTurn(r, now, a => Same(a, agent) || reachable == null || reachable(a));
        if (!Same(r.TurnOf, agent)) return (ClaimOutcome.NotYourTurn, r, r.TurnOf);
        var before = IsHeld(r, now) ? r.HeldBy : null;
        Take(r, agent, person: false, purpose, until, now);
        return (before == null ? ClaimOutcome.Taken : ClaimOutcome.TakenOver, r, before);
    }

    private static void Wait(SharedResource r, string who)
    {
        if (PlaceInLine(r, who) > 0) return;
        r.Waiting.Add(who);
        // In line anew: what became of an earlier place is over.
        ForgetMissed(r, who);
    }

    private static void ForgetMissed(SharedResource r, string who)
    {
        r.Missed?.RemoveAll(m => Same(m.By, who));
        if (r.Missed?.Count == 0) r.Missed = null;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The place in line, from 1; 0 when they aren't in it.</summary>
    public static int PlaceInLine(SharedResource r, string who) => r.Waiting.FindIndex(w => Same(w, who)) + 1;

    /// <summary>
    /// The lines move on (#8cc361fe): what's free or overdue is the turn of the first in line who can be reached. One who
    /// doesn't take it within <see cref="TurnKept"/> goes to the end of the line, and the second time out of it; one who
    /// can't be reached is passed over but keeps their place, unless they're not even <paramref name="connected"/> (null: the
    /// same as reachable) for <see cref="GoneAfter"/>; one who disconnects during their turn is passed over too. Call it on every change and every little while, after
    /// <see cref="Advance"/>. True when anything changed.
    /// </summary>
    public static bool PassTurns(WorkspaceSettings settings, DateTime now, Func<string, bool> reachable, Func<string, bool>? connected = null)
    {
        var changed = false;
        foreach (var r in settings.SharedResources ?? [])
        {
            Settle(r, now);
            changed |= PassTurn(r, now, reachable, connected ?? reachable);
        }
        return changed;
    }

    /// <summary>With <paramref name="connected"/> null nobody's absence is looked at (a claim only asks whose turn it is).</summary>
    private static bool PassTurn(SharedResource r, DateTime now, Func<string, bool> reachable, Func<string, bool>? connected = null)
    {
        var changed = r.Missed?.RemoveAll(m => now - m.At > MissedKept) > 0;
        if (r.Missed?.Count == 0) r.Missed = null;
        foreach (var who in r.Waiting.ToList())
        {
            if (connected == null) break;
            if (connected(who))
            {
                if (r.Notes?.Find(n => Same(n.Name, who)) is { AwaySince: not null } back) back.AwaySince = null;
                continue;
            }
            var note = NoteOn(r, who);
            note.AwaySince ??= now;
            if (now - note.AwaySince < GoneAfter) continue;
            OutOfLine(r, who);
            Remember(r, new MissedTurn { By = who, At = now, OutOfLine = true, Away = true });
            changed = true;
        }

        // Nobody's turn while someone holds it, or while it's the user's next.
        var upForGrabs = (!IsHeld(r, now) || IsOverdue(r, now)) && QueuedFor(r) == null &&
                         !(NextSlot(r, now) is { } slot && slot.From - now < TimeSpan.FromMinutes(MinMinutes));
        if (!upForGrabs || (r.TurnOf != null && PlaceInLine(r, r.TurnOf) == 0)) changed |= EndTurn(r);
        if (!upForGrabs) return changed;

        // Gone in the middle of its turn: not a turn missed, it only goes to the next one meanwhile.
        if (r.TurnOf is { } gone && connected?.Invoke(gone) == false) changed |= EndTurn(r);
        if (r.TurnOf is { } late && now >= r.TurnUntil)
        {
            var note = NoteOn(r, late);
            var again = note.MissedOne;
            OutOfLine(r, late);
            if (!again)
            {
                r.Waiting.Add(late);
                NoteOn(r, late).MissedOne = true;
            }
            Remember(r, new MissedTurn { By = late, At = now, OutOfLine = again });
            changed = true;
        }
        if (r.TurnOf == null && r.Waiting.Find(w => reachable(w)) is { } next)
        {
            r.TurnOf = next;
            r.TurnUntil = now + TurnKept;
            changed = true;
        }
        return changed;
    }

    private static bool EndTurn(SharedResource r)
    {
        if (r.TurnOf == null) return false;
        r.TurnOf = null;
        r.TurnUntil = null;
        return true;
    }

    private static WaiterNote NoteOn(SharedResource r, string who)
    {
        r.Notes ??= [];
        if (r.Notes.Find(n => Same(n.Name, who)) is { } note) return note;
        r.Notes.Add(note = new WaiterNote { Name = who });
        return note;
    }

    private static void Remember(SharedResource r, MissedTurn missed) => (r.Missed ??= []).Add(missed);

    /// <summary>Out of the line, with their turn and what was noted about them.</summary>
    private static void OutOfLine(SharedResource r, string who)
    {
        r.Waiting.RemoveAll(w => Same(w, who));
        r.Notes?.RemoveAll(n => Same(n.Name, who));
        if (r.Notes?.Count == 0) r.Notes = null;
        if (Same(r.TurnOf, who)) EndTurn(r);
    }

    /// <summary>The agent doesn't need it any more: it gives up its place in line. Null when it isn't in line.</summary>
    public static SharedResource? LeaveLine(WorkspaceSettings settings, string name, string agent)
    {
        if (Find(settings, name) is not { } r || PlaceInLine(r, agent) == 0) return null;
        OutOfLine(r, agent);
        return r;
    }

    /// <summary>Nobody can be told anything now (agents were put to sleep): turns wait, and nobody counts as away meanwhile.</summary>
    public static bool HoldTurns(WorkspaceSettings settings)
    {
        var changed = false;
        foreach (var r in settings.SharedResources ?? [])
        {
            changed |= EndTurn(r);
            foreach (var note in r.Notes ?? []) note.AwaySince = null;
        }
        return changed;
    }

    /// <summary>
    /// ProJict starts again, or the PC slept (#8cc361fe): nobody could take their turn or come back meanwhile, so that time
    /// doesn't count. A turn starts over, and so does the time a holder or someone in line has been away.
    /// </summary>
    public static bool Resumed(WorkspaceSettings settings, DateTime now)
    {
        var changed = false;
        foreach (var r in settings.SharedResources ?? [])
        {
            if (r.TurnOf != null)
            {
                r.TurnUntil = now + TurnKept;
                changed = true;
            }
            if (r.HolderLeftAt != null)
            {
                r.HolderLeftAt = now;
                changed = true;
            }
            foreach (var note in r.Notes ?? [])
            {
                changed |= note.AwaySince != null;
                note.AwaySince = null;
            }
        }
        return changed;
    }

    /// <summary>An agent goes by another name now: what it holds and its places in line go with it.</summary>
    public static bool Renamed(WorkspaceSettings settings, string from, string to)
    {
        var changed = false;
        foreach (var r in settings.SharedResources ?? [])
        {
            if (!r.Person && Same(r.HeldBy, from))
            {
                r.HeldBy = to;
                changed = true;
            }
            var place = PlaceInLine(r, from);
            if (place == 0) continue;
            changed = true;
            if (!Same(from, to) && PlaceInLine(r, to) > 0)
            {
                OutOfLine(r, from);
                continue;
            }
            r.Waiting[place - 1] = to;
            if (Same(r.TurnOf, from)) r.TurnOf = to;
            if (r.Notes?.Find(n => Same(n.Name, from)) is { } note) note.Name = to;
        }
        return changed;
    }

    /// <summary>
    /// It's <paramref name="holder"/>'s now, until <paramref name="until"/>: whoever held it before is written in its
    /// history (and, taken off it by the user, waits for it first); an overdue holder was taken over.
    /// </summary>
    private static void Take(SharedResource r, string holder, bool person, string? purpose, DateTime until, DateTime now)
    {
        var before = IsHeld(r, now) ? r.HeldBy : null;
        if (before != null)
        {
            Record(r, now);
            r.LastHolder = before;
            r.LastUntil = r.Until;
            if (person && !r.Person && !r.Waiting.Contains(before, StringComparer.OrdinalIgnoreCase)) r.Waiting.Insert(0, before);
        }
        r.TakenOver = before != null;
        r.HeldBy = holder;
        r.Person = person;
        r.For = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Trim();
        r.Since = now;
        r.Until = until;
        r.HolderLeftAt = null;
        OutOfLine(r, holder);
        ForgetMissed(r, holder);
        EndTurn(r);
    }

    /// <summary>
    /// The user reserves it themselves (#6f04e17e), for <paramref name="minutes"/> or, when null, until they free it. Free or
    /// not, it's theirs at once: an agent holding it is taken off it (and waits for it, so it's told when it's free again).
    /// Agents asking for it meanwhile wait, as for any holder. Returns the outcome and the agent that held it before.
    /// </summary>
    public static (ClaimOutcome Outcome, SharedResource Resource, string? Before) Reserve(WorkspaceSettings settings, string name, string person, string? purpose,
        int? minutes, DateTime now)
    {
        if (Problem(name, purpose) is { } problem) throw new ArgumentException(problem);
        var r = FindOrAdd(settings, name, now);
        var until = minutes is { } m ? now.AddMinutes(Math.Clamp(m, MinMinutes, MaxMinutes)) : DateTime.MaxValue;
        // Taking it now ends their place in the queue.
        r.Bookings.RemoveAll(b => b.Queued && string.Equals(b.By, person, StringComparison.OrdinalIgnoreCase));
        if (string.Equals(r.HeldBy, person, StringComparison.OrdinalIgnoreCase) && IsHeld(r, now))
        {
            r.Until = until;
            r.Person = true;
            if (!string.IsNullOrWhiteSpace(purpose)) r.For = purpose.Trim();
            return (ClaimOutcome.Extended, r, null);
        }
        var before = IsHeld(r, now) ? r.HeldBy : null;
        Take(r, person, person: true, purpose, until, now);
        return (before == null ? ClaimOutcome.Taken : ClaimOutcome.TakenOver, r, before);
    }

    /// <summary>
    /// The user queues for it (#68c97287): when it's freed it's theirs at once, ahead of agents just waiting, for
    /// <paramref name="minutes"/> (or until they free it). Free now, it's theirs now. True when it's theirs now.
    /// </summary>
    public static (bool Now, SharedResource Resource) Queue(WorkspaceSettings settings, string name, string person, int? minutes, DateTime now)
    {
        if (Problem(name, null) is { } problem) throw new ArgumentException(problem);
        var r = FindOrAdd(settings, name, now);
        if (string.Equals(r.HeldBy, person, StringComparison.OrdinalIgnoreCase) && IsHeld(r, now)) return (true, r);
        if (!IsHeld(r, now))
        {
            Reserve(settings, name, person, null, minutes, now);
            return (true, r);
        }
        r.Bookings.RemoveAll(b => b.Queued && string.Equals(b.By, person, StringComparison.OrdinalIgnoreCase));
        r.Bookings.Add(new Booking { By = person, Minutes = minutes is { } m ? Math.Clamp(m, MinMinutes, MaxMinutes) : null, BookedAt = now });
        return (false, r);
    }

    /// <summary>
    /// The user books a slot ahead (#68c97287): from <paramref name="from"/> to <paramref name="to"/> it's theirs (an agent
    /// on it then is taken off), and agents' claims before it end when it begins. A slot that has begun already is theirs now.
    /// Returns the booking (null when it began at once). Throws ArgumentException when it can't be booked.
    /// </summary>
    public static Booking? Book(WorkspaceSettings settings, string name, string person, DateTime from, DateTime to, string? purpose, DateTime now)
    {
        if (Problem(name, purpose) is { } problem) throw new ArgumentException(problem);
        CheckSlot(from, to, now);
        var r = FindOrAdd(settings, name, now);
        if (Clash(r, from, to, except: null) is { } clash)
            throw new ArgumentException($"It's booked from {Clock(clash.From!.Value)} to {Clock(clash.To!.Value)} already.");
        var booking = new Booking { By = person, From = from, To = to, For = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Trim(), BookedAt = now };
        r.Bookings.Add(booking);
        if (from > now) return booking;
        Advance(settings, now);
        return null;
    }

    private static void CheckSlot(DateTime from, DateTime to, DateTime now)
    {
        if (to <= from) throw new ArgumentException("A booking ends after it starts.");
        if (to <= now) throw new ArgumentException("That time is over already.");
        if (to - from > LongestBooking) throw new ArgumentException($"Book at most {LongestBooking.TotalDays:0} days at a time.");
        if (from - now > BookAhead) throw new ArgumentException($"Book at most {BookAhead.TotalDays:0} days ahead.");
    }

    private static Booking? Clash(SharedResource r, DateTime from, DateTime to, Guid? except) =>
        r.Bookings.FirstOrDefault(b => !b.Queued && b.Id != except && b.From < to && from < b.To);

    /// <summary>
    /// The user moves a booked slot (#d27b8c7b): new times, and what for. It must not clash with their other slots; one
    /// moved to begin now (or earlier) is theirs at once. Returns false when there's no such booking; throws
    /// ArgumentException when the new times can't be booked.
    /// </summary>
    public static bool Rebook(WorkspaceSettings settings, string name, Guid booking, DateTime from, DateTime to, string? purpose, DateTime now)
    {
        if (Problem(name, purpose) is { } problem) throw new ArgumentException(problem);
        if (Find(settings, name) is not { } r || r.Bookings.FirstOrDefault(b => b.Id == booking && !b.Queued) is not { } b) return false;
        CheckSlot(from, to, now);
        if (Clash(r, from, to, except: booking) is { } clash)
            throw new ArgumentException($"It's booked from {Clock(clash.From!.Value)} to {Clock(clash.To!.Value)} already.");
        b.From = from;
        b.To = to;
        b.For = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Trim();
        if (from <= now) Advance(settings, now);
        return true;
    }

    /// <summary>
    /// The user changes when their hold on it ends (#d27b8c7b): a time ahead (at most a week), or null for until they free
    /// it. Returns false when it isn't theirs; throws ArgumentException for a time that's over.
    /// </summary>
    public static bool SetHoldEnd(WorkspaceSettings settings, string name, string person, DateTime? until, string? purpose, DateTime now)
    {
        if (Problem(name, purpose) is { } problem) throw new ArgumentException(problem);
        if (Find(settings, name) is not { } r || !IsHeld(r, now) || !string.Equals(r.HeldBy, person, StringComparison.OrdinalIgnoreCase)) return false;
        if (until is { } end && end <= now) throw new ArgumentException("Pick an end that's still to come, or Until I free it.");
        if (until is { } far && far - now > LongestBooking) throw new ArgumentException($"Hold it at most {LongestBooking.TotalDays:0} days ahead; or Until I free it.");
        r.Until = until ?? DateTime.MaxValue;
        r.Person = true;
        r.For = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Trim();
        return true;
    }

    /// <summary>Cancels one of the user's bookings, or their place in the queue; false when it isn't there.</summary>
    public static bool Cancel(WorkspaceSettings settings, string name, Guid booking) =>
        Find(settings, name)?.Bookings.RemoveAll(b => b.Id == booking) > 0;

    /// <summary>
    /// What's due now (#68c97287): a booked slot that began becomes the user's (an agent on it is taken off it, and waits
    /// first), and what the user queued for becomes theirs once it's free. Slots that went by unused are dropped. Call it on
    /// every change and every little while. Returns the reservations that began.
    /// </summary>
    public static List<BookingStarted> Advance(WorkspaceSettings settings, DateTime now)
    {
        var started = new List<BookingStarted>();
        foreach (var r in settings.SharedResources ?? [])
        {
            Settle(r, now);
            r.Bookings.RemoveAll(b => !b.Queued && b.To <= now);
            if (r.Bookings.Where(b => !b.Queued && b.From <= now).OrderBy(b => b.From).FirstOrDefault() is { } due)
            {
                r.Bookings.Remove(due);
                var before = IsHeld(r, now) && !string.Equals(r.HeldBy, due.By, StringComparison.OrdinalIgnoreCase) ? r.HeldBy : null;
                if (before == null && IsHeld(r, now))
                {
                    // Theirs already: it lasts at least to the slot's end.
                    r.Person = true;
                    if (!OpenEnded(r) && r.Until < due.To!.Value) r.Until = due.To.Value;
                }
                else Take(r, due.By, person: true, due.For, due.To!.Value, now);
                started.Add(new BookingStarted(r, due, before));
                continue;
            }
            if ((!IsHeld(r, now) || IsOverdue(r, now)) && QueuedFor(r) is { } next)
            {
                r.Bookings.Remove(next);
                var before = IsHeld(r, now) ? r.HeldBy : null;
                var until = next.Minutes is { } m ? now.AddMinutes(m) : DateTime.MaxValue;
                if (NextSlot(r, now) is { } slot && slot.From < until) until = slot.From!.Value;
                Take(r, next.By, person: true, next.For, until, now);
                started.Add(new BookingStarted(r, next, before));
            }
        }
        return started;
    }

    /// <summary>A holder that left for good lets it go (at the end of its grace time), so it's written in the history.</summary>
    private static void Settle(SharedResource r, DateTime now)
    {
        if (r.HeldBy != null && HasLeft(r, now)) Free(r, r.HeldBy, r.HolderLeftAt!.Value + Grace);
    }

    /// <summary>Reserved with no end time: it's held until its holder frees it, and never overdue.</summary>
    public static bool OpenEnded(SharedResource r) => r.Until == DateTime.MaxValue;

    /// <summary>"until 13:35 (8 min left)" (with "about" when <paramref name="about"/>), or "until they free it".</summary>
    public static string UntilPhrase(SharedResource r, DateTime now, bool about = false) =>
        OpenEnded(r) ? "until they free it" : "until " + (about ? "about " : "") + UntilText(r, now);

    /// <summary>The agent (or the user, <paramref name="by"/>) frees it; null when the agent doesn't hold it.</summary>
    public static SharedResource? Release(WorkspaceSettings settings, string name, string? holder, string by, DateTime now)
    {
        var r = Find(settings, name);
        if (r?.HeldBy == null || (holder != null && !string.Equals(r.HeldBy, holder, StringComparison.OrdinalIgnoreCase))) return null;
        Free(r, by, now);
        return r;
    }

    /// <summary>The agent's last session ended: what it holds counts as free after the grace time unless it comes back.</summary>
    public static void Left(WorkspaceSettings settings, string agent, DateTime now)
    {
        foreach (var r in settings.SharedResources ?? [])
            if (!r.Person && string.Equals(r.HeldBy, agent, StringComparison.OrdinalIgnoreCase) && r.HolderLeftAt == null) r.HolderLeftAt = now;
    }

    /// <summary>The agent is back: what it held is still its own.</summary>
    public static bool Back(WorkspaceSettings settings, string agent, DateTime now)
    {
        var changed = false;
        foreach (var r in settings.SharedResources ?? [])
            if (string.Equals(r.HeldBy, agent, StringComparison.OrdinalIgnoreCase) && r.HolderLeftAt != null)
            {
                if (HasLeft(r, now)) Free(r, r.HeldBy!, r.HolderLeftAt.Value + Grace);
                else r.HolderLeftAt = null;
                changed = true;
            }
        return changed;
    }

    private static void Free(SharedResource r, string by, DateTime at)
    {
        Record(r, at);
        r.LastHolder = r.HeldBy;
        r.LastUntil = r.Until;
        r.TakenOver = false;
        r.FreedBy = by;
        r.FreedAt = at;
        r.HeldBy = null;
        r.Person = false;
        r.For = null;
        r.HolderLeftAt = null;
    }

    /// <summary>Writes the holder's stretch, up to <paramref name="end"/>, in the history (the last 60 days of it are kept).</summary>
    private static void Record(SharedResource r, DateTime end)
    {
        if (r.HeldBy == null) return;
        r.History.Add(new HeldSpan { By = r.HeldBy, Person = r.Person, For = r.For, From = r.Since, To = end < r.Since ? r.Since : end });
        r.History.RemoveAll(h => end - h.To > HistoryKept);
        if (r.History.Count > MaxHistory) r.History.RemoveRange(0, r.History.Count - MaxHistory);
    }

    /// <summary>Free things nobody waits for or booked, freed long ago, go.</summary>
    private static void Forget(List<SharedResource> all, DateTime now) =>
        all.RemoveAll(r => r.HeldBy == null && r.Waiting.Count == 0 && r.Bookings.Count == 0 && r.FreedAt is { } freed && now - freed > ForgottenAfter);

    /// <summary>"13:35 (8 min left)" or "13:35 (overdue by 5 min)".</summary>
    public static string UntilText(SharedResource r, DateTime now)
    {
        var minutes = (int)Math.Round(Math.Abs((r.Until - now).TotalMinutes));
        return r.Until.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) +
               (now > r.Until ? $" (overdue by {minutes} min)" : $" ({minutes} min left)");
    }

    /// <summary>"14:00" today, "Thu 14:00" within the week, "13 Nov 14:00" further.</summary>
    public static string Clock(DateTime at)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var days = (at.Date - DateTime.Today).TotalDays;
        return at.ToString(days == 0 ? "HH:mm" : days is > 0 and < 7 ? "ddd HH:mm" : "d MMM HH:mm", culture);
    }

    // ───────────── The calendar (#68c97287) ─────────────

    /// <summary>
    /// What the calendar shows between <paramref name="from"/> and <paramref name="to"/>, for each thing: who held it
    /// (the past), who holds it now (until when they said, or an hour on when there's no end), the user's place in the
    /// queue (from when it's expected to be free) and their booked slots.
    /// </summary>
    public static List<CalendarSpan> Calendar(IEnumerable<SharedResource> all, DateTime from, DateTime to, DateTime now)
    {
        var spans = new List<CalendarSpan>();
        foreach (var r in all)
        {
            foreach (var h in r.History) spans.Add(new CalendarSpan(r.Name, h.By, h.Person, SpanKind.Past, h.From, h.To, h.For, null, false));
            var freeFrom = now;
            if (IsHeld(r, now))
            {
                var open = OpenEnded(r);
                var end = open ? now.AddHours(1) : r.Until < now ? now : r.Until;
                spans.Add(new CalendarSpan(r.Name, r.HeldBy!, r.Person, SpanKind.Now, r.Since, end, r.For, null, open));
                freeFrom = end;
            }
            if (QueuedFor(r) is { } q)
                spans.Add(new CalendarSpan(r.Name, q.By, true, SpanKind.Queued, freeFrom, freeFrom.AddMinutes(q.Minutes ?? 60), q.For, q.Id, q.Minutes == null));
            foreach (var b in r.Bookings.Where(b => !b.Queued))
                spans.Add(new CalendarSpan(r.Name, b.By, true, SpanKind.Booked, b.From!.Value, b.To!.Value, b.For, b.Id, false));
        }
        return spans.Where(s => s.From < to && s.To > from).OrderBy(s => s.From).ToList();
    }
}

/// <summary>Held before, held now, the user's place in the queue, or a slot they booked.</summary>
public enum SpanKind { Past, Now, Queued, Booked }

/// <summary>
/// A stretch on the calendar: which thing, who, held or reserved how, from when to when, what for; the booking's id for
/// cancelling it; <see cref="OpenEnded"/> when it lasts until it's freed (drawn as an hour, fading).
/// </summary>
public sealed record CalendarSpan(string Resource, string By, bool Person, SpanKind Kind, DateTime From, DateTime To, string? For, Guid? Booking, bool OpenEnded)
{
    /// <summary>The holds a joined stretch is made of (<see cref="CalendarLayout.JoinPast"/>); null for a single one.</summary>
    public IReadOnlyList<CalendarSpan>? Parts { get; init; }
}
