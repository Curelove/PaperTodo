using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace PaperTodo;

internal sealed record EdgeCapsuleDragWindowOptions
{
    public required EdgeCapsuleFloatingShape Shape { get; init; }
    public required double WindowChromeMargin { get; init; }
    public required double OutlineMargin { get; init; }
    public required double OutlineThickness { get; init; }
    public required double OutlineOverlap { get; init; }
    public required double LeftPadding { get; init; }
    public required double IconGap { get; init; }
    public required double RightPadding { get; init; }
    public required string Icon { get; init; }
    public CapsuleIconKind IconKind { get; init; } = CapsuleIconKind.Note;
    public string EmptyVisualMode { get; init; } = EmptyCapsuleVisualModes.Off;
    public bool DistinguishEmptyEnabled { get; init; }
    public string Tag { get; init; } = "";
    public required string Label { get; init; }
    public required double IconFontSize { get; init; }
    public required double LabelFontSize { get; init; }
    public required FontWeight LabelFontWeight { get; init; }
    public required FontFamily UiFontFamily { get; init; }
    public required FontFamily SymbolFontFamily { get; init; }
    public required XmlLanguage Language { get; init; }
    public required Brush PaperBrush { get; init; }
    public required Brush PaperBorderBrush { get; init; }
    public required Brush IconBrush { get; init; }
    public Brush? TagForegroundBrush { get; init; }
    public required Brush LabelBrush { get; init; }
    public required Brush OutlineBrush { get; init; }
    public required bool Topmost { get; init; }
}

internal enum EdgeCapsuleNativeDragResult
{
    Completed,
    NotStarted,
    Aborted
}

internal readonly record struct EdgeCapsuleNativeDragOutcome(
    EdgeCapsuleNativeDragResult Result,
    DeviceScreenPoint DropPosition);

// A detached capsule is a complete, real-size pill in its own HWND. It never reuses the docked
// one-sided tag or any of its edge-specific columns, margins, corners, or width animation state.
internal sealed class EdgeCapsuleDragWindow : Window
{
    private enum DockingHandoffAnimationPhase
    {
        Flight,
        Reveal
    }

    private sealed record DockingHandoffAnimation(
        DockingHandoffAnimationPhase Phase,
        EdgeCapsuleFloatingHandoffGeometry Geometry,
        EdgeCapsuleEdge Edge,
        double SurfaceStartWidthDip,
        double SurfaceTargetWidthDip,
        double StartOpacity,
        long StartedAtTimestamp,
        long DurationTimestampTicks,
        Action<bool> Completed);

    private const double FloatingDragOpacity = 0.72;
    private readonly ScaleTransform _entranceScale = new(1, 1);
    private readonly double _widthDip;
    private readonly double _heightDip;
    private readonly Grid _root;
    private readonly Grid _surface;
    private readonly Border _outline;
    private DockingHandoffAnimation? _dockingHandoffAnimation;
    private double _currentSurfaceWidthDip;
    private EdgeCapsuleEdge _currentDockingEdge;
    private bool _dockingPresentationActive;
    private bool _closingByOwner;
    private bool _nativeDragAttemptActive;
    private bool _isClosed;

    public EdgeCapsuleDragWindow(EdgeCapsuleDragWindowOptions options)
    {
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        FontFamily = options.UiFontFamily;
        Language = options.Language;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        AppTypography.ApplyTextRendering(this);
        Topmost = options.Topmost;
        Opacity = 0;
        Debug.Assert(
            options.Shape.Visible && options.Shape.Kind == EdgeCapsuleSurfaceKind.FloatingFree,
            "EdgeCapsuleDragWindow only renders the FloatingFree shape.");
        _widthDip = options.Shape.WindowWidthDip;
        _heightDip = options.Shape.WindowHeightDip;
        Width = _widthDip;
        Height = _heightDip;
        _currentSurfaceWidthDip = _widthDip;
        (_root, _surface, _outline) = BuildContent(options);
        Content = _root;

        SourceInitialized += (_, _) => WindowNative.ApplyNoActivateStyle(this);
    }

    public event EventHandler? UnexpectedlyClosed;

