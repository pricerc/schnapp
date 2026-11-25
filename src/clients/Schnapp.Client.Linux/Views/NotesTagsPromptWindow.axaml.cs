namespace Schnapp.Client.Linux.Views;

using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Interactivity;

using Schnapp.Client.Core.Journal;
using Schnapp.Client.Linux.Services;

/// <summary>Asks whether notes and tags follow a journal-target change.</summary>
public partial class NotesTagsPromptWindow : Window
{
    public NotesTagsPromptWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Returns the notes and tags to apply, or null when the user cancels the target change.
    /// Skips the dialog when the target is unchanged or both fields are empty.
    /// </summary>
    public static async Task<(string? Notes, string? Tags)?> ResolveAsync(
        Window owner,
        JournalSessionService journal,
        string? nextCustomer,
        string? nextProject,
        string? nextTask,
        string? notes,
        string? tags)
    {
        if (!NeedsPrompt(journal, nextCustomer, nextProject, nextTask, notes, tags))
        {
            return (notes, tags);
        }

        var w = new NotesTagsPromptWindow();
        var choice = await w.ShowDialog<string?>(owner);
        if (choice == "cancel" || choice == null)
        {
            return null;
        }

        if (choice == "clear")
        {
            return ("", "");
        }

        return (notes, tags);
    }

    private static bool NeedsPrompt(
        JournalSessionService journal,
        string? nextCustomer,
        string? nextProject,
        string? nextTask,
        string? notes,
        string? tags)
    {
        var open = journal.OpenJournal;
        var known = false;
        string? customer = null;
        string? project = null;
        string? task = null;
        if (open != null)
        {
            var target = journal.Targets.FirstOrDefault(t => t.Id == open.JournalTargetId);
            known = target != null;
            if (target != null)
            {
                var names = journal.NamesFor(target);
                customer = names.Customer;
                project = names.Project;
                task = names.Task;
            }
        }

        return JournalTargetChange.NeedsNotesTagsPrompt(
            open != null, known, customer, project, task,
            nextCustomer, nextProject, nextTask, notes, tags);
    }

    private void OnKeep(object? sender, RoutedEventArgs e) => Close("keep");

    private void OnClearNotes(object? sender, RoutedEventArgs e) => Close("clear");

    private void OnCancel(object? sender, RoutedEventArgs e) => Close("cancel");
}
