using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace PaperTodo;

// Standalone "collapse-all" master capsule. It is permanently pinned at deep-capsule
// slot 0 (real capsules shift down to slot 1..N). Clicking it toggles whether the
// real capsules are retracted behind it. It owns only its own pill chrome and the
// vertical stack anchor; the controller drives the retract/release of the real
// capsule windows.
public sealed class MasterCapsuleWindow : Window
{
    private enum MasterGestureState
    {
        Idle,
        Pending,
        Dragging,
        FloatingDragging,
        DockingFlight
    }

    private sealed class MasterDragSession
    {
        public MasterDragSession(
            DeviceScreenPoint startScreenPosition,
            double startTopMargin,
            string startMonitorDeviceName)
        {
            StartScreenPosition = startScreenPosition;
            LastScreenPosition = startScreenPosition;
            StartTopMargin = startTopMargin;
            StartMonitorDeviceName = startMonitorDeviceName;
        }

        public DeviceScreenPoint StartScreenPosition { get; }
        public DeviceScreenPoint LastScreenPosition { get; set; }
        public double StartTopMargin { get; }
        public string StartMonitorDeviceName { get; }
    }

    private const double FloatingDragOpacity = 0.72;
    private const int DockingFlightDurationMilliseconds = 165;
    private const double CrossQueueDragUnlockDistance = 56;

    private const int WmSettingChange = 0x001A;
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;
    // Compact internal metrics controlling how tightly the glyph + label sit inside the pill.
    // The master owns exactly the width it renders; no full pill is hidden outside its HWND.
    private const double WindowChromeMargin = EdgeCapsuleLayout.WindowChromeMargin;
    private const double MasterLeftPadding = 5;
    private const double MasterGlyphGap = 4;
    private const double MasterRightPadding = 3;
    private const double MasterInteriorBorderThickness = 1;

    private readonly AppController _controller;
    private readonly DeepCapsuleContextMenuSession _contextMenuSession;
    private double MasterGlyphFontSize => AppTypography.Scale(12);
    private double MasterLabelFontSize => VisualTextSizes.FontSize(12, _controller.State.CapsuleTextSize);
    private FontFamily MasterLabelFontFamily =>
        AppTypography.FontFamilyFor(content: false, bold: _controller.State.CapsuleTextBold);

    private FontWeight MasterLabelFontWeight =>
        AppTypography.FontWeightFor(_controller.State.CapsuleTextBold);

    // Which queue this master serves: (monitor device, edge). Each docked-capsule queue has its
    // own master pill at slot 0 of that queue. Geometry resolves against this queue's monitor+edge.
    private EdgeCapsuleEdge _queueEdge;
    private string _queueMonitorDeviceName = "";

    private Border _pill = null!;
    private Border _hoverOverlay = null!;
    private Border _topRim = null!;
    private Border _spineCrease = null!;
    private Viewbox _glyph = null!;
    private readonly RotateTransform _glyphRotation = new(0);
    private readonly TranslateTransform _hoverNudge = new(0, 0);
    private TextBlock _label = null!;
    private StackPanel _contentStack = null!;

    private bool _isHovering;
    private bool _isFullscreenConcealed;
    private int _count;
    private bool _active;
    private MasterGestureState _gestureState;
    private double _currentTopDip = double.NaN;
    private MonitorGeometry? _animatedMonitorGeometry;
    private double _animatedWidthDip;
    private int _moveGeneration;
    private bool _isClosingForReal;
    // The master pill is dragged vertically only: it slides its queue's stack by driving the
    // shared start-top margin. It never detaches or changes edge/monitor — that is done by
    // dragging an individual side capsule to another edge / screen.
    private MasterDragSession? _dragSession;
    private Stopwatch? _dockingFlightClock;
    private DeviceScreenRect _dockingFlightFromBounds;
    private DeviceScreenRect _dockingFlightToBounds;
    private bool _isRenderingHookAttached;

    private static readonly DependencyProperty AnimatedTopProperty =
        DependencyProperty.Register(
            nameof(AnimatedTop),
            typeof(double),
            typeof(MasterCapsuleWindow),
            new PropertyMetadata(double.NaN, OnAnimatedTopChanged));

    private double AnimatedTop
    {
        get => (double)GetValue(AnimatedTopProperty);
        set => SetValue(AnimatedTopProperty, value);
    }

