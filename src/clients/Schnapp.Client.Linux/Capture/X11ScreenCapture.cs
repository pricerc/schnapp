namespace Schnapp.Client.Linux.Capture;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Schnapp.Client.Core.Capture;
using Schnapp.Client.Linux.Services;

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

/// <summary>
/// In-process X11 capture via shared <see cref="X11Native"/> (no external screenshot tools).
/// Two-phase bulk capture: sequential raw <c>XGetImage</c>, then parallel BGRA→RGBA + PNG encode.
/// </summary>
public sealed class X11ScreenCapture : IScreenCapture, IDisposable
{
    private static readonly TimeSpan MinCaptureInterval = TimeSpan.FromSeconds(1);

    /// <summary>XA_ATOM. Window-type properties are lists of atoms.</summary>
    private static readonly IntPtr XaAtom = new(4);

    /// <summary>
    /// EWMH types that are chrome (panel, desktop, menu, notification), not an application window.
    /// The tray click focuses xfce4-panel, which is a dock.
    /// </summary>
    private static readonly string[] ShellWindowTypes =
    [
        "_NET_WM_WINDOW_TYPE_DESKTOP",
        "_NET_WM_WINDOW_TYPE_DOCK",
        "_NET_WM_WINDOW_TYPE_TOOLBAR",
        "_NET_WM_WINDOW_TYPE_MENU",
        "_NET_WM_WINDOW_TYPE_DROPDOWN_MENU",
        "_NET_WM_WINDOW_TYPE_POPUP_MENU",
        "_NET_WM_WINDOW_TYPE_NOTIFICATION",
        "_NET_WM_WINDOW_TYPE_SPLASH",
    ];

    /// <summary>Panel and desktop class or instance names, when a window omits <c>_NET_WM_WINDOW_TYPE</c>.</summary>
    private static readonly string[] ShellPrograms =
    [
        "xfce4-panel",
        "xfdesktop",
        "plank",
        "tint2",
        "polybar",
        "lxpanel",
        "mate-panel",
        "gnome-shell",
        "gnome-panel",
        "plasmashell",
        "budgie-panel",
        "cairo-dock",
        "latte-dock",
        "waybar",
        "snixembed",
        "xfce4-notifyd",
    ];

    private readonly IScreenInfoProvider _screenInfo;
    private readonly SemaphoreSlim _throttleGate = new(1, 1);
    private DateTime _lastCaptureStartUtc = DateTime.MinValue;
    private bool _disposed;
    private List<string> _excludedPrograms = [];
    private List<string> _excludedTitles = [];
    private string? _windowSkipReason;

    private readonly struct X11WindowIdentity
    {
        public X11WindowIdentity(string? title, string? className, string? instanceName, string? comm)
        {
            Title = title;
            ClassName = className;
            InstanceName = instanceName;
            Comm = comm;
        }

        public string? Title { get; }
        public string? ClassName { get; }
        public string? InstanceName { get; }
        public string? Comm { get; }
    }

    private sealed class RawXImageCapture
    {
        public IntPtr XImagePtr { get; set; }
        public X11Native.XImage XImageStruct { get; set; }
        public string CaptureType { get; set; } = "Full";
        public int? MonitorIndex { get; set; }
        public string? MonitorName { get; set; }
        public string? WindowTitle { get; set; }
        public string? ProgramName { get; set; }
        public long? NativeWindowId { get; set; }
        public string Description { get; set; } = "Screenshot";
        public Dictionary<string, string> Metadata { get; set; } = [];
    }

    /// <summary>
    /// Creates a capture backend that uses <paramref name="screenInfo"/> for monitor layout.
    /// </summary>
    public X11ScreenCapture(IScreenInfoProvider screenInfo)
    {
        _screenInfo = screenInfo;
        AppLog.Debug($"X11ScreenCapture: ctor, X11 available={X11Native.IsAvailable}, monitorCount={_screenInfo.GetMonitorCount()}");
    }

    /// <inheritdoc />
    public bool IsAvailable => X11Native.IsAvailable;

    /// <inheritdoc />
    public int GetMonitorCount() => _screenInfo.GetMonitorCount();

    /// <inheritdoc />
    public string GetMonitorName(int monitorIndex) => _screenInfo.GetMonitorName(monitorIndex);

    /// <inheritdoc />
    public double GetMonitorDetectedScale(int monitorIndex) =>
        _screenInfo.GetMonitorDetectedScale(monitorIndex);

    /// <inheritdoc />
    public MonitorGeometry GetMonitorGeometry(int monitorIndex) =>
        _screenInfo.GetMonitorGeometry(monitorIndex);

    /// <inheritdoc />
    public double GetDesktopAutoScale() => _screenInfo.GetDesktopAutoScale();

    /// <inheritdoc />
    public long? TryGetFocusedWindowId() => TryGetFocusedWindow()?.Id;

