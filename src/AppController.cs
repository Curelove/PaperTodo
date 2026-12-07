using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace PaperTodo;

public sealed partial class AppController : IDisposable
{
    private enum AppLifecycleState
    {
        Running,
        Exiting,
        Disposed
    }

    private enum DisplayMetricsRefreshState
    {
        Idle,
        Scheduled,
        DeferredForCapsuleDrag
    }

    public static AppController Current { get; private set; } = null!;

    private readonly StateStore _store = new();
    private readonly NoteImageStore _imageStore = new();
    private readonly Dictionary<string, PaperWindow> _windows = new();
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _forceSaveTimer;
    private readonly DispatcherTimer _topmostRefreshTimer;
    private readonly DispatcherTimer _fullscreenEventDebounceTimer;
    private readonly DispatcherTimer _fullscreenProximityTimer;
    private readonly DispatcherTimer _displayMetricsRefreshTimer;
    private bool _hasPendingDirty;

    private TaskbarIcon? _trayIcon;
    private ContextMenu? _trayMenu;
    private readonly List<WeakReference<ContextMenu>> _liveTrayMenus = new();
    private Window? _settingsWindow;
    private TextBox? _settingsExternalMarkdownTextBox;
    private CheckBox? _settingsHidePapersFromTaskbarCheckBox;
    private CheckBox? _settingsHidePapersFromWindowSwitcherCheckBox;
    private CheckBox? _settingsCapsuleModeCheckBox;
    private CheckBox? _settingsDeepCapsuleModeCheckBox;
    private CheckBox? _settingsDeepCapsuleExpandedSlotCheckBox;
    private CheckBox? _settingsRememberDeepCapsuleExpandedPositionCheckBox;
    private CheckBox? _settingsCollapseExpandedDeepCapsuleOnClickCheckBox;
    private CheckBox? _settingsCapsuleCollapseAllCheckBox;
    private CheckBox? _settingsAllowDeepCapsuleCrossEdgeDragCheckBox;
    private FrameworkElement? _settingsEmptyCapsuleModeLabel;
    private FrameworkElement? _settingsEmptyCapsuleModeSelector;
    private AppLifecycleState _lifecycleState = AppLifecycleState.Running;
    private bool _suppressDirty;
    private bool _hasShownSaveFailure;
    private bool _ignoreSaveFailures;
    private int _trayRefreshSuppressionDepth;
    private bool _isRestoringStartupPapers;
    private bool _isRestoringRuntimePaperBatch;
    private bool _isPreparingStartupEdgeCapsules;
    private int _paperSurfaceRestoreGeneration;
    private int _startupShellPrewarmGeneration;
    private bool _sharedNoteRuntimeWarmedUp;
    private long _saveVersion;
    private long _stateRevision;
    private readonly Dictionary<string, int> _visibilityAnimationVersions = new();
    private FullscreenForegroundWindowWatcher? _fullscreenForegroundWindowWatcher;
    private int _fullscreenEventForceGlobalScan;
    private IntPtr _fullscreenAvoidanceWindow;
    private string _fullscreenAvoidanceMonitorDeviceName = "";
    private DateTimeOffset _lastFullscreenGlobalScanAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastFullscreenDebugLogAt = DateTimeOffset.MinValue;
    private bool? _lastFullscreenDebugSuppressState;
    private DisplayMetricsRefreshState _displayMetricsRefreshState;
    private readonly EdgeCapsuleArrangeGate _deepCapsuleArrangeGate = new();
    private PaperWindow? _noteLinkTargetWindow;
    private string? _noteLinkTargetItemId;
    private readonly HashSet<string> _deepCapsuleContextMenuOwners = new(StringComparer.Ordinal);
    // One master pill per docked-capsule queue, keyed by QueueKey(monitorDevice, edge).
    private readonly Dictionary<string, MasterCapsuleWindow> _masterCapsules = new();
    private readonly Dictionary<string, IntPtr> _fullscreenMonitors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FullscreenEdgeStripWindow> _fullscreenEdgeStrips = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fullscreenProximityAwakeQueues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _fullscreenSeamDwellStartedTicks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _fullscreenHoldLastInsideTicks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _queueScrollOffsetsDip = new(StringComparer.Ordinal);
    private readonly HashSet<PaperWindow> _fullscreenTypingWindows = new();
    private bool _pulseFullscreenStripOnNextSync;

    private static Brush TrayPaperBrush => Theme.PaperBrush;
    private static Brush TrayBorderBrush => Theme.PaperBorderBrush;
    private static Brush TrayTextBrush => Theme.TextBrush;
    private static Brush TrayWeakTextBrush => Theme.WeakTextBrush;
    private static Brush TrayHoverBrush => Theme.HoverBrush;
    private static readonly bool EnableFullscreenDebugLog = false;
    private static string FullscreenDebugLogPath => Path.Combine(AppContext.BaseDirectory, "fullscreen-debug.log");

    public AppState State { get; private set; }
    public NoteImageStore ImageStore => _imageStore;
    internal bool IsRunning => _lifecycleState == AppLifecycleState.Running;
    public bool SuppressDeepCapsuleTopmostForContextMenu => _deepCapsuleContextMenuOwners.Count > 0;
    private string EffectiveFullscreenMode => FullscreenTopmostModes.Normalize(State.FullscreenTopmostMode);
    private bool IsConcealFullscreenMode => EffectiveFullscreenMode == FullscreenTopmostModes.Conceal;
    private bool ShouldAvoidFullscreenTopmost => EffectiveFullscreenMode == FullscreenTopmostModes.Avoid;
    internal bool HasAnyFullscreenMonitor => _fullscreenMonitors.Count > 0;
    private bool IsExiting => _lifecycleState != AppLifecycleState.Running;

    internal bool IsMonitorFullscreen(string? monitorDeviceName)
    {
        if (_fullscreenMonitors.Count == 0)
        {
            return false;
        }

        var key = LiveQueueMonitorDeviceName(monitorDeviceName ?? "");
        return _fullscreenMonitors.ContainsKey(key);
    }

    internal bool IsWindowOnFullscreenMonitor(Window? window)
    {
        if (_fullscreenMonitors.Count == 0 || window == null)
        {
            return false;
        }

        return WindowWorkAreaHelper.TryGetMonitorDeviceName(window, out var deviceName) &&
            IsMonitorFullscreen(deviceName);
    }

    internal bool IsRectOnFullscreenMonitor(Rect dipRect)
    {
        if (_fullscreenMonitors.Count == 0 || dipRect.IsEmpty)
        {
            return false;
        }

        return WindowWorkAreaHelper.TryGetMonitorDeviceNameForDipRect(dipRect, out var deviceName) &&
            IsMonitorFullscreen(deviceName);
    }

    internal bool TryGetFullscreenTargetForWindow(
        Window? window,
        out string monitorKey,
        out IntPtr fullscreenHwnd)
    {
        monitorKey = "";
        fullscreenHwnd = IntPtr.Zero;
        if (_fullscreenMonitors.Count == 0 || window == null)
        {
            return false;
        }

        if (!WindowWorkAreaHelper.TryGetMonitorDeviceName(window, out var deviceName))
        {
            return false;
        }

        var key = LiveQueueMonitorDeviceName(deviceName);
        if (!_fullscreenMonitors.TryGetValue(key, out fullscreenHwnd) || fullscreenHwnd == IntPtr.Zero)
        {
            return false;
        }

        monitorKey = key;
        return true;
    }

    internal bool ShouldGuardWindowActivationForFullscreen(Window? window)
    {
        return State.FullscreenTaskbarGuard && IsWindowOnFullscreenMonitor(window);
    }

    internal bool IsFullscreenTypingWindow(PaperWindow window) =>
        _fullscreenTypingWindows.Contains(window);

    internal void EnterFullscreenTypingSession(PaperWindow window)
    {
        if (IsExiting || window.IsClosed)
        {
            return;
        }

        WindowNative.SetNoActivateStyle(window, noActivate: false);
        if (!window.IsVisible || !State.FullscreenTaskbarGuard)
        {
            return;
        }

        if (!TryGetFullscreenTargetForWindow(window, out var monitorKey, out var fullscreenHwnd))
        {
            return;
        }

        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        _fullscreenTypingWindows.Add(window);
        FullscreenTaskbarGuard.Acquire(handle, monitorKey, fullscreenHwnd);
    }

    internal void ExitFullscreenTypingSession(PaperWindow window)
    {
        var removed = _fullscreenTypingWindows.Remove(window);
        var handle = window.IsClosed
            ? IntPtr.Zero
            : new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            FullscreenTaskbarGuard.Release(handle);
        }
        else if (removed && _fullscreenTypingWindows.Count == 0)
        {
            FullscreenTaskbarGuard.ReleaseAll();
        }