    public MasterCapsuleWindow(AppController controller, EdgeCapsuleEdge queueEdge, string queueMonitorDeviceName)
    {
        _controller = controller;
        _queueEdge = queueEdge;
        _queueMonitorDeviceName = queueMonitorDeviceName ?? "";
        _contextMenuSession = new DeepCapsuleContextMenuSession(
            controller,
            $"master:{Guid.NewGuid():N}",
            Dispatcher,
            IsPointInsideMasterOwnerSurface);
        ConfigureWindow();
        BuildContent();
        UpdateToolTipSetting();
        // Clicking the pill must never pull foreground focus: activating this window would
        // deactivate whatever app was in front, forcing it to repaint — the click "flash".
        // WS_EX_NOACTIVATE makes the window unable to become the active/foreground window,
        // so the click toggles collapse-all without disturbing the current foreground app.
        SourceInitialized += (_, _) =>
        {
            WindowNative.ApplyNoActivateStyle(this);
            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(OnWindowMessage);
            }

            // The HWND can acquire a different per-monitor DPI than the pre-show WPF visual.
            // Re-measure and re-anchor once that real source exists.
            Dispatcher.BeginInvoke(
                (Action)(() =>
                {
                    if (!_isClosingForReal)
                    {
                        MoveToTarget(animate: false);
                    }
                }),
                System.Windows.Threading.DispatcherPriority.Loaded);
        };
    }

    private void ConfigureWindow()
    {
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = AppTypography.UiFontFamily;
        FontSize = AppTypography.Scale(12);
        Language = AppTypography.Language;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        AppTypography.ApplyTextRendering(this);
        // Don't steal foreground when first shown — activating would force every other
        // paper window to repaint, which reads as a whole-app flash.
        ShowActivated = false;
        // Start invisible; ShowPlaced() positions us first, then fades in, so we never
        // flash for one frame at the top-left (the default NaN → 0,0 position).
        Opacity = 0;
        RefreshEffectiveTopmost();
    }

    private void BuildContent()
    {
        var host = new Grid
        {
            Background = Brushes.Transparent,
            ClipToBounds = false
        };

        _pill = new Border
        {
            Margin = new Thickness(WindowChromeMargin, WindowChromeMargin, 0, WindowChromeMargin),
            CornerRadius = new CornerRadius(EdgeCapsuleLayout.CornerRadius),
            BorderThickness = new Thickness(1),
            Background = Theme.PaperBrush,
            BorderBrush = Theme.PaperBorderBrush,
            SnapsToDevicePixels = true,
            Cursor = System.Windows.Input.Cursors.Hand,
            Effect = new DropShadowEffect
            {
                BlurRadius = 4,
                ShadowDepth = 0,
                Opacity = 0.10
            }
        };

        // The pill background stays opaque (PaperBrush) at all times. Hover tint is a separate
        // overlay layered on top — the same shape as the pill — so the (semi-transparent)
        // HoverBrush never replaces the only opaque layer and let the desktop show through.
        var content = new Grid();

        _hoverOverlay = new Border
        {
            CornerRadius = new CornerRadius(EdgeCapsuleLayout.CornerRadius),
            Background = Brushes.Transparent,
            SnapsToDevicePixels = true
        };
        content.Children.Add(_hoverOverlay);

        _topRim = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(5, 0, 2, 0),
            Background = Theme.PaperRimBrush,
            IsHitTestVisible = false
        };
        content.Children.Add(_topRim);

        _spineCrease = new Border
        {
            Width = 1.5,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Theme.CapsuleSpineBrush,
            Opacity = 0.65,
            IsHitTestVisible = false
        };
        content.Children.Add(_spineCrease);

        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            // Hug the left edge; the master pill is never truncated, so content sits flush left.
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(MasterLeftPadding, 0, MasterRightPadding, 0),
            RenderTransform = _hoverNudge
        };
        _contentStack = stack;

        _glyph = PaperIcons.Create(PaperIconGlyph.ChevronDown, Math.Max(11.5, MasterGlyphFontSize), Theme.TextBrush);
        _glyph.VerticalAlignment = VerticalAlignment.Center;
        _glyph.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        _glyph.RenderTransform = _glyphRotation;
        stack.Children.Add(_glyph);

        _label = new TextBlock
        {
            Text = Strings.Get("CapsuleCollapseAllLabel"),
            Foreground = Theme.WeakTextBrush,
            FontFamily = MasterLabelFontFamily,
            FontSize = MasterLabelFontSize,
            FontWeight = MasterLabelFontWeight,
            Margin = new Thickness(MasterGlyphGap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        AppTypography.ApplyTextRendering(_label);
        stack.Children.Add(_label);
        content.Children.Add(stack);

        _pill.Child = content;
        // Same chrome as the tray menu, but skip tray-style Activate (NOACTIVATE host) and
        // let DeepCapsuleContextMenuSession own promote / guards / stale-focus cleanup.
        var contextMenu = _controller.CreateTrayMenu(activateOnOpen: false, registerForLiveRefresh: true);
        _pill.ContextMenu = contextMenu;
        _pill.ContextMenuOpening += (_, _) => _controller.RebuildTrayMenu(contextMenu);
        contextMenu.Opened += (_, _) => _contextMenuSession.HandleOpened(contextMenu);
        contextMenu.Closed += (_, _) => _contextMenuSession.HandleClosed(contextMenu);
        host.Children.Add(_pill);
        Content = host;

        _pill.MouseEnter += (_, _) =>
        {
            _hoverOverlay.Background = Theme.HoverBrush;
            SetHover(true);
        };
        _pill.MouseLeave += (_, _) =>
        {
            _hoverOverlay.Background = Brushes.Transparent;
            SetHover(false);
        };
        _pill.PreviewMouseWheel += (_, e) =>
        {
            if (e.Delta == 0)
            {
                return;
            }

            var notches = -Math.Sign(e.Delta) * Math.Max(1, Math.Abs(e.Delta) / 120);
            _controller.ScrollDeepCapsuleQueue(_queueMonitorDeviceName, _queueEdge, notches);
            e.Handled = true;
        };
        _pill.PreviewMouseLeftButtonDown += (_, e) =>
        {
            CancelDockingFlight();
            var startPos = DeviceScreenPoint.FromPoint(PointToScreen(e.GetPosition(this)));
            var startMonitor = WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(
                _queueMonitorDeviceName,
                this,
                out var startGeom)
                    ? startGeom.DeviceName
                    : _queueMonitorDeviceName;
            _dragSession = new MasterDragSession(
                startPos,
                _controller.DeepCapsuleStartTopMarginForQueue(_queueMonitorDeviceName, _queueEdge),
                startMonitor);
            _gestureState = MasterGestureState.Pending;
            _pill.CaptureMouse();
            e.Handled = true;
        };
        _pill.PreviewMouseMove += (_, e) =>
        {
            var session = _dragSession;
            if (_gestureState is MasterGestureState.Idle or MasterGestureState.DockingFlight ||
                session == null ||
                _pill.IsMouseCaptured != true)
            {
                return;
            }

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                FinishMasterGesture(commit: false);
                return;
            }

            var currentScreenPos = DeviceScreenPoint.FromPoint(PointToScreen(e.GetPosition(this)));
            session.LastScreenPosition = currentScreenPos;
            if (_gestureState == MasterGestureState.FloatingDragging)
            {
                MoveFloatingToScreenPoint(currentScreenPos);
                e.Handled = true;
                return;
            }

            if (!WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(_queueMonitorDeviceName, this, out var geometry))
            {
                return;
            }

            var deltaX = (currentScreenPos.X - session.StartScreenPosition.X) / geometry.DpiScaleX;
            var deltaY = (currentScreenPos.Y - session.StartScreenPosition.Y) / geometry.DpiScaleY;
            if (_gestureState == MasterGestureState.Pending &&
                Math.Abs(deltaX) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(deltaY) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            if (ShouldUnlockCrossQueueDrag(currentScreenPos, session, geometry))
            {
                _gestureState = MasterGestureState.FloatingDragging;
                ++_moveGeneration;
                _animatedMonitorGeometry = null;
                BeginAnimation(AnimatedTopProperty, null);
                _controller.SetDeepCapsuleStartTopMargin(
                    _queueMonitorDeviceName,
                    _queueEdge,
                    session.StartTopMargin);
                ApplyMasterFloatingLayout();
                _pill.Opacity = FloatingDragOpacity;
                Mouse.OverrideCursor = System.Windows.Input.Cursors.SizeAll;
                MoveFloatingToScreenPoint(currentScreenPos);
                e.Handled = true;
                return;
            }

            if (_gestureState == MasterGestureState.Pending)
            {
                _gestureState = MasterGestureState.Dragging;
                ++_moveGeneration;
                _animatedMonitorGeometry = null;
                BeginAnimation(AnimatedTopProperty, null);
            }

            var targetMargin = session.StartTopMargin + deltaY;
            _controller.SetDeepCapsuleStartTopMargin(_queueMonitorDeviceName, _queueEdge, targetMargin);

            e.Handled = true;
        };
        _pill.PreviewMouseLeftButtonUp += (_, e) =>
        {
            var wasDragging = FinishMasterGesture(commit: true, clearFocus: false);
            if (!wasDragging)
            {
                _controller.ToggleCapsuleCollapseAllActive(_queueMonitorDeviceName, _queueEdge);
            }

            ClearCapsuleInteractionKeyboardFocus();
            e.Handled = true;
        };
        _pill.LostMouseCapture += (_, _) => FinishMasterGesture(commit: false);
        _pill.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
        };
    }

    public void UpdateTheme()
    {
        // Pill background is always the opaque PaperBrush; the hover tint lives on the overlay.
        _pill.Background = Theme.PaperBrush;
        _pill.BorderBrush = Theme.PaperBorderBrush;
        _topRim.Background = Theme.PaperRimBrush;
        _spineCrease.Background = Theme.CapsuleSpineBrush;
        _hoverOverlay.Background = _isHovering ? Theme.HoverBrush : Brushes.Transparent;
        PaperIcons.SetBrush(_glyph, Theme.TextBrush);
        _label.Foreground = Theme.WeakTextBrush;
    }

    public void UpdateTypography()
    {
        FontFamily = AppTypography.UiFontFamily;
        FontSize = AppTypography.Scale(12);
        Language = AppTypography.Language;
        AppTypography.ApplyTextRendering(this);
        var glyphSize = Math.Max(11.5, MasterGlyphFontSize);
        _glyph.Width = glyphSize;
        _glyph.Height = glyphSize;
        _label.FontFamily = MasterLabelFontFamily;
        _label.FontSize = MasterLabelFontSize;
        _label.FontWeight = MasterLabelFontWeight;
        AppTypography.ApplyTextRendering(_label);
        MoveToTarget(animate: false);
    }

    public void UpdateToolTipSetting()
    {
        ToolTipPreferences.Apply(this, _controller.State.EnableToolTips);
    }

    public void RefreshEffectiveTopmost()
    {
        var avoidanceWindow = _controller.FullscreenAvoidanceWindowForQueue(
            _queueMonitorDeviceName);
        var topmost = avoidanceWindow == IntPtr.Zero &&
            !_controller.SuppressDeepCapsuleTopmostForContextMenu;
        Topmost = topmost;
        if (IsVisible)
        {
            WindowNative.ApplyTopmostZOrder(this, topmost, avoidanceWindow);
        }
    }

    // count = number of real capsules behind the master; active = whether they are retracted.
    public void UpdateState(int count, bool active, bool animate)
    {
        _count = count;
        _active = active;
        ApplyStateVisuals(animate);
        if (_isFullscreenConcealed)
        {
            if (IsVisible)
            {
                Hide();
            }
            return;
        }

        MoveToTarget(animate);
        RefreshEffectiveTopmost();
    }

    public void SetFullscreenConcealed(bool concealed, bool animate)
    {
        if (_isClosingForReal || _isFullscreenConcealed == concealed)
        {
            return;
        }

        _isFullscreenConcealed = concealed;
        if (concealed)
        {
            SetHover(false);
            _hoverOverlay.Background = Brushes.Transparent;
            var duration = animate ? AnimationHelper.ScaleDurationMs(135, 35) : 0;
            if (!IsVisible || duration <= 0)
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 0;
                if (IsVisible)
                {
                    Hide();
                }
                return;
            }

            var fadeOut = new DoubleAnimation
            {
                From = Opacity,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(duration),
                EasingFunction = AnimationHelper.SmoothEase
            };
            fadeOut.Completed += (_, _) =>
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 0;
                if (_isFullscreenConcealed && !_isClosingForReal && IsVisible)
                {
                    Hide();
                }
            };
            BeginAnimation(OpacityProperty, fadeOut);
            return;
        }

        ShowPlaced(_count, _active, animate);
    }

    private void ApplyStateVisuals(bool animate = false)
    {
        var targetAngle = !_active
            ? 0.0
            : (_queueEdge == EdgeCapsuleEdge.Left ? -90.0 : 90.0);
        var rotateMs = animate ? AnimationHelper.ScaleDurationMs(160, 40) : 0;
        _glyphRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        if (rotateMs > 0 && Math.Abs(_glyphRotation.Angle - targetAngle) > 0.5)
        {
            var fromAngle = _glyphRotation.Angle;
            _glyphRotation.Angle = targetAngle;
            var rotAnim = new DoubleAnimation(fromAngle, targetAngle, TimeSpan.FromMilliseconds(rotateMs))
            {
                EasingFunction = AnimationHelper.PrimaryEase,
                FillBehavior = FillBehavior.Stop
            };
            _glyphRotation.BeginAnimation(RotateTransform.AngleProperty, rotAnim);
        }
        else
        {
            _glyphRotation.Angle = targetAngle;
        }

        _label.Visibility = _controller.State.CompactMasterCapsule ? Visibility.Collapsed : Visibility.Visible;
        _label.Text = _active
            ? string.Format(UiLanguages.EffectiveUiCulture, Strings.Get("CapsuleCollapseAllCountFormat"), _count)
            : Strings.Get("CapsuleCollapseAllLabel");
        var baseTip = _active
            ? Strings.Get("CapsuleCollapseAllCollapsedTip")
            : Strings.Get("CapsuleCollapseAllExpandedTip");
        if (!_active && _controller.IsDeepCapsuleQueueOverflowing(_queueMonitorDeviceName, _queueEdge))
        {
            baseTip += Strings.Get("CapsuleScrollHintSuffix");
        }
        _pill.ToolTip = baseTip;
    }

    private void SetHover(bool hovering)
    {
        _isHovering = hovering;
        var targetX = hovering && AnimationHelper.IsEnabled && !AnimationHelper.IsSubtle
            ? (_queueEdge == EdgeCapsuleEdge.Left ? 1.5 : -1.5)
            : 0.0;
        var nudgeMs = AnimationHelper.ScaleDurationMs(130, 35);
        _hoverNudge.BeginAnimation(TranslateTransform.XProperty, null);
        if (nudgeMs > 0 && Math.Abs(_hoverNudge.X - targetX) > 0.05)
        {
            var fromX = _hoverNudge.X;
            _hoverNudge.X = targetX;
            var anim = new DoubleAnimation(fromX, targetX, TimeSpan.FromMilliseconds(nudgeMs))
            {
                EasingFunction = AnimationHelper.SmoothEase,
                FillBehavior = FillBehavior.Stop
            };
            _hoverNudge.BeginAnimation(TranslateTransform.XProperty, anim);
        }
        else
        {
            _hoverNudge.X = targetX;
        }
    }

    private bool ShouldUnlockCrossQueueDrag(
        DeviceScreenPoint currentScreenPos,
        MasterDragSession session,
        MonitorGeometry startGeometry)
    {
        if (!_controller.State.AllowDeepCapsuleCrossEdgeDrag)
        {
            return false;
        }

        var horizontalDelta = Math.Abs(currentScreenPos.X - session.StartScreenPosition.X);
        if (horizontalDelta >= CrossQueueDragUnlockDistance * startGeometry.DpiScaleX)
        {
            return true;
        }

        if (string.IsNullOrEmpty(session.StartMonitorDeviceName))
        {
            return false;
        }

        var currentMonitor = WindowWorkAreaHelper.MonitorAtDeviceScreenPoint(currentScreenPos);
        return currentMonitor.HasValue &&
            !string.IsNullOrEmpty(currentMonitor.Value.DeviceName) &&
            !string.Equals(
                currentMonitor.Value.DeviceName,
                session.StartMonitorDeviceName,
                StringComparison.Ordinal);
    }

    private bool FinishMasterGesture(bool commit, bool clearFocus = true)
    {
        var session = _dragSession;
        var previousState = _gestureState;
        var wasDragging = previousState is MasterGestureState.Dragging or MasterGestureState.FloatingDragging &&
            session != null;
        _dragSession = null;
        Mouse.OverrideCursor = null;
        var hadCapture = _pill.IsMouseCaptured;
        if (_pill.IsMouseCaptured)
        {
            _pill.ReleaseMouseCapture();
        }

        if (previousState == MasterGestureState.FloatingDragging && session != null)
        {
            if (commit)
            {
                if (!WindowWorkAreaHelper.TryGetMonitorGeometryAtDeviceScreenPoint(
                        session.LastScreenPosition,
                        out var targetGeometry) &&
                    !WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(
                        _queueMonitorDeviceName,
                        this,
                        out targetGeometry))
                {
                    _gestureState = MasterGestureState.Idle;
                    _pill.Opacity = 1;
                    MoveToTarget(animate: true);
                    return wasDragging;
                }
                var targetMonitor = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(targetGeometry.DeviceName);
                var targetSide = session.LastScreenPosition.X <
                    targetGeometry.WorkArea.Left + targetGeometry.WorkArea.Width / 2.0
                        ? DeepCapsuleSides.Left
                        : DeepCapsuleSides.Right;
                var currentSide = _queueEdge == EdgeCapsuleEdge.Left
                    ? DeepCapsuleSides.Left
                    : DeepCapsuleSides.Right;
                var currentMonitor = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(_queueMonitorDeviceName);
                var queueChanged = targetSide != currentSide ||
                    !string.Equals(targetMonitor, currentMonitor, StringComparison.Ordinal);

                var hasStartBounds = WindowNative.TryGetWindowDeviceBounds(this, out var startBounds);
                _gestureState = MasterGestureState.DockingFlight;
                if (queueChanged)
                {
                    _controller.MoveCapsuleQueue(
                        _queueMonitorDeviceName,
                        currentSide,
                        targetMonitor,
                        targetSide,
                        session.LastScreenPosition);
                }

                if (!_isClosingForReal)
                {
                    if (hasStartBounds)
                    {
                        BeginMasterDockingFlight(startBounds);
                    }
                    else
                    {
                        _gestureState = MasterGestureState.Idle;
                        _pill.Opacity = 1;
                        MoveToTarget(animate: true);
                    }
                }
            }
            else
            {
                _gestureState = MasterGestureState.Idle;
                _pill.Opacity = 1;
                MoveToTarget(animate: true);
            }
        }
        else if (previousState == MasterGestureState.Dragging && session != null)
        {
            _gestureState = MasterGestureState.Idle;
            // Live movement updates the queue immediately so the stack follows the pointer.
            // Only the explicit MouseUp path persists that value; every other exit restores the
            // session snapshot before the autosave timer can make the preview authoritative.
            _controller.SetDeepCapsuleStartTopMargin(
                _queueMonitorDeviceName,
                _queueEdge,
                commit
                    ? _controller.DeepCapsuleStartTopMarginForQueue(_queueMonitorDeviceName, _queueEdge)
                    : session.StartTopMargin,
                commit);
        }
        else
        {
            _gestureState = MasterGestureState.Idle;
        }

        if (hadCapture && clearFocus)
        {
            ClearCapsuleInteractionKeyboardFocus();
        }

        return wasDragging;
    }

    private void ClearCapsuleInteractionKeyboardFocus()
    {
        WindowNative.ClearCurrentThreadKeyboardFocus();
        Dispatcher.BeginInvoke(
            (Action)WindowNative.ClearCurrentThreadKeyboardFocus,
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private double MasterDockedWidth(double pixelsPerDip)
    {
        var glyphWidth = Math.Ceiling(Math.Max(11.5, MasterGlyphFontSize));
        if (_controller.State.CompactMasterCapsule)
        {
            // Removing the label also removes its gap; keep the existing real HWND geometry
            // and input surface, rather than clipping the original full-width master.
            return Math.Max(1, Math.Ceiling(MasterLeftPadding + glyphWidth + MasterRightPadding +
                MasterInteriorBorderThickness) + WindowChromeMargin);
        }
        var expandedLabelWidth = MeasureText(
            Strings.Get("CapsuleCollapseAllLabel"),
            MasterLabelFontSize,
            MasterLabelFontWeight,
            MasterLabelFontFamily,
            pixelsPerDip);
        var currentLabelWidth = MeasureText(
            _label.Text,
            MasterLabelFontSize,
            MasterLabelFontWeight,
            MasterLabelFontFamily,
            pixelsPerDip);
        var textWidth = Math.Max(expandedLabelWidth, currentLabelWidth);
        var bodyWidth = Math.Ceiling(
            MasterLeftPadding +
            glyphWidth +
            MasterGlyphGap +
            textWidth +
            MasterRightPadding +
            MasterInteriorBorderThickness);
        return Math.Max(1, bodyWidth + WindowChromeMargin);
    }

    internal double DesiredDockedWidth
    {
        get
        {
            var pixelsPerDip = WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(
                _queueMonitorDeviceName,
                this,
                out var geometry)
                    ? geometry.DpiScaleY
                    : VisualTreeHelper.GetDpi(this).PixelsPerDip;
            return MasterDockedWidth(pixelsPerDip);
        }
    }

    // Mirror one real docked tag. The wall side is square and has no transparent margin; the
    // interior side owns its rounded cap and margin inside the actual top-level window bounds.
    private void ApplyMasterEdgeLayout()
    {
        var leftEdge = _queueEdge == EdgeCapsuleEdge.Left;
        var radius = EdgeCapsuleLayout.CornerRadius;
        var edgeCorner = leftEdge
            ? new CornerRadius(0, radius, radius, 0)
            : new CornerRadius(radius, 0, 0, radius);

        _pill.Margin = leftEdge
            ? new Thickness(0, WindowChromeMargin, WindowChromeMargin, WindowChromeMargin)
            : new Thickness(WindowChromeMargin, WindowChromeMargin, 0, WindowChromeMargin);
        _pill.HorizontalAlignment = HorizontalAlignment.Stretch;
        _pill.Width = double.NaN;
        _pill.CornerRadius = edgeCorner;
        _pill.BorderThickness = leftEdge
            ? new Thickness(0, MasterInteriorBorderThickness, MasterInteriorBorderThickness, MasterInteriorBorderThickness)
            : new Thickness(MasterInteriorBorderThickness, MasterInteriorBorderThickness, 0, MasterInteriorBorderThickness);
        _hoverOverlay.CornerRadius = edgeCorner;
        _spineCrease.Visibility = Visibility.Visible;
        _spineCrease.HorizontalAlignment = leftEdge ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        _topRim.Margin = leftEdge ? new Thickness(0, 0, 5, 0) : new Thickness(5, 0, 0, 0);

        _contentStack.HorizontalAlignment = leftEdge ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _contentStack.Margin = leftEdge
            ? new Thickness(MasterRightPadding, 0, MasterLeftPadding, 0)
            : new Thickness(MasterLeftPadding, 0, MasterRightPadding, 0);

        _contentStack.Children.Clear();
        _label.Margin = leftEdge
            ? new Thickness(0, 0, MasterGlyphGap, 0)
            : new Thickness(MasterGlyphGap, 0, 0, 0);
        if (leftEdge)
        {
            _contentStack.Children.Add(_label);
            _contentStack.Children.Add(_glyph);
        }
        else
        {
            _contentStack.Children.Add(_glyph);
            _contentStack.Children.Add(_label);
        }
    }

    private static double MeasureText(
        string text,
        double fontSize,
        FontWeight weight,
        FontFamily fontFamily,
        double pixelsPerDip)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        try
        {
            var formatted = new FormattedText(
                text,
                UiLanguages.EffectiveUiCulture,
                FlowDirection.LeftToRight,
                new Typeface(fontFamily, FontStyles.Normal, weight, FontStretches.Normal),
                fontSize,
                Theme.WeakTextBrush,
                null,
                AppTypography.TextFormattingMode,
                pixelsPerDip);
            return formatted.WidthIncludingTrailingWhitespace;
        }
        catch
        {
            return text.Length * fontSize;
        }
    }

    public void SetQueue(EdgeCapsuleEdge queueEdge, string queueMonitorDeviceName)
    {
        _queueEdge = queueEdge;
        _queueMonitorDeviceName = queueMonitorDeviceName ?? "";
    }

    private double QueueStartTopMargin =>
        _controller.DeepCapsuleStartTopMarginForQueue(_queueMonitorDeviceName, _queueEdge);

    private int QueueSlotCount => Math.Max(1, _count + 1);

    private void ApplyMasterFloatingLayout()
    {
        var radius = new CornerRadius(EdgeCapsuleLayout.CornerRadius);
        _pill.Margin = new Thickness(WindowChromeMargin);
        _pill.HorizontalAlignment = HorizontalAlignment.Stretch;
        _pill.Width = double.NaN;
        _pill.CornerRadius = radius;
        _pill.BorderThickness = new Thickness(MasterInteriorBorderThickness);
        _hoverOverlay.CornerRadius = radius;
        _spineCrease.Visibility = Visibility.Collapsed;
        _topRim.Margin = new Thickness(5, 0, 5, 0);

        _contentStack.HorizontalAlignment = HorizontalAlignment.Center;
        _contentStack.Margin = new Thickness(MasterLeftPadding, 0, MasterRightPadding, 0);
        _contentStack.Children.Clear();
        _label.Margin = new Thickness(MasterGlyphGap, 0, 0, 0);
        _contentStack.Children.Add(_glyph);
        _contentStack.Children.Add(_label);
    }

    private void MoveFloatingToScreenPoint(DeviceScreenPoint screenPoint)
    {
        if (_isClosingForReal)
        {
            return;
        }

        if (!WindowWorkAreaHelper.TryGetMonitorGeometryAtDeviceScreenPoint(
                screenPoint,
                out var geometry) &&
            !WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(
                _queueMonitorDeviceName,
                this,
                out geometry))
        {
            return;
        }
        var widthDip = MasterDockedWidth(geometry.DpiScaleY) + WindowChromeMargin;
        var heightDip = PaperLayoutDefaults.CapsuleHeight + WindowChromeMargin * 2;
        var widthPx = Math.Max(1, (int)Math.Round(widthDip * geometry.DpiScaleX));
        var heightPx = Math.Max(1, (int)Math.Round(heightDip * geometry.DpiScaleY));
        var leftPx = (int)Math.Round(screenPoint.X - widthPx / 2.0);
        var topPx = (int)Math.Round(screenPoint.Y - heightPx / 2.0);
        WindowNative.TrySetWindowDeviceBounds(
            this,
            new DeviceScreenRect(leftPx, topPx, widthPx, heightPx));
    }

    private void BeginMasterDockingFlight(DeviceScreenRect fromBounds)
    {
        if (_isClosingForReal ||
            !WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(
                _queueMonitorDeviceName,
                this,
                out var geometry))
        {
            CancelDockingFlight();
            _pill.Opacity = 1;
            MoveToTarget(animate: false);
            return;
        }

        var requestedWidth = MasterDockedWidth(geometry.DpiScaleY);
        var targetTop = EdgeCapsuleLayout.TopForIndex(
            0,
            QueueStartTopMargin,
            geometry.LocalWorkAreaDip,
            QueueSlotCount);
        var targetLayout = EdgeCapsuleGeometry.Calculate(new EdgeCapsuleGeometryInput(
            geometry,
            _queueEdge,
            targetTop,
            requestedWidth,
            0,
            PaperLayoutDefaults.CapsuleHeight));
        _dockingFlightFromBounds = fromBounds;
        _dockingFlightToBounds = targetLayout.Bounds;
        _dockingFlightClock = Stopwatch.StartNew();
        AttachDockingFlightRenderingHook();
    }

    private void AttachDockingFlightRenderingHook()
    {
        if (_isRenderingHookAttached)
        {
            return;
        }

        CompositionTarget.Rendering += OnDockingFlightRendering;
        _isRenderingHookAttached = true;
    }

    private void DetachDockingFlightRenderingHook()
    {
        if (!_isRenderingHookAttached)
        {
            return;
        }

        CompositionTarget.Rendering -= OnDockingFlightRendering;
        _isRenderingHookAttached = false;
    }

    private void CancelDockingFlight()
    {
        DetachDockingFlightRenderingHook();
        _dockingFlightClock = null;
        if (_gestureState == MasterGestureState.DockingFlight)
        {
            _gestureState = MasterGestureState.Idle;
            _pill.Opacity = 1;
        }
    }

    private void OnDockingFlightRendering(object? sender, EventArgs e)
    {
        if (_isClosingForReal ||
            _gestureState != MasterGestureState.DockingFlight ||
            _dockingFlightClock == null)
        {
            CancelDockingFlight();
            return;
        }

        var progress = Math.Clamp(
            _dockingFlightClock.Elapsed.TotalMilliseconds / DockingFlightDurationMilliseconds,
            0.0,
            1.0);
        var inverse = 1.0 - progress;
        var eased = 1.0 - inverse * inverse * inverse;
        _pill.Opacity = FloatingDragOpacity + (1.0 - FloatingDragOpacity) * eased;

        var left = (int)Math.Round(_dockingFlightFromBounds.Left + (_dockingFlightToBounds.Left - _dockingFlightFromBounds.Left) * eased);
        var top = (int)Math.Round(_dockingFlightFromBounds.Top + (_dockingFlightToBounds.Top - _dockingFlightFromBounds.Top) * eased);
        var width = Math.Max(1, (int)Math.Round(_dockingFlightFromBounds.Width + (_dockingFlightToBounds.Width - _dockingFlightFromBounds.Width) * eased));
        var height = Math.Max(1, (int)Math.Round(_dockingFlightFromBounds.Height + (_dockingFlightToBounds.Height - _dockingFlightFromBounds.Height) * eased));
        WindowNative.TrySetWindowDeviceBounds(this, new DeviceScreenRect(left, top, width, height));

        if (progress >= 1.0)
        {
            CancelDockingFlight();
            MoveToTarget(animate: false);
        }
    }

    private void MoveToTarget(bool animate)
    {
        if (_isClosingForReal ||
            _gestureState is MasterGestureState.FloatingDragging or MasterGestureState.DockingFlight)
        {
            return;
        }

        var moveGeneration = ++_moveGeneration;
        if (!WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(
                _queueMonitorDeviceName,
                this,
                out var geometry))
        {
            ScheduleMasterSettle(moveGeneration);
            return;
        }

        animate = animate && AnimationHelper.IsEnabled;
        var localArea = geometry.LocalWorkAreaDip;
        var requestedWidth = MasterDockedWidth(geometry.DpiScaleY);
        var targetTop = EdgeCapsuleLayout.TopForIndex(
            0,
            QueueStartTopMargin,
            localArea,
            QueueSlotCount);
        var currentTop = double.IsNaN(_currentTopDip) ? targetTop : _currentTopDip;

        ApplyMasterDeviceBounds(currentTop, requestedWidth, geometry);
        var moveDurationMs = AnimationHelper.ScaleDurationMs(EdgeCapsuleLayout.SlotMoveMilliseconds, 40);
        if (!animate || moveDurationMs <= 0 || Math.Abs(currentTop - targetTop) < 0.5)
        {
            _animatedMonitorGeometry = null;
            BeginAnimation(AnimatedTopProperty, null);
            ApplyMasterDeviceBounds(targetTop, requestedWidth, geometry);
            ScheduleMasterSettle(moveGeneration);
            return;
        }

        // One animation is one monitor-space transaction. A display/DPI refresh starts a new
        // generation; individual frames never re-enumerate screens or switch scale mid-flight.
        _animatedMonitorGeometry = geometry;
        _animatedWidthDip = requestedWidth;
        var topAnim = new DoubleAnimation
        {
            From = currentTop,
            To = targetTop,
            Duration = TimeSpan.FromMilliseconds(moveDurationMs),
            EasingFunction = AnimationHelper.PrimaryEase
        };
        topAnim.Completed += (_, _) =>
        {
            if (moveGeneration != _moveGeneration)
            {
                return;
            }

            _animatedMonitorGeometry = null;
            BeginAnimation(AnimatedTopProperty, null);
            ApplyMasterDeviceBounds(targetTop, requestedWidth, geometry);
            ScheduleMasterSettle(moveGeneration);
        };
        BeginAnimation(AnimatedTopProperty, topAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private void ScheduleMasterSettle(int moveGeneration, int pass = 0)
    {
        // Windows can move an HWND again while completing WM_DPICHANGED/display removal. Resolve
        // the queue once more after WPF's layout work, guarded by the existing move generation.
        Dispatcher.BeginInvoke(
            (Action)(() =>
            {
                if (_isClosingForReal || moveGeneration != _moveGeneration ||
                    !WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(
                        _queueMonitorDeviceName,
                        this,
                        out var geometry))
                {
                    return;
                }

                var targetTop = EdgeCapsuleLayout.TopForIndex(
                    0,
                    QueueStartTopMargin,
                    geometry.LocalWorkAreaDip,
                    QueueSlotCount);
                ApplyMasterDeviceBounds(
                    targetTop,
                    MasterDockedWidth(geometry.DpiScaleY),
                    geometry);
                if (pass == 0)
                {
                    // Display removal can deliver a second WPF/native rewrite after the first idle
                    // turn. One guarded follow-up keeps slot 0 on the same settle depth as its queue.
                    ScheduleMasterSettle(moveGeneration, pass: 1);
                }
            }),
            System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void ApplyMasterDeviceBounds(double topDip)
    {
        if (!WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(
                _queueMonitorDeviceName,
                this,
                out var geometry))
        {
            return;
        }

        ApplyMasterDeviceBounds(topDip, MasterDockedWidth(geometry.DpiScaleY), geometry);
    }

    private void ApplyMasterDeviceBounds(
        double topDip,
        double widthDip,
        MonitorGeometry geometry)
    {
        if (_isClosingForReal)
        {
            return;
        }

        ApplyMasterEdgeLayout();
        var layout = EdgeCapsuleGeometry.Calculate(new EdgeCapsuleGeometryInput(
            geometry,
            _queueEdge,
            topDip,
            widthDip,
            0,
            PaperLayoutDefaults.CapsuleHeight));
        if (WindowNative.TrySetWindowDeviceBounds(this, layout.Bounds))
        {
            _currentTopDip = topDip;
        }
    }

    // Local target-monitor DIP. Real capsule hosts use the same coordinate space.
    public double AnchorTop => EdgeCapsuleLayout.TopForIndex(
        0,
        QueueStartTopMargin,
        EdgeCapsuleLayout.LocalWorkAreaForQueue(_queueMonitorDeviceName),
        QueueSlotCount);

    private static void OnAnimatedTopChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MasterCapsuleWindow w &&
            !w._isClosingForReal &&
            e.NewValue is double top &&
            !double.IsNaN(top) &&
            !double.IsInfinity(top))
        {
            if (w._animatedMonitorGeometry is MonitorGeometry geometry)
            {
                w.ApplyMasterDeviceBounds(top, w._animatedWidthDip, geometry);
            }
            else
            {
                w.ApplyMasterDeviceBounds(top);
            }
        }
    }
    // First-time show: position at the final edge-aligned spot BEFORE becoming visible,
    // then fade in. This avoids both the top-left flash and the slide-in from the wrong place.
    public void ShowPlaced(int count, bool active, bool animate)
    {
        _count = count;
        _active = active;
        ApplyStateVisuals(animate: false);
        if (_isFullscreenConcealed)
        {
            if (IsVisible)
            {
                Hide();
            }
            return;
        }

        MoveToTarget(animate: false);
        Show();
        MoveToTarget(animate: false);
        RefreshEffectiveTopmost();

        var fadeMs = animate ? AnimationHelper.ScaleDurationMs(160, 35) : 0;
        if (fadeMs <= 0)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
            return;
        }

        var fadeIn = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(fadeMs),
            EasingFunction = AnimationHelper.SmoothEase
        };
        fadeIn.Completed += (_, _) =>
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
        };
        BeginAnimation(OpacityProperty, fadeIn);
    }

    public void CloseForReal()
    {
        if (_isClosingForReal)
        {
            return;
        }

        _isClosingForReal = true;
        CancelDockingFlight();
        FinishMasterGesture(commit: false, clearFocus: false);
        _contextMenuSession.Dispose();
        ++_moveGeneration;
        _animatedMonitorGeometry = null;
        BeginAnimation(AnimatedTopProperty, null);
        Close();
    }

    private bool IsPointInsideMasterOwnerSurface(System.Windows.Point screenPoint) =>
        DeepCapsuleContextMenuSession.IsPointInsideElement(_pill, screenPoint);

    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is WmDpiChanged or WmDisplayChange or WmSettingChange)
        {
            WindowWorkAreaHelper.InvalidateMonitorGeometryCache();
            _controller.ScheduleDisplayMetricsRefresh();
        }

        return IntPtr.Zero;
    }
}
