using System.Globalization;
using ProJict.Core.Features;
using ProJict.Core.Model;

namespace ProJict.Core.Storage;

/// <summary>InPlace: the project here became as it was. Returned: it wasn't here any more, and is again. Copied: a new project beside it.</summary>
public enum RestoreKind { InPlace, Returned, Copied }

/// <summary>What was restored: the project (one Returned or Copied is still to be added to the workspace), and the backup made just before.</summary>
public sealed record RestoredProject(Project Project, RestoreKind Kind, string Backup);

/// <summary>
/// Puts a project from a backup back, in place of the one here now or as a copy. What went on outside ProJict since isn't
/// undone, as with Undo: in place, the ship requests, publish plans, tests, clean-ups, studios and test build stay as they
/// are now. Restoring never shows a project to anyone new, never carries on an approval given back then, and never
/// changes issues on GitHub by itself.
/// </summary>
public static class ProjectRestore
{
    /// <summary>The project here that a backed-up one would replace; null when it isn't here (deleted, or its file is damaged).</summary>
    public static Project? CurrentOf(IEnumerable<Project> projects, Project backedUp) =>
        // A damaged Inbox was replaced by a new one, with an id of its own.
        projects.FirstOrDefault(p => p.Remote == null && (backedUp.IsInbox ? p.IsInbox : p.Id == backedUp.Id));

    /// <summary>
    /// Restores a project, after backing up everything as it is now, so that can be restored in turn. When the backup
    /// can't be made this throws and nothing has changed. The caller has saved what's open, and saves the result.
    /// </summary>
    /// <param name="projects">The workspace's projects.</param>
    /// <param name="by">You, for the log of requests that end here.</param>
    /// <param name="replacing">Called with the project here right before it changes.</param>
    public static RestoredProject Restore(ProjectStore store, IReadOnlyCollection<Project> projects, BackedUpProject source, bool asCopy,
        string by, Action<Project>? replacing = null)
    {
        var current = CurrentOf(projects, source.Project);
        if (!asCopy && current == null && projects.FirstOrDefault(p => p.Id == source.Project.Id)?.Remote is { } remote)
            throw new InvalidOperationException($"{remote.HostName} shares this project with you, so it's here already. Restore it as a copy instead.");

        var restored = asCopy ? CopyOf(source, projects) : AsItWas(source, current);
        // Another project may have its key (the name of its files) by now.
        var others = projects.Where(p => p.Remote == null && (asCopy || p != current));
        if (asCopy || restored.Key != current?.Key) restored.Key = Unused(restored.Key, "-", others.Select(p => p.Key));
        if (!asCopy && current == null) EndRequests(restored, by);

        var backup = store.Backup();
        if (asCopy || current == null) return new(restored, asCopy ? RestoreKind.Copied : RestoreKind.Returned, backup);
        replacing?.Invoke(current);
        Replace(current, restored);
        return new(current, RestoreKind.InPlace, backup);
    }

    /// <summary>What restoring would change in the project here now (null when it isn't here: all of it comes back); neither is touched.</summary>
    public static ProjectDifferences Compare(BackedUpProject source, Project? current)
    {
        if (current == null)
        {
            var returned = AsItWas(source, null);
            var nothing = Clone(returned);
            (nothing.Categories, nothing.Notes, nothing.Releases, nothing.ArchivedFiles) = ([], [], [], []);
            return ProjectDifferences.Between(nothing, returned);
        }
        var after = Clone(current);
        Replace(after, AsItWas(source, current));
        return ProjectDifferences.Between(current, after);
    }

    /// <summary>The backed-up project, without what was going on back then: check-outs and time still running (unless they still are).</summary>
    private static Project AsItWas(BackedUpProject source, Project? current)
    {
        var project = Clone(source.Project);
        var now = (current?.Walk() ?? []).GroupBy(l => l.Item.Id).ToDictionary(g => g.Key, g => g.First().Item);
        foreach (var item in project.Walk().Select(l => l.Item))
        {
            var here = now.GetValueOrDefault(item.Id);
            if (here?.State != ItemState.InProgress || !string.Equals(here.ClaimedBy, item.ClaimedBy, StringComparison.OrdinalIgnoreCase)) item.ClaimedBy = null;
            foreach (var span in (item.Work ?? []).Where(w => w.IsOpen))
                if (here?.Work?.Any(w => w.IsOpen && w.Start == span.Start && w.By == span.By) != true)
                    span.End = source.At > span.Start ? source.At : span.Start;
        }
        return project;
    }

