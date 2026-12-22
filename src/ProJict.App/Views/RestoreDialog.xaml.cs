using System.IO;
using System.Windows;
using System.Windows.Controls;
using ProJict.App.Services;
using ProJict.App.ViewModels;
using ProJict.Core.Features;
using ProJict.Core.Model;
using ProJict.Core.Storage;

namespace ProJict.App.Views;

/// <summary>
/// Settings › Data › Restore from a backup: pick a date (or the projects you deleted), see the projects in it and what
/// differs from now, and restore one, in place or as a copy.
/// </summary>
public partial class RestoreDialog : Window
{
    /// <summary>A date to pick; without a backup, the projects you deleted. With seconds, when others are from the same minute.</summary>
    private sealed record DateChoice(BackupFolder? Backup, bool Seconds = false)
    {
        public override string ToString() => Backup == null ? "Deleted projects" : When(Backup.At) + (Seconds ? $"{Backup.At:':'ss}" : "");
    }

    /// <summary>A project in the backup, beside the one here now.</summary>
    private sealed record Row(BackedUpProject Source, bool IsHere, string? SharedBy, ProjectDifferences Differences, bool Deleted)
    {
        public string Name => Source.Project.Name;
        /// <summary>Like the sidebar's and the board's: without sub-items.</summary>
        public string Counts
        {
            get
            {
                var items = Source.Project.Categories.SelectMany(c => c.Items).ToList();
                return $"{items.Count(i => !i.IsDone)} open · {items.Count(i => i.IsDone)} done";
            }
        }
        public string State => (Deleted ? $"Deleted {ProjectViewModel.When(Source.At)} · " : "") +
                               (SharedBy != null ? $"{SharedBy} shares it with you now" : !IsHere ? "Not here now" : Differences.Summary);
        public string AccessibleName => $"{Name}, {Counts}, {State}";
        public string Details => SharedBy != null ? $"{SharedBy} shares this project with you, so it's here already. You can restore yours as a copy."
            : !IsHere ? "It isn't here now, and comes back as it was.\n\n" + Differences.Describe()
            : Differences.Describe();
        /// <summary>There's something to restore in place.</summary>
        public bool CanRestore => SharedBy == null && !(IsHere && Differences.None);
    }

    private readonly AppState _state;
    private readonly BackupReader _backups;
    /// <summary>Counts the readings, so a slow one doesn't show over the date picked after it.</summary>
    private int _reading;
    /// <summary>The project picked last: it stays picked from date to date, and after restoring it.</summary>
    private BackedUpProject? _picked;

    public RestoreDialog(AppState state)
    {
        InitializeComponent();
        _state = state;
        _backups = new BackupReader(state.Store);
        ShowDates(null);
    }

    /// <summary>The latest reading of a backup, so off-screen tests can wait for it.</summary>
    public Task Reading { get; private set; } = Task.CompletedTask;

    private static string When(DateTime at)
    {
        var when = ProjectViewModel.When(at);
        return char.ToUpper(when[0]) + when[1..];
    }

