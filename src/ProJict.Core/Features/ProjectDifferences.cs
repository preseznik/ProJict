using System.Text;
using ProJict.Core.Model;
using ProJict.Core.Storage;

namespace ProJict.Core.Features;

/// <summary>An item that's in both versions but not the same: as it is now, and what about it changes ("to do → done").</summary>
public sealed record ChangingItem(ItemLocation Now, IReadOnlyList<string> What);

/// <summary>Something else that changes: what it is ("notes"), and how ("2 notes come back").</summary>
public sealed record OtherChange(string What, string How);

/// <summary>
/// What would change in a project if another version took its place, such as one from a backup: in items (sub-items too),
/// and in the rest. Folded categories and what GitHub says about issues don't count.
/// </summary>
public sealed class ProjectDifferences
{
    /// <summary>Items only the other version has.</summary>
    public IReadOnlyList<ItemLocation> ComingBack { get; private init; } = [];
    /// <summary>Items only this version has.</summary>
    public IReadOnlyList<ItemLocation> GoingAway { get; private init; } = [];
    public IReadOnlyList<ChangingItem> Changing { get; private init; } = [];
    public IReadOnlyList<OtherChange> Other { get; private init; } = [];
    public bool None => ComingBack.Count + GoingAway.Count + Changing.Count + Other.Count == 0;

    public static ProjectDifferences Between(Project now, Project then)
    {
        var here = ById(now);
        var there = ById(then);
        var changing = new List<ChangingItem>();
        foreach (var (id, item) in here)
            if (there.TryGetValue(id, out var other) && Changes(item, other) is { Count: > 0 } what) changing.Add(new(item, what));
        return new()
        {
            ComingBack = there.Values.Where(l => !here.ContainsKey(l.Item.Id)).ToList(),
            GoingAway = here.Values.Where(l => !there.ContainsKey(l.Item.Id)).ToList(),
            Changing = changing,
            Other = [.. Details(now, then), .. Lists(now, then), .. Order(here, there)],
        };
    }

    /// <summary>"2 items come back, 1 item goes away, 3 items change; also name, notes", or "Same as now".</summary>
    public string Summary
    {
        get
        {
            if (None) return "Same as now";
            var items = string.Join(", ", new[]
            {
                Count(ComingBack.Count, "item", "comes back", "come back"),
                Count(GoingAway.Count, "item", "goes away", "go away"),
                Count(Changing.Count, "item", "changes", "change"),
            }.OfType<string>());
            var other = string.Join(", ", Other.Select(o => o.What));
            return items.Length == 0 ? $"Differs in {other}" : other.Length == 0 ? items : $"{items}; also {other}";
        }
    }

    /// <summary>Everything that changes, line by line under headings; at most <paramref name="max"/> items under each.</summary>
    public string Describe(int max = 100)
    {
        if (None) return "It's the same as now.";
        var text = new StringBuilder();
        Section("Comes back", ComingBack.Select(Line).ToList());
        Section("Goes away", GoingAway.Select(Line).ToList());
        Section("Changes", Changing.Select(c => $"{Line(c.Now)}: {string.Join("; ", c.What)}").ToList());
        Section("Also", Other.Select(o => o.How).ToList());
        return text.ToString().TrimEnd();

        void Section(string title, List<string> lines)
        {
            if (lines.Count == 0) return;
            text.Append(title).Append(" (").Append(lines.Count).Append(")\n");
            foreach (var line in lines.Take(max)) text.Append("• ").Append(line).Append('\n');
            if (lines.Count > max) text.Append($"… and {lines.Count - max} more\n");
            text.Append('\n');
        }

        static string Line(ItemLocation l) => $"{l.Category.Name} › {Short(l.Item.DisplayText())}";
    }

    private static Dictionary<Guid, ItemLocation> ById(Project project) =>
        project.Walk().GroupBy(l => l.Item.Id).ToDictionary(g => g.Key, g => g.First());

    private static List<string> Changes(ItemLocation now, ItemLocation then)
    {
        var (a, b) = (now.Item, then.Item);
        var what = new List<string>();
        if (a.DisplayText() != b.DisplayText()) what.Add($"text to “{Short(b.DisplayText())}”");
        if (a.State != b.State) what.Add($"{Name(a.State)} → {Name(b.State)}");
        else
        {
            if (a.NeedsReview != b.NeedsReview) what.Add(b.NeedsReview ? "waits for your review again" : "no longer waits for your review");
            if (a.ClaimedBy != null && b.ClaimedBy == null) what.Add($"{a.ClaimedBy}'s check-out ends");
        }
        if (a.Priority != b.Priority) what.Add($"priority {a.Priority.ToString().ToLowerInvariant()} → {b.Priority.ToString().ToLowerInvariant()}");
        if (now.Category.Id != then.Category.Id) what.Add($"moves to {then.Category.Name}");
        else if (now.Parent?.Id != then.Parent?.Id) what.Add(then.Parent == null ? "no longer a sub-item" : $"moves under “{Short(then.Parent.DisplayText())}”");
        if (Differ(a.Comments, b.Comments)) what.Add("discussion");
        if (Differ(a.Attachments, b.Attachments) || Differ(a.Media, b.Media)) what.Add("files");
        if (Differ(a.Work, b.Work)) what.Add("time spent");
        if (a.ReleaseId != b.ReleaseId) what.Add("its release");
        // Almost every change is in the history too: said only when there's nothing else.
        if (what.Count == 0 && Differ(a.Activity, b.Activity)) what.Add("history");
        return what;
    }

