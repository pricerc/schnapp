namespace Schnapp.Client.Windows.Forms;

using System;
using System.Linq;
using System.Windows.Forms;

using Schnapp.Client.Core.Journal;
using Schnapp.Client.Windows.Services;

/// <summary>
/// Yes/No/Cancel prompt for carrying notes and tags onto a different journal target.
/// Yes keeps them, No clears them, Cancel aborts the target change.
/// </summary>
internal static class NotesTagsPrompt
{
    /// <summary>
    /// Resolves the notes and tags to send with a target change.
    /// </summary>
    /// <returns>False when the user cancels. <paramref name="notes"/> and <paramref name="tags"/> are cleared when the user chooses No.</returns>
    public static bool TryResolve(
        IWin32Window? owner,
        JournalSessionService journal,
        string? nextCustomer,
        string? nextProject,
        string? nextTask,
        ref string? notes,
        ref string? tags)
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

        if (!JournalTargetChange.NeedsNotesTagsPrompt(
                open != null, known, customer, project, task,
                nextCustomer, nextProject, nextTask, notes, tags))
        {
            return true;
        }

        var result = MessageBox.Show(
            owner,
            "Keep the current notes and tags on the new target?"
            + Environment.NewLine + Environment.NewLine
            + "Yes keeps them. No clears them.",
            "Notes and tags",
            MessageBoxButtons.YesNoCancel,
            MessageBoxIcon.Question);
        if (result == DialogResult.Cancel)
        {
            return false;
        }

        if (result == DialogResult.No)
        {
            notes = "";
            tags = "";
        }

        return true;
    }
}
