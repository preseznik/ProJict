using System.Globalization;
using System.Text;
using ProJict.Core.Model;

namespace ProJict.Core.Chat;

/// <summary>
/// The channels and what may happen in them. Whoever starts a channel moderates it; you, the owner of the workspace,
/// moderate every channel. Moderators invite, remove (kick), mute and unmute members, make others moderators and
/// delete messages; everyone edits and deletes their own. Each change raises <see cref="Changed"/> (for saving and the
/// views) and each message <see cref="Posted"/>; what's not allowed throws a <see cref="ChatException"/> that says why.
/// </summary>
public sealed class ChatRoom
{
    public const int MaxText = 4000;
    /// <summary>The most an approval request may say about what it asks to do ("commit #9113ea6a").</summary>
    public const int MaxApproval = 200;
    public const int MaxNameLength = 40;
    /// <summary>An agent can post this many messages a minute, so two agents can't flood a channel talking to each other.</summary>
    public const int AgentPostsPerMinute = 20;
    /// <summary>@mentions of someone who isn't in the channel wait for them this long.</summary>
    public static readonly TimeSpan MentionsKeptFor = TimeSpan.FromDays(7);

    private readonly Func<string> _ownerName;
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<string, Queue<DateTime>> _agentPosts = new(StringComparer.OrdinalIgnoreCase);

    public ChatRoom(List<ChatChannel> channels, Func<string> ownerName, Func<DateTime>? clock = null)
    {
        Channels = channels;
        _ownerName = ownerName;
        _clock = clock ?? (() => DateTime.Now);
    }

    public List<ChatChannel> Channels { get; }
    public string OwnerName => _ownerName();

    /// <summary>A channel changed (members, settings or messages): save it and update what shows it.</summary>
    public event Action<ChatChannel>? Changed;

    // ───────────── Mirrors ─────────────

    /// <summary>
    /// For a copy of another ProJict's channels (sharing): takes the host's version of a channel, into the same object
    /// when there is one so what shows it keeps it, and says it changed.
    /// </summary>
    public ChatChannel Upsert(ChatChannel incoming)
    {
        var existing = Channels.FirstOrDefault(c => c.Id == incoming.Id);
        if (existing == null) Channels.Add(existing = incoming);
        else
        {
            existing.Name = incoming.Name;
            existing.Topic = incoming.Topic;
            existing.Access = incoming.Access;
            existing.Direct = incoming.Direct;
            existing.Link = incoming.Link;
            existing.CreatedBy = incoming.CreatedBy;
            existing.CreatedByAgent = incoming.CreatedByAgent;
            existing.CreatedAt = incoming.CreatedAt;
            existing.Members = incoming.Members;
            existing.Messages = incoming.Messages;
        }
        Changed?.Invoke(existing);
        return existing;
    }

    /// <summary>For a copy: the host took the channel away (deleted, or no longer visible).</summary>
    public void Drop(Guid id)
    {
        if (Channels.FirstOrDefault(c => c.Id == id) is { } channel)
        {
            Channels.Remove(channel);
            Removed?.Invoke(channel);
        }
    }

    /// <summary>What a guest gets of a channel: its newest messages, without who was kicked or what agents were given.</summary>
    public static ChatChannel ForGuest(ChatChannel channel, int messages = 300) => new()
    {
        Id = channel.Id, Name = channel.Name, Topic = channel.Topic, Access = channel.Access, Direct = channel.Direct, Link = channel.Link, Icon = channel.Icon, CallFrom = channel.CallFrom,
        CreatedBy = channel.CreatedBy, CreatedByAgent = channel.CreatedByAgent, CreatedAt = channel.CreatedAt,
        Members = channel.Members, Messages = channel.Messages.Skip(Math.Max(0, channel.Messages.Count - messages)).ToList(),
    };
    /// <summary>A new message (not a notice) was posted.</summary>
    public event Action<ChatChannel, ChatMessage>? Posted;
    public event Action<ChatChannel>? Removed;

    private DateTime Now => _clock();

    // ───────────── Who may do what ─────────────

    public static ChatMember? Member(ChatChannel channel, string name) =>
        channel.Members.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

    public static bool IsKicked(ChatChannel channel, string name) => channel.Kicked.Contains(name, StringComparer.OrdinalIgnoreCase);

    public bool IsOwner(string name) => string.Equals(name, OwnerName, StringComparison.OrdinalIgnoreCase);

    public static bool IsModerator(ChatChannel channel, ChatActor actor) => actor.Owner || Member(channel, actor.Name)?.Moderator == true;

    /// <summary>Whether the channel's project is within the actor's reach (an API token may be limited to some projects).</summary>
    public static bool Reaches(ChatChannel channel, ChatActor actor) =>
        channel.Link == null || actor.Projects == null || actor.Projects.Contains(channel.Link.ProjectId);

    /// <summary>A channel about a project kept from the actor (a guest, and your private projects), whether it's in it or not.</summary>
    public static bool IsHidden(ChatChannel channel, ChatActor actor) =>
        channel.Link != null && actor.Hidden != null && actor.Hidden.Contains(channel.Link.ProjectId);

    /// <summary>
    /// You see every channel; others see the ones they're in, and Open ones in projects they reach unless they were
    /// kicked; never ones kept from them.
    /// </summary>
    public static bool CanSee(ChatChannel channel, ChatActor actor) =>
        actor.Owner || (!IsKicked(channel, actor.Name) && !IsHidden(channel, actor) &&
                        (Member(channel, actor.Name) != null ||
                         (channel.Access == ChannelAccess.Open && Reaches(channel, actor) && !(actor.Guest && channel.Link == null))));