        if (!window.IsClosed)
        {
            window.SyncFullscreenActivationPolicy();
        }
    }

    internal IntPtr FullscreenAvoidanceWindowFor(Window? window)
    {
        if (_fullscreenAvoidanceWindow == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        return WindowWorkAreaHelper.TryGetMonitorDeviceName(window, out var monitorDeviceName)
            ? FullscreenAvoidanceWindowForMonitor(monitorDeviceName)
            : _fullscreenAvoidanceWindow;
    }

    internal IntPtr FullscreenAvoidanceWindowForQueue(string? queueMonitorDeviceName)
    {
        if (_fullscreenAvoidanceWindow == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        return WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(queueMonitorDeviceName, out var geometry)
            ? FullscreenAvoidanceWindowForMonitor(geometry.DeviceName)
            : _fullscreenAvoidanceWindow;
    }

    private IntPtr FullscreenAvoidanceWindowForMonitor(string? monitorDeviceName)
    {
        if (_fullscreenAvoidanceWindow == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        // If either monitor cannot be resolved, retain the previous safe behavior and yield
        // globally. Normal connected-monitor paths always compare concrete device names.
        if (string.IsNullOrEmpty(_fullscreenAvoidanceMonitorDeviceName) ||
            string.IsNullOrEmpty(monitorDeviceName))
        {
            return _fullscreenAvoidanceWindow;
        }

        return string.Equals(
                monitorDeviceName,
                _fullscreenAvoidanceMonitorDeviceName,
                StringComparison.OrdinalIgnoreCase)
            ? _fullscreenAvoidanceWindow
            : IntPtr.Zero;
    }

    public AppController()
    {
        Current = this;
        FullscreenTaskbarGuard.RecoverIfLeftActive();
        State = _store.Load();
        Theme.Invalidate();
        RefreshApplicationThemeResources();
        _imageStore.AutoCompressLargeImages = State.AutoCompressLargeImages;
        _imageStore.Load();
        var strippedInternalImageMarkers = StripInternalImageRenderMarkersFromState();
        var protectedImageIdsForReuse = TryCollectUnprotectedImages();
        // Only rebuild free numbers when the same protection scan that gates GC succeeded.
        // A failed scan leaves reuse disabled so missing-but-referenced ids are never reissued.
        _imageStore.PrepareReusableImageNumbers(protectedImageIdsForReuse);
        NormalizePaperSystemVisibilitySettings();
        AppTypography.Configure(
            State.UiFontPreset,
            State.Zoom,
            State.CustomFontEnhancedBold,
            State.TextRenderingProfile);
        NoteTypography.Configure(State.NoteTextSize, State.NoteTextBold);
        ToolTipPreferences.Register(() => State.EnableToolTips);

        // Idle debounce: save ~1s after the last change.
        // Force cap: while edits keep resetting the idle timer, still flush at least every 10s.
        _saveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveNow();
        };
        _forceSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(10)
        };
        _forceSaveTimer.Tick += (_, _) =>
        {
            _forceSaveTimer.Stop();
            SaveNow();
        };

        if (strippedInternalImageMarkers)
        {
            MarkDirty();
        }

        _topmostRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(750)
        };
        _topmostRefreshTimer.Tick += (_, _) => RefreshTopmostForForegroundWindow();

        _fullscreenEventDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        _fullscreenEventDebounceTimer.Tick += (_, _) =>
        {
            _fullscreenEventDebounceTimer.Stop();
            if (!IsExiting)
            {
                var forceGlobalScan = Interlocked.Exchange(ref _fullscreenEventForceGlobalScan, 0) != 0;
                RefreshTopmostForForegroundWindow(forceGlobalScan);
            }
        };

        _fullscreenProximityTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        _fullscreenProximityTimer.Tick += (_, _) =>
        {
            if (IsExiting || _fullscreenMonitors.Count == 0 || !IsConcealFullscreenMode)
            {
                _fullscreenProximityTimer.Stop();
                return;
            }

            UpdateFullscreenProximityState(animate: AnimationHelper.IsEnabled, pulseStripArrival: false);
        };

        _displayMetricsRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _displayMetricsRefreshTimer.Tick += (_, _) =>
        {
            _displayMetricsRefreshTimer.Stop();
            RefreshAfterDisplayMetricsChanged();
        };

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    private bool StripInternalImageRenderMarkersFromState()
    {
        var changed = false;
        foreach (var paper in State.Papers)
        {
            if (paper.Type != PaperTypes.Note || string.IsNullOrEmpty(paper.Content))
            {
                continue;
            }

            var cleaned = MarkdownImageReferences.StripRenderMarkers(paper.Content);
            if (!string.Equals(cleaned, paper.Content, StringComparison.Ordinal))
            {
                paper.Content = cleaned;
                changed = true;
            }
        }

        return changed;
    }

    public async Task StartAsync(
        bool createDefaultPaper = true,
        StartupCommandKind initialVisibilityCommand = StartupCommandKind.None)
    {
        if (IsExiting) return;

        // Do not publish tray/hotkey entry points until display enumeration settles: their
        // show-all path performs off-screen rescue and would otherwise overwrite saved positions.
        var startupRestoreGeneration = _paperSurfaceRestoreGeneration;
        await WaitForStartupDisplayTopologyAsync();
        if (IsExiting || startupRestoreGeneration != _paperSurfaceRestoreGeneration) return;

        CreateTrayIcon();
        InitializeGlobalHotkeys();
        _ = Task.Run(PaperWindow.CleanupOldScriptCapsuleTempFiles);
        _ = Application.Current.Dispatcher.BeginInvoke(
            () =>
            {
                if (!IsExiting)
                {
                    PaperWindow.EnsurePersistentScriptProcessForSettings(State);
                }
            },
            DispatcherPriority.SystemIdle);
        RefreshFullscreenAvoidanceRuntime();

        if (State.Papers.Count == 0)
        {
            if (createDefaultPaper)
            {
                var showDefaultPaper = initialVisibilityCommand is not
                    (StartupCommandKind.Hide or StartupCommandKind.Toggle);
                CreatePaper(PaperTypes.Todo, show: showDefaultPaper);
                if (!showDefaultPaper)
                {
                    ArrangeDeepCapsules();
                }
                SaveNow();
            }
            return;
        }

        ApplyInitialStartupVisibility(initialVisibilityCommand);
        var rescuedPapers = EnsurePapersOnScreen();

        // Respect persisted IsVisible: hide closes the paper surface, delete removes it.
        // Tray/show-all (and second-instance show) still restore everything intentionally.
        var papersToRestore = State.Papers.Where(paper => paper.IsVisible).ToList();
        await RestorePaperSurfacesAsync(papersToRestore);

        if (rescuedPapers)
        {
            SaveNow();
        }

        StartCrossSyncIfEnabled();
    }

    private async Task RestorePaperSurfacesAsync(IReadOnlyList<PaperData> papersToRestore)
    {
        if (IsExiting)
        {
            return;
        }

        var restoreGeneration = ++_paperSurfaceRestoreGeneration;
        var activationPaper = papersToRestore.LastOrDefault(paper =>
            !(State.UseCapsuleMode && State.UseDeepCapsuleMode && paper.IsCollapsed && CanPaperDisplayAsCapsule(paper)));
        var edgeCapsulesToPrepare = papersToRestore
            .Where(ShouldPrepareStartupEdgeCapsule)
            .ToList();
        _isPreparingStartupEdgeCapsules = edgeCapsulesToPrepare.Count > 0;

        if (edgeCapsulesToPrepare.Count > 0)
        {
            var wasSuppressingDirty = _suppressDirty;
            var wasRestoringPapers = _isRestoringStartupPapers;
            _suppressDirty = true;
            _trayRefreshSuppressionDepth++;
            _isRestoringStartupPapers = true;
            try
            {
                foreach (var paper in edgeCapsulesToPrepare)
                {
                    GetOrCreatePaperWindow(paper, deferShellConstruction: true);
                }

                ArrangeDeepCapsules(
                    animate: State.EnableAnimations,
                    flushInitialPresentations: true);
            }
            finally
            {
                _isRestoringStartupPapers = wasRestoringPapers;
                _trayRefreshSuppressionDepth--;
                _suppressDirty = wasSuppressingDirty;
            }

            RefreshTrayMenu();

            // The continuation runs below Render/Loaded so edge hosts reach the compositor
            // before full paper shells begin their sequential construction.
            await Application.Current.Dispatcher.InvokeAsync(
                static () => { },
                DispatcherPriority.ApplicationIdle);
            if (restoreGeneration != _paperSurfaceRestoreGeneration)
            {
                return;
            }
            if (IsExiting)
            {
                _isPreparingStartupEdgeCapsules = false;
                return;
            }
        }

        var hasNonEdgePapersToShow = papersToRestore.Any(paper =>
            !(paper.IsCollapsed &&
              ShouldPrepareStartupEdgeCapsule(paper) &&
              _windows.TryGetValue(paper.Id, out var existingCapsuleWindow) &&
              existingCapsuleWindow.IsDeepCapsulePlaced));

        if (!hasNonEdgePapersToShow && edgeCapsulesToPrepare.Count > 0)
        {
            _isPreparingStartupEdgeCapsules = false;
            ScheduleSharedNoteRuntimeWarmup(papersToRestore);
            return;
        }

        var wasSuppressingDirtyForShow = _suppressDirty;
        var wasRestoringPapersForShow = _isRestoringStartupPapers;
        _suppressDirty = true;
        _trayRefreshSuppressionDepth++;
        _isRestoringStartupPapers = true;
        try
        {
            var showedAdditionalPapers = false;
            foreach (var paper in papersToRestore)
            {
                if (!paper.IsVisible || !State.Papers.Contains(paper))
                {
                    continue;
                }

                if (paper.IsCollapsed &&
                    ShouldPrepareStartupEdgeCapsule(paper) &&
                    _windows.TryGetValue(paper.Id, out var capsuleWindow) &&
                    capsuleWindow.IsDeepCapsulePlaced)
                {
                    continue;
                }

                ShowPaper(paper, activate: ReferenceEquals(paper, activationPaper));
                showedAdditionalPapers = true;
            }

            _isPreparingStartupEdgeCapsules = false;
            if (showedAdditionalPapers || edgeCapsulesToPrepare.Count == 0)
            {
                ArrangeDeepCapsules(
                    animate: State.EnableAnimations,
                    flushInitialPresentations: true);
            }
        }
        finally
        {
            _isPreparingStartupEdgeCapsules = false;
            _isRestoringStartupPapers = wasRestoringPapersForShow;
            _trayRefreshSuppressionDepth--;
            _suppressDirty = wasSuppressingDirtyForShow;
        }

        RefreshTrayMenu();
        ScheduleSharedNoteRuntimeWarmup(papersToRestore);
    }

    private void ApplyInitialStartupVisibility(StartupCommandKind command)
    {
        bool? isVisible = command switch
        {
            StartupCommandKind.Hide => false,
            StartupCommandKind.Toggle => !State.Papers.Any(paper => paper.IsVisible),
            _ => null
        };
        if (!isVisible.HasValue)
        {
            return;
        }

        foreach (var paper in State.Papers)
        {
            paper.IsVisible = isVisible.Value;
        }
        MarkDirty();
    }

    private bool ShouldPrepareStartupEdgeCapsule(PaperData paper)
    {
        return State.UseCapsuleMode &&
            State.UseDeepCapsuleMode &&
            paper.IsVisible &&
            CanPaperDisplayAsCapsule(paper) &&
            (paper.IsCollapsed || State.ShowDeepCapsuleWhileExpanded);
    }

    private void ScheduleSharedNoteRuntimeWarmup(IEnumerable<PaperData> papers)
    {
        if (_sharedNoteRuntimeWarmedUp)
        {
            return;
        }

        var hasUnbuiltNote = false;
        foreach (var paper in papers)
        {
            if (paper.Type == PaperTypes.Note &&
                _windows.TryGetValue(paper.Id, out var window) &&
                !window.IsClosed &&
                !window.IsShellBuilt)
            {
                hasUnbuiltNote = true;
                break;
            }
        }

        if (!hasUnbuiltNote)
        {
            return;
        }

        var generation = ++_startupShellPrewarmGeneration;
        Application.Current.Dispatcher.BeginInvoke(
            (Action)(() =>
            {
                if (generation != _startupShellPrewarmGeneration ||
                    IsExiting ||
                    _sharedNoteRuntimeWarmedUp)
                {
                    return;
                }

                _sharedNoteRuntimeWarmedUp = true;
                try
                {
                    // Warm up shared AvalonEdit & MarkdownTextBox static metadata once without
                    // instantiating N full editor windows for collapsed capsules that stay closed.
                    System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
                        typeof(ICSharpCode.AvalonEdit.TextEditor).TypeHandle);
                    System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
                        typeof(MarkdownTextBox).TypeHandle);
                }
                catch
                {
                    // Warmup is best-effort only.
                }
            }),
            DispatcherPriority.ApplicationIdle);
    }

    public const int MaxPaperCount = 200;

    public PaperData? CreatePaper(string type, bool show = true, PaperData? sourcePaper = null)
    {
        if (IsExiting)
        {
            return null;
        }

        if (State.Papers.Count >= MaxPaperCount)
        {
            ShowPaperLimitDialog();
            return null;
        }

        (string DeviceName, Rect WorkArea)? cursorMonitor = null;
        if (sourcePaper == null && WindowNative.TryGetCursorScreenPosition(out var cursorPosition))
        {
            cursorMonitor = WindowWorkAreaHelper.MonitorAtDeviceScreenPoint(cursorPosition);
        }

        var offset = State.Papers.Count * 24;
        double newX = 140 + offset;
        double newY = 140 + offset;

        if (sourcePaper != null)
        {
            var sourceX = sourcePaper.X;
            var sourceY = sourcePaper.Y;
            if (_windows.TryGetValue(sourcePaper.Id, out var sourceWindow) &&
                sourceWindow.IsVisible &&
                !sourcePaper.IsCollapsed &&
                !double.IsNaN(sourceWindow.Left) &&
                !double.IsNaN(sourceWindow.Top))
            {
                sourceX = sourceWindow.Left;
                sourceY = sourceWindow.Top;
            }

            newX = sourceX + 30;
            newY = sourceY + 30;
        }
        else if (cursorMonitor is { } cursorTarget)
        {
            // Provisional; refined to cursor-centered placement after size is known.
            newX = cursorTarget.WorkArea.Left + 40;
            newY = cursorTarget.WorkArea.Top + 40;
        }

        var paperType = type == PaperTypes.Note ? PaperTypes.Note : PaperTypes.Todo;
        var paper = new PaperData
        {
            Type = paperType,
            Title = PaperTitles.DefaultTitle(paperType, NextTitleNumber(paperType)),
            X = newX,
            Y = newY,
            Width = type == PaperTypes.Note ? PaperLayoutDefaults.NoteDefaultWidth : PaperLayoutDefaults.TodoDefaultWidth,
            Height = type == PaperTypes.Note ? PaperLayoutDefaults.NoteDefaultHeight : PaperLayoutDefaults.TodoDefaultHeight,
            IsVisible = show,
            AlwaysOnTop = sourcePaper?.AlwaysOnTop ?? false
        };
        InitializeNewPaperCapsuleQueue(paper, sourcePaper, cursorMonitor?.DeviceName);

        if (cursorMonitor is { } targetMonitor)
        {
            paper.Width = ClampPaperDimension(
                paper.Width,
                paper.Type == PaperTypes.Note ? PaperLayoutDefaults.NoteDefaultWidth : PaperLayoutDefaults.TodoDefaultWidth,
                PaperLayoutDefaults.MinWidth,
                Math.Max(PaperLayoutDefaults.MinWidth, targetMonitor.WorkArea.Width - 80));
            paper.Height = ClampPaperDimension(
                paper.Height,
                paper.Type == PaperTypes.Note ? PaperLayoutDefaults.NoteDefaultHeight : PaperLayoutDefaults.TodoDefaultHeight,
                PaperLayoutDefaults.MinHeight,
                Math.Max(PaperLayoutDefaults.MinHeight, targetMonitor.WorkArea.Height - 80));
            if (sourcePaper == null &&
                TryCreateCursorPaperPlacement(paper.Width, paper.Height, out var cursorLeft, out var cursorTop))
            {
                paper.X = cursorLeft;
                paper.Y = cursorTop;
            }
            else
            {
                PlacePaperInWorkArea(paper, targetMonitor.WorkArea, State.Papers.Count);
            }
        }
        else
        {
            RescuePaperIfOffScreen(paper, State.Papers.Count);
        }
        ClampNewPaperAwayFromDeepCapsuleStrip(paper);
        var placementArea = cursorMonitor is { } target
            ? target.WorkArea
            : WorkAreaForPaper(paper);
        NudgeNewPaperAwayFromExistingPapers(paper, placementArea);

        if (paper.Type == PaperTypes.Todo)
        {
            paper.Items.Add(new PaperItem
            {
                Text = "",
                Done = false,
                Order = 0
            });
        }

        State.Papers.Add(paper);

        if (show)
        {
            _trayRefreshSuppressionDepth++;
            try
            {
                ShowPaper(paper);
                if (sourcePaper != null && _windows.TryGetValue(paper.Id, out var window))
                {
                    ForceWindowToFront(window);
                }
            }
            finally
            {
                _trayRefreshSuppressionDepth--;
            }
        }

        RefreshTrayMenu();
        MarkDirty();
        return paper;
    }

    private void InitializeNewPaperCapsuleQueue(
        PaperData paper,
        PaperData? sourcePaper,
        string? cursorMonitorDeviceName)
    {
        paper.CapsuleSide = string.IsNullOrWhiteSpace(sourcePaper?.CapsuleSide)
            ? DeepCapsuleSides.Normalize(State.DeepCapsuleSide)
            : DeepCapsuleSides.Normalize(sourcePaper.CapsuleSide);

        var monitor = sourcePaper != null
            ? sourcePaper.CapsuleMonitorDeviceName ?? ""
            : !string.IsNullOrWhiteSpace(cursorMonitorDeviceName)
                ? cursorMonitorDeviceName
                : State.DeepCapsuleMonitorDeviceName ?? "";
        paper.CapsuleMonitorDeviceName = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(monitor);
    }

    private void ClampNewPaperAwayFromDeepCapsuleStrip(PaperData paper)
    {
        if (!paper.IsVisible ||
            !State.UseCapsuleMode ||
            !State.UseDeepCapsuleMode ||
            !State.ShowDeepCapsuleWhileExpanded ||
            !CanPaperDisplayAsCapsule(paper))
        {
            return;
        }

        var area = EdgeCapsuleLayout.WorkAreaForQueue(paper.CapsuleMonitorDeviceName);
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        const double margin = 8;
        var width = Math.Max(paper.Width, PaperLayoutDefaults.MinWidth);
        var height = Math.Max(paper.Height, PaperLayoutDefaults.MinHeight);
        var minX = area.Left + margin;
        var maxX = Math.Max(minX, area.Right - width - margin);
        ApplyNewPaperCapsuleStripBounds(paper, area, width, ref minX, ref maxX);

        var minY = area.Top + margin;
        var maxY = Math.Max(minY, area.Bottom - height - margin);
        paper.X = Math.Round(Math.Clamp(paper.X, minX, maxX));
        paper.Y = Math.Round(Math.Clamp(paper.Y, minY, maxY));
    }

    private void ApplyNewPaperCapsuleStripBounds(
        PaperData paper,
        Rect area,
        double width,
        ref double minX,
        ref double maxX)
    {
        if (!paper.IsVisible ||
            !State.UseCapsuleMode ||
            !State.UseDeepCapsuleMode ||
            !State.ShowDeepCapsuleWhileExpanded ||
            !CanPaperDisplayAsCapsule(paper))
        {
            return;
        }

        var edgeInset = Math.Min(
            Math.Max(
                EdgeCapsuleLayout.ExpandedEdgeInset,
                Math.Max(
                    VisibleDeepCapsuleRestingWidthForQueue(paper) + EdgeCapsuleLayout.Gap,
                    PaperLayoutDefaults.CapsuleWidth + EdgeCapsuleLayout.Gap)),
            Math.Max(0, area.Width - width));
        if (paper.CapsuleSide == DeepCapsuleSides.Left)
        {
            minX = Math.Min(maxX, Math.Max(minX, area.Left + edgeInset));
        }
        else
        {
            maxX = Math.Max(minX, Math.Min(maxX, area.Right - width - edgeInset));
        }
    }

    private int NextTitleNumber(string paperType)
    {
        var normalizedType = paperType == PaperTypes.Note ? PaperTypes.Note : PaperTypes.Todo;
        var prefix = PaperTitles.DefaultTitlePrefix(normalizedType);
        var usedNumbers = new HashSet<int>();

        foreach (var paper in State.Papers.Where(p => p.Type == normalizedType))
        {
            var title = PaperTitles.CleanCustomTitle(paper.Title);
            if (title.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(title[prefix.Length..], out var number) &&
                number > 0)
            {
                usedNumbers.Add(number);
            }
        }

        var next = 1;
        while (usedNumbers.Contains(next))
        {
            next++;
        }

        return next;
    }

    public int TitleNumberFor(PaperData paper)
    {
        var normalizedType = paper.Type == PaperTypes.Note ? PaperTypes.Note : PaperTypes.Todo;
        var number = 1;
        foreach (var existing in State.Papers)
        {
            if (existing.Type != normalizedType)
            {
                continue;
            }

            if (existing.Id == paper.Id)
            {
                return number;
            }

            number++;
        }

        return Math.Max(1, number);
    }

    public string PaperTitleText(PaperData paper)
    {
        return PaperTitles.EffectiveTitle(paper, TitleNumberFor(paper));
    }

    public string PaperCapsuleTitle(PaperData paper)
    {
        return PaperTitles.CapsuleText(paper, TitleNumberFor(paper));
    }

    public string PaperTooltipText(PaperData paper)
    {
        var title = PaperTitleText(paper);
        var tag = PaperTitles.CleanTag(paper.Tag);
        return string.IsNullOrEmpty(tag) ? title : $"[{tag}] {title}";
    }

    public void SetPaperTag(PaperData paper, string? tag)
    {
        var cleaned = PaperTitles.CleanTag(tag);
        var addedToLibrary = false;
        if (!string.IsNullOrEmpty(cleaned) &&
            !State.SavedPaperTags.Contains(cleaned, StringComparer.Ordinal))
        {
            State.SavedPaperTags.Add(cleaned);
            State.SavedPaperTagsInitialized = true;
            addedToLibrary = true;
        }

        var paperChanged = !string.Equals(paper.Tag, cleaned, StringComparison.Ordinal);
        if (!paperChanged && !addedToLibrary)
        {
            return;
        }

        paper.Tag = cleaned;
        if (_windows.TryGetValue(paper.Id, out var window))
        {
            window.RefreshPaperTitle();
        }
        if (addedToLibrary)
        {
            RefreshAllPaperContextMenus();
        }
        RefreshTrayMenu();
        MarkDirty();
    }

    public bool AddSavedPaperTag(string? tag, PaperData? applyToPaper = null)
    {
        var cleaned = PaperTitles.CleanTag(tag);
        if (string.IsNullOrEmpty(cleaned))
        {
            return false;
        }

        var added = false;
        if (!State.SavedPaperTags.Contains(cleaned, StringComparer.Ordinal))
        {
            State.SavedPaperTags.Add(cleaned);
            State.SavedPaperTagsInitialized = true;
            added = true;
        }

        if (applyToPaper != null)
        {
            SetPaperTag(applyToPaper, cleaned);
            if (added)
            {
                RefreshAllPaperContextMenus();
            }
            return true;
        }

        if (added)
        {
            RefreshAllPaperContextMenus();
            MarkDirty();
        }
        return true;
    }

    public bool RemoveSavedPaperTag(string? tag)
    {
        var cleaned = PaperTitles.CleanTag(tag);
        if (string.IsNullOrEmpty(cleaned))
        {
            return false;
        }

        var removed = State.SavedPaperTags.RemoveAll(
            existing => string.Equals(existing, cleaned, StringComparison.Ordinal)) > 0;
        State.SavedPaperTagsInitialized = true;

        var anyPaperCleared = false;
        foreach (var paper in State.Papers)
        {
            if (string.Equals(paper.Tag, cleaned, StringComparison.Ordinal))
            {
                paper.Tag = "";
                anyPaperCleared = true;
                if (_windows.TryGetValue(paper.Id, out var window))
                {
                    window.RefreshPaperTitle();
                }
            }
        }

        if (!removed && !anyPaperCleared)
        {
            return false;
        }

        RefreshAllPaperContextMenus();
        RefreshTrayMenu();
        MarkDirty();
        return true;
    }

    private void RefreshAllPaperContextMenus()
    {
        foreach (var window in _windows.Values)
        {
            window.RefreshTagMenusFromController();
        }
    }

    public void UpdatePaperTitle(PaperData paper, string title)
    {
        var cleaned = PaperTitles.CleanCustomTitle(title, State.MaxTitleLength);
        if (paper.Title == cleaned)
        {
            return;
        }

        paper.Title = cleaned;
        if (_windows.TryGetValue(paper.Id, out var window))
        {
            window.RefreshPaperTitle();
        }
        RefreshTodoRowsForLinkedNote(paper.Id);
        RefreshTrayMenu();
        MarkDirty();
    }

    public void SetPaperTextZoom(PaperData paper, double zoom)
    {
        if (paper.Type != PaperTypes.Note)
        {
            return;
        }

        var normalized = Math.Round(Math.Clamp(zoom, 0.5, 1.5), 1);
        if (Math.Abs(paper.TextZoom - normalized) < 0.001)
        {
            return;
        }

        paper.TextZoom = normalized;
        if (_windows.TryGetValue(paper.Id, out var window))
        {
            window.UpdateTextZoom();
        }
        MarkDirty();
    }

    public void TogglePaperVisibility(PaperData paper)
    {
        if (IsPaperShown(paper))
        {
            HidePaper(paper);
        }
        else
        {
            ShowPaper(paper);
        }
    }

    public bool IsExistingNote(string? noteId)
    {
        return FindLinkedPaper(noteId) != null;
    }

    public bool TryGetLinkedNoteTitle(string? noteId, out string title)
    {
        var note = FindLinkedPaper(noteId);
        if (note == null)
        {
            title = "";
            return false;
        }

        title = PaperTitleText(note);
        return true;
    }

    public bool IsLinkedNoteShown(string? noteId)
    {
        var note = FindLinkedPaper(noteId);
        return note != null &&
            _windows.TryGetValue(note.Id, out var window) &&
            note.IsVisible &&
            window.HasExpandedPaperSurface;
    }

    public bool ShouldRunLinkedScriptCapsule(string? noteId)
    {
        return State.EnableTodoNoteLinks &&
            State.RunLinkedScriptCapsulesOnClick &&
            IsLinkedScriptCapsule(noteId);
    }

    private bool IsLinkedScriptCapsule(string? noteId)
    {
        var note = FindLinkedPaper(noteId);
        return note != null && IsCurrentScriptCapsule(note);
    }

    public bool RunLinkedScriptCapsule(string? noteId)
    {
        var note = FindLinkedPaper(noteId);
        if (note == null || !IsCurrentScriptCapsule(note))
        {
            return false;
        }

        var window = GetOrCreatePaperWindow(note);
        return window.TryRunScriptCapsule();
    }

    private bool IsCurrentScriptCapsule(PaperData note)
    {
        return _windows.TryGetValue(note.Id, out var window)
            ? window.IsCurrentScriptCapsule()
            : PaperWindow.IsScriptCapsuleContent(note.Content);
    }

    public void RefreshTodoRowsForLinkedNote(string? noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId))
        {
            return;
        }

        foreach (var window in _windows.Values)
        {
            window.RefreshLinkedNoteRows(noteId);
        }
    }

    public bool IsNoteLinkedToAnyTodo(PaperData paper)
    {
        if (paper.Type is not (PaperTypes.Note or PaperTypes.Todo))
        {
            return false;
        }

        var noteId = paper.Id;
        foreach (var sourcePaper in State.Papers)
        {
            if (sourcePaper.Type != PaperTypes.Todo)
            {
                continue;
            }

            foreach (var item in sourcePaper.Items)
            {
                if (string.Equals(item.LinkedNoteId, noteId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool CanPaperDisplayAsCapsule(PaperData paper)
    {
        if (!State.UseCapsuleMode)
        {
            return false;
        }

        return !(State.EnableTodoNoteLinks &&
            State.HideLinkedNotesFromCapsules &&
            IsNoteLinkedToAnyTodo(paper));
    }

    public void OpenLinkedNote(
        string? noteId,
        Window? anchorWindow = null,
        bool toggleIfExcludedFromCapsules = false)
    {
        var note = FindLinkedPaper(noteId);
        if (note == null)
        {
            return;
        }

        if (_windows.TryGetValue(note.Id, out var window))
        {
            if (IsLinkedNoteShown(note.Id))
            {
                // Only an explicit linked-button click toggles excluded papers. Context-menu
                // Open and other programmatic callers must remain open/bring-to-front actions.
                if (toggleIfExcludedFromCapsules && State.CollapseExpandedDeepCapsuleOnClick &&
                    State.EnableTodoNoteLinks && State.HideLinkedNotesFromCapsules &&
                    IsNoteLinkedToAnyTodo(note))
                {
                    HidePaper(note);
                    return;
                }
                if (State.CollapseExpandedDeepCapsuleOnClick && window.TryHandleLinkedNoteRepeatedOpenAsDeepCapsuleToggle())
                {
                    RefreshTodoRowsForLinkedNote(note.Id);
                    RefreshTrayMenu();
                    MarkDirty();
                    return;
                }

                BringPaperToFront(note);
                RefreshTodoRowsForLinkedNote(note.Id);
                return;
            }

            note.IsVisible = true;
            RescuePaperIfOffScreen(note, State.Papers.IndexOf(note));
            window.CancelPendingVisibilityTransitions();
            // Resolve the final origin before Show()/shell visibility can expose the old capsule HWND.
            var programmaticOrigin = PlaceLinkedNoteBesideAnchor(note, window, anchorWindow);

            if (note.IsCollapsed)
            {
                window.ExpandForProgrammaticOpen(programmaticOrigin);
            }
            else if (!window.HasVisibleSurface)
            {
                RestoreExistingPaperWindowSurface(note, window);
            }

            ForceWindowToFront(window);
            RefreshTodoRowsForLinkedNote(note.Id);
            RefreshTrayMenu();
            MarkDirty();
            return;
        }

        SetPaperCollapsedRuntime(note, collapsed: false, animate: false, saveGeometry: false);
        PlaceLinkedNoteBesideAnchor(note, null, anchorWindow);
        ShowPaper(note);
        if (_windows.TryGetValue(note.Id, out window))
        {
            ForceWindowToFront(window);
        }
        RefreshTodoRowsForLinkedNote(note.Id);
    }

    public void BeginNoteLinkDrag(PaperData sourceNote)
    {
        if (!State.EnableTodoNoteLinks ||
            sourceNote.Type is not (PaperTypes.Note or PaperTypes.Todo))
        {
            return;
        }

        ClearNoteLinkDropTarget();
    }

    public void UpdateNoteLinkDrag(PaperData sourceNote, Point screenPoint)
    {
        if (!State.EnableTodoNoteLinks ||
            sourceNote.Type is not (PaperTypes.Note or PaperTypes.Todo))
        {
            ClearNoteLinkDropTarget();
            return;
        }

        PaperWindow? targetWindow = null;
        string? targetItemId = null;

        foreach (var (paperId, window) in _windows)
        {
            if (string.Equals(paperId, sourceNote.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (window.TryHitTodoRow(screenPoint, out var itemId))
            {
                targetWindow = window;
                targetItemId = itemId;
            }
        }

        if (ReferenceEquals(_noteLinkTargetWindow, targetWindow) &&
            string.Equals(_noteLinkTargetItemId, targetItemId, StringComparison.Ordinal))
        {
            return;
        }

        ClearNoteLinkDropTarget();

        if (targetWindow != null && !string.IsNullOrWhiteSpace(targetItemId))
        {
            _noteLinkTargetWindow = targetWindow;
            _noteLinkTargetItemId = targetItemId;
            targetWindow.SetNoteLinkDropTarget(targetItemId);
        }
    }

    public void EndNoteLinkDrag(PaperData sourceNote, bool commit)
    {
        if (State.EnableTodoNoteLinks &&
            sourceNote.Type is PaperTypes.Note or PaperTypes.Todo &&
            commit &&
            _noteLinkTargetWindow != null &&
            !string.IsNullOrWhiteSpace(_noteLinkTargetItemId))
        {
            _noteLinkTargetWindow.LinkNoteToTodo(_noteLinkTargetItemId, sourceNote.Id);
        }

        ClearNoteLinkDropTarget();
    }

    private static PaperWindow.ProgrammaticPaperExpansionOrigin? PlaceLinkedNoteBesideAnchor(
        PaperData note,
        Window? noteWindow,
        Window? anchorWindow)
    {
        if (anchorWindow == null || double.IsNaN(anchorWindow.Left) || double.IsNaN(anchorWindow.Top))
        {
            return null;
        }

        const double gap = 10;
        const double margin = 8;
        var area = WindowWorkAreaHelper.WorkAreaFor(anchorWindow);

        var noteWidth = Math.Max(
            Math.Max(noteWindow is { ActualWidth: > 1 } ? noteWindow.ActualWidth : 0, note.Width),
            PaperLayoutDefaults.MinWidth);
        var noteHeight = Math.Max(
            Math.Max(noteWindow is { ActualHeight: > 1 } ? noteWindow.ActualHeight : 0, note.Height),
            PaperLayoutDefaults.MinHeight);

        noteWidth = Math.Min(noteWidth, Math.Max(PaperLayoutDefaults.MinWidth, area.Width - (margin * 2)));
        noteHeight = Math.Min(noteHeight, Math.Max(PaperLayoutDefaults.MinHeight, area.Height - (margin * 2)));

        var anchorWidth = anchorWindow.ActualWidth > 1 ? anchorWindow.ActualWidth : anchorWindow.Width;
        if (double.IsNaN(anchorWidth) || double.IsInfinity(anchorWidth) || anchorWidth <= 1)
        {
            anchorWidth = PaperLayoutDefaults.TodoDefaultWidth;
        }

        var rightX = anchorWindow.Left + anchorWidth + gap;
        var leftX = anchorWindow.Left - noteWidth - gap;
        var minX = area.Left + margin;
        var maxX = Math.Max(minX, area.Right - noteWidth - margin);

        var targetX = rightX <= maxX
            ? rightX
            : leftX >= minX
                ? leftX
                : Math.Clamp(rightX, minX, maxX);

        var minY = area.Top + margin;
        var maxY = Math.Max(minY, area.Bottom - noteHeight - margin);
        var targetY = Math.Clamp(anchorWindow.Top, minY, maxY);

        note.X = Math.Round(targetX);
        note.Y = Math.Round(targetY);

        if (noteWindow != null)
        {
            noteWindow.Left = note.X;
            noteWindow.Top = note.Y;
        }

        return new PaperWindow.ProgrammaticPaperExpansionOrigin(note.X, note.Y);
    }

    private void ClearNoteLinkDropTarget()
    {
        _noteLinkTargetWindow?.SetNoteLinkDropTarget(null);
        _noteLinkTargetWindow = null;
        _noteLinkTargetItemId = null;
    }

    private PaperData? FindLinkedPaper(string? paperId)
    {
        if (string.IsNullOrWhiteSpace(paperId))
        {
            return null;
        }

        return State.Papers.FirstOrDefault(paper =>
            string.Equals(paper.Id, paperId, StringComparison.Ordinal) &&
            paper.Type is PaperTypes.Note or PaperTypes.Todo);
    }

    private PaperData? FindNote(string? noteId)
    {
        if (string.IsNullOrWhiteSpace(noteId))
        {
            return null;
        }

        return State.Papers.FirstOrDefault(p => p.Id == noteId && p.Type == PaperTypes.Note);
    }

    public void ExecuteStartupCommand(StartupCommand command)
    {
        if (IsExiting)
        {
            return;
        }

        if (command.Kind is StartupCommandKind.Show or
            StartupCommandKind.Toggle or
            StartupCommandKind.NewTodo or
            StartupCommandKind.NewNote)
        {
            // Startup and secondary-instance commands arrive before PaperTodo intentionally takes focus.
            // Refresh here so a recent desktop/taskbar switch cannot leave stale fullscreen avoidance.
            RefreshTopmostForForegroundWindow(forceGlobalScan: true);
        }

        switch (command.Kind)
        {
            case StartupCommandKind.Show:
                ShowAllPapers();
                break;
            case StartupCommandKind.Hide:
                HideAllPapers();
                break;
            case StartupCommandKind.Toggle:
                if (State.Papers.Any(IsPaperShown))
                {
                    HideAllPapers();
                }
                else
                {
                    ShowAllPapers();
                }
                break;
            case StartupCommandKind.NewTodo:
                CreatePaper(PaperTypes.Todo, show: true);
                break;
            case StartupCommandKind.NewNote:
                CreatePaper(PaperTypes.Note, show: true);
                break;
            case StartupCommandKind.Settings:
                ShowSettingsWindow(SettingsPage.General);
                break;
            case StartupCommandKind.SettingsVisual:
                ShowSettingsWindow(SettingsPage.Visual);
                break;
            case StartupCommandKind.Exit:
                Exit();
                break;
        }
    }

    private int NextVisibilityAnimationVersion(string paperId)
    {
        _visibilityAnimationVersions.TryGetValue(paperId, out var current);
        var next = current + 1;
        _visibilityAnimationVersions[paperId] = next;
        return next;
    }

    private bool IsVisibilityAnimationCurrent(string paperId, int version)
    {
        return _visibilityAnimationVersions.TryGetValue(paperId, out var current) && current == version;
    }

    private PaperWindow GetOrCreatePaperWindow(
        PaperData paper,
        bool deferShellConstruction = false)
    {
        if (_windows.TryGetValue(paper.Id, out var existing))
        {
            if (!existing.IsClosed)
            {
                if (!deferShellConstruction)
                {
                    existing.EnsureShellBuilt();
                }
                return existing;
            }

            _windows.Remove(paper.Id);
        }

        var paperId = paper.Id;
        var window = new PaperWindow(paper, this, deferShellConstruction);
        window.Closed += (_, _) =>
        {
            if (_windows.TryGetValue(paperId, out var current) && ReferenceEquals(current, window))
            {
                _windows.Remove(paperId);
            }
        };
        _windows[paperId] = window;
        return window;
    }

    private void SetPaperCollapsedRuntime(
        PaperData paper,
        bool collapsed,
        bool animate,
        bool saveGeometry)
    {
        // Hidden windows are still live presentation owners. Let them consume the complete form
        // transition before falling back to the persisted source for papers with no live window.
        if (_windows.TryGetValue(paper.Id, out var window) && !window.IsClosed)
        {
            window.SetCollapsedState(collapsed, animate, saveGeometry);
            return;
        }

        paper.IsCollapsed = collapsed;
    }

    public void ShowPaper(PaperData paper, bool activate = true)
    {
        if (IsExiting)
        {
            return;
        }

        if (!_suppressDirty)
        {
            RefreshTopmostForForegroundWindow();
        }
        if (paper.IsCollapsed && !CanPaperDisplayAsCapsule(paper))
        {
            SetPaperCollapsedRuntime(paper, collapsed: false, animate: false, saveGeometry: false);
        }
        paper.IsVisible = true;
        var visibilityVersion = NextVisibilityAnimationVersion(paper.Id);
        if (!_suppressDirty)
        {
            RescuePaperIfOffScreen(paper, State.Papers.IndexOf(paper));
        }
        Rect? snapTileBounds = null;

        var showAsDeepCapsuleOnly = State.UseCapsuleMode && State.UseDeepCapsuleMode && paper.IsCollapsed;
        var window = GetOrCreatePaperWindow(
            paper,
            deferShellConstruction: showAsDeepCapsuleOnly);
        window.CancelPendingVisibilityTransitions();
        if (!showAsDeepCapsuleOnly)
        {
            RestoreWindowIfMinimized(window);
        }
        // Restore first: a hidden minimized window raises StateChanged while it is still invisible,
        // so that event cannot resume note image rendering on its own.
        window.PrepareForShow();
        if (!paper.IsCollapsed && window.TryGetRememberedSnapTileBoundsForRestore(out var rememberedSnapTileBounds))
        {
            snapTileBounds = rememberedSnapTileBounds;
        }

        if (!showAsDeepCapsuleOnly && !window.IsVisible)
        {
            var targetBounds = snapTileBounds is Rect snapTile
                ? snapTile
                : new Rect(paper.X, paper.Y, paper.Width, paper.Height);
            window.Left = targetBounds.Left;
            window.Top = targetBounds.Top;
            if (paper.IsCollapsed && State.UseCapsuleMode)
            {
                window.Width = window.DesiredCapsuleWindowWidth;
                window.Height = PaperLayoutDefaults.CapsuleHeight;
            }
            else
            {
                window.Width = targetBounds.Width;
                window.Height = targetBounds.Height;
            }
            var restoredDeepCapsuleExpandedGeometry = !snapTileBounds.HasValue &&
                window.TryRestoreRememberedDeepCapsuleExpandedGeometry();
            if (restoredDeepCapsuleExpandedGeometry)
            {
                snapTileBounds = null;
            }
            // To prevent a 1-frame DWM cache flash when a window's size changes while hidden,
            // we show it fully transparent first, then restore opacity after layout is complete.
            double originalOpacity = window.Opacity > 0.01 ? window.Opacity : 1.0;
            var targetWindowRect = new Rect(
                window.Left,
                window.Top,
                Math.Max(1.0, window.Width),
                Math.Max(1.0, window.Height));
            var targetOnFullscreenMonitor = IsWindowOnFullscreenMonitor(window) ||
                IsRectOnFullscreenMonitor(targetWindowRect);
            var suppressActivateForFullscreen = State.FullscreenTaskbarGuard && targetOnFullscreenMonitor;
            window.ShowActivated = activate && !suppressActivateForFullscreen;
            window.Opacity = 0;
            window.Show();
            if (restoredDeepCapsuleExpandedGeometry)
            {
                _ = window.TryRestoreRememberedDeepCapsuleExpandedGeometry();
            }

            window.Dispatcher.InvokeAsync(() =>
            {
                if (!paper.IsVisible ||
                    window.IsClosed ||
                    !IsVisibilityAnimationCurrent(paper.Id, visibilityVersion) ||
                    !_windows.TryGetValue(paper.Id, out var currentWindow) ||
                    !ReferenceEquals(currentWindow, window))
                {
                    return;
                }

                if (snapTileBounds is Rect snapTile)
                {
                    window.RestoreSnapTilePresentation(snapTile);
                }

                // A retracted collapse-all capsule must stay at Opacity 0 only when this HWND
                // is itself a collapsed non-deep capsule; expanded paper HWNDs must always restore opacity.
                if (window.IsCollapseAllRetracted && paper.IsCollapsed && !State.UseDeepCapsuleMode)
                {
                    return;
                }

                // 显示动画：淡入
                var fadeMs = AnimationHelper.ScaleDurationMs(200, 40);
                if (fadeMs > 0 && originalOpacity > 0)
                {
                    var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0, originalOpacity, TimeSpan.FromMilliseconds(fadeMs))
                    {
                        EasingFunction = AnimationHelper.QuickEase
                    };
                    fadeIn.Completed += (_, _) =>
                    {
                        if (!window.IsClosed && IsVisibilityAnimationCurrent(paper.Id, visibilityVersion))
                        {
                            window.BeginAnimation(Window.OpacityProperty, null);
                            window.Opacity = originalOpacity;
                        }
                    };
                    window.BeginAnimation(Window.OpacityProperty, fadeIn);
                }
                else
                {
                    window.BeginAnimation(Window.OpacityProperty, null);
                    window.Opacity = originalOpacity;
                }
            }, System.Windows.Threading.DispatcherPriority.Render);
        }
        else if (showAsDeepCapsuleOnly && window.IsVisible)
        {
            window.HideMainWindowForDeepCapsuleMode();
        }
        else if (!showAsDeepCapsuleOnly && window.IsVisible && !paper.IsCollapsed)
        {
            window.EnsureExpandedSurfaceGeometry();
        }

        var guardWindowActivation = ShouldGuardWindowActivationForFullscreen(window);
        if (activate && !guardWindowActivation && FullscreenAvoidanceWindowFor(window) == IntPtr.Zero && window.IsVisible)
        {
            window.Activate();
        }
        else if (activate && guardWindowActivation && FullscreenAvoidanceWindowFor(window) == IntPtr.Zero && window.IsVisible)
        {
            window.RefreshEffectiveTopmost();
            WindowNative.BringToFrontNoActivate(window);
        }
        if (!_isRestoringStartupPapers &&
            !_isRestoringRuntimePaperBatch &&
            State.UseCapsuleMode &&
            State.UseDeepCapsuleMode &&
            ShouldPaperOccupyDeepCapsuleSlot(paper, window))
        {
            ArrangeDeepCapsules(animate: State.EnableAnimations);
        }
        if (showAsDeepCapsuleOnly &&
            !window.IsShellBuilt &&
            !_isRestoringRuntimePaperBatch)
        {
            ScheduleSharedNoteRuntimeWarmup([paper]);
        }
        RefreshTrayMenu();
        if (!_suppressDirty)
        {
            RefreshTodoRowsForLinkedNote(paper.Id);
        }
        MarkDirty();
    }

    private static void ForceWindowToFront(PaperWindow window)
    {
        RestoreWindowIfMinimized(window);
        Current.RefreshTopmostForForegroundWindow(forceGlobalScan: true);
        if (Current.FullscreenAvoidanceWindowFor(window) != IntPtr.Zero)
        {
            return;
        }

        window.Topmost = true;
        if (Current.ShouldGuardWindowActivationForFullscreen(window))
        {
            window.SyncFullscreenActivationPolicy();
            WindowNative.BringToFrontNoActivate(window);
        }
        else
        {
            window.Activate();
            window.Focus();
        }
        window.Dispatcher.BeginInvoke(
            () =>
            {
                if (!window.IsClosed && window.IsVisible)
                {
                    // Recompute from current app/fullscreen/pin state. Restoring a captured bool
                    // can overwrite a setting changed while this dispatcher pulse was pending.
                    window.RefreshEffectiveTopmost();
                }
            },
            DispatcherPriority.ApplicationIdle);
    }

    private static void ForceWindowToFrontWithEmphasis(PaperWindow window, AppState state)
    {
        ForceWindowToFront(window);

        // 强调动画：轻微弹跳
        if (state.EnableAnimations && window.IsVisible)
        {
            window.Dispatcher.InvokeAsync(() =>
            {
                if (!window.IsClosed && window.IsVisible && !window.IsDeepCapsulePlaced)
                {
                    AnimationHelper.QuickBounce(window, 1.03, 100);
                }
            }, DispatcherPriority.Render);
        }
    }

    public void BringPaperToFront(PaperData paper)
    {
        if (!_windows.TryGetValue(paper.Id, out var window) || !window.IsVisible)
        {
            if (paper.IsVisible && window != null && (!paper.IsCollapsed || window.IsDeepCapsuleSlotVisible))
            {
                ShowPaper(paper);
            }
            return;
        }

        window.CancelPendingVisibilityTransitions();
        RestoreWindowIfMinimized(window);
        if (!paper.IsCollapsed)
        {
            window.EnsureExpandedSurfaceGeometry();
        }
        ForceWindowToFrontWithEmphasis(window, State);
    }

    internal bool IsActiveExpandedPaperWindowHandle(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        foreach (var (paperId, window) in _windows)
        {
            if (window.IsClosed || !window.IsVisible)
            {
                continue;
            }

            var paper = State.Papers.FirstOrDefault(p => p.Id == paperId);
            if (paper is not { IsVisible: true, IsCollapsed: false })
            {
                continue;
            }

            if (new System.Windows.Interop.WindowInteropHelper(window).Handle == handle)
            {
                return true;
            }
        }

        return false;
    }

    private static void RestoreWindowIfMinimized(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            SystemCommands.RestoreWindow(window);
        }
    }

    private void RefreshFullscreenAvoidanceRuntime()
    {
        if (IsExiting)
        {
            return;
        }

        _fullscreenForegroundWindowWatcher ??=
            new FullscreenForegroundWindowWatcher(QueueFullscreenForegroundRefresh);
        _lastFullscreenGlobalScanAt = DateTimeOffset.MinValue;
        RefreshTopmostForForegroundWindow(forceGlobalScan: true);
        _topmostRefreshTimer.Start();
    }

    private void StopFullscreenAvoidanceRuntime(bool restoreTopmost)
    {
        _topmostRefreshTimer.Stop();
        _fullscreenEventDebounceTimer.Stop();
        _fullscreenProximityTimer.Stop();
        _ = Interlocked.Exchange(ref _fullscreenEventForceGlobalScan, 0);
        _fullscreenForegroundWindowWatcher?.Dispose();
        _fullscreenForegroundWindowWatcher = null;
        _lastFullscreenGlobalScanAt = DateTimeOffset.MinValue;
        _fullscreenAvoidanceWindow = IntPtr.Zero;
        _fullscreenAvoidanceMonitorDeviceName = "";
        _fullscreenMonitors.Clear();
        _fullscreenProximityAwakeQueues.Clear();
        _fullscreenSeamDwellStartedTicks.Clear();
        _fullscreenHoldLastInsideTicks.Clear();
        _fullscreenTypingWindows.Clear();
        FullscreenTaskbarGuard.ReleaseAll();
        DestroyAllFullscreenEdgeStrips();

        if (!restoreTopmost)
        {
            return;
        }

        foreach (var window in _windows.Values)
        {
            window.SyncFullscreenActivationPolicy();
            window.RefreshEffectiveTopmost();
        }
        foreach (var m in _masterCapsules.Values)
        {
            m.RefreshEffectiveTopmost();
        }
    }

    private void QueueFullscreenForegroundRefresh(bool forceGlobalScan)
    {
        if (IsExiting)
        {
            return;
        }

        if (forceGlobalScan)
        {
            _ = Interlocked.Exchange(ref _fullscreenEventForceGlobalScan, 1);
        }

        var dispatcher = _fullscreenEventDebounceTimer.Dispatcher;
        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(
                (Action)RestartFullscreenEventDebounce,
                DispatcherPriority.Background);
            return;
        }

        RestartFullscreenEventDebounce();
    }

    private void RestartFullscreenEventDebounce()
    {
        if (IsExiting)
        {
            return;
        }

        _fullscreenEventDebounceTimer.Stop();
        _fullscreenEventDebounceTimer.Start();
    }

    private static bool FullscreenMonitorMapsEqual(
        IReadOnlyDictionary<string, IntPtr> left,
        IReadOnlyDictionary<string, IntPtr> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || other != value)
            {
                return false;
            }
        }

        return true;
    }

    private void RefreshTopmostForForegroundWindow(bool forceGlobalScan = false)
    {
        if (IsExiting)
        {
            return;
        }

        var latestMonitors = FullscreenForegroundWindowDetector.ScanFullscreenMonitors();
        var monitorsChanged = !FullscreenMonitorMapsEqual(_fullscreenMonitors, latestMonitors);
        var newlyEnteredFullscreen = false;
        if (monitorsChanged)
        {
            foreach (var (monKey, hwnd) in latestMonitors)
            {
                if (!_fullscreenMonitors.TryGetValue(monKey, out var prevHwnd) || prevHwnd != hwnd)
                {
                    newlyEnteredFullscreen = true;
                    break;
                }
            }

            _fullscreenMonitors.Clear();
            foreach (var (monKey, hwnd) in latestMonitors)
            {
                _fullscreenMonitors[monKey] = hwnd;
            }
        }

        var avoidanceWindow = IntPtr.Zero;
        var avoidanceMonitorDeviceName = "";
        if (ShouldAvoidFullscreenTopmost)
        {
            var now = DateTimeOffset.UtcNow;
            var allowGlobalScan = forceGlobalScan ||
                now - _lastFullscreenGlobalScanAt >= TimeSpan.FromSeconds(5);
            if (allowGlobalScan)
            {
                _lastFullscreenGlobalScanAt = now;
            }

            if (FullscreenForegroundWindowDetector.TryGetFullscreenWindow(out var fullscreenWindow, allowGlobalScan))
            {
                avoidanceWindow = fullscreenWindow;
                WindowWorkAreaHelper.TryGetMonitorDeviceName(
                    fullscreenWindow,
                    out avoidanceMonitorDeviceName);
            }
            else if (latestMonitors.Count > 0)
            {
                var first = latestMonitors.First();
                avoidanceWindow = first.Value;
                WindowWorkAreaHelper.TryGetMonitorDeviceName(
                    avoidanceWindow,
                    out avoidanceMonitorDeviceName);
            }
        }

        if (!State.FullscreenTaskbarGuard)
        {
            if (_fullscreenTypingWindows.Count > 0 || FullscreenTaskbarGuard.IsActive)
            {
                _fullscreenTypingWindows.Clear();
                FullscreenTaskbarGuard.ReleaseAll();
            }
        }
        else
        {
            foreach (var typingWindow in _fullscreenTypingWindows.ToList())
            {
                var typingHandle = typingWindow.IsClosed
                    ? IntPtr.Zero
                    : new System.Windows.Interop.WindowInteropHelper(typingWindow).Handle;
                if (typingWindow.IsClosed ||
                    !typingWindow.IsVisible ||
                    !IsWindowOnFullscreenMonitor(typingWindow) ||
                    (typingHandle != IntPtr.Zero && !FullscreenTaskbarGuard.IsSessionActive(typingHandle)))
                {
                    ExitFullscreenTypingSession(typingWindow);
                }
            }

            FullscreenTaskbarGuard.SyncFullscreenMonitors(_fullscreenMonitors);
        }

        var avoidanceWindowChanged = avoidanceWindow != _fullscreenAvoidanceWindow;
        var avoidanceMonitorChanged = !string.Equals(
            avoidanceMonitorDeviceName,
            _fullscreenAvoidanceMonitorDeviceName,
            StringComparison.OrdinalIgnoreCase);

        _fullscreenAvoidanceWindow = avoidanceWindow;
        _fullscreenAvoidanceMonitorDeviceName = avoidanceMonitorDeviceName;

        var shouldRunConcealment = _fullscreenMonitors.Count > 0 &&
            IsConcealFullscreenMode &&
            State.UseCapsuleMode &&
            State.UseDeepCapsuleMode;

        if (shouldRunConcealment)
        {
            if (!_fullscreenProximityTimer.IsEnabled)
            {
                _fullscreenProximityTimer.Start();
            }

            if (monitorsChanged || forceGlobalScan)
            {
                if (newlyEnteredFullscreen)
                {
                    _pulseFullscreenStripOnNextSync = true;
                }
                UpdateFullscreenProximityState(
                    animate: AnimationHelper.IsEnabled,
                    pulseStripArrival: newlyEnteredFullscreen,
                    forceArrange: true);
            }
        }
        else
        {
            var hadConcealmentActive = _fullscreenProximityTimer.IsEnabled ||
                _fullscreenEdgeStrips.Values.Any(s => s.IsVisible) ||
                _fullscreenProximityAwakeQueues.Count > 0 ||
                monitorsChanged;
            _fullscreenProximityTimer.Stop();
            _fullscreenProximityAwakeQueues.Clear();
            _fullscreenSeamDwellStartedTicks.Clear();
            _fullscreenHoldLastInsideTicks.Clear();
            HideAllFullscreenEdgeStrips();
            if (hadConcealmentActive && State.UseCapsuleMode && State.UseDeepCapsuleMode)
            {
                ArrangeDeepCapsules(animate: AnimationHelper.IsEnabled);
            }
        }

        if (monitorsChanged || avoidanceWindowChanged || avoidanceMonitorChanged || forceGlobalScan)
        {
            foreach (var window in _windows.Values)
            {
                window.SyncFullscreenActivationPolicy();
                window.RefreshEffectiveTopmost();
                if (newlyEnteredFullscreen &&
                    !ShouldAvoidFullscreenTopmost &&
                    window.IsVisible &&
                    IsWindowOnFullscreenMonitor(window))
                {
                    WindowNative.BringToFrontNoActivate(window);
                }
            }

            foreach (var m in _masterCapsules.Values)
            {
                m.RefreshEffectiveTopmost();
            }

            foreach (var strip in _fullscreenEdgeStrips.Values)
            {
                if (strip.IsVisible)
                {
                    WindowNative.BringToFrontNoActivate(strip);
                }
            }
        }

        if (ShouldAvoidFullscreenTopmost)
        {
            WriteFullscreenDebugSnapshot(avoidanceWindow != IntPtr.Zero);
        }
    }

    internal void RefreshFullscreenRuntimeFromSettings()
    {
        if (!State.FullscreenTaskbarGuard && (_fullscreenTypingWindows.Count > 0 || FullscreenTaskbarGuard.IsActive))
        {
            _fullscreenTypingWindows.Clear();
            FullscreenTaskbarGuard.ReleaseAll();
        }

        foreach (var window in _windows.Values)
        {
            window.SyncFullscreenActivationPolicy();
        }

        _pulseFullscreenStripOnNextSync = true;
        RefreshFullscreenAvoidanceRuntime();
        if (State.UseCapsuleMode && State.UseDeepCapsuleMode)
        {
            ArrangeDeepCapsules(animate: AnimationHelper.IsEnabled);
        }
    }

    internal void RefreshFullscreenEdgeStripsTheme()
    {
        foreach (var strip in _fullscreenEdgeStrips.Values)
        {
            strip.ApplyTheme();
        }
    }

    private bool IsQueueConcealedByFullscreen(string queueKey)
    {
        if (!IsConcealFullscreenMode || _fullscreenMonitors.Count == 0)
        {
            return false;
        }

        if (HasDeepCapsuleReorderDragInProgress() || _deepCapsuleContextMenuOwners.Count > 0)
        {
            return false;
        }

        var sep = queueKey.LastIndexOf('|');
        var monitorPart = sep >= 0 ? queueKey[..sep] : "";
        if (!_fullscreenMonitors.ContainsKey(monitorPart))
        {
            return false;
        }

        return !_fullscreenProximityAwakeQueues.Contains(queueKey);
    }

    private void UpdateFullscreenProximityState(
        bool animate,
        bool pulseStripArrival,
        bool forceArrange = false)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode || !IsConcealFullscreenMode || _fullscreenMonitors.Count == 0)
        {
            return;
        }

        if (HasDeepCapsuleReorderDragInProgress() || _deepCapsuleContextMenuOwners.Count > 0)
        {
            return;
        }

        var hasCursor = WindowNative.TryGetCursorScreenPosition(out var cursorPx);
        var nowTick = Environment.TickCount64;
        var changed = false;

        var capsulePapers = DeepCapsulePapersInOrder();
        var grouped = capsulePapers.GroupBy(QueueKey).ToList();
        var liveKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var group in grouped)
        {
            var key = group.Key;
            liveKeys.Add(key);
            var sep = key.LastIndexOf('|');
            var monitorKey = sep >= 0 ? key[..sep] : "";
            if (!_fullscreenMonitors.ContainsKey(monitorKey))
            {
                if (_fullscreenProximityAwakeQueues.Remove(key))
                {
                    changed = true;
                }
                _fullscreenSeamDwellStartedTicks.Remove(key);
                _fullscreenHoldLastInsideTicks.Remove(key);
                continue;
            }

            var sample = group.First();
            var edge = sample.CapsuleSide == DeepCapsuleSides.Left ? EdgeCapsuleEdge.Left : EdgeCapsuleEdge.Right;
            if (!WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(monitorKey, out var monitorGeometry) ||
                monitorGeometry.WorkArea.IsEmpty)
            {
                continue;
            }

            var isCurrentlyAwake = _fullscreenProximityAwakeQueues.Contains(key);
            if (!hasCursor)
            {
                continue;
            }

            var scaleX = Math.Max(1.0, monitorGeometry.DpiScaleX);
            var scaleY = Math.Max(1.0, monitorGeometry.DpiScaleY);
            var localX = (cursorPx.X - monitorGeometry.WorkArea.Left) / scaleX;
            var localY = (cursorPx.Y - monitorGeometry.WorkArea.Top) / scaleY;
            var widthDip = monitorGeometry.LocalWorkAreaDip.Width;
            var heightDip = monitorGeometry.LocalWorkAreaDip.Height;

            var cursorOnMonitorX = edge == EdgeCapsuleEdge.Left
                ? (localX >= -4.0 && localX <= widthDip)
                : (localX >= 0.0 && localX <= widthDip + 4.0);
            var cursorOnMonitorY = localY >= -4.0 && localY <= heightDip + 4.0;
            var distFromWallDip = edge == EdgeCapsuleEdge.Left
                ? Math.Max(0.0, localX)
                : Math.Max(0.0, widthDip - localX);

            if (!isCurrentlyAwake)
            {
                const double triggerBandDip = 12.0;
                const double cornerExclusionDip = 44.0;
                var inTriggerBand = cursorOnMonitorX &&
                    distFromWallDip <= triggerBandDip &&
                    localY >= cornerExclusionDip &&
                    localY <= Math.Max(cornerExclusionDip, heightDip - cornerExclusionDip);

                if (inTriggerBand)
                {
                    var isSharedSeam = WindowWorkAreaHelper.HasAdjacentMonitorOnEdge(monitorGeometry, edge);
                    if (!isSharedSeam)
                    {
                        _fullscreenProximityAwakeQueues.Add(key);
                        _fullscreenHoldLastInsideTicks[key] = nowTick;
                        _fullscreenSeamDwellStartedTicks.Remove(key);
                        changed = true;
                    }
                    else
                    {
                        if (!_fullscreenSeamDwellStartedTicks.TryGetValue(key, out var dwellStart))
                        {
                            _fullscreenSeamDwellStartedTicks[key] = nowTick;
                        }
                        else if (nowTick - dwellStart >= 140)
                        {
                            _fullscreenProximityAwakeQueues.Add(key);
                            _fullscreenHoldLastInsideTicks[key] = nowTick;
                            _fullscreenSeamDwellStartedTicks.Remove(key);
                            changed = true;
                        }
                    }
                }
                else
                {
                    _fullscreenSeamDwellStartedTicks.Remove(key);
                }
            }
            else
            {
                var count = group.Count();
                var visualOffset = State.UseCapsuleCollapseAll && count > 0 ? 1 : 0;
                var slotCount = count + visualOffset;
                var startMargin = DeepCapsuleStartTopMarginForQueue(monitorKey, edge);
                var queueTopDip = EdgeCapsuleLayout.TopForIndex(0, startMargin, monitorGeometry.LocalWorkAreaDip, slotCount);
                var visibleSpanDip = Math.Min(
                    monitorGeometry.LocalWorkAreaDip.Height,
                    PaperLayoutDefaults.CapsuleHeight + Math.Max(0, slotCount - 1) * EdgeCapsuleLayout.SlotHeight);
                var queueBottomDip = Math.Min(monitorGeometry.LocalWorkAreaDip.Height, queueTopDip + visibleSpanDip);
                var holdWidthDip = Math.Max(140.0, VisibleDeepCapsuleRestingWidthForQueue(sample) + 48.0);

                var insideHoldZone = cursorOnMonitorX &&
                    cursorOnMonitorY &&
                    distFromWallDip <= holdWidthDip &&
                    localY >= queueTopDip - 32.0 &&
                    localY <= queueBottomDip + 32.0;

                if (insideHoldZone || Mouse.LeftButton == MouseButtonState.Pressed)
                {
                    _fullscreenHoldLastInsideTicks[key] = nowTick;
                }
                else
                {
                    if (!_fullscreenHoldLastInsideTicks.TryGetValue(key, out var lastInside))
                    {
                        _fullscreenHoldLastInsideTicks[key] = nowTick;
                    }
                    else if (nowTick - lastInside >= 280)
                    {
                        _fullscreenProximityAwakeQueues.Remove(key);
                        _fullscreenHoldLastInsideTicks.Remove(key);
                        _fullscreenSeamDwellStartedTicks.Remove(key);
                        changed = true;
                    }
                }
            }
        }

        foreach (var stale in _fullscreenProximityAwakeQueues.Where(k => !liveKeys.Contains(k)).ToList())
        {
            _fullscreenProximityAwakeQueues.Remove(stale);
            changed = true;
        }

        if (changed || forceArrange)
        {
            if (pulseStripArrival)
            {
                _pulseFullscreenStripOnNextSync = true;
            }
            ArrangeDeepCapsules(animate: animate);
        }
    }

    private void SyncFullscreenEdgeStrips(EdgeCapsuleQueuePlan plan, bool pulseArrival)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode || !IsConcealFullscreenMode || _fullscreenMonitors.Count == 0)
        {
            HideAllFullscreenEdgeStrips();
            return;
        }

        var activeStripKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var queue in plan.Queues)
        {
            if (queue.Papers.Count == 0 || !IsQueueConcealedByFullscreen(queue.Key))
            {
                continue;
            }

            var sample = queue.Papers[0];
            var edge = sample.CapsuleSide == DeepCapsuleSides.Left ? EdgeCapsuleEdge.Left : EdgeCapsuleEdge.Right;
            var sep = queue.Key.LastIndexOf('|');
            var monitorKey = sep >= 0 ? queue.Key[..sep] : "";
            if (!WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(monitorKey, out var monitorGeometry) ||
                monitorGeometry.WorkArea.IsEmpty)
            {
                continue;
            }

            activeStripKeys.Add(queue.Key);
            if (!_fullscreenEdgeStrips.TryGetValue(queue.Key, out var strip))
            {
                strip = new FullscreenEdgeStripWindow();
                _fullscreenEdgeStrips[queue.Key] = strip;
            }

            var visualOffset = queue.HasMaster ? 1 : 0;
            var slotCount = queue.Papers.Count + visualOffset;
            var startMargin = DeepCapsuleStartTopMarginForQueue(monitorKey, edge);
            var anchorTopDip = EdgeCapsuleLayout.TopForIndex(0, startMargin, monitorGeometry.LocalWorkAreaDip, slotCount);
            var queueSpanDip = Math.Min(
                monitorGeometry.LocalWorkAreaDip.Height - anchorTopDip,
                PaperLayoutDefaults.CapsuleHeight + Math.Max(0, slotCount - 1) * EdgeCapsuleLayout.SlotHeight);

            strip.Present(
                monitorGeometry,
                edge,
                anchorTopDip,
                queueSpanDip,
                State.FullscreenStripIdleOpacity,
                pulseArrival);
        }

        foreach (var (key, strip) in _fullscreenEdgeStrips)
        {
            if (!activeStripKeys.Contains(key))
            {
                strip.HideStrip();
            }
        }
    }

    private void HideAllFullscreenEdgeStrips()
    {
        foreach (var strip in _fullscreenEdgeStrips.Values)
        {
            strip.HideStrip();
        }
    }

    private void DestroyAllFullscreenEdgeStrips()
    {
        foreach (var strip in _fullscreenEdgeStrips.Values.ToList())
        {
            TryExitCleanup(() =>
            {
                strip.HideStrip();
                strip.Close();
            });
        }

        _fullscreenEdgeStrips.Clear();
    }

    private void RefreshTopmostAfterSystemResume()
    {
        if (IsExiting)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(
            (Action)(() =>
            {
                RefreshTopmostForForegroundWindow();
                foreach (var window in _windows.Values)
                {
                    window.RefreshEffectiveTopmost();
                }
                foreach (var m in _masterCapsules.Values)
                {
                    m.RefreshEffectiveTopmost();
                }
            }),
            DispatcherPriority.ApplicationIdle);
    }

    internal void ScheduleDisplayMetricsRefresh()
    {
        if (IsExiting)
        {
            return;
        }

        WindowWorkAreaHelper.InvalidateMonitorGeometryCache();
        var dispatcher = _displayMetricsRefreshTimer.Dispatcher;
        if (dispatcher.CheckAccess())
        {
            RestartDisplayMetricsRefreshTimer();
            return;
        }

        dispatcher.BeginInvoke(
            (Action)RestartDisplayMetricsRefreshTimer,
            DispatcherPriority.Background);
    }

    private void RestartDisplayMetricsRefreshTimer()
    {
        if (IsExiting)
        {
            return;
        }

        _displayMetricsRefreshTimer.Stop();
        _displayMetricsRefreshState = DisplayMetricsRefreshState.Scheduled;
        _displayMetricsRefreshTimer.Start();
    }

    private void RefreshAfterDisplayMetricsChanged()
    {
        if (IsExiting)
        {
            return;
        }

        // Scheduling invalidates immediately, but an early per-window reconcile can repopulate the
        // cache before Windows finishes a topology change. Invalidate again at execution time and
        // capture one fresh monitor snapshot for every queue in this settle pass.
        WindowWorkAreaHelper.InvalidateMonitorGeometryCache();
        RefreshTopmostForForegroundWindow();
        if (HasDeepCapsuleReorderDragInProgress())
        {
            DeferDisplayMetricsRefreshUntilDeepCapsuleDragEnds();
        }
        else
        {
            _displayMetricsRefreshState = DisplayMetricsRefreshState.Idle;
            _ = WindowWorkAreaHelper.ConnectedMonitorGeometries();
            foreach (var window in _windows.Values)
            {
                window.InvalidateEdgeCapsuleDisplayMetrics();
            }
            ArrangeDeepCapsules(animate: false);
        }
        foreach (var window in _windows.Values)
        {
            window.RefreshEffectiveTopmost();
        }
        foreach (var m in _masterCapsules.Values)
        {
            m.RefreshEffectiveTopmost();
        }
        RefreshSettingsWindowContent();
    }

    private bool HasDeepCapsuleReorderDragInProgress()
        => _windows.Values.Any(window => window.IsDeepCapsuleReorderDragInProgress);

    internal void BeginDeepCapsuleReorderDrag(PaperData draggedPaper)
    {
        foreach (var entry in _windows)
        {
            if (string.Equals(entry.Key, draggedPaper.Id, StringComparison.Ordinal))
            {
                entry.Value.NotifyEdgeCapsulePeerReorderFinished();
            }
            else
            {
                entry.Value.NotifyEdgeCapsulePeerReorderStarted();
            }
        }
    }

    internal void DeferDisplayMetricsRefreshUntilDeepCapsuleDragEnds()
    {
        if (!IsExiting)
        {
            _displayMetricsRefreshTimer.Stop();
            _displayMetricsRefreshState = DisplayMetricsRefreshState.DeferredForCapsuleDrag;
        }
    }

    internal void CompleteDeepCapsuleReorderDrag()
    {
        if (IsExiting || HasDeepCapsuleReorderDragInProgress())
        {
            return;
        }

        foreach (var window in _windows.Values)
        {
            window.NotifyEdgeCapsulePeerReorderFinished();
        }

        if (_displayMetricsRefreshState == DisplayMetricsRefreshState.DeferredForCapsuleDrag)
        {
            // Commit the accumulated queue move before the floating drag HWND is destroyed. The
            // delayed display refresh remains as a second pass after WPF finishes its DPI hand-off.
            _displayMetricsRefreshState = DisplayMetricsRefreshState.Idle;
            FlushPendingDeepCapsuleArrange();
            ScheduleDisplayMetricsRefresh();
            return;
        }

        FlushPendingDeepCapsuleArrange();
    }

    private void FlushPendingDeepCapsuleArrange()
    {
        if (IsExiting || HasDeepCapsuleReorderDragInProgress() || !_deepCapsuleArrangeGate.HasPending)
        {
            return;
        }

        ArrangeDeepCapsules();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        ScheduleDisplayMetricsRefresh();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is PowerModes.Resume or PowerModes.StatusChange)
        {
            RefreshTopmostAfterSystemResume();
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            RefreshTopmostAfterSystemResume();
        }
    }

    private void WriteFullscreenDebugSnapshot(bool shouldSuppress)
    {
        if (!EnableFullscreenDebugLog)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var stateChanged = _lastFullscreenDebugSuppressState != shouldSuppress;
        if (!stateChanged && now - _lastFullscreenDebugLogAt < TimeSpan.FromSeconds(3))
        {
            return;
        }

        _lastFullscreenDebugLogAt = now;
        _lastFullscreenDebugSuppressState = shouldSuppress;
        try
        {
            TrimFullscreenDebugLogIfNeeded();
            File.AppendAllText(
                FullscreenDebugLogPath,
                $"==== PaperTodo fullscreen debug shouldSuppress={shouldSuppress} ====" + Environment.NewLine +
                FullscreenForegroundWindowDetector.BuildDebugSnapshot() +
                Environment.NewLine,
                Encoding.UTF8);
        }
        catch
        {
            // Debug logging must never affect normal window behavior.
        }
    }

    private static void TrimFullscreenDebugLogIfNeeded()
    {
        var file = new FileInfo(FullscreenDebugLogPath);
        if (!file.Exists || file.Length < 512 * 1024)
        {
            return;
        }

        File.WriteAllText(FullscreenDebugLogPath, string.Empty, Encoding.UTF8);
    }

    public void RefreshFloatingSurfaceZOrder()
    {
        foreach (var window in _windows.Values)
        {
            window.RefreshDeepCapsuleSlotTopmost();
        }
        foreach (var m in _masterCapsules.Values) m.RefreshEffectiveTopmost();
    }

    public void SetDeepCapsuleContextMenuOpen(string paperId, bool open)
    {
        if (string.IsNullOrWhiteSpace(paperId))
        {
            return;
        }

        var changed = open
            ? _deepCapsuleContextMenuOwners.Add(paperId)
            : _deepCapsuleContextMenuOwners.Remove(paperId);
        if (changed)
        {
            RefreshFloatingSurfaceZOrder();
        }
    }

    public void HidePaper(PaperData paper)
    {
        _windows.TryGetValue(paper.Id, out var window);
        var hadVisibleMainWindow = window != null &&
            window.IsVisible &&
            window.Opacity > 0.01 &&
            (!paper.IsCollapsed || !State.UseDeepCapsuleMode || !CanPaperDisplayAsCapsule(paper));
        window?.PrepareForHide();
        paper.IsVisible = false;
        var visibilityVersion = NextVisibilityAnimationVersion(paper.Id);

        if (window != null)
        {
            if (!paper.IsCollapsed && !window.IsDeepCapsulePlaced)
            {
                window.SaveGeometryForCurrentPresentation();
            }
            window.DetachFromDeepCapsuleStack(animate: State.EnableAnimations);

            // 隐藏动画：淡出（仅当笔记纸主窗口在隐藏前确实可见时才播放淡出动画，避免对透明或纯深胶囊状态播放幽灵动画）
            var hideFadeMs = AnimationHelper.ScaleDurationMs(150, 35);
            if (hideFadeMs > 0 && hadVisibleMainWindow && window.IsVisible)
            {
                var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(window.Opacity, 0, TimeSpan.FromMilliseconds(hideFadeMs))
                {
                    EasingFunction = AnimationHelper.QuickEase
                };
                fadeOut.Completed += (s, e) =>
                {
                    window.BeginAnimation(Window.OpacityProperty, null);
                    window.Opacity = 1;
                    if (paper.IsVisible ||
                        window.IsClosed ||
                        !IsVisibilityAnimationCurrent(paper.Id, visibilityVersion) ||
                        !_windows.TryGetValue(paper.Id, out var currentWindow) ||
                        !ReferenceEquals(currentWindow, window))
                    {
                        return;
                    }

                    window.HideWithoutGeometrySave();
                    window.ReleaseHiddenNoteImages();
                };
                window.BeginAnimation(Window.OpacityProperty, fadeOut);
            }
            else
            {
                window.BeginAnimation(Window.OpacityProperty, null);
                window.Opacity = 1;
                window.HideWithoutGeometrySave();
                window.ReleaseHiddenNoteImages();
            }
        }

        ArrangeDeepCapsules(animate: State.EnableAnimations);
        RefreshTrayMenu();
        RefreshTodoRowsForLinkedNote(paper.Id);
        MarkDirty();
    }

    public void ShowAllPapers()
    {
        if (IsExiting)
        {
            return;
        }

        // A runtime show supersedes any startup restore still waiting below Render/Loaded.
        _paperSurfaceRestoreGeneration++;
        _startupShellPrewarmGeneration++;
        _isPreparingStartupEdgeCapsules = false;
        EnsurePapersOnScreen();

        // Runtime show-all follows normal per-paper restore so remembered expanded geometry
        // wins before edge placement. Queue arrange and shell prewarm are batched afterward.
        var papersToShow = State.Papers.ToList();
        var wasSuppressingDirty = _suppressDirty;
        var wasRestoringRuntimePaperBatch = _isRestoringRuntimePaperBatch;
        _suppressDirty = true;
        _trayRefreshSuppressionDepth++;
        _isRestoringRuntimePaperBatch = true;
        try
        {
            var activationPaper = papersToShow.LastOrDefault(paper =>
                !(State.UseCapsuleMode && State.UseDeepCapsuleMode && paper.IsCollapsed && CanPaperDisplayAsCapsule(paper)));
            foreach (var paper in papersToShow)
            {
                ShowPaper(paper, activate: ReferenceEquals(paper, activationPaper));
            }
        }
        finally
        {
            _isRestoringRuntimePaperBatch = wasRestoringRuntimePaperBatch;
            _trayRefreshSuppressionDepth--;
            _suppressDirty = wasSuppressingDirty;
        }

        ArrangeDeepCapsules(animate: State.EnableAnimations);
        ScheduleSharedNoteRuntimeWarmup(papersToShow);
        RefreshAllTodoRowsForPaperVisibility();
        RefreshTrayMenu();
        MarkDirty();
    }

    private void RefreshAllTodoRowsForPaperVisibility()
    {
        foreach (var paper in State.Papers.Where(paper => paper.Type == PaperTypes.Todo))
        {
            if (_windows.TryGetValue(paper.Id, out var window))
            {
                window.RefreshTodoRowsForPaperVisibility();
            }
        }
    }

    public void HideAllPapers()
    {
        _paperSurfaceRestoreGeneration++;
        _isPreparingStartupEdgeCapsules = false;

        foreach (var window in _windows.Values)
        {
            window.PrepareForHide();
        }

        foreach (var paper in State.Papers)
        {
            paper.IsVisible = false;
        }

        foreach (var window in _windows.Values)
        {
            // Fully detach from the stack, not just the expanded reservation: a docked collapsed
            // capsule shows its own slot-host window that a reservation-only clear leaves on screen.
            window.DetachFromDeepCapsuleStack();
            window.HideWithoutGeometrySave();
            window.ReleaseHiddenNoteImages();
        }

        // Linked-note buttons cache whether their note currently has an expanded surface. Keep
        // hidden todo windows current so showing only one paper later cannot revive a stale state.
        foreach (var paper in State.Papers.Where(paper => paper.Type == PaperTypes.Todo))
        {
            if (_windows.TryGetValue(paper.Id, out var window))
            {
                window.RefreshTodoRowsForPaperVisibility();
            }
        }

        ArrangeDeepCapsules();
        RefreshTrayMenu();
        MarkDirty();
    }

    public void DeletePaper(PaperData paper)
    {
        paper.IsVisible = false;
        NextVisibilityAnimationVersion(paper.Id);

        if (_windows.TryGetValue(paper.Id, out var window))
        {
            window.CloseForReal(saveBeforeClose: false);
            _windows.Remove(paper.Id);
        }

        State.Papers.RemoveAll(p => p.Id == paper.Id);
        _visibilityAnimationVersions.Remove(paper.Id);

        ClearTodoLinksToNote(paper.Id);

        if (State.Papers.Count == 0)
        {
            _trayRefreshSuppressionDepth++;
            try
            {
                CreatePaper(PaperTypes.Todo, show: true);
            }
            finally
            {
                _trayRefreshSuppressionDepth--;
            }
        }

        ArrangeDeepCapsules();
        RefreshTrayMenu();
        NotifyCrossSyncPaperDeleted(paper);
        SaveNow();
    }

    private void ClearTodoLinksToNote(string noteId)
    {
        var affectedPaperIds = new HashSet<string>();

        foreach (var paper in State.Papers.Where(p => p.Type == PaperTypes.Todo))
        {
            foreach (var item in paper.Items)
            {
                if (!string.Equals(item.LinkedNoteId, noteId, StringComparison.Ordinal))
                {
                    continue;
                }

                item.LinkedNoteId = null;
                affectedPaperIds.Add(paper.Id);
            }
        }

        foreach (var paperId in affectedPaperIds)
        {
            if (_windows.TryGetValue(paperId, out var todoWindow))
            {
                todoWindow.RefreshTodoRowsForExternalChange();
            }
        }

        RefreshCapsuleEligibilityForLinkedNotesCore();
    }

    private void RefreshCapsuleEligibilityForLinkedNotesCore()
    {
        foreach (var window in _windows.Values)
        {
            window.RefreshAssociationButton();
            window.RefreshCapsuleEligibility();
        }
    }

    public void RefreshCapsuleEligibilityForLinkedNotes()
    {
        RefreshCapsuleEligibilityForLinkedNotesCore();
        ArrangeDeepCapsules(animate: State.EnableAnimations);
        RefreshTrayMenu();
    }

    public void RefreshCapsuleEligibilityForLinkedNote(string? noteId)
        => RefreshCapsuleEligibilityForLinkedNotes([noteId]);

    public void RefreshCapsuleEligibilityForLinkedNotes(IEnumerable<string?> noteIds)
    {
        var linkedNoteIds = noteIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var noteId in linkedNoteIds)
        {
            if (_windows.TryGetValue(noteId, out var noteWindow))
            {
                noteWindow.RefreshAssociationButton();
            }
        }

        if (!State.EnableTodoNoteLinks ||
            !State.HideLinkedNotesFromCapsules ||
            !State.UseCapsuleMode)
        {
            return;
        }

        var refreshedAny = false;
        foreach (var noteId in linkedNoteIds)
        {
            var note = FindLinkedPaper(noteId);
            if (note == null)
            {
                continue;
            }

            refreshedAny = true;
            if (_windows.TryGetValue(note.Id, out var noteWindow))
            {
                noteWindow.RefreshCapsuleEligibility();
            }
        }

        if (!refreshedAny)
        {
            return;
        }

        ArrangeDeepCapsules(animate: State.EnableAnimations);
        RefreshTrayMenu();
    }

    public bool IsPaperEmpty(PaperData paper)
    {
        if (paper.Type == PaperTypes.Note)
        {
            return _windows.TryGetValue(paper.Id, out var window)
                ? window.IsCurrentNoteEmpty()
                : string.IsNullOrWhiteSpace(paper.Content);
        }

        return !paper.Items.Any(item =>
            !string.IsNullOrWhiteSpace(item.Text) ||
            item.Done ||
            IsExistingNote(item.LinkedNoteId) ||
            !string.IsNullOrWhiteSpace(item.LinkedPath));
    }

    public int VisibleDeepCapsuleCount()
    {
        return DeepCapsulePapersInOrder().Count;
    }

    // Count of capsules in only the given paper's (monitor, edge) queue.
    public int VisibleDeepCapsuleCountForQueue(PaperData target)
    {
        var key = QueueKey(target);
        return DeepCapsulePapersInOrder().Count(p => QueueKey(p) == key);
    }

    public double VisibleDeepCapsuleRestingWidth()
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return 0;
        }

        double width = 0;
        foreach (var paper in DeepCapsulePapersInOrder())
        {
            if (_windows.TryGetValue(paper.Id, out var window))
            {
                width = Math.Max(width, window.DeepCapsuleRestingVisibleWidth);
            }
        }

        return width;
    }

    // Widest resting capsule in ONLY the queue that the given paper belongs to. Used to reserve
    // expanded-window edge inset per queue, so a long title on another screen/edge doesn't push
    // this paper's expanded window away from its own wall.
    public double VisibleDeepCapsuleRestingWidthForQueue(PaperData target)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return 0;
        }

        var targetKey = QueueKey(target);
        double width = 0;
        foreach (var paper in DeepCapsulePapersInOrder())
        {
            if (QueueKey(paper) != targetKey)
            {
                continue;
            }
            if (_windows.TryGetValue(paper.Id, out var window))
            {
                width = Math.Max(width, window.DeepCapsuleRestingVisibleWidth);
            }
        }

        if (State.UseCapsuleCollapseAll)
        {
            var queueCount = DeepCapsulePapersInOrder().Count(p => QueueKey(p) == targetKey);
            if (queueCount > 0)
            {
                // During the first arrange the master HWND does not exist yet, so reserve the
                // standard pill width. Subsequent layouts use the master's actual localized,
                // DPI-aware text width.
                var masterWidth = _masterCapsules.TryGetValue(targetKey, out var master)
                    ? master.DesiredDockedWidth
                    : PaperLayoutDefaults.CapsuleWidth;
                width = Math.Max(width, masterWidth);
            }
        }

        return width;
    }

    // Reorder a capsule WITHIN its own (monitor, edge) queue. targetIndex is an index into that
    // queue's members (matching the per-queue slot the drop landed on), NOT the global capsule
    // list — with multiple queues those differ, so a global reorder would mis-place the capsule.
    public void ReorderDeepCapsule(PaperData paper, int targetIndex)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return;
        }

        var queueKey = QueueKey(paper);
        var queueMembers = DeepCapsulePapersInOrder().Where(p => QueueKey(p) == queueKey).ToList();
        var currentIndex = queueMembers.FindIndex(p => p.Id == paper.Id);
        if (currentIndex < 0 || queueMembers.Count == 0)
        {
            return;
        }

        targetIndex = Math.Clamp(targetIndex, 0, queueMembers.Count - 1);
        if (targetIndex == currentIndex)
        {
            ArrangeDeepCapsules(animate: true);
            return;
        }

        var draggedPaper = queueMembers[currentIndex];
        queueMembers.RemoveAt(currentIndex);
        targetIndex = Math.Clamp(targetIndex, 0, queueMembers.Count);
        queueMembers.Insert(targetIndex, draggedPaper);

        // Rebuild State.Papers: the slots occupied by THIS queue's members get refilled in the new
        // order; every other paper (other queues, non-capsule papers) stays exactly in place.
        var queueIds = new HashSet<string>(queueMembers.Select(p => p.Id), StringComparer.Ordinal);
        var reorderedPapers = new List<PaperData>(State.Papers.Count);
        var cursor = 0;
        foreach (var existing in State.Papers)
        {
            if (queueIds.Contains(existing.Id))
            {
                reorderedPapers.Add(queueMembers[cursor]);
                cursor++;
            }
            else
            {
                reorderedPapers.Add(existing);
            }
        }

        State.Papers = reorderedPapers;
        ArrangeDeepCapsules(animate: true);
        RefreshTrayMenu();
        MarkDirty();
    }

    public void PreviewDeepCapsuleReorder(PaperData paper, int targetIndex)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return;
        }

        var queueKey = QueueKey(paper);
        var queueMembers = DeepCapsulePapersInOrder().Where(p => QueueKey(p) == queueKey).ToList();
        var currentIndex = queueMembers.FindIndex(p => p.Id == paper.Id);
        if (currentIndex < 0 || queueMembers.Count <= 1)
        {
            return;
        }

        targetIndex = Math.Clamp(targetIndex, 0, queueMembers.Count - 1);
        var draggedPaper = queueMembers[currentIndex];
        queueMembers.RemoveAt(currentIndex);
        targetIndex = Math.Clamp(targetIndex, 0, queueMembers.Count);
        queueMembers.Insert(targetIndex, draggedPaper);

        var plan = EdgeCapsuleQueueCoordinator.Build(
            queueMembers.Select(member => new EdgeCapsuleQueueMember(member, queueKey)),
            State.UseCapsuleCollapseAll);
        if (plan.Queues.Count == 0)
        {
            return;
        }
        if (plan.Queues[0].HasMaster && IsCapsuleCollapseAllActiveForQueue(queueKey))
        {
            return;
        }

        foreach (var member in queueMembers)
        {
            if (member.Id == paper.Id ||
                !_windows.TryGetValue(member.Id, out var window) ||
                !ShouldPaperOccupyDeepCapsuleSlot(member, window))
            {
                continue;
            }

            window.PreviewDeepCapsulePlacement(plan.Placements[member.Id]);
        }
    }

    // Reassign a capsule to a different (monitor, edge) queue — the cross-edge / cross-monitor
    // drag. The paper keeps its identity; only its queue tag + position among the target queue's
    // members change. Order within State.Papers is rebuilt so the dragged paper lands at the slot
    // matching the drop height in the target queue.
    internal void MoveCapsuleToQueue(
        PaperData paper,
        string monitorDeviceName,
        string side,
        DeviceScreenPoint dropPoint)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return;
        }

        var normalizedSide = DeepCapsuleSides.Normalize(side);
        var normalizedMonitor = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(monitorDeviceName);
        if (!WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(normalizedMonitor, out var monitorGeometry))
        {
            return;
        }

        paper.CapsuleSide = normalizedSide;
        paper.CapsuleMonitorDeviceName = normalizedMonitor;

        // Members already in the target queue (excluding the dragged paper), in State.Papers order.
        var targetKey = QueueKey(normalizedMonitor, normalizedSide);
        var targetMembers = new List<PaperData>();
        foreach (var p in State.Papers)
        {
            if (p.Id == paper.Id || !p.IsVisible)
            {
                continue;
            }
            if (_windows.TryGetValue(p.Id, out var w) && ShouldPaperOccupyDeepCapsuleSlot(p, w) && QueueKey(p) == targetKey)
            {
                targetMembers.Add(p);
            }
        }

        // Insertion index by drop height against the target queue's monitor work area.
        var area = monitorGeometry.LocalWorkAreaDip;
        var dropY = monitorGeometry.DeviceYToLocalDip(dropPoint.Y);
        var targetRealCount = targetMembers.Count + 1;
        var visualOffset = State.UseCapsuleCollapseAll && targetRealCount > 0 ? 1 : 0;
        var startTop = EdgeCapsuleLayout.NormalizeStartTopMargin(
            DeepCapsuleStartTopMarginForQueue(normalizedMonitor,
                normalizedSide == DeepCapsuleSides.Left ? EdgeCapsuleEdge.Left : EdgeCapsuleEdge.Right),
            area,
            targetRealCount + visualOffset);
        var slotHeight = PaperLayoutDefaults.CapsuleHeight + EdgeCapsuleLayout.Gap;
        var firstTop = EdgeCapsuleLayout.TopForIndex(visualOffset, startTop, area, targetRealCount + visualOffset);
        var rawIndex = (int)Math.Floor((dropY - firstTop) / slotHeight + 0.5);
        var insertAt = Math.Clamp(rawIndex, 0, targetMembers.Count);

        // Rebuild State.Papers: drop the dragged paper, then re-insert it right before the target
        // queue member currently at insertAt (or at the end of that queue's run).
        var anchorPaper = insertAt < targetMembers.Count ? targetMembers[insertAt] : null;
        var rebuilt = new List<PaperData>(State.Papers.Count);
        foreach (var p in State.Papers)
        {
            if (p.Id == paper.Id)
            {
                continue;
            }
            if (anchorPaper != null && p.Id == anchorPaper.Id)
            {
                rebuilt.Add(paper);
            }
            rebuilt.Add(p);
        }
        if (anchorPaper == null)
        {
            // Append after the last target-queue member, or at the end if the queue was empty.
            if (targetMembers.Count > 0)
            {
                var lastId = targetMembers[^1].Id;
                var idx = rebuilt.FindIndex(p => p.Id == lastId);
                rebuilt.Insert(idx + 1, paper);
            }
            else
            {
                rebuilt.Add(paper);
            }
        }

        State.Papers = rebuilt;
        ArrangeDeepCapsules(animate: true);
        RefreshTrayMenu();
        SaveNow();
    }

    internal void MoveCapsuleQueue(
        string sourceMonitorDeviceName,
        string sourceSide,
        string targetMonitorDeviceName,
        string targetSide,
        DeviceScreenPoint dropPoint)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return;
        }

        var normalizedSourceSide = DeepCapsuleSides.Normalize(sourceSide);
        var normalizedSourceMonitor = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(sourceMonitorDeviceName);
        var normalizedTargetSide = DeepCapsuleSides.Normalize(targetSide);
        var normalizedTargetMonitor = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(targetMonitorDeviceName);
        var sourceKey = QueueKey(normalizedSourceMonitor, normalizedSourceSide);
        var targetKey = QueueKey(normalizedTargetMonitor, normalizedTargetSide);
        if (string.Equals(sourceKey, targetKey, StringComparison.Ordinal))
        {
            ArrangeDeepCapsules(animate: true);
            return;
        }

        if (!WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(normalizedTargetMonitor, out var targetGeometry))
        {
            return;
        }

        var sourceMembers = DeepCapsulePapersInOrder().Where(p => QueueKey(p) == sourceKey).ToList();
        if (sourceMembers.Count == 0)
        {
            return;
        }

        var targetHadMembers = DeepCapsulePapersInOrder().Any(p => QueueKey(p) == targetKey);
        foreach (var paper in sourceMembers)
        {
            paper.CapsuleSide = normalizedTargetSide;
            paper.CapsuleMonitorDeviceName = normalizedTargetMonitor;
        }

        if (!targetHadMembers)
        {
            if (IsCapsuleCollapseAllActiveForQueue(sourceKey))
            {
                State.CapsuleCollapseAllActiveQueues[targetKey] = true;
            }
            State.CapsuleCollapseAllActiveQueues.Remove(sourceKey);
            SyncLegacyCollapseAllActiveSummary();

            var area = targetGeometry.LocalWorkAreaDip;
            var dropY = targetGeometry.DeviceYToLocalDip(dropPoint.Y);
            var desiredStartTop = dropY - area.Top - PaperLayoutDefaults.CapsuleHeight / 2.0;
            var slotCount = sourceMembers.Count + (State.UseCapsuleCollapseAll ? 1 : 0);
            State.DeepCapsuleQueueStartTopMargins[targetKey] =
                EdgeCapsuleLayout.NormalizeStartTopMargin(desiredStartTop, area, slotCount);
            State.DeepCapsuleQueueStartTopMargins.Remove(sourceKey);

            if (_masterCapsules.Remove(sourceKey, out var sourceMaster) &&
                !_masterCapsules.ContainsKey(targetKey))
            {
                var targetEdge = normalizedTargetSide == DeepCapsuleSides.Left
                    ? EdgeCapsuleEdge.Left
                    : EdgeCapsuleEdge.Right;
                sourceMaster.SetQueue(targetEdge, normalizedTargetMonitor);
                _masterCapsules[targetKey] = sourceMaster;
            }
        }
        else
        {
            State.CapsuleCollapseAllActiveQueues.Remove(sourceKey);
            State.DeepCapsuleQueueStartTopMargins.Remove(sourceKey);
            SyncLegacyCollapseAllActiveSummary();
        }

        ArrangeDeepCapsules(animate: true);
        RefreshTrayMenu();
        SaveNow();
    }

    public void UpdateGeometry(PaperData paper, Window window)
    {
        if (window is PaperWindow { SuppressGeometrySave: true })
        {
            return;
        }

        if (window is PaperWindow { UsesNonPaperGeometry: true })
        {
            return;
        }

        if (double.IsNaN(window.Left) || double.IsNaN(window.Top))
        {
            return;
        }

        if (State.RememberDeepCapsuleExpandedPosition &&
            window is PaperWindow { ShouldSaveDeepCapsuleExpandedGeometry: true } &&
            window.WindowState != WindowState.Maximized)
        {
            UpdateDeepCapsuleExpandedGeometry(paper, window);
            return;
        }

        if (window is PaperWindow paperWindow &&
            paperWindow.TryGetSnappedPresentationBoundsForGeometrySave(out _))
        {
            return;
        }

        // While collapsed the window reports capsule geometry. Simple capsule mode
        // intentionally persists the capsule's own position through paper.X/Y (that is
        // where ShowPaper restores it from), so position is still saved — but the capsule's
        // width/height must never overwrite the expanded paper's size.
        paper.X = Math.Round(window.Left);
        paper.Y = Math.Round(window.Top);
        if (!paper.IsCollapsed)
        {
            paper.Width = Math.Round(Math.Max(window.ActualWidth > 0 ? window.ActualWidth : window.Width, PaperLayoutDefaults.MinWidth));
            paper.Height = Math.Round(Math.Max(window.ActualHeight > 0 ? window.ActualHeight : window.Height, PaperLayoutDefaults.MinHeight));
        }
        MarkDirty();
    }

    internal bool TryGetRememberedDeepCapsuleExpandedGeometry(
        PaperData paper,
        double fallbackWidth,
        double fallbackHeight,
        out PaperRestoreGeometry geometry)
    {
        geometry = default;
        if (!TryGetUnclampedDeepCapsuleExpandedGeometry(
                paper, fallbackWidth, fallbackHeight, out var rememberedRect, out _))
        {
            return false;
        }

        var savedScale = paper.DeepCapsuleExpandedDpiScale is double scale && double.IsFinite(scale) && scale > 0
            ? scale
            : WindowWorkAreaHelper.SystemDpiScale().ScaleX;
        if (!PaperRestoreGeometry.TryGetDeviceBounds(rememberedRect, savedScale, out var deviceBounds) ||
            !WindowWorkAreaHelper.TryGetMonitorGeometryForDeviceBounds(deviceBounds, out var monitor))
        {
            return false;
        }

        geometry = PaperRestoreGeometry.ClampToMonitor(deviceBounds, rememberedRect.Width, rememberedRect.Height, monitor);
        return true;
    }

    // Restore and startup readiness must agree about which saved snapshot is still usable.
    // Keep its original rectangle until display enumeration has had a chance to settle.
    private bool TryGetUnclampedDeepCapsuleExpandedGeometry(
        PaperData paper,
        double fallbackWidth,
        double fallbackHeight,
        out Rect bounds,
        out Point screenCenter)
    {
        bounds = default;
        screenCenter = default;
        if (!State.RememberDeepCapsuleExpandedPosition ||
            !paper.DeepCapsuleExpandedX.HasValue ||
            !paper.DeepCapsuleExpandedY.HasValue ||
            !paper.DeepCapsuleExpandedWidth.HasValue ||
            !paper.DeepCapsuleExpandedHeight.HasValue)
        {
            return false;
        }

        var currentSide = DeepCapsuleSides.Normalize(paper.CapsuleSide);
        var currentMonitor = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(paper.CapsuleMonitorDeviceName);
        var rememberedSide = DeepCapsuleSides.Normalize(paper.DeepCapsuleExpandedSide);
        var rememberedMonitor = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(paper.DeepCapsuleExpandedMonitorDeviceName);
        if (rememberedSide != currentSide ||
            !string.Equals(rememberedMonitor, currentMonitor, StringComparison.Ordinal))
        {
            return false;
        }

        if (!IsFinite(paper.DeepCapsuleExpandedX.Value) ||
            !IsFinite(paper.DeepCapsuleExpandedY.Value))
        {
            return false;
        }

        // The remembered monitor/side identify the edge queue that owns this memory, not
        // the screen the expanded paper must stay on. Resolve that screen from the saved
        // paper rectangle before clamping, so cross-monitor positions can be restored.
        var rememberedWidth = ClampPaperDimension(
            paper.DeepCapsuleExpandedWidth.Value,
            fallbackWidth,
            PaperLayoutDefaults.MinWidth,
            double.MaxValue);
        var rememberedHeight = ClampPaperDimension(
            paper.DeepCapsuleExpandedHeight.Value,
            fallbackHeight,
            PaperLayoutDefaults.MinHeight,
            double.MaxValue);
        bounds = new Rect(
            paper.DeepCapsuleExpandedX.Value,
            paper.DeepCapsuleExpandedY.Value,
            rememberedWidth,
            rememberedHeight);
        // Old data did not capture DPI and cannot disambiguate every mixed-DPI position.
        // Keep its system-DPI interpretation until a real expanded HWND supplies a new snapshot.
        var savedScale = paper.DeepCapsuleExpandedDpiScale is double scale && double.IsFinite(scale) && scale > 0
            ? scale
            : WindowWorkAreaHelper.SystemDpiScale().ScaleX;
        if (!PaperRestoreGeometry.TryGetDeviceBounds(bounds, savedScale, out var deviceBounds))
        {
            return false;
        }

        // WorkAreaForDevice uses system-DPI coordinates. The saved rectangle belongs to
        // the capture monitor's DPI, so only this readiness comparison needs the projection.
        var center = WindowWorkAreaHelper.DeviceScreenPointToDip(new DeviceScreenPoint(
            deviceBounds.Left + deviceBounds.Width / 2.0,
            deviceBounds.Top + deviceBounds.Height / 2.0));
        screenCenter = new Point(center.X, center.Y);
        return true;
    }

    internal void UpdateDeepCapsuleExpandedGeometry(PaperData paper, Window window)
    {
        if (!WindowNative.TryGetWindowDeviceBounds(window, out var bounds) ||
            !WindowWorkAreaHelper.TryGetMonitorGeometryForWindowHandle(
                new System.Windows.Interop.WindowInteropHelper(window).Handle, out var monitor))
        {
            return;
        }

        var scale = monitor.DpiScaleX;
        paper.DeepCapsuleExpandedX = bounds.Left / scale;
        paper.DeepCapsuleExpandedY = bounds.Top / scale;
        paper.DeepCapsuleExpandedWidth = Math.Max(bounds.Width / scale, PaperLayoutDefaults.MinWidth);
        paper.DeepCapsuleExpandedHeight = Math.Max(bounds.Height / scale, PaperLayoutDefaults.MinHeight);
        paper.DeepCapsuleExpandedDpiScale = scale;
        paper.DeepCapsuleExpandedSide = DeepCapsuleSides.Normalize(paper.CapsuleSide);
        paper.DeepCapsuleExpandedMonitorDeviceName = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(paper.CapsuleMonitorDeviceName);
        MarkDirty();
    }

    // A queue is identified by (monitor device, edge). All docked capsules sharing the same
    // pair form one vertical stack with its own master pill. At runtime, a disconnected monitor
    // falls back to the primary queue so unplugging a screen cannot leave duplicate masters on
    // the same physical edge; the paper's persisted monitor tag is left intact for reconnects.
    private static string LiveQueueMonitorDeviceName(string monitorDeviceName)
    {
        var normalized = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(monitorDeviceName);
        if (string.IsNullOrEmpty(normalized))
        {
            return "";
        }

        return WindowWorkAreaHelper.WorkAreaForDevice(normalized).HasValue
            ? normalized
            : "";
    }

    private static string QueueKey(string monitorDeviceName, string side)
        => $"{LiveQueueMonitorDeviceName(monitorDeviceName)}|{(side == DeepCapsuleSides.Left ? DeepCapsuleSides.Left : DeepCapsuleSides.Right)}";

    private static string QueueKey(PaperData paper) => QueueKey(paper.CapsuleMonitorDeviceName, paper.CapsuleSide);

    private bool IsCapsuleCollapseAllActiveForQueue(string queueKey)
    {
        return State.CapsuleCollapseAllActiveQueues.TryGetValue(queueKey, out var active) && active;
    }

    private void MigrateLegacyCollapseAllActiveQueues(IEnumerable<string> liveQueueKeys)
    {
        var liveKeys = liveQueueKeys.ToList();
        if (!State.CapsuleCollapseAllActive ||
            liveKeys.Any(key => State.CapsuleCollapseAllActiveQueues.ContainsKey(key)))
        {
            return;
        }

        foreach (var key in liveKeys)
        {
            State.CapsuleCollapseAllActiveQueues[key] = true;
        }
        SyncLegacyCollapseAllActiveSummary();
    }

    private void RemoveStaleCollapseAllActiveQueues(IEnumerable<string> liveQueueKeys)
    {
        if (State.CapsuleCollapseAllActiveQueues.Count == 0)
        {
            return;
        }

        var live = liveQueueKeys.ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var staleKey in State.CapsuleCollapseAllActiveQueues.Keys.Where(key => !live.Contains(key)).ToList())
        {
            if (TryGetDisconnectedQueueFallbackKey(staleKey, out var fallbackKey) &&
                live.Contains(fallbackKey) &&
                State.CapsuleCollapseAllActiveQueues.TryGetValue(staleKey, out var active) &&
                active)
            {
                State.CapsuleCollapseAllActiveQueues[fallbackKey] = true;
                changed = true;
                continue;
            }

            State.CapsuleCollapseAllActiveQueues.Remove(staleKey);
            changed = true;
        }
        if (changed)
        {
            SyncLegacyCollapseAllActiveSummary();
        }
    }

    private bool TryGetDisconnectedQueueFallbackKey(string queueKey, out string fallbackKey)
    {
        fallbackKey = "";
        var separator = queueKey.LastIndexOf('|');
        if (separator <= 0 || separator >= queueKey.Length - 1)
        {
            return false;
        }

        var monitor = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(queueKey[..separator]);
        if (string.IsNullOrEmpty(monitor) || WindowWorkAreaHelper.WorkAreaForDevice(monitor).HasValue)
        {
            return false;
        }

        var side = queueKey[(separator + 1)..] == DeepCapsuleSides.Left
            ? DeepCapsuleSides.Left
            : DeepCapsuleSides.Right;
        if (!DeepCapsulePapersInOrder().Any(p =>
                string.Equals(WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(p.CapsuleMonitorDeviceName), monitor, StringComparison.Ordinal) &&
                DeepCapsuleSides.Normalize(p.CapsuleSide) == side))
        {
            return false;
        }

        fallbackKey = QueueKey("", side);
        return true;
    }

    private void SyncLegacyCollapseAllActiveSummary()
    {
        State.CapsuleCollapseAllActive = State.CapsuleCollapseAllActiveQueues.Count > 0;
    }

    public void ArrangeDeepCapsules(
        bool animate = false,
        bool flushInitialPresentations = false)
    {
        if (HasDeepCapsuleReorderDragInProgress())
        {
            _deepCapsuleArrangeGate.Defer(animate);
            return;
        }

        animate = _deepCapsuleArrangeGate.Consume(animate);
        animate = animate && AnimationHelper.IsEnabled;
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            foreach (var window in _windows.Values)
            {
                window.DetachFromDeepCapsuleStack();
            }
            DestroyAllMasterCapsules();
            HideAllFullscreenEdgeStrips();
            _queueScrollOffsetsDip.Clear();
            return;
        }

        var capsulePapers = DeepCapsulePapersInOrder();

        var plan = EdgeCapsuleQueueCoordinator.Build(
            capsulePapers.Select(paper => new EdgeCapsuleQueueMember(paper, QueueKey(paper))),
            State.UseCapsuleCollapseAll);
        var queueKeys = plan.Queues.Select(queue => queue.Key).ToList();
        RemoveStaleCollapseAllActiveQueues(queueKeys);
        MigrateLegacyCollapseAllActiveQueues(queueKeys);
        NormalizeQueueScrollOffsets(plan);

        var pulseStrip = _pulseFullscreenStripOnNextSync;
        _pulseFullscreenStripOnNextSync = false;

        if (flushInitialPresentations)
        {
            // The master owns slot 0, so startup creates it before publishing the real slots.
            // Suppress its standalone fade so the complete queue reaches the first frame together.
            SyncMasterCapsules(plan, animate: false);
        }

        foreach (var paper in State.Papers)
        {
            if (!_windows.TryGetValue(paper.Id, out var window))
            {
                continue;
            }

            if (ShouldPaperOccupyDeepCapsuleSlot(paper, window))
            {
                var key = QueueKey(paper);
                if (!plan.Placements.TryGetValue(paper.Id, out var placement))
                {
                    window.DetachFromDeepCapsuleStack();
                    continue;
                }
                var concealedByFullscreen = IsQueueConcealedByFullscreen(key);
                var retracted = concealedByFullscreen ||
                    (placement.VisualOffset > 0 && IsCapsuleCollapseAllActiveForQueue(key));
                if (retracted)
                {
                    window.RetractIntoMaster(placement, animate);
                }
                else if (paper.IsCollapsed)
                {
                    window.ApplyDeepCapsulePlacement(placement, animate);
                }
                else
                {
                    window.ApplyExpandedDeepCapsuleSlotPlacement(
                        placement,
                        animate,
                        deferInitialPresentation: flushInitialPresentations);
                }
            }
            else
            {
                if (!paper.IsVisible && window.IsDeepCapsuleLeavingQueue)
                {
                    continue;
                }

                window.DetachFromDeepCapsuleStack();
            }
        }

        if (flushInitialPresentations)
        {
            foreach (var queue in plan.Queues)
            {
                foreach (var paper in queue.Papers)
                {
                    if (_windows.TryGetValue(paper.Id, out var window) &&
                        ShouldPaperOccupyDeepCapsuleSlot(paper, window))
                    {
                        window.FlushStartupDeepCapsulePresentation();
                    }
                }
            }
        }

        if (!flushInitialPresentations)
        {
            SyncMasterCapsules(plan, animate);
        }

        SyncFullscreenEdgeStrips(plan, pulseStrip);
    }

    // Reconcile one master pill per non-empty queue (when collapse-all is on). Creates/updates the
    // masters for live queues and closes masters whose queue disappeared.
    private void SyncMasterCapsules(EdgeCapsuleQueuePlan plan, bool animate)
    {
        if (!State.UseCapsuleCollapseAll)
        {
            DestroyAllMasterCapsules();
            return;
        }

        var liveKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var queue in plan.Queues)
        {
            var key = queue.Key;
            var papers = queue.Papers;
            if (papers.Count == 0)
            {
                continue;
            }

            liveKeys.Add(key);
            var sample = papers[0];
            var edge = sample.CapsuleSide == DeepCapsuleSides.Left ? EdgeCapsuleEdge.Left : EdgeCapsuleEdge.Right;
            var monitor = sample.CapsuleMonitorDeviceName;
            var retracted = IsCapsuleCollapseAllActiveForQueue(key);
            var concealed = IsQueueConcealedByFullscreen(key);

            if (!_masterCapsules.TryGetValue(key, out var master))
            {
                master = new MasterCapsuleWindow(this, edge, monitor);
                _masterCapsules[key] = master;
                if (concealed)
                {
                    master.SetFullscreenConcealed(true, animate: false);
                    master.UpdateState(papers.Count, retracted, animate: false);
                }
                else
                {
                    master.ShowPlaced(papers.Count, retracted, animate);
                }
            }
            else
            {
                master.SetQueue(edge, monitor);
                master.SetFullscreenConcealed(concealed, animate);
                if (!concealed)
                {
                    master.UpdateState(papers.Count, retracted, animate);
                }
            }
        }

        if (liveKeys.Count == 0)
        {
            DestroyAllMasterCapsules();
            return;
        }

        // Close masters for queues that no longer exist.
        foreach (var staleKey in _masterCapsules.Keys.Where(k => !liveKeys.Contains(k)).ToList())
        {
            State.CapsuleCollapseAllActiveQueues.Remove(staleKey);
            _masterCapsules[staleKey].CloseForReal();
            _masterCapsules.Remove(staleKey);
        }
        SyncLegacyCollapseAllActiveSummary();
    }

    private void DestroyAllMasterCapsules()
    {
        // Collapsing the masters must never strand retracted capsules off-screen at Opacity 0.
        if (State.CapsuleCollapseAllActive || State.CapsuleCollapseAllActiveQueues.Count > 0)
        {
            State.CapsuleCollapseAllActive = false;
            State.CapsuleCollapseAllActiveQueues.Clear();
        }

        if (_masterCapsules.Count == 0)
        {
            return;
        }

        foreach (var master in _masterCapsules.Values)
        {
            master.CloseForReal();
        }
        _masterCapsules.Clear();
    }

    // Toggle whether the real capsules are retracted behind the master pill.
    public void ToggleCapsuleCollapseAllActive(string monitorDeviceName, EdgeCapsuleEdge edge)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode || !State.UseCapsuleCollapseAll)
        {
            return;
        }

        var side = edge == EdgeCapsuleEdge.Left ? DeepCapsuleSides.Left : DeepCapsuleSides.Right;
        var key = QueueKey(monitorDeviceName, side);
        var active = !IsCapsuleCollapseAllActiveForQueue(key);
        if (active)
        {
            State.CapsuleCollapseAllActiveQueues[key] = true;
        }
        else
        {
            State.CapsuleCollapseAllActiveQueues.Remove(key);
        }
        SyncLegacyCollapseAllActiveSummary();
        ArrangeDeepCapsules(animate: true);
        SaveNow();
    }

    private void ToggleCapsuleCollapseAll()
    {
        State.UseCapsuleCollapseAll = !State.UseCapsuleCollapseAll;

        if (!State.UseCapsuleCollapseAll)
        {
            // Disabling the master only clears retraction, not the user's queue positions.
            State.CapsuleCollapseAllActive = false;
            State.CapsuleCollapseAllActiveQueues.Clear();
        }

        // Collapse-all rides on top of edge-aligned capsules; enabling it implies both prerequisites.
        if (State.UseCapsuleCollapseAll && (!State.UseCapsuleMode || !State.UseDeepCapsuleMode))
        {
            State.UseCapsuleMode = true;
            State.UseDeepCapsuleMode = true;
            foreach (var window in _windows.Values)
            {
                window.UpdateCapsuleMode();
                window.UpdateDeepCapsuleMode();
            }
        }

        ArrangeDeepCapsules(animate: true);
        SaveNow();
        RebuildTrayMenu();
        RefreshSettingsCapsuleToggleStates();
    }

    private List<PaperData> DeepCapsulePapersInOrder()
    {
        var papers = new List<PaperData>();
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return papers;
        }

        foreach (var paper in State.Papers)
        {
            if (!paper.IsVisible)
            {
                continue;
            }

            if (!_windows.TryGetValue(paper.Id, out var window))
            {
                continue;
            }

            if (ShouldPaperOccupyDeepCapsuleSlot(paper, window))
            {
                papers.Add(paper);
            }
        }

        return papers;
    }

    private bool ShouldPaperOccupyDeepCapsuleSlot(PaperData paper, PaperWindow window)
    {
        if (!paper.IsVisible || !CanPaperDisplayAsCapsule(paper))
        {
            return false;
        }

        if (paper.IsCollapsed)
        {
            return true;
        }

        return State.UseDeepCapsuleMode &&
            State.ShowDeepCapsuleWhileExpanded &&
            (window.HasVisibleSurface || _isPreparingStartupEdgeCapsules);
    }

    public void MarkDirty()
    {
        if (IsExiting || _suppressDirty)
        {
            return;
        }

        Interlocked.Increment(ref _stateRevision);
        if (!_hasPendingDirty)
        {
            _hasPendingDirty = true;
            _forceSaveTimer.Stop();
            _forceSaveTimer.Start();
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void SaveNow(bool sync = false)
    {
        if (!IsExiting)
        {
            _ = TrySaveNow(sync);
        }
    }

    private bool TrySaveNow(bool sync)
    {
        long? attemptedVersion = null;
        try
        {
            _saveTimer.Stop();
            _forceSaveTimer.Stop();
            _hasPendingDirty = false;
            CommitPendingNoteContentsForSave();
            NotifyCrossSyncStateSaved();
            var version = Interlocked.Increment(ref _saveVersion);
            attemptedVersion = version;
            var stateRevision = Interlocked.Read(ref _stateRevision);
            var json = _store.SerializeState(State);
            if (sync)
            {
                _store.SaveJsonSync(json, version);
                if (!IsExiting)
                {
                    TryReleaseUnreferencedImageCache();
                }
                _hasShownSaveFailure = false;
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _store.SaveJsonAsync(json, version);
                        Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                        {
                            if (!IsExiting &&
                                version == Interlocked.Read(ref _saveVersion) &&
                                stateRevision == Interlocked.Read(ref _stateRevision))
                            {
                                TryReleaseUnreferencedImageCache();
                            }
                            _hasShownSaveFailure = false;
                        }));
                    }
                    catch (Exception ex)
                    {
                        Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                        {
                            HandleSaveFailure(ex, version);
                        }));
                    }
                });
            }

            return true;
        }
        catch (Exception ex)
        {
            HandleSaveFailure(ex, attemptedVersion);
            return false;
        }
    }

    internal void CommitPendingNoteContentsForSave()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            // Note commit touches WPF controls; only run on the UI thread.
            return;
        }

        foreach (var window in _windows.Values)
        {
            window.CommitPendingNoteContentForSave();
        }
    }

    private void TryReleaseUnreferencedImageCache()
    {
        try
        {
            _imageStore.ReleaseUnreferencedBitmapCache(State);
        }
        catch
        {
            // Decoded-image cache cleanup is optional; the saved note data remains authoritative.
        }
    }

    /// <summary>
    /// Runs startup GC when protection ids can be collected. Returns that set for free-id reuse,
    /// or null when collection is skipped/failed so reuse must stay off.
    /// </summary>
    private IReadOnlySet<string>? TryCollectUnprotectedImages()
    {
        try
        {
            if (!_store.TryCollectProtectedImageIds(State, out var protectedImageIds))
            {
                return null;
            }

            _imageStore.CollectUnprotectedImages(protectedImageIds);
            return protectedImageIds;
        }
        catch
        {
            // Collection is optional and destructive; any uncertainty keeps the image bytes
            // and disables free-id reuse for this startup.
            return null;
        }
    }

    private static Style BuildDialogButtonStyle()
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 4, 10, 4)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Theme.TextBrush));
        style.Setters.Add(new Setter(Control.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(Control.FontSizeProperty, AppTypography.Scale(13)));

        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bd";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };

        var mouseOver = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        mouseOver.Setters.Add(new Setter(Control.BackgroundProperty, Theme.HoverBrush));

        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.7));

        template.Triggers.Add(mouseOver);
        template.Triggers.Add(pressed);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));

        return style;
    }

    private void HandleSaveFailure(Exception ex, long? failedVersion = null)
    {
        if (IsExiting)
        {
            return;
        }

        // If nothing newer has superseded this attempt, keep trying after the force interval
        // so a transient write failure does not drop the dirty state permanently.
        ArmSaveRetryIfNeeded(failedVersion);

        if (!_hasShownSaveFailure && !_ignoreSaveFailures)
        {
            _hasShownSaveFailure = true;
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (IsExiting)
                {
                    return;
                }

                var dlg = new Window
                {
                    Title = Strings.Get("SaveFailureTitle"),
                    Width = 360,
                    Height = 180,
                    WindowStyle = WindowStyle.None,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    AllowsTransparency = true,
                    Background = Brushes.Transparent,
                    Topmost = true
                };
                AppTypography.ApplyTextRendering(dlg);
                var border = new Border
                {
                    Background = Theme.PaperBrush,
                    BorderBrush = Theme.PaperBorderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(20)
                };
                var grid = new Grid();
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var txt = new TextBlock
                {
                    Text = Strings.Format("SaveFailureMessage", ex.Message),
                    Foreground = Theme.TextBrush,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = AppTypography.Scale(14)
                };
                grid.Children.Add(txt);
                var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                Grid.SetRow(btnPanel, 1);
                var btnOk = new Button { Content = Strings.Get("CommonOk"), Width = 80, Margin = new Thickness(0, 0, 10, 0), Style = BuildDialogButtonStyle() };
                btnOk.Click += (s, e) =>
                {
                    _hasShownSaveFailure = false;
                    dlg.Close();
                };
                var btnIgnore = new Button { Content = Strings.Get("SaveFailureIgnore"), Width = 110, Style = BuildDialogButtonStyle() };
                btnIgnore.Click += (s, e) => { _ignoreSaveFailures = true; dlg.Close(); };
                btnPanel.Children.Add(btnOk);
                btnPanel.Children.Add(btnIgnore);
                grid.Children.Add(btnPanel);
                border.Child = grid;
                dlg.Content = border;
                dlg.ShowDialog();
            });
        }
    }

    private void ArmSaveRetryIfNeeded(long? failedVersion)
    {
        if (IsExiting)
        {
            return;
        }

        if (failedVersion is long version &&
            version != Interlocked.Read(ref _saveVersion))
        {
            return;
        }

        if (!_hasPendingDirty)
        {
            _hasPendingDirty = true;
            _forceSaveTimer.Stop();
            _forceSaveTimer.Start();
            return;
        }

        if (!_forceSaveTimer.IsEnabled)
        {
            _forceSaveTimer.Start();
        }
    }

    private static void ShowPaperLimitDialog()
    {
        var dialog = new Window
        {
            Title = Strings.Get("PaperLimitTitle"),
            Width = 340,
            Height = 176,
            MinWidth = 340,
            MinHeight = 176,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true
        };
        AppTypography.ApplyTextRendering(dialog);

        var root = new Border
        {
            Background = Theme.PaperBrush,
            BorderBrush = Theme.PaperBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18),
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 2,
                Opacity = 0.22
            }
        };

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            Text = Strings.Get("PaperLimitTitle"),
            Foreground = Theme.TextBrush,
            FontSize = AppTypography.Scale(16),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        };

        var message = new TextBlock
        {
            Text = Strings.Get("PaperLimitMessage"),
            Foreground = Theme.WeakTextBrush,
            FontSize = AppTypography.Scale(13),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };

        var ok = new Button
        {
            Content = Strings.Get("CommonOk"),
            MinWidth = 72,
            Style = BuildDialogButtonStyle()
        };
        ok.Click += (_, _) => dialog.Close();
        buttons.Children.Add(ok);

        Grid.SetRow(title, 0);
        Grid.SetRow(message, 1);
        Grid.SetRow(buttons, 2);

        layout.Children.Add(title);
        layout.Children.Add(message);
        layout.Children.Add(buttons);

        root.Child = layout;
        dialog.Content = root;
        dialog.ShowDialog();
    }

    private bool IsPaperShown(PaperData paper)
    {
        return paper.IsVisible && _windows.TryGetValue(paper.Id, out var window) && window.HasVisibleSurface;
    }

    private bool EnsurePapersOnScreen()
    {
        var changed = false;
        for (var i = 0; i < State.Papers.Count; i++)
        {
            changed |= RescuePaperIfOffScreen(State.Papers[i], i);
        }

        return changed;
    }

    private static bool RescuePaperIfOffScreen(PaperData paper, int offsetIndex)
    {
        var area = WorkAreaForPaper(paper);
        var persistedSnapTile = LooksLikePersistedSnapTileGeometry(paper, area);
        var originalWidth = paper.Width;
        var originalHeight = paper.Height;
        paper.Width = ClampPaperDimension(
            paper.Width,
            paper.Type == PaperTypes.Note ? PaperLayoutDefaults.NoteDefaultWidth : PaperLayoutDefaults.TodoDefaultWidth,
            PaperLayoutDefaults.MinWidth,
            Math.Max(PaperLayoutDefaults.MinWidth, area.Width - 80));
        paper.Height = ClampPaperDimension(
            paper.Height,
            paper.Type == PaperTypes.Note ? PaperLayoutDefaults.NoteDefaultHeight : PaperLayoutDefaults.TodoDefaultHeight,
            PaperLayoutDefaults.MinHeight,
            Math.Max(PaperLayoutDefaults.MinHeight, area.Height - 80));
        var resized = DimensionChanged(originalWidth, paper.Width) ||
            DimensionChanged(originalHeight, paper.Height);

        if (persistedSnapTile)
        {
            PlacePaperInWorkArea(paper, area, offsetIndex);
            return true;
        }

        var clamped = ClampPaperToWorkArea(paper, area);

        if (IsPaperUsablyInsideWorkArea(paper, area))
        {
            return resized || clamped;
        }

        PlacePaperInWorkArea(paper, area, offsetIndex);
        return true;
    }

    private static double ClampPaperDimension(double value, double fallback, double min, double max)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
        {
            value = fallback;
        }

        return Math.Clamp(value, min, max);
    }

    private static bool DimensionChanged(double oldValue, double newValue)
    {
        if (double.IsNaN(oldValue) || double.IsInfinity(oldValue))
        {
            return true;
        }

        return Math.Abs(newValue - oldValue) > 0.001;
    }

    private static bool ClampPaperToWorkArea(PaperData paper, Rect area)
    {
        if (!IsFinite(paper.X) || !IsFinite(paper.Y) || area.Width <= 0 || area.Height <= 0)
        {
            return false;
        }

        const double margin = 8;
        var minX = area.Left + margin;
        var maxX = Math.Max(minX, area.Right - paper.Width - margin);
        var minY = area.Top + margin;
        var maxY = Math.Max(minY, area.Bottom - paper.Height - margin);

        var newX = Math.Clamp(paper.X, minX, maxX);
        var newY = Math.Clamp(paper.Y, minY, maxY);
        var changed = Math.Abs(newX - paper.X) > 0.001 || Math.Abs(newY - paper.Y) > 0.001;

        paper.X = newX;
        paper.Y = newY;
        return changed;
    }

    private static bool IsPaperUsablyInsideWorkArea(PaperData paper, Rect area)
    {
        if (!IsFinite(paper.X) || !IsFinite(paper.Y) || !IsFinite(paper.Width) || !IsFinite(paper.Height))
        {
            return false;
        }

        var paperRect = new Rect(
            paper.X,
            paper.Y,
            Math.Max(paper.Width, 80),
            Math.Max(paper.Height, 80));

        return area.Contains(paperRect.TopLeft) &&
               paperRect.Right <= area.Right + 0.001 &&
               paperRect.Bottom <= area.Bottom + 0.001;
    }

    private static void PlacePaperInWorkArea(PaperData paper, Rect area, int offsetIndex)
    {
        const double margin = 40;
        var offset = Math.Min(Math.Max(offsetIndex, 0), 8) * 22;

        var minX = area.Left + margin;
        var maxX = Math.Max(minX, area.Right - paper.Width - margin);
        var minY = area.Top + margin;
        var maxY = Math.Max(minY, area.Bottom - paper.Height - margin);

        paper.X = Math.Round(Math.Clamp(area.Left + margin + offset, minX, maxX));
        paper.Y = Math.Round(Math.Clamp(area.Top + margin + offset, minY, maxY));
    }

    // Center a paper on the current mouse pointer (global screen DIP), clamped into that
    // monitor's work area. Used by shortcut/tray create and optional edge-queue open-at-cursor.
    public bool TryCreateCursorPaperPlacement(double width, double height, out double left, out double top)
    {
        left = 0;
        top = 0;
        if (!WindowNative.TryGetCursorScreenPosition(out var cursorDevice) ||
            WindowWorkAreaHelper.MonitorAtDeviceScreenPoint(cursorDevice) is not { } monitor)
        {
            return false;
        }

        var dip = WindowWorkAreaHelper.DeviceScreenPointToDip(cursorDevice);
        const double margin = 8;
        var area = monitor.WorkArea;
        if (area.Width <= 0 || area.Height <= 0)
        {
            return false;
        }

        var w = Math.Max(width, PaperLayoutDefaults.MinWidth);
        var h = Math.Max(height, PaperLayoutDefaults.MinHeight);
        w = Math.Min(w, Math.Max(PaperLayoutDefaults.MinWidth, area.Width - (margin * 2)));
        h = Math.Min(h, Math.Max(PaperLayoutDefaults.MinHeight, area.Height - (margin * 2)));

        var minX = area.Left + margin;
        var maxX = Math.Max(minX, area.Right - w - margin);
        var minY = area.Top + margin;
        var maxY = Math.Max(minY, area.Bottom - h - margin);

        left = Math.Round(Math.Clamp(dip.X - (w / 2.0), minX, maxX));
        top = Math.Round(Math.Clamp(dip.Y - (h / 2.0), minY, maxY));
        return true;
    }

    private void NudgeNewPaperAwayFromExistingPapers(PaperData paper, Rect area)
    {
        const double margin = 40;
        const double step = 22;
        var minX = area.Left + margin;
        var maxX = Math.Max(minX, area.Right - paper.Width - margin);
        var minY = area.Top + margin;
        var maxY = Math.Max(minY, area.Bottom - paper.Height - margin);
        ApplyNewPaperCapsuleStripBounds(paper, area, paper.Width, ref minX, ref maxX);

        bool Occupied(double x, double y) =>
            State.Papers.Any(p => Math.Abs(p.X - x) < 5 && Math.Abs(p.Y - y) < 5);

        var x = paper.X;
        var y = paper.Y;
        var wrapped = false;
        for (var attempts = 0; attempts <= State.Papers.Count && Occupied(x, y); attempts++)
        {
            x += step;
            y += step;
            if (x > maxX || y > maxY)
            {
                if (wrapped)
                {
                    break;
                }
                wrapped = true;
                x = minX;
                y = minY;
            }
        }

        paper.X = Math.Round(x);
        paper.Y = Math.Round(y);
    }

    private static bool LooksLikePersistedSnapTileGeometry(PaperData paper, Rect area)
    {
        if (!IsFinite(paper.X) ||
            !IsFinite(paper.Y) ||
            !IsFinite(paper.Width) ||
            !IsFinite(paper.Height) ||
            paper.Width <= 0 ||
            paper.Height <= 0 ||
            area.Width <= 0 ||
            area.Height <= 0)
        {
            return false;
        }

        const double tolerance = 1.0;
        var rect = new Rect(paper.X, paper.Y, paper.Width, paper.Height);
        bool nearLeft = Math.Abs(rect.Left - area.Left) <= tolerance;
        bool nearTop = Math.Abs(rect.Top - area.Top) <= tolerance;
        bool nearRight = Math.Abs(rect.Right - area.Right) <= tolerance;
        bool nearBottom = Math.Abs(rect.Bottom - area.Bottom) <= tolerance;
        bool halfWidth = Math.Abs(rect.Width - area.Width / 2) <= tolerance;
        bool halfHeight = Math.Abs(rect.Height - area.Height / 2) <= tolerance;
        bool fullWidth = Math.Abs(rect.Width - area.Width) <= tolerance;
        bool fullHeight = Math.Abs(rect.Height - area.Height) <= tolerance;

        return (fullWidth && fullHeight && nearLeft && nearTop && nearRight && nearBottom) ||
            (fullHeight && halfWidth && nearTop && nearBottom && (nearLeft || nearRight)) ||
            (fullWidth && halfHeight && nearLeft && nearRight && (nearTop || nearBottom)) ||
            (halfWidth && halfHeight && (nearLeft || nearRight) && (nearTop || nearBottom));
    }

    private static bool IsFinite(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private static Rect WorkAreaForPaper(PaperData paper)
    {
        if (IsFinite(paper.X) &&
            IsFinite(paper.Y) &&
            IsFinite(paper.Width) &&
            IsFinite(paper.Height) &&
            paper.Width > 0 &&
            paper.Height > 0)
        {
            return WindowWorkAreaHelper.WorkAreaFor(new Rect(paper.X, paper.Y, paper.Width, paper.Height));
        }

        return SystemParameters.WorkArea;
    }

    // Per-queue vertical rest position, keyed by (monitor, edge). Falls back to the legacy global
    // margin when a queue has no stored value, so old configs are unchanged and a queue's first
    // slide forks it from the global default.
    public double DeepCapsuleStartTopMarginFor(PaperData paper)
    {
        var edge = paper.CapsuleSide == DeepCapsuleSides.Left ? EdgeCapsuleEdge.Left : EdgeCapsuleEdge.Right;
        return DeepCapsuleStartTopMarginForQueue(paper.CapsuleMonitorDeviceName, edge);
    }

    public double DeepCapsuleStartTopMarginForQueue(string monitorDeviceName, EdgeCapsuleEdge edge)
    {
        var key = QueueKey(monitorDeviceName, edge == EdgeCapsuleEdge.Left ? DeepCapsuleSides.Left : DeepCapsuleSides.Right);
        return State.DeepCapsuleQueueStartTopMargins.TryGetValue(key, out var m)
            ? m
            : State.DeepCapsuleStartTopMargin;
    }

    internal double DeepCapsuleQueueScrollOffsetFor(PaperData paper)
    {
        var key = QueueKey(paper);
        return _queueScrollOffsetsDip.TryGetValue(key, out var offset) ? offset : 0;
    }

    internal bool IsDeepCapsuleQueueOverflowing(string monitorDeviceName, EdgeCapsuleEdge edge)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return false;
        }

        var side = edge == EdgeCapsuleEdge.Left ? DeepCapsuleSides.Left : DeepCapsuleSides.Right;
        var key = QueueKey(monitorDeviceName, side);
        if (IsCapsuleCollapseAllActiveForQueue(key))
        {
            return false;
        }

        var realCount = DeepCapsulePapersInOrder().Count(p => QueueKey(p) == key);
        if (realCount <= 1)
        {
            return false;
        }

        var visualOffset = State.UseCapsuleCollapseAll ? 1 : 0;
        var area = EdgeCapsuleLayout.LocalWorkAreaForQueue(monitorDeviceName);
        var startMargin = DeepCapsuleStartTopMarginForQueue(monitorDeviceName, edge);
        return EdgeCapsuleLayout.MaxScrollOffsetDip(area, startMargin, realCount + visualOffset, visualOffset) > 0.5;
    }

    internal void ScrollDeepCapsuleQueue(string monitorDeviceName, EdgeCapsuleEdge edge, int wheelNotches)
    {
        if (wheelNotches == 0 || !State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return;
        }

        var side = edge == EdgeCapsuleEdge.Left ? DeepCapsuleSides.Left : DeepCapsuleSides.Right;
        var key = QueueKey(monitorDeviceName, side);
        if (IsCapsuleCollapseAllActiveForQueue(key) || IsQueueConcealedByFullscreen(key))
        {
            return;
        }

        var realCount = DeepCapsulePapersInOrder().Count(p => QueueKey(p) == key);
        if (realCount <= 1)
        {
            _queueScrollOffsetsDip.Remove(key);
            return;
        }

        var visualOffset = State.UseCapsuleCollapseAll ? 1 : 0;
        var area = EdgeCapsuleLayout.LocalWorkAreaForQueue(monitorDeviceName);
        var startMargin = DeepCapsuleStartTopMarginForQueue(monitorDeviceName, edge);
        var maxScroll = EdgeCapsuleLayout.MaxScrollOffsetDip(area, startMargin, realCount + visualOffset, visualOffset);
        if (maxScroll <= 0.5)
        {
            _queueScrollOffsetsDip.Remove(key);
            return;
        }

        _queueScrollOffsetsDip.TryGetValue(key, out var current);
        var target = Math.Clamp(current + wheelNotches * EdgeCapsuleLayout.SlotHeight, 0, maxScroll);
        if (Math.Abs(target - current) < 0.5)
        {
            return;
        }

        _queueScrollOffsetsDip[key] = target;
        ArrangeDeepCapsules(animate: AnimationHelper.IsEnabled);
    }

    private void NormalizeQueueScrollOffsets(EdgeCapsuleQueuePlan plan)
    {
        if (_queueScrollOffsetsDip.Count == 0)
        {
            return;
        }

        var liveKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var queue in plan.Queues)
        {
            if (queue.Papers.Count == 0)
            {
                continue;
            }

            liveKeys.Add(queue.Key);
            if (!_queueScrollOffsetsDip.TryGetValue(queue.Key, out var current))
            {
                continue;
            }

            var sample = queue.Papers[0];
            var edge = sample.CapsuleSide == DeepCapsuleSides.Left ? EdgeCapsuleEdge.Left : EdgeCapsuleEdge.Right;
            var sep = queue.Key.LastIndexOf('|');
            var monitorKey = sep >= 0 ? queue.Key[..sep] : "";
            var area = EdgeCapsuleLayout.LocalWorkAreaForQueue(monitorKey);
            var startMargin = DeepCapsuleStartTopMarginForQueue(monitorKey, edge);
            var visualOffset = queue.HasMaster ? 1 : 0;
            var maxScroll = EdgeCapsuleLayout.MaxScrollOffsetDip(area, startMargin, queue.Papers.Count + visualOffset, visualOffset);
            if (maxScroll <= 0.5)
            {
                _queueScrollOffsetsDip.Remove(queue.Key);
            }
            else
            {
                _queueScrollOffsetsDip[queue.Key] = Math.Clamp(current, 0, maxScroll);
            }
        }

        foreach (var stale in _queueScrollOffsetsDip.Keys.Where(k => !liveKeys.Contains(k)).ToList())
        {
            _queueScrollOffsetsDip.Remove(stale);
        }
    }

    // Only explicit restore-defaults clears both legacy and per-queue heights. Disabling
    // capsule presentation clears transient slots/retraction, not this persistent preference.
    private void ResetDeepCapsuleStartTopMargins()
    {
        State.DeepCapsuleStartTopMargin = EdgeCapsuleLayout.StartTopMargin;
        State.DeepCapsuleQueueStartTopMargins.Clear();
    }

    // Live-adjust ONE queue's vertical rest position while its master pill is dragged. Writes the
    // per-queue margin (keyed by monitor+edge) so other queues are untouched. Relayouts immediately;
    // persists only on commit (drag release) so mid-drag frames don't thrash the save path.
    public void SetDeepCapsuleStartTopMargin(string monitorDeviceName, EdgeCapsuleEdge edge, double startTopMargin, bool commit = false)
    {
        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
        {
            return;
        }

        var side = edge == EdgeCapsuleEdge.Left ? DeepCapsuleSides.Left : DeepCapsuleSides.Right;
        var key = QueueKey(monitorDeviceName, side);
        var area = EdgeCapsuleLayout.LocalWorkAreaForQueue(monitorDeviceName);

        // Slot count for THIS queue (+1 if its master occupies slot 0).
        var queueCount = DeepCapsulePapersInOrder().Count(p => QueueKey(p) == key);
        var slotCount = queueCount + (State.UseCapsuleCollapseAll && queueCount > 0 ? 1 : 0);
        var normalized = EdgeCapsuleLayout.NormalizeStartTopMargin(startTopMargin, area, slotCount);

        var current = State.DeepCapsuleQueueStartTopMargins.TryGetValue(key, out var m) ? m : State.DeepCapsuleStartTopMargin;
        if (Math.Abs(current - normalized) < 0.01)
        {
            if (commit)
            {
                SaveNow();
            }
            return;
        }

        State.DeepCapsuleQueueStartTopMargins[key] = normalized;
        ArrangeDeepCapsules(animate: false);

        if (commit)
        {
            SaveNow();
        }
    }

    public void Exit()
    {
        if (IsExiting)
        {
            return;
        }

        // Freeze queued restore/prewarm/commands before committing editors. A save-error dialog
        // can pump the Dispatcher; it must not resume startup or create another script process.
        BeginRuntimeShutdown();
        CommitSettingsExternalMarkdownEditor(saveImmediately: false);
        foreach (var window in _windows.Values.ToList())
        {
            window.CommitPendingEditsForSave();
        }

        if (!TrySaveNow(sync: true))
        {
            TryExitCleanup(() =>
            {
                MessageBox.Show(
                    Strings.Get("ExitSaveFailureMessage"),
                    Strings.Get("SaveFailureTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            });
        }

        DisposeRuntimeResources();
        _lifecycleState = AppLifecycleState.Disposed;
        // Release the single-instance lock and arm a bounded shutdown watchdog before handing off
        // to WPF teardown, preventing third-party window hooks from wedging Application.Shutdown().
        (Application.Current as App)?.PrepareForTerminalShutdown();
        Application.Current.Shutdown();
    }

    private static void TryExitCleanup(Action cleanup)
    {
        try
        {
            cleanup();
        }
        catch
        {
            // One stale window or child process must not leave the app half-exited.
        }
    }

    private void DisposeTrayIcon()
    {
        if (_trayMenu != null)
        {
            _trayMenu.IsOpen = false;
        }

        var trayIcon = _trayIcon;
        _trayIcon = null;
        _trayMenu = null;

        if (trayIcon == null)
        {
            return;
        }

        try
        {
            trayIcon.Visibility = Visibility.Hidden;
            trayIcon.Dispose();
        }
        catch
        {
            // Exit cleanup must not be blocked by a stale shell notification icon.
        }
    }

    public void Dispose()
    {
        if (_lifecycleState == AppLifecycleState.Disposed)
        {
            return;
        }

        var wasRunning = IsRunning;
        BeginRuntimeShutdown();
        if (wasRunning)
        {
            foreach (var window in _windows.Values.ToList())
            {
                window.CommitPendingEditsForSave();
            }

            TrySaveNow(sync: true);
        }

        DisposeRuntimeResources();
        _lifecycleState = AppLifecycleState.Disposed;
    }

    private void BeginRuntimeShutdown()
    {
        if (IsExiting)
        {
            return;
        }

        _lifecycleState = AppLifecycleState.Exiting;
        _paperSurfaceRestoreGeneration++;
        _startupShellPrewarmGeneration++;
        _isPreparingStartupEdgeCapsules = false;
        StopStateBackupPolicy();
        StopCrossSync();
        _saveTimer.Stop();
        _forceSaveTimer.Stop();
        StopFullscreenAvoidanceRuntime(restoreTopmost: false);
        _displayMetricsRefreshTimer.Stop();
    }

    private void DisposeRuntimeResources()
    {
        // Snapshot every retained engine/window-style pool, then let their bounded stop waits
        // overlap each other and UI teardown. The workers only receive Process objects.
        var scriptShutdown = PaperWindow.StopAllScriptProcessesAsync();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _saveTimer.Stop();
        _forceSaveTimer.Stop();
        StopFullscreenAvoidanceRuntime(restoreTopmost: false);
        _displayMetricsRefreshTimer.Stop();
        // The final snapshot is already saved. Withdraw surfaces without changing the persisted
        // IsVisible flags, and keep all WPF Hide/Close operations on the owning UI thread.
        foreach (Window surface in Application.Current.Windows.Cast<Window>().ToArray())
        {
            TryExitCleanup(surface.Hide);
        }
        ClearNoteLinkDropTarget();
        _deepCapsuleContextMenuOwners.Clear();
        _displayMetricsRefreshState = DisplayMetricsRefreshState.Idle;
        TryExitCleanup(DisposeGlobalHotkeys);
        TryExitCleanup(DisposeTrayIcon);
        TryExitCleanup(() => _settingsWindow?.Close());
        _settingsWindow = null;
        foreach (var window in _windows.Values.ToList())
        {
            TryExitCleanup(() => window.CloseForReal(saveBeforeClose: false));
        }
        _windows.Clear();
        foreach (var m in _masterCapsules.Values.ToList())
        {
            TryExitCleanup(m.CloseForReal);
        }
        _masterCapsules.Clear();
        DestroyAllFullscreenEdgeStrips();
        _fullscreenTypingWindows.Clear();
        TryExitCleanup(() => FullscreenTaskbarGuard.ReleaseAll());
        TryExitCleanup(_imageStore.Dispose);
        TryExitCleanup(() => scriptShutdown.GetAwaiter().GetResult());
    }
}