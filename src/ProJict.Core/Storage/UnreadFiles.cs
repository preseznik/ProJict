using System.Collections.Concurrent;
using System.Globalization;

namespace ProJict.Core.Storage;

/// <summary>
/// Files ProJict found but couldn't use when it loaded them: damaged, or in use by another program. They stay where they
/// are until ProJict writes a file of the same name (<see cref="AtomicFile"/>); then the old one is moved into a
/// "set-aside" folder first, so it's never written over (#d1294587).
/// </summary>
public static class UnreadFiles
{
    public const string FolderName = "set-aside";
    private static readonly ConcurrentDictionary<string, string> Folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentQueue<string> SettingsErrors = new();

    /// <summary>This computer's settings files that couldn't be read, each with why, to tell the user (the data folder's are in <see cref="ProjectStore.LoadErrors"/>).</summary>
    public static IReadOnlyList<string> Settings => [.. SettingsErrors];

    /// <summary>Remembers a file that couldn't be used, and the folder whose "set-aside" it goes to when its name is written.</summary>
    public static void Keep(string path, string folder) => Folders[Path.GetFullPath(path)] = Path.Combine(folder, FolderName);

    /// <summary>
    /// What a settings file of this computer holds, or a new one when there's none. One that can't be read gives a new one
    /// too, but is kept (set aside next to where it was) and reported in <see cref="Settings"/>.
    /// </summary>
    public static T LoadSettings<T>(string path) where T : new()
    {
        try { return File.Exists(path) ? Json.Deserialize<T>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception ex)
        {
            Keep(path, Path.GetDirectoryName(Path.GetFullPath(path))!);
            SettingsErrors.Enqueue($"{Path.GetFileName(path)}: {ex.Message}");
            return new();
        }
    }

    /// <summary>
    /// Called before a file is written over: moves the one there out of the way if it couldn't be read. When it can't be
    /// moved this throws, so the write fails and the file stays.
    /// </summary>
    internal static void SetAside(string path)
    {
        path = Path.GetFullPath(path);
        if (!Folders.TryGetValue(path, out var folder)) return;
        if (File.Exists(path))
        {
            Directory.CreateDirectory(folder);
            var name = $"{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Path.GetFileName(path)}";
            var target = Path.Combine(folder, name);
            for (var i = 2; File.Exists(target); i++) target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)}-{i}{Path.GetExtension(name)}");
            File.Move(path, target);
        }
        Folders.TryRemove(path, out _);
    }
}