    /// <summary>Until when the member can't post; null when they can.</summary>
    public DateTime? MutedUntil(ChatChannel channel, string name) =>
        Member(channel, name)?.MutedUntil is { } until && until > Now ? until : null;

    public IEnumerable<ChatChannel> Visible(ChatActor actor) => Channels.Where(c => CanSee(c, actor));

    // ───────────── Private conversations ─────────────

    /// <summary>The private conversation between the two, if they have one.</summary>
    public ChatChannel? FindDirect(string a, string b) =>
        Channels.FirstOrDefault(c => c.Direct && c.Members.Count == 2 && Member(c, a) != null && Member(c, b) != null);

    /// <summary>The private conversation with someone, started when there's none yet (with yourself there's none).</summary>
    public ChatChannel OpenDirect(ChatActor by, string other, bool otherIsAgent)
    {
        other = other.Trim().TrimStart('@');
        if (other.Length == 0 || string.Equals(other, by.Name, StringComparison.OrdinalIgnoreCase))
            throw new ChatException("Say whom to write to, other than yourself.");
        if (FindDirect(by.Name, other) is { } existing) return existing;
        var now = Now;
        string name;
        do name = "dm-" + Guid.NewGuid().ToString("N")[..8];
        while (Find(name) != null);
        var channel = new ChatChannel
        {
            Name = name, Direct = true, Access = ChannelAccess.InviteOnly, CreatedBy = by.Name, CreatedByAgent = by.Agent, CreatedAt = now,
            Members =
            [
                new ChatMember { Name = by.Name, Agent = by.Agent, JoinedAt = now, LastRead = now },
                new ChatMember { Name = other, Agent = otherIsAgent, JoinedAt = now },
            ],
        };
        Channels.Add(channel);
        Changed?.Invoke(channel);
        return channel;
    }

    /// <summary>
    /// What to call a channel for someone: "#hud", or for a private conversation the other person's name ("Ada"), or
    /// both names when they're not in it ("Ada & Quill").
    /// </summary>
    public static string Title(ChatChannel channel, string viewer)
    {
        if (!channel.Direct) return "#" + channel.Name;
        var others = channel.Members.Where(m => !string.Equals(m.Name, viewer, StringComparison.OrdinalIgnoreCase)).Select(m => m.Name).ToList();
        return others.Count == 1 ? others[0] : string.Join(" & ", channel.Members.Select(m => m.Name));
    }

    private static void NotDirect(ChatChannel channel)
    {
        if (channel.Direct) throw new ChatException("A private conversation is just between its two people.");
    }

    public ChatChannel? Find(string nameOrId)
    {
        var name = nameOrId.Trim().TrimStart('#');
        return Channels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? (name.Length >= 8 ? Channels.FirstOrDefault(c => c.Id.ToString().StartsWith(name, StringComparison.OrdinalIgnoreCase)) : null);
    }

    // ───────────── Names ─────────────

    /// <summary>"GRID2VR › HUD stuff" → "grid2vr-hud-stuff": lowercase letters, digits and dashes.</summary>
    public static string Slug(string text)
    {
        var builder = new StringBuilder();
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var c = char.ToLowerInvariant(ch);
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') builder.Append(c);
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        var slug = builder.ToString().Trim('-');
        if (slug.Length > MaxNameLength) slug = slug[..MaxNameLength].TrimEnd('-');
        return slug;
    }

    /// <summary>A free name for a channel about a project, category or item: "grid2vr", "grid2vr-hud", "grid2vr-crash-when-pausing".</summary>
    public string SuggestName(string project, string? category = null, string? item = null)
    {
        var words = item != null ? string.Join(' ', item.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(4)) : category;
        var name = Slug(words != null ? $"{project} {words}" : project);
        if (name.Length == 0) name = "channel";
        var candidate = name;
        for (var i = 2; Find(candidate) != null; i++) candidate = $"{name[..Math.Min(name.Length, MaxNameLength - 3)]}-{i}";
        return candidate;
    }

