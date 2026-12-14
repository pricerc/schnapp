namespace Schnapp.Client.Core.Capture;

using System;
using System.Collections.Generic;

/// <summary>
/// Decides whether a focused window must not be stored as its own snapshot.
/// Full-desktop and per-monitor frames are unaffected.
/// </summary>
public static class CaptureExclusion
{
    /// <summary>
    /// True when <paramref name="window"/> matches a program name or a title phrase.
    /// </summary>
    /// <param name="window">Focused window, or null when none is eligible.</param>
    /// <param name="programs">Program rules (process name, window class, or comm).</param>
    /// <param name="titleContains">Title substrings.</param>
    /// <param name="reason">User-facing skip sentence when this returns true.</param>
    public static bool IsExcluded(
        FocusedWindow? window,
        IReadOnlyList<string>? programs,
        IReadOnlyList<string>? titleContains,
        out string? reason)
    {
        if (window == null)
        {
            reason = null;
            return false;
        }

        return IsExcluded(window.ProgramNames, window.Title, programs, titleContains, out reason);
    }

    /// <summary>
    /// True when any program name matches a program rule, or the title contains a title phrase.
    /// Program rules are exact and case-insensitive. A trailing <c>.exe</c> is ignored.
    /// Title rules are case-insensitive substrings.
    /// </summary>
    /// <param name="programNames">Candidate names for the window.</param>
    /// <param name="title">Window caption.</param>
    /// <param name="programs">Program rules.</param>
    /// <param name="titleContains">Title substrings.</param>
    /// <param name="reason">User-facing skip sentence when this returns true.</param>
    public static bool IsExcluded(
        IReadOnlyList<string>? programNames,
        string? title,
        IReadOnlyList<string>? programs,
        IReadOnlyList<string>? titleContains,
        out string? reason)
    {
        reason = null;
        if (programs != null && programNames != null)
        {
            for (var i = 0; i < programs.Count; i++)
            {
                var label = ProgramLabel(programs[i]);
                if (label.Length == 0)
                {
                    continue;
                }

                for (var n = 0; n < programNames.Count; n++)
                {
                    var candidate = ProgramLabel(programNames[n]);
                    if (candidate.Length == 0)
                    {
                        continue;
                    }

                    if (string.Equals(candidate, label, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "Skipped window snapshot; " + label + " is excluded.";
                        return true;
                    }
                }
            }
        }

        var haystack = (title ?? "").Trim();
        if (haystack.Length == 0 || titleContains == null)
        {
            return false;
        }

        for (var i = 0; i < titleContains.Count; i++)
        {
            var phrase = (titleContains[i] ?? "").Trim();
            if (phrase.Length == 0)
            {
                continue;
            }

            if (haystack.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                reason = "Skipped window snapshot; title contains \"" + phrase + "\".";
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Window id to feed the focus-dwell tracker. An excluded window is reported as none,
    /// so the current session drops and the next real window starts a new wait.
    /// </summary>
    public static long? EligibleWindowId(
        FocusedWindow? window,
        IReadOnlyList<string>? programs,
        IReadOnlyList<string>? titleContains)
    {
        if (window == null || window.Id <= 0)
        {
            return null;
        }

        if (IsExcluded(window, programs, titleContains, out _))
        {
            return null;
        }

        return window.Id;
    }

    /// <summary>
    /// Clears <paramref name="captureWindow"/> when the focused window is excluded.
    /// A null window leaves the flag alone; the grab still checks the real foreground window.
    /// </summary>
    /// <returns>True when the window target was turned off.</returns>
    public static bool TrySuppressWindowTarget(
        FocusedWindow? window,
        IReadOnlyList<string>? programs,
        IReadOnlyList<string>? titleContains,
        ref bool captureWindow,
        out string? reason)
    {
        reason = null;
        if (!captureWindow)
        {
            return false;
        }

        if (!IsExcluded(window, programs, titleContains, out reason))
        {
            return false;
        }

        captureWindow = false;
        return true;
    }

    /// <summary>Trims, strips a trailing <c>.exe</c>, and drops blanks and case-insensitive duplicates.</summary>
    public static List<string> NormalizePrograms(IEnumerable<string>? entries)
    {
        return Normalize(entries, stripExe: true);
    }

    /// <summary>Trims and drops blanks and case-insensitive duplicates. Titles keep a trailing <c>.exe</c>.</summary>
    public static List<string> NormalizeTitles(IEnumerable<string>? entries)
    {
        return Normalize(entries, stripExe: false);
    }

    /// <summary>Program-name form used for both storage and comparison.</summary>
    public static string ProgramLabel(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length > 4 && text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            text = text.Substring(0, text.Length - 4).Trim();
        }

        return text;
    }

    /// <summary>Splits a settings text box into non-empty lines.</summary>
    public static string[] SplitLines(string? text)
    {
        var source = text ?? "";
        if (source.Trim().Length == 0)
        {
            return Array.Empty<string>();
        }

        return source.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>One stored entry per line.</summary>
    public static string JoinLines(IReadOnlyList<string>? lines)
    {
        if (lines == null || lines.Count == 0)
        {
            return "";
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static List<string> Normalize(IEnumerable<string>? entries, bool stripExe)
    {
        var list = new List<string>();
        if (entries == null)
        {
            return list;
        }

        foreach (var entry in entries)
        {
            var text = stripExe ? ProgramLabel(entry) : (entry ?? "").Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var seen = false;
            for (var i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], text, StringComparison.OrdinalIgnoreCase))
                {
                    seen = true;
                    break;
                }
            }

            if (!seen)
            {
                list.Add(text);
            }
        }

        return list;
    }
}