    /// <summary>Lists the backups there are now, with the one picked before still picked.</summary>
    private void ShowDates(DateChoice? picked)
    {
        IReadOnlyList<BackupFolder> backups = [];
        string? problem = null;
        try { backups = _backups.List(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problem = ex.Message; }
        Dates.Items.Clear();
        Dates.Items.Add(new DateChoice(Backup: null));
        var perMinute = backups.CountBy(b => When(b.At)).ToDictionary();
        foreach (var backup in backups) Dates.Items.Add(new DateChoice(backup, Seconds: perMinute[When(backup.At)] > 1));
        // Making a backup prunes older ones: the one picked may be gone. The newest one, then.
        Dates.SelectedItem = (picked == null ? null : Dates.Items.Cast<DateChoice>().FirstOrDefault(c => c.Backup == picked.Backup)) ??
                             Dates.Items[backups.Count > 0 ? 1 : 0];
        Dates.ScrollIntoView(Dates.SelectedItem);
        if (problem != null) ShowProblem(problem);
    }

    private void Dates_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Dates.SelectedItem is DateChoice choice) Reading = ShowProjectsAsync(choice);
    }

    /// <summary>Reads the backup and compares it with now, off the UI thread.</summary>
    private async Task ShowProjectsAsync(DateChoice choice)
    {
        var turn = ++_reading;
        Problem.Visibility = Visibility.Collapsed;
        ProjectsTitle.Text = choice.Backup == null ? "Projects you deleted" : "Projects in it";
        ProjectList.ItemsSource = null;
        ShowNothing("Reading…");
        var now = _state.Projects.Where(p => p.Remote == null).Select(Json.SerializeCompact).ToList();
        var shared = _state.Projects.Where(p => p.Remote != null).ToDictionary(p => p.Id, p => p.Remote!.HostName);
        try
        {
            var (rows, unreadable) = await Task.Run(() =>
            {
                var here = now.Select(json => Json.Deserialize<Project>(json)!).ToList();
                var contents = choice.Backup == null ? _backups.DeletedProjects() : _backups.ProjectsIn(choice.Backup);
                var list = contents.Projects.Select(p =>
                {
                    var current = ProjectRestore.CurrentOf(here, p.Project);
                    return new Row(p, current != null, current == null ? shared.GetValueOrDefault(p.Project.Id) : null,
                        ProjectRestore.Compare(p, current), choice.Backup == null);
                }).ToList();
                return (list, contents.Unreadable);
            });
            if (turn != _reading) return;
            ProjectList.ItemsSource = rows;
            ShowNothing(rows.Count > 0 ? null : choice.Backup == null ? "You haven't deleted any projects." : "There are no projects in this backup.");
            if (unreadable.Count > 0) ShowProblem("Couldn't be read in this backup: " + string.Join("; ", unreadable));
            ProjectList.SelectedItem = rows.FirstOrDefault(r => r.Source.File == _picked?.File) ?? rows.FirstOrDefault(r => r.Source.Project.Id == _picked?.Project.Id);
            if (ProjectList.SelectedItem != null) ProjectList.ScrollIntoView(ProjectList.SelectedItem);
        }
        catch (Exception ex)
        {
            if (turn != _reading) return;
            ShowNothing(null);
            ShowProblem("Couldn't read this backup: " + ex.Message);
        }
    }

    private void ProjectList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = ProjectList.SelectedItem as Row;
        if (row != null) _picked = row.Source;
        Details.Text = row?.Details ?? "";
        Details.ScrollToHome();
        RestoreButton.IsEnabled = row?.CanRestore == true;
        CopyButton.IsEnabled = row != null;
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (ProjectList.SelectedItem is not Row { CanRestore: true } row) return;
        if (row.IsHere && !Confirm.Ask($"Restore {row.Name} as it was {ProjectViewModel.When(row.Source.At)}?\n\n{row.Differences.Summary}.\n\n" +
                                       "It takes the place of the project here now. Everything as it is now is backed up first.", "Restore project")) return;
        Restore(row, asCopy: false);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (ProjectList.SelectedItem is Row row) Restore(row, asCopy: true);
    }

    private void Restore(Row row, bool asCopy)
    {
        Problem.Visibility = Result.Visibility = Visibility.Collapsed;
        RestoredProject restored;
        try { restored = _state.RestoreProject(row.Source, asCopy); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowProblem($"{row.Name} wasn't restored: {ex.Message}");
            return;
        }
        var when = ProjectViewModel.When(row.Source.At);
        Result.Text = restored.Kind switch
        {
            RestoreKind.InPlace => $"{restored.Project.Name} is as it was {when}. To undo that, restore it from the newest backup, made just before.",
            RestoreKind.Returned => $"{restored.Project.Name} is back as it was {when}, in {restored.Project.Group}.",
            _ => $"Added {restored.Project.Name} to {restored.Project.Group}, beside the original.",
        };
        Result.Visibility = Visibility.Visible;
        _state.StatusText = Result.Text;
        ShowDates(Dates.SelectedItem as DateChoice);
    }

    private void ShowNothing(string? text)
    {
        Nothing.Text = text ?? "";
        Nothing.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowProblem(string text)
    {
        Problem.Text = text;
        Problem.Visibility = Visibility.Visible;
    }
}
