using ProJict.Core.Model;

namespace ProJict.Core.Storage;

/// <summary>One of the automatic backups (see <see cref="ProjectStore.Backup"/>): its folder, and when it was made.</summary>
public sealed record BackupFolder(string Folder, DateTime At);

/// <summary>
/// A project as a backup has it, read into memory, so it can still be restored when making the next backup prunes the
/// one it came from. <paramref name="At"/>: when the backup was made, or the project deleted.
/// </summary>
public sealed record BackedUpProject(string File, DateTime At, Project Project);

/// <summary>The projects in a backup, and the files in it that couldn't be read, each with why.</summary>
public sealed record BackupContents(IReadOnlyList<BackedUpProject> Projects, IReadOnlyList<string> Unreadable);

/// <summary>Reads projects back from the automatic backups and from backups/deleted; it changes nothing there.</summary>
public sealed class BackupReader(ProjectStore store)
{
    /// <summary>The backups there are, newest first.</summary>
    public IReadOnlyList<BackupFolder> List()
    {
        if (!Directory.Exists(store.BackupsDir)) return [];
        return Directory.GetDirectories(store.BackupsDir)
            .Select(d => (Folder: d, At: ProjectStore.ParseStamp(Path.GetFileName(d))))
            .Where(b => b.At != null)
            .Select(b => new BackupFolder(b.Folder, b.At!.Value))
            .OrderByDescending(b => b.At)
            .ThenByDescending(b => b.Folder, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The projects in a backup, by name after the Inbox; none when it was pruned meanwhile.</summary>
    public BackupContents ProjectsIn(BackupFolder backup)
    {
        var contents = Read(Path.Combine(backup.Folder, "projects"), _ => true, _ => backup.At);
        return contents with
        {
            Projects = contents.Projects.OrderBy(p => p.Project.IsInbox ? 0 : 1).ThenBy(p => p.Project.Name, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    /// <summary>The projects you deleted, the last one first, each as it was then.</summary>
    public BackupContents DeletedProjects()
    {
        var contents = Read(store.DeletedDir, IsProject, f => ProjectStore.ParseStamp(Path.GetFileName(f)) ?? File.GetLastWriteTime(f));
        return contents with { Projects = contents.Projects.OrderByDescending(p => p.At).ToList() };
    }

    /// <summary>One project's file out of a backup; throws when it can't be read.</summary>
    public static BackedUpProject ReadProject(string file, DateTime at) =>
        new(file, at, Json.Deserialize<Project>(File.ReadAllText(file)) ?? throw new InvalidDataException("There's no project in it."));

    private static BackupContents Read(string folder, Func<string, bool> wanted, Func<string, DateTime> at)
    {
        var projects = new List<BackedUpProject>();
        var unreadable = new List<string>();
        if (Directory.Exists(folder))
            foreach (var file in Directory.GetFiles(folder, "*.json").Where(wanted))
            {
                // A backup also copies the files that were damaged when it was made: those are said, the rest still show.
                try { projects.Add(ReadProject(file, at(file))); }
                catch (Exception ex) { unreadable.Add($"{Path.GetFileName(file)}: {ex.Message}"); }
            }
        return new(projects, unreadable);
    }

    /// <summary>backups/deleted also holds chat channels and wiki pages: &lt;when&gt;-chat-…-&lt;id&gt;.json, &lt;when&gt;-wiki-…-&lt;id&gt;.json.</summary>
    private static bool IsProject(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        const int stamp = 16, id = 36; // "20261222-145000-", and a Guid
        return name.Length < stamp + id ||
               !(name.AsSpan(stamp).StartsWith("chat-") || name.AsSpan(stamp).StartsWith("wiki-")) ||
               !Guid.TryParse(name.AsSpan(name.Length - id), out _);
    }
}
