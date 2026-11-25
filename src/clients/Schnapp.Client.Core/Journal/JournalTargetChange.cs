namespace Schnapp.Client.Core.Journal;

using System;

/// <summary>
/// Decides when a customer/project/task change should ask whether notes and tags carry over.
/// </summary>
public static class JournalTargetChange
{
    /// <summary>
    /// True when an open journal is moving to a different customer, project, or task
    /// and there is note or tag text that could be kept or cleared.
    /// </summary>
    /// <param name="hasOpenJournal">A journal entry is open on this machine.</param>
    /// <param name="currentTargetKnown">The open entry's target resolved to list names.</param>
    /// <param name="currentCustomer">Customer name on the open target.</param>
    /// <param name="currentProject">Project name on the open target.</param>
    /// <param name="currentTask">Task name on the open target.</param>
    /// <param name="nextCustomer">Customer about to be applied.</param>
    /// <param name="nextProject">Project about to be applied.</param>
    /// <param name="nextTask">Task about to be applied.</param>
    /// <param name="notes">Notes that would be written with the new target.</param>
    /// <param name="tags">Tags that would be written with the new target.</param>
    public static bool NeedsNotesTagsPrompt(
        bool hasOpenJournal,
        bool currentTargetKnown,
        string? currentCustomer,
        string? currentProject,
        string? currentTask,
        string? nextCustomer,
        string? nextProject,
        string? nextTask,
        string? notes,
        string? tags)
    {
        if (!hasOpenJournal)
        {
            return false;
        }

        if (IsBlank(notes) && IsBlank(tags))
        {
            return false;
        }

        if (!currentTargetKnown)
        {
            return true;
        }

        return !Same(currentCustomer, nextCustomer)
            || !Same(currentProject, nextProject)
            || !Same(currentTask, nextTask);
    }

    private static bool Same(string? left, string? right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string? value)
    {
        var trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0
            || trimmed.Equals("(none)", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("NONE", StringComparison.OrdinalIgnoreCase)
            || trimmed == "-")
        {
            return "";
        }

        return trimmed;
    }

    private static bool IsBlank(string? value) => string.IsNullOrWhiteSpace(value);
}