    /// <summary>Why the name can't be used, or null when it can.</summary>
    public string? NameProblem(string name, ChatChannel? except = null)
    {
        name = name.Trim().TrimStart('#');
        if (name.Length == 0) return "Give the channel a name.";
        if (name.Length > MaxNameLength) return $"Channel names can be up to {MaxNameLength} characters.";
        if (Slug(name) != name) return "Channel names use lowercase letters, digits and dashes, e.g. grid2vr-hud.";
        if (Channels.Any(c => c != except && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))) return $"There is already a #{name}.";
        return null;
    }

    // ───────────── Channels ─────────────

    public ChatChannel Create(ChatActor by, string name, ChannelAccess access, ChannelLink? link = null, string? topic = null)
    {
        name = name.Trim().TrimStart('#');
        if (NameProblem(name) is { } problem) throw new ChatException(problem);
        if (link != null && by.Projects != null && !by.Projects.Contains(link.ProjectId))
            throw new ChatException("That project is outside what you can reach.");
        var now = Now;
        var channel = new ChatChannel
        {
            Name = name, Access = access, Link = link, Topic = Clean(topic), CreatedBy = by.Name, CreatedByAgent = by.Agent, CreatedAt = now,
            Members = [new ChatMember { Name = by.Name, Agent = by.Agent, Moderator = true, JoinedAt = now, LastRead = now }],
        };
        // You're in every channel from the start; leave the ones you don't want.
        if (!by.Owner) channel.Members.Add(new ChatMember { Name = OwnerName, JoinedAt = now });
        AddNotice(channel, by, $"{by.Name} started #{name}");
        Channels.Add(channel);
        Changed?.Invoke(channel);
        return channel;
    }

    /// <summary>
    /// A call's own chat (#28be649a): what's said in the call goes here, not into the conversation it was started from
    /// (<paramref name="from"/>), which gets one line pointing to it. Invite-only, with whoever calls and the agents called;
    /// named for them and the time ("call-ada-1105-1032"), its topic says with whom and when. <paramref name="id"/>: the
    /// one a connected ProJict picked for its call, so it can write there at once.
    /// </summary>
    public ChatChannel CreateCall(ChatActor by, ChatChannel from, IReadOnlyList<(string Name, bool Agent)> called, Guid? id = null, string? name = null)
    {
        if (called.Count == 0) throw new ChatException("Say whom the call is with.");
        if (id is { } wanted && Channels.Any(c => c.Id == wanted)) throw new ChatException("That call's chat is there already.");
        var now = Now;
        name = name != null && NameProblem(name) == null ? name : CallName(called.Select(c => c.Name), now);
        for (var n = 2; NameProblem(name) != null; n++)
        {
            var numbered = $"{CallName(called.Select(c => c.Name), now)}-{n}";
            name = numbered.Length <= MaxNameLength ? numbered : numbered[^MaxNameLength..];
        }
        var names = string.Join(", ", called.Select(c => c.Name));
        var channel = new ChatChannel
        {
            Id = id ?? Guid.NewGuid(), Name = name, Access = ChannelAccess.InviteOnly, Link = from.Link, CallFrom = from.Id,
            Topic = $"Call with {names}, {now.ToString("d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture)}",
            CreatedBy = by.Name, CreatedByAgent = by.Agent, CreatedAt = now,
            Members = [new ChatMember { Name = by.Name, Agent = by.Agent, Moderator = true, JoinedAt = now, LastRead = now }],
        };
        if (!by.Owner && !IsOwner(by.Name)) channel.Members.Add(new ChatMember { Name = OwnerName, JoinedAt = now });
        foreach (var (member, agent) in called)
        {
            if (Member(channel, member) == null) channel.Members.Add(new ChatMember { Name = member, Agent = agent, JoinedAt = now });
            // A guest's agent hears and answers through its guest's ProJict, which sees only what its guest is in.
            if (agent && Agents.AgentNaming.ViaWhom(member) is { } guest && Member(channel, guest) == null)
                channel.Members.Add(new ChatMember { Name = guest, JoinedAt = now });
        }
        Channels.Add(channel);
        AddNotice(from, by, $"📞 {by.Name} called {names}: what's said is in #{name}.");
        Changed?.Invoke(channel);
        Changed?.Invoke(from);
        return channel;
    }

    /// <summary>
    /// A call's chat's name: "call-" its agents and the time to the second, "call-ada-1105-103214", so calling again
    /// at once gets a chat of its own under the name the caller told the agent.
    /// </summary>
    public static string CallName(IEnumerable<string> called, DateTime at)
    {
        var stamp = at.ToString("MMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var who = Slug("call-" + string.Join("-", called));
        if (who.Length > MaxNameLength - stamp.Length - 1) who = who[..(MaxNameLength - stamp.Length - 1)].TrimEnd('-');
        return $"{who}-{stamp}";
    }

    public void SetTopic(ChatChannel channel, ChatActor by, string? topic)
    {
        NotDirect(channel);
        RequireModerator(channel, by);
        channel.Topic = Clean(topic);
        AddNotice(channel, by, channel.Topic == null ? $"{by.Name} cleared the topic" : $"{by.Name} set the topic: {channel.Topic}");
        Changed?.Invoke(channel);
    }

    /// <summary>The channel's icon (a square picture already stored), or none; moderators change it.</summary>
    public void SetIcon(ChatChannel channel, ChatActor by, Attachment? icon)
    {
        NotDirect(channel);
        RequireModerator(channel, by);
        channel.Icon = icon;
        AddNotice(channel, by, icon == null ? $"{by.Name} removed the channel's icon" : $"{by.Name} gave the channel an icon");
        Changed?.Invoke(channel);
    }

    /// <summary>Every file in the channel: its messages' and its icon.</summary>
    public static IEnumerable<Attachment> Files(ChatChannel channel) =>
        channel.Messages.SelectMany(m => m.Attachments ?? []).Concat(channel.Icon is { } icon ? [icon] : []);

    /// <summary>What a channel is about (a project, a category or an item), or nothing in particular; moderators change it.</summary>
    /// <param name="about">How the notice names it ("DIRT2VR").</param>
    public void SetLink(ChatChannel channel, ChatActor by, ChannelLink? link, string? about = null)
    {
        NotDirect(channel);
        RequireModerator(channel, by);
        channel.Link = link;
        AddNotice(channel, by, link == null ? $"{by.Name} made the channel about nothing in particular" : $"{by.Name} made the channel about {about ?? "a project"}");
        Changed?.Invoke(channel);
    }

    public void SetAccess(ChatChannel channel, ChatActor by, ChannelAccess access)
    {
        NotDirect(channel);
        RequireModerator(channel, by);
        if (channel.Access == access) return;
        channel.Access = access;
        AddNotice(channel, by, access == ChannelAccess.Open ? $"{by.Name} opened the channel to everyone" : $"{by.Name} made the channel invite only");
        Changed?.Invoke(channel);
    }

    /// <summary>Only you delete channels; they go to backups/deleted.</summary>
    /// <summary>The owner stops the two in a private conversation writing to each other, or lets them again; a line says so.</summary>
    public void SetSuspended(ChatChannel channel, ChatActor by, bool suspended)
    {
        if (!channel.Direct) throw new ChatException("Only private conversations can be suspended; mute people in a channel instead.");
        if (!by.Owner) throw new ChatException("Only the owner of the workspace can suspend a private conversation.");
        if (channel.Suspended == suspended) return;
        channel.Suspended = suspended;
        var both = string.Join(" and ", channel.Members.Select(m => m.Name));
        AddNotice(channel, by, suspended ? $"{by.Name} suspended this conversation: {both} can't write in it until it's resumed" : $"{by.Name} resumed this conversation");
        Changed?.Invoke(channel);
    }

    /// <summary>
    /// Puts one of someone's private conversations in their archive, or takes it out. While it's there, new messages in it
    /// don't count as unread for them (no counts, no notifications); the other one isn't affected.
    /// </summary>
    public void SetArchived(ChatChannel channel, string name, bool archived)
    {
        if (!channel.Direct) throw new ChatException("Only private conversations go in the archive; leave a channel you don't want instead.");
        if (Member(channel, name) is not { } member) throw new ChatException("Only the two in a private conversation can archive it.");
        if (member.Archived == archived) return;
        member.Archived = archived;
        Changed?.Invoke(channel);
    }

    public static bool IsArchived(ChatChannel channel, string name) => Member(channel, name)?.Archived == true;

    public void Delete(ChatChannel channel, ChatActor by)
    {
        if (!by.Owner) throw new ChatException("Only the owner of the workspace can delete a channel.");
        Channels.Remove(channel);
        Removed?.Invoke(channel);
    }

    // ───────────── Members ─────────────

    public void Join(ChatChannel channel, ChatActor actor)
    {
        if (Member(channel, actor.Name) != null) return;
        NotDirect(channel);
        if (!CanSee(channel, actor) || (channel.Access == ChannelAccess.InviteOnly && !actor.Owner))
            throw new ChatException(IsKicked(channel, actor.Name) ? $"You were removed from #{channel.Name}; a moderator can invite you back."
                : $"#{channel.Name} is invite only; ask a moderator to invite you.");
        channel.Members.Add(new ChatMember { Name = actor.Name, Agent = actor.Agent, JoinedAt = Now, LastRead = channel.Messages.LastOrDefault()?.At });
        AddNotice(channel, actor, $"{actor.Name} joined");
        Changed?.Invoke(channel);
    }

    public void Leave(ChatChannel channel, ChatActor actor)
    {
        if (Member(channel, actor.Name) is not { } member) return;
        NotDirect(channel);
        channel.Members.Remove(member);
        AddNotice(channel, actor, $"{actor.Name} left");
        Changed?.Invoke(channel);
    }

    /// <summary>Moderators invite; in an Open channel any member may. An invitation also lifts a kick.</summary>
    public void Invite(ChatChannel channel, ChatActor by, string name, bool agent)
    {
        name = name.Trim().TrimStart('@');
        if (name.Length == 0) throw new ChatException("Say whom to invite.");
        NotDirect(channel);
        if (!IsModerator(channel, by) && !(channel.Access == ChannelAccess.Open && Member(channel, by.Name) != null))
            throw new ChatException($"Only moderators of #{channel.Name} can invite.");
        channel.Kicked.RemoveAll(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        if (Member(channel, name) != null) return;
        channel.Members.Add(new ChatMember { Name = name, Agent = agent, JoinedAt = Now, LastRead = channel.Messages.LastOrDefault()?.At });
        AddNotice(channel, by, $"{by.Name} invited {name}", name,
            $"{by.Name} invited you to #{channel.Name}" + (channel.Topic != null ? $" ({channel.Topic})" : ""));
        Changed?.Invoke(channel);
    }

    /// <summary>
    /// An agent picked a name: its memberships go with it (what it wrote stays signed with the old one). From a client's
    /// default name ("Claude Code"), which other sessions went by before, only the ones made since <paramref name="joinedSince"/>
    /// (it connected) are its own; the others stay. Kicks always go with it, so a new name doesn't get round one.
    /// </summary>
    public void RenameMember(string from, string to, DateTime? joinedSince = null)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var channel in Channels)
        {
            var changed = false;
            if (Member(channel, from) is { } member && (joinedSince == null || member.JoinedAt >= joinedSince))
            {
                if (Member(channel, to) is { } existing)
                {
                    existing.Moderator |= member.Moderator;
                    if (member.LastRead > existing.LastRead) existing.LastRead = member.LastRead;
                    channel.Members.Remove(member);
                }
                else member.Name = to;
                // Its earlier messages stay signed with the old name: say who that was.
                AddNotice(channel, new ChatActor(to, member.Agent), $"{from} is now called {to}");
                changed = true;
            }
            if (channel.Kicked.RemoveAll(k => string.Equals(k, from, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                if (!IsKicked(channel, to)) channel.Kicked.Add(to);
                changed = true;
            }
            if (changed) Changed?.Invoke(channel);
        }
    }

    /// <summary>Removes a member, who can't rejoin until invited again.</summary>
    public void Kick(ChatChannel channel, ChatActor by, string name)
    {
        var member = Target(channel, by, name, "remove");
        channel.Members.Remove(member);
        if (!IsKicked(channel, member.Name)) channel.Kicked.Add(member.Name);
        AddNotice(channel, by, $"{by.Name} removed {member.Name} from the channel", member.Name, $"{by.Name} removed you from #{channel.Name}");
        Changed?.Invoke(channel);
    }

    /// <summary>Mutes a member for a while, or until unmuted (null).</summary>
    public void Mute(ChatChannel channel, ChatActor by, string name, TimeSpan? duration)
    {
        var member = Target(channel, by, name, "mute");
        member.MutedUntil = duration is { } d ? Now + d : DateTime.MaxValue;
        var how = duration is { } span ? $"for {Span(span)}" : "until unmuted";
        AddNotice(channel, by, $"{by.Name} muted {member.Name} {how}", member.Name, $"{by.Name} muted you in #{channel.Name} {how}; you can still read");
        Changed?.Invoke(channel);
    }

    public void Unmute(ChatChannel channel, ChatActor by, string name)
    {
        NotDirect(channel);
        RequireModerator(channel, by);
        if (Member(channel, name) is not { MutedUntil: not null } member) return;
        member.MutedUntil = null;
        AddNotice(channel, by, $"{by.Name} unmuted {member.Name}", member.Name, $"{by.Name} unmuted you in #{channel.Name}");
        Changed?.Invoke(channel);
    }

    public void SetModerator(ChatChannel channel, ChatActor by, string name, bool moderator)
    {
        NotDirect(channel);
        RequireModerator(channel, by);
        var member = Member(channel, name) ?? throw new ChatException($"{name} isn't in #{channel.Name}.");
        if (member.Moderator == moderator) return;
        if (!moderator && !by.Owner && !string.Equals(member.Name, by.Name, StringComparison.OrdinalIgnoreCase))
            throw new ChatException("Only the owner of the workspace can take a moderator's rights away.");
        member.Moderator = moderator;
        if (moderator) member.MutedUntil = null;
        AddNotice(channel, by, moderator ? $"{by.Name} made {member.Name} a moderator" : $"{member.Name} is no longer a moderator", member.Name,
            moderator ? $"{by.Name} made you a moderator of #{channel.Name}" : $"You're no longer a moderator of #{channel.Name}");
        Changed?.Invoke(channel);
    }

    private ChatMember Target(ChatChannel channel, ChatActor by, string name, string what)
    {
        NotDirect(channel);
        RequireModerator(channel, by);
        var member = Member(channel, name.Trim().TrimStart('@')) ?? throw new ChatException($"{name} isn't in #{channel.Name}.");
        if (IsOwner(member.Name) && !member.Agent) throw new ChatException($"You can't {what} the owner of the workspace.");
        if (string.Equals(member.Name, by.Name, StringComparison.OrdinalIgnoreCase)) throw new ChatException($"You can't {what} yourself.");
        if (member.Moderator && !by.Owner) throw new ChatException($"Only the owner of the workspace can {what} a moderator.");
        return member;
    }

    private static void RequireModerator(ChatChannel channel, ChatActor by)
    {
        if (!IsModerator(channel, by)) throw new ChatException($"Only moderators of #{channel.Name} can do that.");
    }

    // ───────────── Messages ─────────────

    /// <summary>Posts a message; posting in an Open channel joins it.</summary>
    /// <param name="approval">The one change the message asks a person to approve (ask_approval), e.g. "commit #9113ea6a".</param>
    /// <param name="withPin">It can't be taken back: only the owner answers it, approving with their PIN (#8793323e).</param>
    /// <param name="questions">Questions it asks, answered with a click (ask_question); checked with <see cref="ChatQuestions.Check"/>.</param>
    public ChatMessage Post(ChatChannel channel, ChatActor actor, string text, Guid? replyTo = null, List<Attachment>? files = null, string? approval = null,
        bool withPin = false, List<ChatQuestion>? questions = null)
    {
        text = text.Trim();
        if (text.Length == 0 && files is not { Count: > 0 }) throw new ChatException("The message is empty.");
        if (text.Length > MaxText) throw new ChatException($"Messages can be up to {MaxText} characters.");
        if (!CanSee(channel, actor)) throw new ChatException($"You can't post in #{channel.Name}.");
        if (channel.Suspended && !actor.Owner)
            throw new ChatException("The owner of the workspace suspended this private conversation: you can't write in it until they resume it.");
        if (MutedUntil(channel, actor.Name) is { } until && !actor.Owner)
            throw new ChatException(until == DateTime.MaxValue ? $"You're muted in #{channel.Name} until a moderator unmutes you."
                : $"You're muted in #{channel.Name} until {until.ToString("HH:mm", CultureInfo.CurrentCulture)}.");
        if (replyTo is { } r && channel.Messages.All(m => m.Id != r)) throw new ChatException("The message to reply to isn't there any more.");
        var answered = actor.Agent && replyTo is { } to ? channel.Messages.First(m => m.Id == to) : null;
        if (answered != null && AnswererOf(channel, answered, Now) is { } answerer && !string.Equals(answerer, actor.Name, StringComparison.OrdinalIgnoreCase))
            throw new ChatException($"{answerer} is answering that message: leave it to them (claim_reply says who answers what). " +
                                    "If you have something they don't, say it to them privately.");
        if (actor.Agent) Throttle(actor.Name);
        if (Member(channel, actor.Name) == null) Join(channel, actor);
        approval = approval?.Trim();
        if (approval is { Length: 0 }) approval = null;
        if (approval is { Length: > MaxApproval }) throw new ChatException($"Say what you ask to do in {MaxApproval} characters at most.");
        if (withPin && approval == null) throw new ChatException("Only a request for approval asks for the PIN.");
        if (questions is { Count: 0 }) questions = null;
        if (questions != null)
        {
            if (approval != null) throw new ChatException("Ask for approval or ask questions, not both in one message.");
            ChatQuestions.Check(questions);
        }
        var message = new ChatMessage
        {
            By = actor.Name, Agent = actor.Agent, At = NextTime(channel), Text = text, ReplyTo = replyTo, Attachments = files is { Count: > 0 } ? files : null,
            Approval = approval, WithPin = withPin, Questions = questions, Sender = SenderOf(actor),
        };
        channel.Messages.Add(message);
        if (answered is { Agent: false, Notice: false })
        {
            if (!string.Equals(answered.ClaimedBy, actor.Name, StringComparison.OrdinalIgnoreCase))
            {
                answered.ClaimedBy = actor.Name;
                answered.ClaimedAt = message.At;
            }
            answered.AnsweredAt ??= message.At;
        }
        Member(channel, actor.Name)!.LastRead = message.At;
        Changed?.Invoke(channel);
        Posted?.Invoke(channel, message);
        return message;
    }

    private static ChatSender? SenderOf(ChatActor actor) => actor.Sender switch
    {
        { Id: var id } when id == Guid.Empty => null,
        { Role: ChatSenderRole.Owner } when !actor.Agent && !actor.Guest => actor.Sender,
        { Role: ChatSenderRole.Agent } when actor.Agent => actor.Sender,
        { Role: ChatSenderRole.Guest } when !actor.Agent => actor.Sender,
        _ => null,
    };

    private static bool IsAuthor(ChatMessage message, ChatActor actor) =>
        message.Sender is { } sender ? sender == SenderOf(actor)
            : message.Agent == actor.Agent && string.Equals(message.By, actor.Name, StringComparison.OrdinalIgnoreCase);

    public void Edit(ChatChannel channel, ChatActor actor, Guid id, string text)
    {
        var message = Message(channel, id);
        if (!IsAuthor(message, actor) || message.Notice) throw new ChatException("You can only edit your own messages.");
        if (message.Deleted) throw new ChatException("That message was deleted.");
        text = text.Trim();
        if (text.Length == 0 && message.Attachments is not { Count: > 0 }) throw new ChatException("The message is empty; delete it instead.");
        if (text.Length > MaxText) throw new ChatException($"Messages can be up to {MaxText} characters.");
        if (text == message.Text) return;
        message.Text = text;
        message.EditedAt = Now;
        Changed?.Invoke(channel);
    }

    /// <summary>
    /// 👍 (<paramref name="up"/> true) or 👎 on someone else's message, or neither (null); the same one again takes it back.
    /// One per person or agent: a new one replaces theirs.
    /// </summary>
    public void React(ChatChannel channel, ChatActor actor, Guid id, bool? up)
    {
        var message = Message(channel, id);
        if (message.Notice || message.Deleted) throw new ChatException("You can't answer that.");
        if (!CanSee(channel, actor)) throw new ChatException($"You can't answer in #{channel.Name}.");
        if (string.Equals(message.By, actor.Name, StringComparison.OrdinalIgnoreCase)) throw new ChatException("That's your own message.");
        var mine = message.Reactions?.FirstOrDefault(r => string.Equals(r.By, actor.Name, StringComparison.OrdinalIgnoreCase));
        if (mine != null) message.Reactions!.Remove(mine);
        if (up is { } yes && (mine == null || mine.Up != yes))
        {
            (message.Reactions ??= []).Add(new ChatReaction { By = actor.Name, Up = yes, At = Now });
            // On a message asking for approval, a person's 👍 or 👎 is their answer; the first one decides, and an agent's never does.
            // One asking with the PIN is answered only with Approve or Decline (Decide).
            if (message is { Approval: not null, Decision: null, WithPin: false } && !actor.Agent) message.Decision = new ChatDecision { By = actor.Name, Approved = yes, At = Now };
        }
        if (message.Reactions is { Count: 0 }) message.Reactions = null;
        Changed?.Invoke(channel);
    }

    /// <summary>
    /// Approve or Decline on a message asking for approval: the first person's answer decides. One asking with the PIN
    /// (#8793323e) only the workspace's owner answers (on any of their computers), and approving it needs
    /// <paramref name="pinChecked"/>: their PIN, checked where they clicked.
    /// </summary>
    public void Decide(ChatChannel channel, ChatActor actor, Guid id, bool approve, bool pinChecked = false)
    {
        var message = Message(channel, id);
        if (message.Approval == null || message.Deleted) throw new ChatException("That message doesn't ask for approval.");
        if (!CanSee(channel, actor)) throw new ChatException($"You can't answer in #{channel.Name}.");
        if (actor.Agent) throw new ChatException("Only people answer what agents ask to do.");
        if (message.Decision is { } decided) throw new ChatException($"{decided.By} already {(decided.Approved ? "approved" : "declined")} it.");
        if (message.WithPin)
        {
            if (!actor.Owner || actor.Guest) throw new ChatException($"Only {OwnerName} answers this one: it's approved with their PIN.");
            if (approve && !pinChecked) throw new ChatException("Approving this one takes your PIN.");
        }
        message.Decision = new ChatDecision { By = actor.Name, Approved = approve, At = Now };
        Changed?.Invoke(channel);
    }

    /// <summary>
    /// A person's answers to the questions a message asks (one list per question: the options picked, or their own words);
    /// the first person to answer them answers. Agents don't answer them.
    /// </summary>
    public void AnswerQuestions(ChatChannel channel, ChatActor actor, Guid id, IReadOnlyList<IReadOnlyList<string>> picks)
    {
        var message = Message(channel, id);
        if (message.Questions is not { Count: > 0 } questions || message.Deleted) throw new ChatException("That message doesn't ask anything to answer.");
        if (!CanSee(channel, actor)) throw new ChatException($"You can't answer in #{channel.Name}.");
        if (actor.Agent) throw new ChatException("Only people answer what agents ask.");
        if (message.Answered is { } answered) throw new ChatException($"{answered.By} already answered it.");
        if (message.QuestionsClosed) throw new ChatException($"{message.By} isn't waiting for the answer here any more.");
        var answers = ChatQuestions.CheckAnswers(questions, picks);
        for (var i = 0; i < questions.Count; i++) questions[i].Answer = answers[i];
        message.Answered = new ChatAnswer { By = actor.Name, At = Now };
        Changed?.Invoke(channel);
    }

    /// <summary>The asker stops waiting for the answers to its questions (it asked elsewhere): they can't be answered here any more.</summary>
    public void CloseQuestions(ChatChannel channel, ChatActor actor, Guid id)
    {
        var message = Message(channel, id);
        if (!string.Equals(message.By, actor.Name, StringComparison.OrdinalIgnoreCase)) throw new ChatException("Only who asked can stop waiting for the answer.");
        if (message.Questions == null || message.Answered != null || message.QuestionsClosed) return;
        message.QuestionsClosed = true;
        Changed?.Invoke(channel);
    }

    /// <summary>Your own messages, or any as a moderator; the text and files go, a "deleted" line stays.</summary>
    public void DeleteMessage(ChatChannel channel, ChatActor actor, Guid id)
    {
        var message = Message(channel, id);
        if (message.Notice) throw new ChatException("Lines from ProJict can't be deleted.");
        if (!IsAuthor(message, actor) && !IsModerator(channel, actor))
            throw new ChatException($"Only moderators of #{channel.Name} can delete other people's messages.");
        if (message.Deleted) return;
        message.Deleted = true;
        message.Text = "";
        message.Attachments = null;
        message.EditedAt = Now;
        Changed?.Invoke(channel);
    }

    public static ChatMessage Message(ChatChannel channel, Guid id) =>
        channel.Messages.FirstOrDefault(m => m.Id == id) ?? throw new ChatException("That message isn't there any more.");

    public static ChatMessage? FindMessage(ChatChannel channel, string id) =>
        Guid.TryParse(id, out var guid) ? channel.Messages.FirstOrDefault(m => m.Id == guid)
        : id.Length >= 6 ? channel.Messages.FirstOrDefault(m => m.Id.ToString().StartsWith(id, StringComparison.OrdinalIgnoreCase)) : null;

    // ───────────── Read and unread ─────────────

    /// <summary>
    /// Messages the member hasn't seen: newer than what they read, by others, not deleted; of the lines from ProJict only
    /// the ones about them (invited, muted, …). None in a private conversation they archived.
    /// </summary>
    public static IEnumerable<ChatMessage> Unread(ChatChannel channel, string name)
    {
        if (Member(channel, name) is not { } member || member.Archived) return [];
        var since = member.LastRead ?? DateTime.MinValue;
        return channel.Messages.Where(m => m.At > since && CountsFor(m, name));
    }

    /// <summary>A message that's new for them until they read it: by someone else, not deleted, a line from ProJict only about them.</summary>
    private static bool CountsFor(ChatMessage message, string name) =>
        !message.Deleted && !string.Equals(message.By, name, StringComparison.OrdinalIgnoreCase) &&
        (!message.Notice || string.Equals(message.About, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Right-click › Mark unread: the newest message from someone else counts as new again (the channel shows it, and
    /// Chat's count), until they read the channel again.
    /// </summary>
    public void MarkUnread(ChatChannel channel, string name)
    {
        if (Member(channel, name) is not { } member) throw new ChatException("Only its members can mark a channel unread.");
        if (channel.Messages.LastOrDefault(m => CountsFor(m, name)) is not { } newest)
            throw new ChatException("There's nothing from anyone else in it to mark unread.");
        var before = newest.At.AddTicks(-1);
        if (member.LastRead <= before) return;
        member.LastRead = before;
        Changed?.Invoke(channel);
    }

    /// <summary>Whether they can mark it unread: they're in it (not archived), it has something from someone else, and they've read it all.</summary>
    public static bool CanMarkUnread(ChatChannel channel, string name) =>
        Member(channel, name) is { Archived: false } && channel.Messages.Any(m => CountsFor(m, name)) && !Unread(channel, name).Any();

    /// <summary>
    /// @mentions of someone who isn't in the channel and hasn't been given them yet (from the past week at most), so an
    /// agent that wasn't connected still gets them.
    /// </summary>
    public IEnumerable<ChatMessage> MentionsOutside(ChatChannel channel, string name)
    {
        if (Member(channel, name) != null) return [];
        var since = Now - MentionsKeptFor;
        if (channel.MentionsRead?.GetValueOrDefault(name.ToLowerInvariant()) is { } read && read > since) since = read;
        return channel.Messages.Where(m => m.At > since && !m.Notice && !m.Deleted && !string.Equals(m.By, name, StringComparison.OrdinalIgnoreCase) &&
                                           ChatText.Mentions(m.Text, name));
    }

    /// <summary>They were given their @mentions here up to <paramref name="upTo"/>.</summary>
    public void MarkMentionsRead(ChatChannel channel, string name, DateTime upTo)
    {
        var key = name.ToLowerInvariant();
        if (channel.MentionsRead?.GetValueOrDefault(key) >= upTo) return;
        (channel.MentionsRead ??= [])[key] = upTo;
        Changed?.Invoke(channel);
    }

    /// <summary>Unread messages that @mention the member.</summary>
    public static IEnumerable<ChatMessage> UnreadMentions(ChatChannel channel, string name) =>
        Unread(channel, name).Where(m => !m.Notice && Mentions(channel, m, name));

    /// <summary>
    /// Whether the message @mentions them: by name, or with @everyone when they're in the channel (its author aside).
    /// @everyone doesn't reach people and agents who only see an Open channel without being in it.
    /// </summary>
    // ───────────── Who answers a person's message (#1581da50) ─────────────

    /// <summary>An agent's claim on a person's message lapses if it hasn't answered by then: another may answer.</summary>
    public static readonly TimeSpan ClaimLapse = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The agent that answers a person's message: the one that claimed it (or replied first), while its claim holds; else
    /// the one agent the message @mentions, if it mentions just one (and not @everyone). Null when any may answer.
    /// </summary>
    public static string? AnswererOf(ChatChannel channel, ChatMessage message, DateTime now)
    {
        if (message.Agent || message.Notice || message.Deleted) return null;
        if (message.ClaimedBy is { } claimer && (message.AnsweredAt != null || message.ClaimedAt is not { } at || now - at < ClaimLapse)) return claimer;
        if (ChatText.MentionsEveryone(message.Text)) return null;
        var mentioned = channel.Members.Where(m => m.Agent && ChatText.Mentions(message.Text, m.Name)).Select(m => m.Name).ToList();
        return mentioned.Count == 1 ? mentioned[0] : null;
    }

    /// <summary>
    /// An agent says it answers a person's message: true when it's its now (nobody else had it), else false with who does.
    /// Others are then told to leave it, and their replies to it are refused.
    /// </summary>
    public (bool Yours, string? Answerer) ClaimReply(ChatChannel channel, ChatActor actor, Guid id)
    {
        var message = Message(channel, id);
        if (!actor.Agent) throw new ChatException("Only agents claim messages to answer.");
        if (message.Agent || message.Notice || message.Deleted) throw new ChatException("Only a person's message is claimed, to answer it.");
        if (!CanSee(channel, actor)) throw new ChatException($"You can't answer in #{channel.Name}.");
        var now = Now;
        if (AnswererOf(channel, message, now) is { } answerer && !string.Equals(answerer, actor.Name, StringComparison.OrdinalIgnoreCase))
            return (false, answerer);
        if (!string.Equals(message.ClaimedBy, actor.Name, StringComparison.OrdinalIgnoreCase))
        {
            message.ClaimedBy = actor.Name;
            message.ClaimedAt = now;
            message.AnsweredAt = null;
            Changed?.Invoke(channel);
        }
        return (true, actor.Name);
    }

    public static bool Mentions(ChatChannel channel, ChatMessage message, string name) =>
        ChatText.Mentions(message.Text, name) ||
        (ChatText.MentionsEveryone(message.Text) && !string.Equals(message.By, name, StringComparison.OrdinalIgnoreCase) && Member(channel, name) != null);

    /// <summary>Marks everything up to the newest message (or <paramref name="upTo"/>) as seen; returns whether anything changed.</summary>
    public bool MarkRead(ChatChannel channel, string name, DateTime? upTo = null)
    {
        if (Member(channel, name) is not { } member || channel.Messages.Count == 0) return false;
        var last = upTo ?? channel.Messages[^1].At;
        if (member.LastRead >= last) return false;
        member.LastRead = last;
        Changed?.Invoke(channel);
        return true;
    }

    /// <summary>
    /// A line from ProJict in the channel (a call ringing, picked up, over); <paramref name="about"/> hears
    /// <paramref name="aboutText"/> instead, as news for it.
    /// </summary>
    public ChatMessage PostNotice(ChatChannel channel, ChatActor by, string text, string? about = null, string? aboutText = null)
    {
        AddNotice(channel, by, text, about, aboutText);
        Changed?.Invoke(channel);
        return channel.Messages[^1];
    }

    // ───────────── Helpers ─────────────

    private void AddNotice(ChatChannel channel, ChatActor by, string text, string? about = null, string? aboutText = null) =>
        channel.Messages.Add(new ChatMessage { By = by.Name, Agent = by.Agent, At = NextTime(channel), Text = text, Notice = true, About = about, AboutText = aboutText });

    /// <summary>Now, but always after the channel's newest message, so "read up to" never hides a message posted in the same tick.</summary>
    private DateTime NextTime(ChatChannel channel)
    {
        var now = Now;
        return channel.Messages.Count > 0 && channel.Messages[^1].At >= now ? channel.Messages[^1].At.AddTicks(1) : now;
    }

    private void Throttle(string agent)
    {
        var now = Now;
        if (!_agentPosts.TryGetValue(agent, out var posts)) _agentPosts[agent] = posts = new Queue<DateTime>();
        while (posts.Count > 0 && now - posts.Peek() >= TimeSpan.FromMinutes(1)) posts.Dequeue();
        if (posts.Count >= AgentPostsPerMinute)
            throw new ChatException($"You've posted {AgentPostsPerMinute} messages in the past minute, the most an agent may; wait a little.");
        posts.Enqueue(now);
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim().Replace("\r\n", " ").Replace('\n', ' ');

    public static string Span(TimeSpan span) => span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes} minutes"
        : span.TotalHours < 24 ? (span.TotalHours == 1 ? "1 hour" : $"{span.TotalHours:0.#} hours")
        : span.TotalDays == 1 ? "1 day" : $"{span.TotalDays:0.#} days";
}