    private static IEnumerable<OtherChange> Details(Project now, Project then)
    {
        if (now.Name != then.Name) yield return new("name", $"name: {now.Name} → {then.Name}");
        if (now.Status != then.Status) yield return new("status", $"status: {now.Status} → {then.Status}");
        if (now.Private != then.Private) yield return new("privacy", then.Private ? "it's private again" : "it's no longer private");
        var details = new List<string>();
        if ((now.Description ?? "") != (then.Description ?? "")) details.Add("description");
        if ((now.PromptPreamble ?? "") != (then.PromptPreamble ?? "")) details.Add("AI prompt text");
        if ((now.RepoPath ?? "") != (then.RepoPath ?? "")) details.Add("local folder");
        if ((now.GitHubUrl ?? "") != (then.GitHubUrl ?? "")) details.Add("GitHub link");
        if (now.Key != then.Key || now.FilePrefix != then.FilePrefix) details.Add("file name for exports");
        if (now.Icon?.Id != then.Icon?.Id) details.Add("icon");
        if (now.Issues == null != (then.Issues == null) || now.Issues?.Enabled != then.Issues?.Enabled) details.Add("syncing GitHub issues");
        if (details.Count > 0) yield return new("details", "details: " + string.Join(", ", details));
    }

    private static IEnumerable<OtherChange> Lists(Project now, Project then) => new[]
    {
        Compare("categories", "category", "categories", now.Categories, then.Categories, c => c.Id, c => new { c.Name, c.Description, Comments = c.Comments ?? [] }),
        Compare("notes", "note", "notes", now.Notes, then.Notes, n => n.Id, n => n),
        Compare("releases", "release", "releases", now.Releases, then.Releases, r => r.Id, r => r),
        Compare("archive", "archived file", "archived files", now.ArchivedFiles, then.ArchivedFiles, f => (f.FileName, f.SourcePath, f.ImportedAt), f => f),
    }.OfType<OtherChange>();

    private static OtherChange? Compare<T, TKey, TValue>(string what, string one, string many, List<T> now, List<T> then, Func<T, TKey> key, Func<T, TValue> value)
        where TKey : notnull
    {
        var here = now.GroupBy(key).ToDictionary(g => g.Key, g => g.First());
        var there = then.GroupBy(key).ToDictionary(g => g.Key, g => g.First());
        var parts = new[]
        {
            Count(there.Keys.Count(k => !here.ContainsKey(k)), one, "comes back", "come back", many),
            Count(here.Keys.Count(k => !there.ContainsKey(k)), one, "goes away", "go away", many),
            Count(here.Count(h => there.TryGetValue(h.Key, out var other) && Differ(value(h.Value), value(other))), one, "changes", "change", many),
        }.OfType<string>().ToList();
        return parts.Count == 0 ? null : new(what, string.Join(", ", parts));
    }

    /// <summary>Whether the items that stay where they are come in another order.</summary>
    private static IEnumerable<OtherChange> Order(Dictionary<Guid, ItemLocation> now, Dictionary<Guid, ItemLocation> then)
    {
        if (!Staying(now, then).SequenceEqual(Staying(then, now))) yield return new("order", "items come in another order");

        static IEnumerable<Guid> Staying(Dictionary<Guid, ItemLocation> all, Dictionary<Guid, ItemLocation> others) =>
            all.Values.Where(l => others.TryGetValue(l.Item.Id, out var other) && other.Category.Id == l.Category.Id && other.Parent?.Id == l.Parent?.Id)
                .Select(l => l.Item.Id);
    }

    private static bool Differ<T>(T now, T then) => Json.SerializeCompact(now) != Json.SerializeCompact(then);

    /// <summary>No list and an empty one are the same.</summary>
    private static bool Differ<T>(List<T>? now, List<T>? then) => (now?.Count ?? 0) != (then?.Count ?? 0) || now?.Count > 0 && Differ<object>(now, then!);

    private static string? Count(int count, string one, string singular, string plural, string? many = null) =>
        count == 0 ? null : count == 1 ? $"1 {one} {singular}" : $"{count} {many ?? one + "s"} {plural}";

    private static string Name(ItemState state) => state switch { ItemState.Todo => "to do", ItemState.InProgress => "in progress", _ => "done" };

    private static string Short(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length <= 100 ? line : line[..99].TrimEnd() + "…";
    }
}
