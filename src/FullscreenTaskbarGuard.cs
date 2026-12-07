using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace PaperTodo;

/// <summary>
/// Prevents only the fullscreen monitor's own taskbar window (Shell_TrayWnd or the matching
/// Shell_SecondaryTrayWnd) from popping over a fullscreen app while a PaperTodo paper on that
/// same monitor temporarily holds keyboard focus for text/IME input.
/// Never toggles Windows' global ABS_AUTOHIDE setting, never alters desktop WorkArea, and never
/// touches taskbars on other non-fullscreen monitors.
/// </summary>
internal static class FullscreenTaskbarGuard
{
    private const string LegacyMarkerFileName = ".taskbar-guard.active";
    private const uint AbmSetState = 0x0000000A;
    private const int AbsAutohide = 0x00000001;
    private const int AbsAlwaysOnTop = 0x00000002;

    private const uint MonitorDefaultToNearest = 2;
    private const uint GaRootOwner = 3;
    private const uint GwHwndNext = 2;
    private const int GwlExStyle = -20;
    private const int WsExTopmost = 0x00000008;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const long ForegroundGracePeriodMs = 450;

    private static readonly IntPtr HwndBottom = new(1);
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);

    private readonly record struct TypingGuardSession(
        IntPtr PaperHwnd,
        string MonitorKey,
        IntPtr FullscreenHwnd,
        IntPtr TargetMonitorHandle,
        long AcquiredAtTick);

    private readonly record struct DemotedTrayRecord(
        string MonitorKey,
        IntPtr FullscreenHwnd);

    private static readonly object Gate = new();
    private static readonly Dictionary<IntPtr, TypingGuardSession> Sessions = new();
    private static readonly Dictionary<IntPtr, DemotedTrayRecord> DemotedTrays = new();
    private static DispatcherTimer? _guardTimer;
    private static ITaskbarList2? _taskbarList2;
    private static bool _taskbarList2InitAttempted;

    public static bool IsActive
    {
        get
        {
            lock (Gate)
            {
                return Sessions.Count > 0;
            }
        }
    }

    public static bool IsSessionActive(IntPtr paperHwnd)
    {
        if (paperHwnd == IntPtr.Zero)
        {
            return false;
        }

        lock (Gate)
        {
            return Sessions.ContainsKey(paperHwnd);
        }
    }

    private static string LegacyMarkerPath => Path.Combine(AppDataDirectory.Current, LegacyMarkerFileName);

    /// <summary>
    /// One-time cleanup if an older build crashed while holding legacy global auto-hide.
    /// Current builds never enable ABS_AUTOHIDE or write this marker file.
    /// </summary>
    public static void RecoverIfLeftActive()
    {
        if (AppDataDirectory.IsIsolated)
        {
            return;
        }

        try
        {
            var path = LegacyMarkerPath;
            if (!File.Exists(path))
            {
                return;
            }

            var raw = File.ReadAllText(path).Trim();
            uint targetState = uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? (parsed & ~(uint)AbsAutohide)
                : (uint)AbsAlwaysOnTop;

            SetLegacyTaskbarState(targetState);
            File.Delete(path);
        }
        catch
        {
            // Best-effort startup recovery; never block app startup.
        }
    }

    public static void Acquire(IntPtr paperHwnd, string monitorKey, IntPtr fullscreenHwnd)
    {
        if (AppDataDirectory.IsIsolated ||
            paperHwnd == IntPtr.Zero ||
            fullscreenHwnd == IntPtr.Zero ||
            !IsWindow(paperHwnd) ||
            !IsWindow(fullscreenHwnd) ||
            !IsWindowVisible(paperHwnd))
        {
            return;
        }

        var targetMonitor = MonitorFromWindow(fullscreenHwnd, MonitorDefaultToNearest);
        if (targetMonitor == IntPtr.Zero)
        {
            return;
        }

        // Strict per-monitor isolation: never suppress any taskbar if the paper window is on a
        // different monitor from the fullscreen application.
        if (MonitorFromWindow(paperHwnd, MonitorDefaultToNearest) != targetMonitor)
        {
            return;
        }

        var session = new TypingGuardSession(
            paperHwnd,
            monitorKey ?? "",
            fullscreenHwnd,
            targetMonitor,
            Environment.TickCount64);

        lock (Gate)
        {
            Sessions[paperHwnd] = session;
        }

        TryMarkFullscreenWindow(paperHwnd, fullscreen: true);
        DemoteMonitorTraysBehindFullscreen(session.MonitorKey, targetMonitor, fullscreenHwnd);
        StartGuardTimer();

        // Catch Explorer's asynchronous HSHELL_WINDOWACTIVATED taskbar promotion right after focus lands.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.BeginInvoke(
                (Action)(() =>
                {
                    TypingGuardSession current;
                    lock (Gate)
                    {
                        if (!Sessions.TryGetValue(paperHwnd, out current))
                        {
                            return;
                        }
                    }

                    if (IsWindow(current.FullscreenHwnd) && IsWindowVisible(current.FullscreenHwnd))
                    {
                        DemoteMonitorTraysBehindFullscreen(
                            current.MonitorKey,
                            current.TargetMonitorHandle,
                            current.FullscreenHwnd);
                    }
                }),
                DispatcherPriority.Input);
        }
    }

    public static void Release(IntPtr paperHwnd)
    {
        if (AppDataDirectory.IsIsolated || paperHwnd == IntPtr.Zero)
        {
            return;
        }

        bool removed;
        bool shouldStopTimer;
        lock (Gate)
        {
            removed = Sessions.Remove(paperHwnd);
            shouldStopTimer = Sessions.Count == 0;
        }

        if (removed)
        {
            TryMarkFullscreenWindow(paperHwnd, fullscreen: false);
        }

        if (shouldStopTimer)
        {
            StopGuardTimer();
        }
    }

    public static void SyncFullscreenMonitors(IReadOnlyDictionary<string, IntPtr> activeFullscreenMonitors)
    {
        if (AppDataDirectory.IsIsolated)
        {
            return;
        }

        var evictedPapers = new List<IntPtr>();
        var traysToRestore = new List<IntPtr>();
        bool shouldStopTimer;

        lock (Gate)
        {
            if (Sessions.Count > 0)
            {
                foreach (var (paperHwnd, session) in Sessions.ToList())
                {
                    if (!activeFullscreenMonitors.TryGetValue(session.MonitorKey, out var liveFullscreenHwnd) ||
                        liveFullscreenHwnd == IntPtr.Zero ||
                        !IsWindow(paperHwnd) ||
                        !IsWindowVisible(paperHwnd))
                    {
                        Sessions.Remove(paperHwnd);
                        evictedPapers.Add(paperHwnd);
                        continue;
                    }

                    var liveMonitor = MonitorFromWindow(liveFullscreenHwnd, MonitorDefaultToNearest);
                    if (liveMonitor == IntPtr.Zero ||
                        MonitorFromWindow(paperHwnd, MonitorDefaultToNearest) != liveMonitor)
                    {
                        Sessions.Remove(paperHwnd);
                        evictedPapers.Add(paperHwnd);
                        continue;
                    }

                    if (liveFullscreenHwnd != session.FullscreenHwnd ||
                        liveMonitor != session.TargetMonitorHandle)
                    {
                        Sessions[paperHwnd] = session with
                        {
                            FullscreenHwnd = liveFullscreenHwnd,
                            TargetMonitorHandle = liveMonitor
                        };
                    }
                }
            }

            if (DemotedTrays.Count > 0)
            {
                foreach (var (trayHwnd, record) in DemotedTrays.ToList())
                {
                    if (!activeFullscreenMonitors.ContainsKey(record.MonitorKey))
                    {
                        DemotedTrays.Remove(trayHwnd);
                        traysToRestore.Add(trayHwnd);
                    }
                }
            }

            shouldStopTimer = Sessions.Count == 0;
        }

        foreach (var paperHwnd in evictedPapers)
        {
            TryMarkFullscreenWindow(paperHwnd, fullscreen: false);
        }

        foreach (var trayHwnd in traysToRestore)
        {
            RestoreTrayTopmost(trayHwnd);
        }

        if (shouldStopTimer)
        {
            StopGuardTimer();
        }
    }

    public static void ReleaseAll(bool restoreAllDemotedTrays = false)
    {
        if (AppDataDirectory.IsIsolated)
        {
            return;
        }

        List<IntPtr> papersToUnmark;
        List<KeyValuePair<IntPtr, DemotedTrayRecord>> traysToInspect;

        lock (Gate)
        {
            papersToUnmark = Sessions.Keys.ToList();
            Sessions.Clear();
            traysToInspect = DemotedTrays.ToList();
            DemotedTrays.Clear();
        }

        StopGuardTimer();

        foreach (var paperHwnd in papersToUnmark)
        {
            TryMarkFullscreenWindow(paperHwnd, fullscreen: false);
        }

        foreach (var (trayHwnd, record) in traysToInspect)
        {
            if (restoreAllDemotedTrays ||
                record.FullscreenHwnd == IntPtr.Zero ||
                !IsWindow(record.FullscreenHwnd) ||
                !IsWindowVisible(record.FullscreenHwnd))
            {
                RestoreTrayTopmost(trayHwnd);
            }
        }
    }

    private static void OnGuardTimerTick()
    {
        List<TypingGuardSession> snapshot;
        lock (Gate)
        {
            if (Sessions.Count == 0)
            {
                StopGuardTimer();
                return;
            }

            snapshot = Sessions.Values.ToList();
        }

        var nowTick = Environment.TickCount64;
        var foreground = GetForegroundWindow();
        var evictedPapers = new List<IntPtr>();
        var activeSessions = new List<TypingGuardSession>();

        foreach (var session in snapshot)
        {
            if (!IsWindow(session.PaperHwnd) ||
                !IsWindowVisible(session.PaperHwnd) ||
                !IsWindow(session.FullscreenHwnd) ||
                !IsWindowVisible(session.FullscreenHwnd) ||
                MonitorFromWindow(session.PaperHwnd, MonitorDefaultToNearest) != session.TargetMonitorHandle)
            {
                evictedPapers.Add(session.PaperHwnd);
                continue;
            }

            if (nowTick - session.AcquiredAtTick > ForegroundGracePeriodMs &&
                !IsForegroundRelatedToPaper(foreground, session.PaperHwnd))
            {
                evictedPapers.Add(session.PaperHwnd);
                continue;
            }

            activeSessions.Add(session);
        }

        bool shouldStopTimer;
        lock (Gate)
        {
            foreach (var evicted in evictedPapers)
            {
                Sessions.Remove(evicted);
            }

            shouldStopTimer = Sessions.Count == 0;
        }

        foreach (var evicted in evictedPapers)
        {
            TryMarkFullscreenWindow(evicted, fullscreen: false);
        }

        foreach (var session in activeSessions)
        {
            DemoteMonitorTraysBehindFullscreen(
                session.MonitorKey,
                session.TargetMonitorHandle,
                session.FullscreenHwnd);
        }

        if (shouldStopTimer)
        {
            StopGuardTimer();
        }
    }

    private static bool IsForegroundRelatedToPaper(IntPtr foreground, IntPtr paperHwnd)
    {
        if (foreground == IntPtr.Zero)
        {
            return false;
        }

        if (foreground == paperHwnd || GetAncestor(foreground, GaRootOwner) == paperHwnd)
        {
            return true;
        }

        _ = GetWindowThreadProcessId(foreground, out var fgPid);
        return fgPid == (uint)Environment.ProcessId;
    }

    private static void DemoteMonitorTraysBehindFullscreen(
        string monitorKey,
        IntPtr targetMonitor,
        IntPtr fullscreenHwnd)
    {
        if (targetMonitor == IntPtr.Zero ||
            fullscreenHwnd == IntPtr.Zero ||
            !IsWindow(fullscreenHwnd) ||
            !IsWindowVisible(fullscreenHwnd))
        {
            return;
        }

        try
        {
            var primaryTray = FindWindow("Shell_TrayWnd", null);
            if (primaryTray != IntPtr.Zero &&
                MonitorFromWindow(primaryTray, MonitorDefaultToNearest) == targetMonitor)
            {
                DemoteSingleTrayIfAboveFullscreen(primaryTray, monitorKey, fullscreenHwnd);
            }

            var secondaryTray = IntPtr.Zero;
            for (var i = 0; i < 16; i++)
            {
                secondaryTray = FindWindowEx(IntPtr.Zero, secondaryTray, "Shell_SecondaryTrayWnd", null);
                if (secondaryTray == IntPtr.Zero)
                {
                    break;
                }

                if (MonitorFromWindow(secondaryTray, MonitorDefaultToNearest) == targetMonitor)
                {
                    DemoteSingleTrayIfAboveFullscreen(secondaryTray, monitorKey, fullscreenHwnd);
                }
            }
        }
        catch
        {
            // Ignore shell lookup errors.
        }
    }

    private static void DemoteSingleTrayIfAboveFullscreen(
        IntPtr trayHwnd,
        string monitorKey,
        IntPtr fullscreenHwnd)
    {
        if (trayHwnd == IntPtr.Zero || !IsWindow(trayHwnd) || !IsWindowVisible(trayHwnd))
        {
            return;
        }

        var isTopmost = (GetWindowLong(trayHwnd, GwlExStyle) & WsExTopmost) != 0;
        if (!isTopmost && IsWindowBehind(trayHwnd, fullscreenHwnd))
        {
            lock (Gate)
            {
                if (DemotedTrays.ContainsKey(trayHwnd))
                {
                    DemotedTrays[trayHwnd] = new DemotedTrayRecord(monitorKey, fullscreenHwnd);
                }
            }
            return;
        }

        lock (Gate)
        {
            DemotedTrays[trayHwnd] = new DemotedTrayRecord(monitorKey, fullscreenHwnd);
        }

        const uint flags = SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;
        _ = SetWindowPos(trayHwnd, HwndNoTopmost, 0, 0, 0, 0, flags);
        _ = SetWindowPos(trayHwnd, fullscreenHwnd, 0, 0, 0, 0, flags);
        if (!IsWindowBehind(trayHwnd, fullscreenHwnd))
        {
            _ = SetWindowPos(trayHwnd, HwndBottom, 0, 0, 0, 0, flags);
        }
    }

    private static void RestoreTrayTopmost(IntPtr trayHwnd)
    {
        if (trayHwnd == IntPtr.Zero || !IsWindow(trayHwnd))
        {
            return;
        }

        try
        {
            _ = SetWindowPos(
                trayHwnd,
                HwndTopmost,
                0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
        }
        catch
        {
            // Ignore shell errors on exit/display switch.
        }
    }

    private static bool IsWindowBehind(IntPtr handle, IntPtr reference)
    {
        if (handle == IntPtr.Zero || reference == IntPtr.Zero || handle == reference ||
            !IsWindow(handle) || !IsWindow(reference))
        {
            return false;
        }

        var current = GetWindow(reference, GwHwndNext);
        for (var inspected = 0; current != IntPtr.Zero && inspected < 4096; inspected++)
        {
            if (current == handle)
            {
                return true;
            }

            current = GetWindow(current, GwHwndNext);
        }

        return false;
    }

    private static void TryMarkFullscreenWindow(IntPtr hwnd, bool fullscreen)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return;
        }

        try
        {
            var taskbar = EnsureTaskbarList2();
            if (taskbar != null)
            {
                _ = taskbar.MarkFullscreenWindow(hwnd, fullscreen);
            }
        }
        catch
        {
            // Best-effort shell hint; per-monitor Z-order demotion handles fallback.
        }
    }

    private static ITaskbarList2? EnsureTaskbarList2()
    {
        if (_taskbarList2 != null || _taskbarList2InitAttempted)
        {
            return _taskbarList2;
        }

        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            return null;
        }

        _taskbarList2InitAttempted = true;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11D0-958A-006097C9A090"));
            if (type == null)
            {
                return null;
            }

            if (Activator.CreateInstance(type) is ITaskbarList2 list && list.HrInit() == 0)
            {
                _taskbarList2 = list;
            }
        }
        catch
        {
            _taskbarList2 = null;
        }

        return _taskbarList2;
    }

    private static void StartGuardTimer()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (_guardTimer == null)
        {
            _guardTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _guardTimer.Tick += (_, _) => OnGuardTimerTick();
        }

        if (!_guardTimer.IsEnabled)
        {
            _guardTimer.Start();
        }
    }

    private static void StopGuardTimer()
    {
        _guardTimer?.Stop();
    }

    private static void SetLegacyTaskbarState(uint state)
    {
        var data = new AppBarData
        {
            cbSize = Marshal.SizeOf<AppBarData>(),
            hWnd = FindWindow("Shell_TrayWnd", null),
            lParam = new IntPtr(unchecked((int)state))
        };
        _ = SHAppBarMessage(AbmSetState, ref data);
    }

    [ComImport]
    [Guid("602D4995-B13A-429B-A66E-1935E44F4317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList2
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);
        [PreserveSig] int MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public NativeRect rc;
        public IntPtr lParam;
    }

    [DllImport("shell32.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr SHAppBarMessage(uint dwMessage, ref AppBarData pData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(
        IntPtr hwndParent,
        IntPtr hwndChildAfter,
        string lpszClass,
        string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);
}
