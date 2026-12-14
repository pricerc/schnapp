namespace Schnapp.Client.Core.Capture;

using System.Collections.Generic;

/// <summary>
/// Identity of a top-level window, supplied by the platform capture backend.
/// </summary>
public sealed class FocusedWindow
{
    /// <summary>Stable window id (HWND on Windows, X11 window id on Linux).</summary>
    public long Id { get; set; }

    /// <summary>Best name to show in settings and to add to the program list.</summary>
    public string? DisplayProgram { get; set; }

    /// <summary>
    /// Names tested against <see cref="Config.ClientSettings.ExcludedPrograms"/>:
    /// process name, window class, class instance, and <c>/proc/pid/comm</c>.
    /// </summary>
    public List<string> ProgramNames { get; set; } = new List<string>();

    /// <summary>Window caption, or null when the platform has none.</summary>
    public string? Title { get; set; }
}