    private static void Replace(Project current, Project restored)
    {
        // Where it is now, it stays: another group might be shared with people who shouldn't see it.
        var group = current.Group;
        var closesIssues = current.Issues?.CloseOnGitHub == true;
        // The issue links as they were then, unlike Undo's: they go with the items' states and the last sync of then, so
        // the next sync brings what GitHub says since. With today's, reopened items would reopen their issues there.
        var links = restored.Walk().Select(l => (l.Item, l.Item.Issue)).ToList();
        current.RestoreFrom(restored);
        foreach (var (item, issue) in links) item.Issue = issue;
        current.Group = group;
        current.Private |= restored.Private;
        if (current.Issues != null) current.Issues.CloseOnGitHub = closesIssues;
    }

    /// <summary>
    /// A new project like the backed-up one, with ids of its own (attached files are shared: they're kept while any project
    /// or backup refers to them). It leaves out what belongs to the original: its requests and plans, test build, the
    /// agents hired to its studios, and syncing GitHub issues.
    /// </summary>
    private static Project CopyOf(BackedUpProject source, IReadOnlyCollection<Project> projects)
    {
        var copy = AsItWas(source, null);
        var current = CurrentOf(projects, source.Project);
        RenewIds(copy);
        copy.Name = Unused($"{copy.Name} ({source.At.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture)})", " ", projects.Select(p => p.Name));
        copy.Key = $"{copy.Key}-{source.At.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}";
        copy.IsInbox = false;
        copy.Group = new[] { current?.Group, copy.Group }.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g)) ?? "Personal";
        copy.Private |= current?.Private == true;
        copy.Issues = null;
        copy.Ships = null;
        copy.Publishes = null;
        copy.Tests = null;
        copy.Cleanups = null;
        copy.TestBuild = null;
        foreach (var studio in new[] { copy.Studio, copy.SecondStudio }.OfType<Studio>())
        {
            foreach (var role in studio.Roles) role.Id = Guid.NewGuid();
            studio.Hires = [];
            studio.Ended = null;
            studio.ChannelId = null;
        }
        return copy;
    }

    /// <summary>What was asked, planned or approved back then may have been done since: it ends, so nothing is done twice.</summary>
    private static void EndRequests(Project project, string by)
    {
        foreach (var ship in (project.Ships ?? []).Where(s => s.IsOpen)) ShipFlow.Withdraw(ship, by);
        foreach (var plan in (project.Publishes ?? []).Where(p => p.IsOpen)) PublishFlow.Withdraw(plan, by);
        foreach (var cleanup in (project.Cleanups ?? []).Where(c => c.IsOpen)) CleanupFlow.Withdraw(cleanup, by);
    }

    private static void RenewIds(Project project)
    {
        var renewed = new Dictionary<Guid, Guid>();
        project.Id = New(project.Id);
        foreach (var release in project.Releases) release.Id = New(release.Id);
        foreach (var category in project.Categories)
        {
            category.Id = New(category.Id);
            RenewComments(category.Comments);
        }
        foreach (var item in project.Walk().Select(l => l.Item).ToList())
        {
            item.Id = New(item.Id);
            if (item.ReleaseId is { } release) item.ReleaseId = New(release);
            RenewComments(item.Comments);
        }
        foreach (var release in project.Releases) release.ItemIds = release.ItemIds.Select(New).ToList();
        foreach (var note in project.Notes) note.Id = New(note.Id);

        // The same new id wherever the old one is, so a release still knows its items.
        Guid New(Guid id) => renewed.TryGetValue(id, out var known) ? known : renewed[id] = Guid.NewGuid();

        void RenewComments(List<Comment>? comments)
        {
            foreach (var comment in comments ?? [])
            {
                comment.Id = New(comment.Id);
                RenewComments(comment.Replies);
            }
        }
    }

    private static string Unused(string wanted, string separator, IEnumerable<string> taken)
    {
        var names = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = wanted;
        for (var i = 2; names.Contains(name); i++) name = $"{wanted}{separator}{i}";
        return name;
    }

    private static Project Clone(Project project) => Json.Deserialize<Project>(Json.SerializeCompact(project))!;
}