    public void ShowWithEntrance(
        DeviceScreenPoint pointer,
        bool animate,
        double scaleFrom,
        int durationMilliseconds)
    {
        // Create only this detached HWND as System Aware, then let the Windows caption move loop
        // own cross-monitor drag position and bitmap scaling just as it did before PMv2.
        PlaceCenteredAtForShow(pointer);
        WindowNative.CreateSystemAwareTopLevelWindowHandle(this);
        _entranceScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _entranceScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _surface.Opacity = FloatingDragOpacity;
        _outline.Opacity = FloatingDragOpacity;
        if (!animate)
        {
            _entranceScale.ScaleX = 1;
            _entranceScale.ScaleY = 1;
            Show();
            RefreshNativeMetricsLayout();
            PlaceCenteredAtCursorForDrag(pointer);
            Opacity = 1;
            return;
        }

        _entranceScale.ScaleX = scaleFrom;
        _entranceScale.ScaleY = scaleFrom;
        Show();
        RefreshNativeMetricsLayout();
        PlaceCenteredAtCursorForDrag(pointer);
        Opacity = 1;
        var animation = new DoubleAnimation
        {
            From = scaleFrom,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(durationMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _entranceScale.BeginAnimation(ScaleTransform.ScaleXProperty, animation, HandoffBehavior.SnapshotAndReplace);
        _entranceScale.BeginAnimation(ScaleTransform.ScaleYProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void PlaceCenteredAtForShow(DeviceScreenPoint pointer)
    {
        var pointerDip = WindowWorkAreaHelper.DeviceScreenPointToDip(pointer);
        Left = pointerDip.X - _widthDip / 2.0;
        Top = pointerDip.Y - _heightDip / 2.0;
    }

    // A pull-out can begin with the cursor already on another monitor. The WPF property write
    // above converts through the uniform system scale, which the monitor-anchored virtual desktop
    // mapping does not honor on mixed-DPI zones, so re-place the shown window once from inside
    // its own System Aware space; Windows then resolves the exact physical rectangle for the
    // cursor's monitor before the native move loop takes ownership.
    private void PlaceCenteredAtCursorForDrag(DeviceScreenPoint fallbackPointer)
    {
        if (!WindowNative.TryCenterSystemAwareWindowAtCursor(this, _widthDip, _heightDip))
        {
            PlaceCenteredAtForShow(fallbackPointer);
        }
    }

    public EdgeCapsuleNativeDragOutcome RunNativeDragFromCursor()
    {
        if (_isClosed ||
            _dockingPresentationActive ||
            _nativeDragAttemptActive)
        {
            return new EdgeCapsuleNativeDragOutcome(
                EdgeCapsuleNativeDragResult.NotStarted,
                default);
        }

        _nativeDragAttemptActive = true;
        try
        {
            // Caption drag is intentional and modal until the left button is released. Escape is not
            // a product cancel for floating capsule reorder: do not register hotkeys or treat the
            // system move-loop Escape restore as Abort. When the loop ends for any reason, land at
            // the live cursor so sorting / cross-queue still commits.
            //
            // WindowNative captures and consumes the native anchor entirely inside the floating
            // HWND's System-Aware coordinate space. The completed drop is sampled separately
            // below in the application's PMv2 device space.
            //
            // SendMessage blocks in DefWindowProc's move loop. Do not require ENTERSIZEMOVE /
            // EXITSIZEMOVE — those are not reliable on layered NOACTIVATE HWNDs.
            if (!WindowNative.TryBeginSystemAwareWindowCaptionDragFromCursor(
                    this,
                    _widthDip,
                    _heightDip))
            {
                return new EdgeCapsuleNativeDragOutcome(
                    EdgeCapsuleNativeDragResult.NotStarted,
                    default);
            }

            if (!WindowNative.TryGetCursorScreenPosition(out var finalCursor))
            {
                return new EdgeCapsuleNativeDragOutcome(
                    EdgeCapsuleNativeDragResult.Aborted,
                    default);
            }

            return new EdgeCapsuleNativeDragOutcome(
                EdgeCapsuleNativeDragResult.Completed,
                finalCursor);
        }
        finally
        {
            _nativeDragAttemptActive = false;
        }
    }

    public void AnimateDockingHandoff(
        DeviceScreenRect dockingAnchorBounds,
        EdgeCapsuleEdge targetEdge,
        int durationMilliseconds,
        Action<bool> completed)
    {
        if (_dockingPresentationActive && targetEdge != _currentDockingEdge)
        {
            CancelDockingHandoffAnimation();
            completed(false);
            return;
        }
        CancelDockingHandoffAnimation();
        if (_isClosed || dockingAnchorBounds.IsEmpty)
        {
            completed(false);
            return;
        }

        // A very quick release can overlap the entrance scale. The docking surface starts from the
        // real full-size pill, so remove that transform before sampling its physical rectangle.
        _entranceScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _entranceScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _entranceScale.ScaleX = 1;
        _entranceScale.ScaleY = 1;
        var startOpacity = Math.Clamp(_surface.Opacity, FloatingDragOpacity, 1.0);
        if (!WindowNative.TryGetWindowDeviceBounds(this, out var startHostBounds) ||
            startHostBounds.IsEmpty)
        {
            completed(false);
            return;
        }

        var targetCenter = new DeviceScreenPoint(
            dockingAnchorBounds.Left + dockingAnchorBounds.Width / 2.0,
            dockingAnchorBounds.Top + dockingAnchorBounds.Height / 2.0);
        if (!WindowWorkAreaHelper.TryGetMonitorGeometryAtDeviceScreenPoint(
                targetCenter,
                out var targetMonitor))
        {
            completed(false);
            return;
        }

        var geometry = EdgeCapsuleGeometry.FloatingHandoffGeometry(
            startHostBounds,
            dockingAnchorBounds,
            targetEdge,
            _widthDip,
            _heightDip,
            targetMonitor.DpiScaleX,
            targetMonitor.DpiScaleY);
        if (!geometry.IsUsable)
        {
            completed(false);
            return;
        }

        var startSurfaceWidthDip = Math.Clamp(_currentSurfaceWidthDip, 1, _widthDip);
        var targetSurfaceWidthDip = geometry.SurfaceTargetWidthDip;
        _dockingPresentationActive = true;
        _currentDockingEdge = targetEdge;

        // The WPF Window keeps its fixed logical Width/Height. Each frame moves only the HWND and
        // changes only the child width, so there is no second native size owner to fight WPF.
        if (!ApplyDockingFrame(
                new DeviceScreenPoint(startHostBounds.Left, startHostBounds.Top),
                startSurfaceWidthDip,
                targetEdge))
        {
            completed(false);
            return;
        }

        _dockingHandoffAnimation = new DockingHandoffAnimation(
            DockingHandoffAnimationPhase.Flight,
            geometry,
            targetEdge,
            startSurfaceWidthDip,
            targetSurfaceWidthDip,
            startOpacity,
            Stopwatch.GetTimestamp(),
            AnimationDurationTicks(durationMilliseconds),
            completed);
        CompositionTarget.Rendering += OnDockingHandoffFrame;
        AdvanceDockingHandoffFrame();
    }

    public void AnimateDockingReveal(int durationMilliseconds, Action<bool> completed)
    {
        CancelDockingHandoffAnimation();
        if (_isClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            completed(false);
            return;
        }

        // The confirmed docked host owns the final outline. Keep the floating body as the
        // anti-flash cover, but do not cross-fade two outlines with different edge geometry.
        _outline.Opacity = 0;
        var startOpacity = Math.Clamp(_surface.Opacity, 0, 1);
        if (startOpacity <= 0.001)
        {
            _surface.Opacity = 0;
            completed(true);
            return;
        }

        _dockingHandoffAnimation = new DockingHandoffAnimation(
            DockingHandoffAnimationPhase.Reveal,
            default,
            default,
            0,
            0,
            startOpacity,
            Stopwatch.GetTimestamp(),
            AnimationDurationTicks(durationMilliseconds),
            completed);
        CompositionTarget.Rendering += OnDockingHandoffFrame;
        AdvanceDockingHandoffFrame();
    }

    public void RestoreDockingCover()
    {
        if (_isClosed)
        {
            return;
        }

        _outline.Opacity = 1;
        _surface.Opacity = 1;
        WindowNative.BringToFrontNoActivate(this);
    }

    private void OnDockingHandoffFrame(object? sender, EventArgs e) =>
        AdvanceDockingHandoffFrame();

    private void AdvanceDockingHandoffFrame()
    {
        var animation = _dockingHandoffAnimation;
        if (animation == null || _isClosed)
        {
            return;
        }

        var elapsed = Math.Max(0, Stopwatch.GetTimestamp() - animation.StartedAtTimestamp);
        var rawProgress = Math.Clamp(
            elapsed / (double)animation.DurationTimestampTicks,
            0,
            1);
        var progress = 1.0 - Math.Pow(1.0 - rawProgress, 3.0);
        if (animation.Phase == DockingHandoffAnimationPhase.Flight)
        {
            var currentOpacity = Math.Clamp(
                animation.StartOpacity + (1.0 - animation.StartOpacity) * progress,
                0,
                1);
            _surface.Opacity = currentOpacity;
            _outline.Opacity = currentOpacity;
            var hostPosition = EdgeCapsuleGeometry.InterpolateDevicePosition(
                animation.Geometry.HostStartBounds,
                animation.Geometry.HostTargetBounds,
                progress);
            var surfaceWidthDip = animation.SurfaceStartWidthDip +
                (animation.SurfaceTargetWidthDip - animation.SurfaceStartWidthDip) * progress;
            if (!ApplyDockingFrame(
                    hostPosition,
                    surfaceWidthDip,
                    animation.Edge))
            {
                CompleteDockingHandoffAnimation(reachedTarget: false);
                return;
            }
        }
        else
        {
            _surface.Opacity = Math.Clamp(
                animation.StartOpacity * (1.0 - progress),
                0,
                1);
        }

        if (rawProgress >= 1)
        {
            CompleteDockingHandoffAnimation(reachedTarget: true);
        }
    }

    private void CompleteDockingHandoffAnimation(bool reachedTarget)
    {
        var animation = _dockingHandoffAnimation;
        if (animation == null)
        {
            return;
        }

        CompositionTarget.Rendering -= OnDockingHandoffFrame;
        if (!reachedTarget ||
            _isClosed ||
            Dispatcher.HasShutdownStarted ||
            Dispatcher.HasShutdownFinished)
        {
            _dockingHandoffAnimation = null;
            animation.Completed(false);
            return;
        }

        if (animation.Phase == DockingHandoffAnimationPhase.Reveal)
        {
            _surface.Opacity = 0;
            _dockingHandoffAnimation = null;
            animation.Completed(true);
            return;
        }

        _surface.Opacity = 1;
        _outline.Opacity = 1;
        if (!ApplyDockingFrame(
                new DeviceScreenPoint(
                    animation.Geometry.HostTargetBounds.Left,
                    animation.Geometry.HostTargetBounds.Top),
                animation.SurfaceTargetWidthDip,
                animation.Edge))
        {
            _dockingHandoffAnimation = null;
            animation.Completed(false);
            return;
        }

        // Let WPF render the child-width endpoint, then verify the single native position/size
        // result. No replay is needed: a failed endpoint takes the existing terminal snap path.
        Dispatcher.BeginInvoke(
            (Action)(() => CompleteDockingHandoffEndpointSettle(animation)),
            System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void CompleteDockingHandoffEndpointSettle(DockingHandoffAnimation animation)
    {
        if (!ReferenceEquals(animation, _dockingHandoffAnimation) || _isClosed)
        {
            return;
        }

        var settled = ApplyDockingFrame(
                new DeviceScreenPoint(
                    animation.Geometry.HostTargetBounds.Left,
                    animation.Geometry.HostTargetBounds.Top),
                animation.SurfaceTargetWidthDip,
                animation.Edge) &&
            WindowNative.TryGetWindowDeviceBounds(this, out var actualHostBounds) &&
            EdgeCapsuleGeometry.DeviceBoundsMatch(
                actualHostBounds,
                animation.Geometry.HostTargetBounds,
                tolerance: 2) &&
            MatchesDockingSurfaceLayout(animation.SurfaceTargetWidthDip);
        _dockingHandoffAnimation = null;
        animation.Completed(settled);
    }

    private bool MatchesDockingSurfaceLayout(double targetWidthDip)
    {
        if (!double.IsFinite(targetWidthDip) ||
            targetWidthDip <= 0 ||
            !double.IsFinite(_surface.ActualWidth) ||
            !double.IsFinite(_surface.ActualHeight) ||
            _surface.ActualWidth <= 0 ||
            _surface.ActualHeight <= 0)
        {
            return false;
        }

        var dpi = VisualTreeHelper.GetDpi(_surface);
        var actualWidth = (int)Math.Round(
            _surface.ActualWidth * dpi.DpiScaleX,
            MidpointRounding.AwayFromZero);
        var actualHeight = (int)Math.Round(
            _surface.ActualHeight * dpi.DpiScaleY,
            MidpointRounding.AwayFromZero);
        var targetWidth = (int)Math.Round(
            targetWidthDip * dpi.DpiScaleX,
            MidpointRounding.AwayFromZero);
        var targetHeight = (int)Math.Round(
            _heightDip * dpi.DpiScaleY,
            MidpointRounding.AwayFromZero);
        return Math.Abs(actualWidth - targetWidth) <= 1 &&
            Math.Abs(actualHeight - targetHeight) <= 1;
    }

    private void CancelDockingHandoffAnimation()
    {
        if (_dockingHandoffAnimation == null)
        {
            return;
        }

        var animation = _dockingHandoffAnimation;
        _dockingHandoffAnimation = null;
        CompositionTarget.Rendering -= OnDockingHandoffFrame;
        animation.Completed(false);
    }

    private bool ApplyDockingFrame(
        DeviceScreenPoint hostPosition,
        double surfaceWidthDip,
        EdgeCapsuleEdge edge)
    {
        if (_isClosed ||
            !double.IsFinite(hostPosition.X) ||
            !double.IsFinite(hostPosition.Y) ||
            !double.IsFinite(surfaceWidthDip) ||
            surfaceWidthDip <= 0)
        {
            return false;
        }

        _surface.HorizontalAlignment = edge == EdgeCapsuleEdge.Left
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Right;
        _surface.VerticalAlignment = VerticalAlignment.Center;
        _surface.Width = Math.Clamp(surfaceWidthDip, 1, _widthDip);
        _surface.Height = _heightDip;
        _currentSurfaceWidthDip = _surface.Width;
        _currentDockingEdge = edge;

        // Position is committed last. Width/Height remain owned by the fixed WPF Window and are
        // never included in this native operation.
        return WindowNative.TryMoveWindowDevicePosition(this, hostPosition);
    }

    private static long AnimationDurationTicks(int durationMilliseconds) =>
        Math.Max(
            1,
            (long)Math.Round(
                Stopwatch.Frequency * Math.Max(1, durationMilliseconds) / 1000.0));

    private void RefreshNativeMetricsLayout()
    {
        _surface.InvalidateMeasure();
        _surface.InvalidateArrange();
        _root.InvalidateMeasure();
        _root.InvalidateArrange();
        InvalidateMeasure();
        InvalidateArrange();
        UpdateLayout();
    }

    public void CloseFromOwner()
    {
        if (_closingByOwner)
        {
            return;
        }

        _closingByOwner = true;
        CancelDockingHandoffAnimation();
        Content = null;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        base.OnClosed(e);
        if (!_closingByOwner)
        {
            UnexpectedlyClosed?.Invoke(this, EventArgs.Empty);
        }
        // UnexpectedlyClosed lets the owner clear its host reference first. Cancellation can then
        // complete the in-flight operation exactly once without re-entering owner recovery through
        // a window that has already closed.
        CancelDockingHandoffAnimation();
    }

    private (Grid Root, Grid Surface, Border Outline) BuildContent(
        EdgeCapsuleDragWindowOptions options)
    {
        var root = new Grid
        {
            Background = null,
            IsHitTestVisible = false
        };
        var surface = new Grid
        {
            Background = null,
            IsHitTestVisible = false,
            RenderTransform = _entranceScale,
            RenderTransformOrigin = new Point(0.5, 0.5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true
        };
        root.Children.Add(surface);

        var isEmptyMist = options.EmptyVisualMode == EmptyCapsuleVisualModes.Mist;
        var isEmptyDashed = options.EmptyVisualMode == EmptyCapsuleVisualModes.Dashed;
        var isEmptyVisual = isEmptyMist || isEmptyDashed;
        var paperFill = isEmptyMist
            ? Theme.EmptyCapsuleMistPaperBrush
            : isEmptyDashed
                ? Theme.EmptyCapsuleDashedPaperBrush
                : options.PaperBrush;
        var paperBorder = isEmptyMist
            ? Theme.EmptyCapsuleMistBorderBrush
            : isEmptyDashed
                ? Brushes.Transparent
                : options.PaperBorderBrush;
        var iconBrush = isEmptyMist
            ? Theme.EmptyCapsuleMistIconBrush
            : isEmptyDashed
                ? Theme.EmptyCapsuleDashedIconBrush
                : options.DistinguishEmptyEnabled
                    ? Theme.CapsuleFilledIconBrush
                    : options.IconBrush;
        var labelBrush = isEmptyMist
            ? Theme.EmptyCapsuleMistTextBrush
            : isEmptyDashed
                ? Theme.EmptyCapsuleDashedTextBrush
                : options.DistinguishEmptyEnabled
                    ? Theme.CapsuleFilledTextBrush
                    : options.LabelBrush;

        var chromeDecor = new Grid { IsHitTestVisible = false };
        chromeDecor.Children.Add(new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6, 0, 6, 0),
            Background = Theme.PaperRimBrush,
            Opacity = isEmptyVisual ? 0.25 : 1.0,
            IsHitTestVisible = false
        });
        if (isEmptyDashed)
        {
            var dashedRect = new Rectangle
            {
                RadiusX = options.Shape.CornerRadiusDip,
                RadiusY = options.Shape.CornerRadiusDip,
                Stroke = Theme.EmptyCapsuleDashedBorderBrush,
                StrokeThickness = 1.15,
                StrokeDashArray = new DoubleCollection { 3.4, 2.4 },
                StrokeDashCap = PenLineCap.Round,
                SnapsToDevicePixels = true,
                IsHitTestVisible = false
            };
            chromeDecor.Children.Add(dashedRect);
        }

        surface.Children.Add(new Border
        {
            Margin = new Thickness(options.WindowChromeMargin),
            Background = paperFill,
            BorderBrush = paperBorder,
            BorderThickness = new Thickness(isEmptyDashed ? 0 : 1),
            CornerRadius = new CornerRadius(options.Shape.CornerRadiusDip),
            SnapsToDevicePixels = true,
            Child = chromeDecor,
            Effect = new DropShadowEffect
            {
                BlurRadius = isEmptyVisual ? 6 : 10,
                ShadowDepth = isEmptyVisual ? 0.5 : 1.5,
                Direction = 270,
                Opacity = isEmptyVisual ? 0.06 : 0.14
            }
        });

        var shell = new Grid
        {
            Margin = new Thickness(options.WindowChromeMargin),
            Height = options.Shape.BodyHeightDip,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent
        };
        var content = new Grid
        {
            Margin = new Thickness(options.LeftPadding, 0, options.RightPadding, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = PaperIcons.Create(
            PaperIcons.ForCapsuleKind(options.IconKind, isEmptyVisual),
            Math.Max(11.5, options.IconFontSize),
            iconBrush);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        content.Children.Add(icon);

        var cleanedTag = PaperTitles.CleanTag(options.Tag);
        if (!string.IsNullOrEmpty(cleanedTag))
        {
            var tagText = new TextBlock
            {
                Text = cleanedTag,
                Foreground = options.TagForegroundBrush ?? Theme.TextBrush,
                FontFamily = options.UiFontFamily,
                FontSize = Math.Max(9.5, Math.Round(options.LabelFontSize - 1.5, 1)),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            AppTypography.ApplyTextRendering(tagText);
            var tagBadge = new Border
            {
                Background = Theme.Tint((byte)(Theme.IsDark ? 52 : 32)),
                BorderBrush = Theme.Tint((byte)(Theme.IsDark ? 128 : 92)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4.5, 0.5, 4.5, 0.5),
                Margin = new Thickness(options.IconGap, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = isEmptyMist ? 0.68 : isEmptyDashed ? 0.78 : 1.0,
                SnapsToDevicePixels = true,
                Child = tagText
            };
            Grid.SetColumn(tagBadge, 1);
            content.Children.Add(tagBadge);
        }

        var label = new TextBlock
        {
            Text = options.Label,
            Foreground = labelBrush,
            FontFamily = options.UiFontFamily,
            FontSize = options.LabelFontSize,
            FontWeight = options.LabelFontWeight,
            Margin = new Thickness(options.IconGap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        AppTypography.ApplyTextRendering(label);
        Grid.SetColumn(label, 2);
        content.Children.Add(label);

        var contentArea = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(options.Shape.CornerRadiusDip),
            Child = content
        };
        shell.Children.Add(contentArea);
        Panel.SetZIndex(shell, 10);
        surface.Children.Add(shell);

        var outline = new Border
        {
            Margin = new Thickness(options.OutlineMargin),
            BorderBrush = options.OutlineBrush,
            BorderThickness = new Thickness(options.OutlineThickness),
            CornerRadius = new CornerRadius(options.Shape.CornerRadiusDip + options.OutlineThickness - options.OutlineOverlap),
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Visibility = options.Shape.OutlineVisible ? Visibility.Visible : Visibility.Collapsed,
            SnapsToDevicePixels = true
        };
        Panel.SetZIndex(outline, 20);
        surface.Children.Add(outline);
        return (root, surface, outline);
    }
}