    /// <inheritdoc />
    public FocusedWindow? TryGetFocusedWindow()
    {
        if (!X11Native.IsAvailable)
        {
            return null;
        }

        var display = X11Native.Display;
        var windowId = GetActiveWindow(display, log: false);
        if (!IsSnapshotCandidate(display, windowId))
        {
            return null;
        }

        return BuildFocusedWindow(display, windowId);
    }

    /// <inheritdoc />
    public FocusedWindow? TryGetSampleWindow()
    {
        var focused = TryGetFocusedWindow();
        if (focused != null && !string.IsNullOrEmpty(focused.DisplayProgram))
        {
            return focused;
        }

        if (!X11Native.IsAvailable)
        {
            return null;
        }

        var display = X11Native.Display;
        var ids = GetClientListStacking(display);
        for (var i = ids.Count - 1; i >= 0; i--)
        {
            if (!IsSnapshotCandidate(display, ids[i]))
            {
                continue;
            }

            var window = BuildFocusedWindow(display, ids[i]);
            if (!string.IsNullOrEmpty(window.DisplayProgram))
            {
                return window;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public void SetWindowExclusions(IReadOnlyList<string>? programs, IReadOnlyList<string>? titles)
    {
        _excludedPrograms = CaptureExclusion.NormalizePrograms(programs);
        _excludedTitles = CaptureExclusion.NormalizeTitles(titles);
    }

    /// <inheritdoc />
    public string? ConsumeWindowSkipReason()
    {
        var reason = _windowSkipReason;
        _windowSkipReason = null;
        return reason;
    }

    /// <summary>True when <paramref name="windowId"/> is a foreign top-level window large enough to snapshot.</summary>
    private static bool IsSnapshotCandidate(IntPtr display, IntPtr windowId)
    {
        if (display == IntPtr.Zero || windowId == IntPtr.Zero)
        {
            return false;
        }

        lock (X11Native.Sync)
        {
            try
            {
                var root = X11Native.DefaultRootWindow(display);
                if (windowId == root)
                {
                    return false;
                }

                var attrs = new X11Native.XWindowAttributes();
                if (X11Native.XGetWindowAttributes(display, windowId, ref attrs) == 0
                    || attrs.width < 32
                    || attrs.height < 32)
                {
                    return false;
                }

                return !IsOwnProcess(display, windowId) && !IsShellChrome(display, windowId);
            }
            catch (Exception ex)
            {
                AppLog.Debug("X11: IsSnapshotCandidate: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// True for panels, the desktop, menus, and notifications.
    /// A tray click leaves xfce4-panel focused, and that is not a program to add or snapshot.
    /// </summary>
    private static bool IsShellChrome(IntPtr display, IntPtr window)
    {
        if (display == IntPtr.Zero || window == IntPtr.Zero)
        {
            return false;
        }

        lock (X11Native.Sync)
        {
            try
            {
                if (HasShellWindowType(display, window))
                {
                    return true;
                }

                var classHint = new X11Native.XClassHint();
                if (X11Native.XGetClassHint(display, window, ref classHint) == 0)
                {
                    return false;
                }

                var instanceName = classHint.res_name != IntPtr.Zero
                    ? Marshal.PtrToStringAnsi(classHint.res_name)
                    : null;
                var className = classHint.res_class != IntPtr.Zero
                    ? Marshal.PtrToStringAnsi(classHint.res_class)
                    : null;
                if (classHint.res_name != IntPtr.Zero)
                {
                    _ = X11Native.XFree(classHint.res_name);
                }

                if (classHint.res_class != IntPtr.Zero)
                {
                    _ = X11Native.XFree(classHint.res_class);
                }

                return IsShellProgram(instanceName) || IsShellProgram(className);
            }
            catch (Exception ex)
            {
                AppLog.Debug("X11: IsShellChrome: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>True when <c>_NET_WM_WINDOW_TYPE</c> is a dock, desktop, menu, or notification.</summary>
    private static bool HasShellWindowType(IntPtr display, IntPtr window)
    {
        var typeAtom = X11Native.XInternAtom(display, "_NET_WM_WINDOW_TYPE", false);
        if (typeAtom == IntPtr.Zero)
        {
            return false;
        }

        IntPtr prop = IntPtr.Zero;
        var result = X11Native.XGetWindowProperty(
            display,
            window,
            typeAtom,
            0,
            16,
            false,
            XaAtom,
            out _,
            out var format,
            out var nItems,
            out _,
            ref prop);
        try
        {
            if (result != 0 || prop == IntPtr.Zero || nItems == 0 || format != 32)
            {
                return false;
            }

            var count = (int)Math.Min(nItems, 16);
            for (var i = 0; i < count; i++)
            {
                var atom = Marshal.ReadIntPtr(prop, i * IntPtr.Size);
                for (var t = 0; t < ShellWindowTypes.Length; t++)
                {
                    var shell = X11Native.XInternAtom(display, ShellWindowTypes[t], true);
                    if (shell != IntPtr.Zero && atom == shell)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        finally
        {
            if (prop != IntPtr.Zero)
            {
                _ = X11Native.XFree(prop);
            }
        }
    }

    private static bool IsShellProgram(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var text = name.Trim();
        for (var i = 0; i < ShellPrograms.Length; i++)
        {
            if (string.Equals(text, ShellPrograms[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="window"/> publishes this process as <c>_NET_WM_PID</c>.
    /// Windows without the property are still eligible.
    /// </summary>
    private static bool IsOwnProcess(IntPtr display, IntPtr window)
    {
        var pid = TryGetWindowPid(display, window);
        return pid > 0 && pid == Environment.ProcessId;
    }

    /// <summary>Reads <c>_NET_WM_PID</c>. Zero when the window does not publish one.</summary>
    private static int TryGetWindowPid(IntPtr display, IntPtr window)
    {
        if (display == IntPtr.Zero || window == IntPtr.Zero)
        {
            return 0;
        }

        lock (X11Native.Sync)
        {
            var atom = X11Native.XInternAtom(display, "_NET_WM_PID", false);
            IntPtr prop = IntPtr.Zero;
            var result = X11Native.XGetWindowProperty(
                display,
                window,
                atom,
                0,
                1,
                false,
                IntPtr.Zero,
                out _,
                out var format,
                out var nItems,
                out _,
                ref prop);
            try
            {
                if (result != 0 || prop == IntPtr.Zero || nItems < 1 || format != 32)
                {
                    return 0;
                }

                // Because a 32-bit CARDINAL is stored in a native long; the low 32 bits are the pid.
                return Marshal.ReadInt32(prop);
            }
            finally
            {
                if (prop != IntPtr.Zero)
                {
                    _ = X11Native.XFree(prop);
                }
            }
        }
    }

    /// <summary>Releases the capture throttle gate.</summary>
    public void Dispose()
    {
        _disposed = true;
        _throttleGate.Dispose();
        AppLog.Debug("X11ScreenCapture: disposed");
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Captures any combination of active window, monitors, and full desktop.
    /// </summary>
    /// <remarks>
    /// Throttled to run no more than once per second: concurrent/rapid calls are serialized via
    /// <see cref="_throttleGate"/> and, if the previous capture started less than
    /// <see cref="MinCaptureInterval"/> ago, this call waits out the remainder before capturing.
    /// </remarks>
    public async Task<IReadOnlyList<ScreenCaptureResult>> CaptureAsync(
        bool captureWindow,
        bool captureMonitors,
        bool captureFullDesktop,
        IReadOnlyList<int>? monitorIndexes = null,
        CancellationToken ct = default)
    {
        await _throttleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var elapsed = DateTime.UtcNow - _lastCaptureStartUtc;
            if (elapsed < MinCaptureInterval)
            {
                var wait = MinCaptureInterval - elapsed;
                AppLog.Debug($"X11: throttling CaptureAsync, waiting {wait.TotalMilliseconds:F0}ms");
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            _lastCaptureStartUtc = DateTime.UtcNow;

            return await CaptureCoreAsync(captureWindow, captureMonitors, captureFullDesktop, monitorIndexes, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _throttleGate.Release();
        }
    }

    private async Task<IReadOnlyList<ScreenCaptureResult>> CaptureCoreAsync(
        bool captureWindow,
        bool captureMonitors,
        bool captureFullDesktop,
        IReadOnlyList<int>? monitorIndexes,
        CancellationToken ct)
    {
        AppLog.Debug("X11: CaptureAsync enter");
        _windowSkipReason = null;
        if (_disposed)
        {
            AppLog.Debug("X11: disposed -> empty");
            return Array.Empty<ScreenCaptureResult>();
        }
        if (!X11Native.IsAvailable)
        {
            AppLog.Warn("X11: not available (display open failed)");
            return Array.Empty<ScreenCaptureResult>();
        }

        if (!captureWindow && !captureMonitors && !captureFullDesktop)
        {
            captureMonitors = true;
        }


        AppLog.Debug($"X11: plan w={captureWindow} m={captureMonitors} f={captureFullDesktop} idx=[{string.Join(",", monitorIndexes ?? Array.Empty<int>())}]");

        var display = X11Native.Display;
        var rawCaptures = new List<(string type, RawXImageCapture raw)>();

        // Window first (often most relevant), then monitors, then full desktop.
        if (captureWindow)
        {
            CaptureActiveWindowRaw(display, rawCaptures, ct);
        }


        if (captureMonitors)
        {
            var indexes = ResolveMonitorIndexes(monitorIndexes);
            CaptureMonitorsRaw(display, indexes, rawCaptures, ct);
        }

        if (captureFullDesktop)
        {
            CaptureFullDesktopRaw(display, rawCaptures, ct);
        }


        if (rawCaptures.Count == 0)
        {
            AppLog.Debug("X11: no raw captures produced");
            return Array.Empty<ScreenCaptureResult>();
        }

        AppLog.Debug($"X11: processing {rawCaptures.Count} raw frames");
        var tasks = rawCaptures.Select(async capture =>
        {
            var (t, raw) = capture;
            try
            {
                var image = await Task.Run(() => ProcessRawToImage(raw), ct).ConfigureAwait(false);
                if (image == null)
                {
                    AppLog.Warn($"X11: ProcessRawToImage returned null for {t}");
                    return null;
                }
                AppLog.Debug($"X11: processed {t} -> {image.Width}x{image.Height}");
                return new ScreenCaptureResult
                {
                    Image = image,
                    CaptureType = raw.CaptureType,
                    MonitorIndex = raw.MonitorIndex,
                    MonitorName = raw.MonitorName,
                    WindowTitle = raw.WindowTitle,
                    ProgramName = raw.ProgramName,
                    NativeWindowId = raw.NativeWindowId,
                    Description = raw.Description,
                    Metadata = raw.Metadata
                };
            }
            finally
            {
                lock (X11Native.Sync)
                {
                    if (raw.XImagePtr != IntPtr.Zero)
                    {
                        int v = X11Native.XDestroyImage(raw.XImagePtr);
                        raw.XImagePtr = IntPtr.Zero;
                    }
                }
            }
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var list = results.Where(r => r != null).Cast<ScreenCaptureResult>().ToList();
        AppLog.Debug($"X11: CaptureAsync -> {list.Count} results");
        return list;
    }

    /// <summary>
    /// Capture the currently active window and add its raw capture to the provided list.
    /// </summary>
    /// <param name="display">The X11 display pointer.</param>
    /// <param name="rawCaptures">The list to add the raw capture to.</param>
    /// <param name="ct">The cancellation token.</param>
    private List<int> ResolveMonitorIndexes(IReadOnlyList<int>? monitorIndexes)
    {
        var count = Math.Max(0, _screenInfo.GetMonitorCount());
        if (monitorIndexes == null || monitorIndexes.Count == 0)
        {

            return [.. Enumerable.Range(0, count)];
        }


        return [.. monitorIndexes
            .Where(i => i >= 0 && i < count)
            .Distinct()
            .OrderBy(i => i)];
    }

    private void CaptureActiveWindowRaw(
        IntPtr display,
        List<(string type, RawXImageCapture raw)> rawCaptures,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var windowId = GetActiveWindow(display);
        if (windowId == IntPtr.Zero)
        {
            AppLog.Debug("X11: active window = 0 (none)");
            return;
        }

        var identity = ReadWindowIdentity(display, windowId);
        if (IsWindowExcluded(identity))
        {
            AppLog.Debug($"X11: active window 0x{windowId.ToInt64():x} excluded");
            return;
        }

        AppLog.Debug($"X11: active window=0x{windowId.ToInt64():x}");
        var raw = CaptureDrawableRaw(display, windowId, 0, 0, null, null);
        if (raw == null)
        {
            AppLog.Warn("X11: CaptureDrawableRaw failed for active window");
            return;
        }

        var name = identity.Title;
        var className = identity.ClassName;
        raw.CaptureType = "Window";
        raw.NativeWindowId = windowId.ToInt64();
        raw.WindowTitle = name;
        raw.ProgramName = className;
        raw.Description = name ?? "Active window";
        raw.Metadata["WindowId"] = $"0x{windowId.ToInt64():x}";
        if (!string.IsNullOrEmpty(name))
        {
            raw.Metadata["WindowTitle"] = name;
        }


        if (!string.IsNullOrEmpty(className))
        {
            raw.Metadata["WindowClass"] = className;
        }

        // Map window center to a monitor so encode can apply per-monitor scale/quality.

        if (TryGetWindowRootCenter(display, windowId, out var cx, out var cy))
        {
            var mon = _screenInfo.FindMonitorAt(cx, cy);
            if (mon is int mi)
            {
                raw.MonitorIndex = mi;
                raw.MonitorName = _screenInfo.GetMonitorName(mi);
                raw.Metadata["MonitorIndex"] = mi.ToString();
                AppLog.Debug($"X11: window center ({cx},{cy}) -> monitor {mi}");
            }
        }

        AppLog.Debug($"X11: window info title='{name}' class='{className}'");
        rawCaptures.Add(("Window", raw));
    }

    /// <summary>
    /// Translates the window client center into root coordinates.
    /// </summary>
    private static bool TryGetWindowRootCenter(IntPtr display, IntPtr windowId, out int rootX, out int rootY)
    {
        rootX = 0;
        rootY = 0;
        lock (X11Native.Sync)
        {
            try
            {
                var attrs = new X11Native.XWindowAttributes();
                if (X11Native.XGetWindowAttributes(display, windowId, ref attrs) == 0)
                {
                    return false;
                }


                var cx = attrs.width / 2;
                var cy = attrs.height / 2;
                var root = X11Native.DefaultRootWindow(display);
                if (X11Native.XTranslateCoordinates(
                        display, windowId, root, cx, cy, out rootX, out rootY, out _) == 0)
                {

                    return false;
                }


                return true;
            }
            catch (Exception ex)
            {
                AppLog.Debug("X11: TryGetWindowRootCenter: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Capture the full desktop and add its raw capture to the provided list.
    /// </summary>
    /// <param name="display">The X11 display pointer.</param>
    /// <param name="rawCaptures">The list to add the raw capture to.</param>
    /// <param name="ct">The cancellation token.</param>
    private static void CaptureFullDesktopRaw(
        IntPtr display,
        List<(string type, RawXImageCapture raw)> rawCaptures,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IntPtr root;
        lock (X11Native.Sync)
        {
            root = X11Native.DefaultRootWindow(display);
        }


        AppLog.Debug($"X11: full desktop root=0x{root.ToInt64():x}");
        var raw = CaptureDrawableRaw(display, root, 0, 0, null, null);
        if (raw == null)
        {
            AppLog.Warn("X11: CaptureDrawableRaw failed for full desktop");
            return;
        }

        raw.CaptureType = "Full";
        raw.MonitorName = "desktop";
        raw.Description = "Full desktop";
        raw.Metadata["CaptureType"] = "FullDesktop";
        rawCaptures.Add(("Full", raw));
    }

    /// <summary>
    /// Capture the specified monitors and add their raw captures to the provided list.
    /// </summary>
    /// <param name="display">The X11 display pointer.</param>
    /// <param name="indexes">The list of monitor indexes to capture.</param>
    /// <param name="rawCaptures">The list to add the raw captures to.</param>
    /// <param name="ct">The cancellation token.</param>
    private void CaptureMonitorsRaw(
        IntPtr display,
        List<int> indexes,
        List<(string type, RawXImageCapture raw)> rawCaptures,
        CancellationToken ct)
    {
        if (indexes.Count == 0)
        {
            AppLog.Debug("X11: no monitor indexes to capture");
            return;
        }

        IntPtr root;
        lock (X11Native.Sync)
        {
            root = X11Native.DefaultRootWindow(display);
        }


        var monitorCount = _screenInfo.GetMonitorCount();
        AppLog.Debug($"X11: capturing {indexes.Count} monitors (reported count={monitorCount})");
        foreach (var i in indexes)
        {
            ct.ThrowIfCancellationRequested();
            if (i < 0 || i >= monitorCount)
            {
                AppLog.Debug($"X11: skip monitor {i} (out of range)");
                continue;
            }

            var bounds = _screenInfo.GetMonitorBounds(i);
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                AppLog.Debug($"X11: skip monitor {i} (bad bounds {bounds.Width}x{bounds.Height})");
                continue;
            }

            AppLog.Debug($"X11: monitor {i} @ ({bounds.X},{bounds.Y}) {bounds.Width}x{bounds.Height}");
            var raw = CaptureDrawableRaw(
                display,
                root,
                bounds.X,
                bounds.Y,
                (uint)bounds.Width,
                (uint)bounds.Height);
            if (raw == null)
            {
                AppLog.Warn($"X11: CaptureDrawableRaw failed for monitor {i}");
                continue;
            }

            raw.CaptureType = "Monitor";
            raw.MonitorIndex = i;
            raw.MonitorName = _screenInfo.GetMonitorName(i);
            raw.Description = raw.MonitorName;
            raw.Metadata["CaptureType"] = "Monitor";
            raw.Metadata["MonitorIndex"] = i.ToString();
            rawCaptures.Add(($"Monitor-{i}", raw));
        }
    }

    /// <summary>
    /// Get the currently active X11 window for the specified display.
    /// If no active window is found, returns <see cref="IntPtr.Zero"/>.
    /// </summary>
    /// <param name="display">The X11 display pointer.</param>
    /// <returns>The handle of the currently active X11 window, or <see cref="IntPtr.Zero"/> if none is active.</returns>
    private static IntPtr GetActiveWindow(IntPtr display, bool log = true)
    {
        if (display == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }


        lock (X11Native.Sync)
        {
            try
            {
                var rootWindow = X11Native.DefaultRootWindow(display);
                var atom = X11Native.XInternAtom(display, "_NET_ACTIVE_WINDOW", false);
                IntPtr prop = IntPtr.Zero;
                var result = X11Native.XGetWindowProperty(
                    display,
                    rootWindow,
                    atom,
                    0,
                    1,
                    false,
                    X11Native.XA_WINDOW,
                    out _,
                    out _,
                    out var nItems,
                    out _,
                    ref prop);

                if (log)
                {
                    AppLog.Debug($"X11: _NET_ACTIVE_WINDOW atom={atom:x} result={result} nItems={nItems}");
                }

                if (result == 0 && prop != IntPtr.Zero && nItems > 0)
                {
                    var windowId = Marshal.ReadIntPtr(prop);
                    _ = X11Native.XFree(prop);
                    if (log)
                    {
                        AppLog.Debug($"X11: active window from prop=0x{windowId.ToInt64():x}");
                    }
                    return windowId;
                }

                if (prop != IntPtr.Zero)
                {
                    _ = X11Native.XFree(prop);
                }

            }
            catch (Exception ex)
            {
                AppLog.Debug("X11: GetActiveWindow threw: " + ex.Message);
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>Title, class, instance, and process comm for <paramref name="window"/>.</summary>
    private static X11WindowIdentity ReadWindowIdentity(IntPtr display, IntPtr window)
    {
        if (display == IntPtr.Zero || window == IntPtr.Zero)
        {
            return new X11WindowIdentity(null, null, null, null);
        }

        var utf8 = ReadUtf8Name(display, window);
        string? fetched = null;
        string? className = null;
        string? instanceName = null;
        lock (X11Native.Sync)
        {
            try
            {
                IntPtr namePtr = IntPtr.Zero;
                X11Native.XFetchName(display, window, ref namePtr);
                fetched = namePtr != IntPtr.Zero ? Marshal.PtrToStringAnsi(namePtr) : null;
                if (namePtr != IntPtr.Zero)
                {
                    _ = X11Native.XFree(namePtr);
                }

                var classHint = new X11Native.XClassHint();
                if (X11Native.XGetClassHint(display, window, ref classHint) != 0)
                {
                    className = classHint.res_class != IntPtr.Zero
                        ? Marshal.PtrToStringAnsi(classHint.res_class)
                        : null;
                    instanceName = classHint.res_name != IntPtr.Zero
                        ? Marshal.PtrToStringAnsi(classHint.res_name)
                        : null;
                    if (classHint.res_name != IntPtr.Zero)
                    {
                        _ = X11Native.XFree(classHint.res_name);
                    }

                    if (classHint.res_class != IntPtr.Zero)
                    {
                        _ = X11Native.XFree(classHint.res_class);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Debug("X11: ReadWindowIdentity threw: " + ex.Message);
            }
        }

        var title = string.IsNullOrWhiteSpace(utf8) ? NullIfBlank(fetched) : utf8.Trim();
        var comm = ReadComm(TryGetWindowPid(display, window));
        return new X11WindowIdentity(title, NullIfBlank(className), NullIfBlank(instanceName), comm);
    }

    /// <summary>Builds the shared focused-window record from an X11 window id.</summary>
    private static FocusedWindow BuildFocusedWindow(IntPtr display, IntPtr windowId)
    {
        var identity = ReadWindowIdentity(display, windowId);
        var names = new List<string>();
        AddName(names, identity.ClassName);
        AddName(names, identity.InstanceName);
        AddName(names, identity.Comm);
        return new FocusedWindow
        {
            Id = windowId.ToInt64(),
            DisplayProgram = identity.ClassName ?? identity.Comm ?? identity.InstanceName,
            ProgramNames = names,
            Title = identity.Title
        };
    }

    /// <summary>Sets the skip reason when <paramref name="identity"/> matches the exclusion lists.</summary>
    private bool IsWindowExcluded(X11WindowIdentity identity)
    {
        var names = new List<string>();
        AddName(names, identity.ClassName);
        AddName(names, identity.InstanceName);
        AddName(names, identity.Comm);
        if (!CaptureExclusion.IsExcluded(names, identity.Title, _excludedPrograms, _excludedTitles, out var reason))
        {
            return false;
        }

        _windowSkipReason = reason;
        return true;
    }

    /// <summary>Reads <c>_NET_WM_NAME</c> as UTF-8. Null when the property is missing.</summary>
    private static string? ReadUtf8Name(IntPtr display, IntPtr window)
    {
        lock (X11Native.Sync)
        {
            IntPtr prop = IntPtr.Zero;
            try
            {
                var atom = X11Native.XInternAtom(display, "_NET_WM_NAME", false);
                if (atom == IntPtr.Zero)
                {
                    return null;
                }

                var result = X11Native.XGetWindowProperty(
                    display,
                    window,
                    atom,
                    0,
                    1024,
                    false,
                    IntPtr.Zero,
                    out _,
                    out var format,
                    out var nItems,
                    out _,
                    ref prop);
                if (result != 0 || prop == IntPtr.Zero || nItems == 0 || format != 8)
                {
                    return null;
                }

                var length = (int)Math.Min(nItems, 4096);
                var bytes = new byte[length];
                Marshal.Copy(prop, bytes, 0, length);
                while (length > 0 && bytes[length - 1] == 0)
                {
                    length--;
                }

                if (length == 0)
                {
                    return null;
                }

                var text = Encoding.UTF8.GetString(bytes, 0, length).Trim();
                return text.Length == 0 ? null : text;
            }
            catch (Exception ex)
            {
                AppLog.Debug("X11: _NET_WM_NAME: " + ex.Message);
                return null;
            }
            finally
            {
                if (prop != IntPtr.Zero)
                {
                    _ = X11Native.XFree(prop);
                }
            }
        }
    }

    /// <summary>Reads <c>/proc/pid/comm</c>. Null when the process is gone or has no name.</summary>
    private static string? ReadComm(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        try
        {
            var text = File.ReadAllText("/proc/" + pid.ToString() + "/comm").Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Debug("X11: comm read failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Top-most window last, per <c>_NET_CLIENT_LIST_STACKING</c>.</summary>
    private static List<IntPtr> GetClientListStacking(IntPtr display)
    {
        var ids = new List<IntPtr>();
        if (display == IntPtr.Zero)
        {
            return ids;
        }

        lock (X11Native.Sync)
        {
            IntPtr prop = IntPtr.Zero;
            try
            {
                var root = X11Native.DefaultRootWindow(display);
                var atom = X11Native.XInternAtom(display, "_NET_CLIENT_LIST_STACKING", false);
                var result = X11Native.XGetWindowProperty(
                    display,
                    root,
                    atom,
                    0,
                    1024,
                    false,
                    X11Native.XA_WINDOW,
                    out _,
                    out var format,
                    out var nItems,
                    out _,
                    ref prop);
                if (result != 0 || prop == IntPtr.Zero || nItems == 0 || format != 32)
                {
                    return ids;
                }

                var count = (int)Math.Min(nItems, 1024);
                for (var i = 0; i < count; i++)
                {
                    var id = Marshal.ReadIntPtr(prop, i * IntPtr.Size);
                    if (id != IntPtr.Zero)
                    {
                        ids.Add(id);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Debug("X11: client list: " + ex.Message);
            }
            finally
            {
                if (prop != IntPtr.Zero)
                {
                    _ = X11Native.XFree(prop);
                }
            }
        }

        return ids;
    }

    private static void AddName(List<string> names, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var text = value.Trim();
        for (var i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], text, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        names.Add(text);
    }

    private static string? NullIfBlank(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    /// <summary>
    /// Capture a raw image of the specified drawable area.
    /// </summary>
    /// <param name="display">The X11 display pointer.</param>
    /// <param name="drawable">The drawable (window or pixmap) to capture.</param>
    /// <param name="x">The X coordinate of the top-left corner of the capture area.</param>
    /// <param name="y">The Y coordinate of the top-left corner of the capture area.</param>
    /// <param name="width">The width of the capture area. If null, the drawable's width is used.</param>
    /// <param name="height">The height of the capture area. If null, the drawable's height is used.</param>
    /// <returns>A raw image capture of the specified area, or null if the capture failed.</returns>
    private static RawXImageCapture? CaptureDrawableRaw(
        IntPtr display,
        IntPtr drawable,
        int x,
        int y,
        uint? width,
        uint? height)
    {
        if (display == IntPtr.Zero || drawable == IntPtr.Zero)
        {
            AppLog.Debug("X11: CaptureDrawableRaw bad display/drawable");
            return null;
        }

        lock (X11Native.Sync)
        {
            try
            {
                uint w, h;
                if (width is null || height is null)
                {
                    var attrs = new X11Native.XWindowAttributes();
                    if (X11Native.XGetWindowAttributes(display, drawable, ref attrs) == 0)
                    {
                        AppLog.Debug("X11: XGetWindowAttributes failed");
                        return null;
                    }
                    w = (uint)attrs.width;
                    h = (uint)attrs.height;
                    AppLog.Debug($"X11: attrs {w}x{h} @ {attrs.x},{attrs.y}");
                }
                else
                {
                    w = width.Value;
                    h = height.Value;
                }

                if (w == 0 || h == 0)
                {
                    AppLog.Debug("X11: zero size drawable");
                    return null;
                }

                AppLog.Debug($"X11: XGetImage {w}x{h} at ({x},{y})");
                var xImagePtr = X11Native.XGetImage(
                    display,
                    drawable,
                    x,
                    y,
                    w,
                    h,
                    X11Native.AllPlanes,
                    X11Native.ZPixmap);

                if (xImagePtr == IntPtr.Zero)
                {
                    AppLog.Warn("X11: XGetImage returned null");
                    return null;
                }

                var xImage = Marshal.PtrToStructure<X11Native.XImage>(xImagePtr);
                AppLog.Debug($"X11: XImage {xImage.width}x{xImage.height} bpp={xImage.bits_per_pixel} bpl={xImage.bytes_per_line} masks r={xImage.red_mask:x} g={xImage.green_mask:x} b={xImage.blue_mask:x}");
                return new RawXImageCapture
                {
                    XImagePtr = xImagePtr,
                    XImageStruct = xImage
                };
            }
            catch (Exception ex)
            {
                AppLog.Debug("X11: CaptureDrawableRaw threw: " + ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// Copy XImage pixels into an ImageSharp <see cref="Image{Bgra32}"/> or <see cref="Image{Rgba32}"/>
    /// with no intermediate codec (row-aware for <c>bytes_per_line</c> padding).
    /// </summary>
    private static Image? ProcessRawToImage(RawXImageCapture raw)
    {
        try
        {
            var xImage = raw.XImageStruct;
            AppLog.Debug($"X11: ProcessRawToImage {xImage.width}x{xImage.height} bpp={xImage.bits_per_pixel} bpl={xImage.bytes_per_line} data=0x{xImage.data:x}");
            if (xImage.width <= 0 || xImage.height <= 0 || xImage.data == IntPtr.Zero)
            {
                AppLog.Warn("X11: ProcessRawToImage bad dimensions or null data");
                return null;
            }

            var bytesPerPixel = xImage.bits_per_pixel / 8;

            // Fast path: standard 32-bit BGRA → Image<Bgra32> (native X11 layout on little-endian)
            if (bytesPerPixel == 4
                && xImage.red_mask == 0xFF0000
                && xImage.green_mask == 0xFF00
                && xImage.blue_mask == 0xFF)
            {
                AppLog.Debug("X11: fast BGRA32 path");
                var image = new Image<Bgra32>(xImage.width, xImage.height);
                unsafe
                {
                    var dataPtr = (byte*)xImage.data;
                    image.ProcessPixelRows(accessor =>
                    {
                        for (var y = 0; y < accessor.Height; y++)
                        {
                            var dest = accessor.GetRowSpan(y);
                            var src = (Bgra32*)(dataPtr + (y * xImage.bytes_per_line));
                            for (var x = 0; x < dest.Length; x++)
                            {

                                dest[x] = src[x];
                            }

                        }
                    });
                }
                return image;
            }

            // Generic path → Rgba32
            AppLog.Debug("X11: generic pixel path");
            var rShift = GetMaskShift(xImage.red_mask);
            var gShift = GetMaskShift(xImage.green_mask);
            var bShift = GetMaskShift(xImage.blue_mask);
            var rBits = GetMaskBits(xImage.red_mask);
            var gBits = GetMaskBits(xImage.green_mask);
            var bBits = GetMaskBits(xImage.blue_mask);
            AppLog.Debug($"X11: mask shifts r={rShift} g={gShift} b={bShift} bits r={rBits} g={gBits} b={bBits}");

            var rgba = new Image<Rgba32>(xImage.width, xImage.height);
            unsafe
            {
                var dataPtr = (byte*)xImage.data;
                for (var row = 0; row < xImage.height; row++)
                {
                    var rowPtr = dataPtr + (row * xImage.bytes_per_line);
                    for (var col = 0; col < xImage.width; col++)
                    {
                        var pixelPtr = rowPtr + (col * Math.Max(1, bytesPerPixel));
                        ulong pixel;
                        if (bytesPerPixel == 4)
                        {
                            pixel = *(uint*)pixelPtr;
                        }

                        else if (bytesPerPixel == 3)
                        {
                            pixel = (ulong)(pixelPtr[0] | (pixelPtr[1] << 8) | (pixelPtr[2] << 16));
                        }

                        else if (bytesPerPixel == 2)
                        {
                            pixel = *(ushort*)pixelPtr;
                        }
                        else
                        {
                            pixel = pixelPtr[0];
                        }


                        var r = ScaleColorComponent((pixel >> rShift) & ((1UL << rBits) - 1), rBits);
                        var g = ScaleColorComponent((pixel >> gShift) & ((1UL << gBits) - 1), gBits);
                        var b = ScaleColorComponent((pixel >> bShift) & ((1UL << bBits) - 1), bBits);
                        rgba[col, row] = new Rgba32(r, g, b, 255);
                    }
                }
            }
            return rgba;
        }
        catch (Exception ex)
        {
            AppLog.Error("X11: ProcessRawToImage threw: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Get the number of bits to shift for the specified color mask.
    /// </summary>
    /// <param name="mask">The color mask.</param>
    /// <returns>The number of bits to shift for the specified color mask.</returns>
    private static int GetMaskShift(ulong mask)
    {
        if (mask == 0)
        {
            return 0;
        }


        var shift = 0;
        while ((mask & 1) == 0 && shift < 64)
        {
            mask >>= 1;
            shift++;
        }
        return shift;
    }

    /// <summary>
    /// Get the number of bits set in the specified color mask.
    /// </summary>
    /// <param name="mask">The color mask.</param>
    /// <returns>The number of bits set in the specified color mask.</returns>
    private static int GetMaskBits(ulong mask)
    {
        if (mask == 0)
        {
            return 0;
        }


        while ((mask & 1) == 0)
        {
            mask >>= 1;
        }


        var bits = 0;
        while ((mask & 1) == 1 && bits < 64)
        {
            mask >>= 1;
            bits++;
        }
        return bits;
    }

    /// <summary>
    /// Scale a color component value from its original bit depth to 8 bits.
    /// </summary>
    /// <param name="value">The color component value.</param>
    /// <param name="bits">The original bit depth of the color component.</param>
    /// <returns>The color component value scaled to 8 bits.</returns>
    private static byte ScaleColorComponent(ulong value, int bits)
    {
        if (bits == 8)
        {
            return (byte)value;
        }


        if (bits < 8)
        {

            return (byte)(value << (8 - bits));
        }


        return (byte)(value >> (bits - 8));
    }
}
