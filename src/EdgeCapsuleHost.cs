using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Windows.Interop;

namespace PaperTodo;

internal sealed record EdgeCapsuleHostOptions(
    double WindowChromeMargin,
    double ChromeCornerRadius,
    double InnerCornerRadius,
    double OutlineThickness,
    double OutlineOverlap,
    double BodyHeight,
    double LeftPadding,
    double IconGap,
    string IconText,
    double IconFontSize,
    double LabelFontSize,
    FontWeight LabelFontWeight,
    string CloseToolTip,
    Brush PaperBrush,
    Brush PaperBorderBrush,
    Brush OutlineBrush,
    Brush HoverBrush,
    Brush IconBrush,
    Brush StrongTextBrush,
    Brush TextBrush,
    FontFamily UiFontFamily,
    FontFamily SymbolFontFamily,
    XmlLanguage Language,
    bool Topmost,
    CapsuleIconKind IconKind = CapsuleIconKind.Note,
    string EmptyVisualMode = EmptyCapsuleVisualModes.Off,
    bool DistinguishEmptyEnabled = false);

internal sealed record EdgeCapsuleHostCallbacks(
    Action PointerInvalidated,
    Action<DeviceScreenPoint> PointerPressed,
    Func<DeviceScreenPoint, bool, bool> PointerMoved,
    Func<DeviceScreenPoint, bool> PointerReleased,
    Func<EdgeCapsuleCaptureLoss, EdgeCapsuleCaptureAction> CaptureLost,
    Action CloseInvoked,
    Action<int>? WheelScrolled = null);

/// <summary>
/// Owns the docked HWND and every visual belonging to it. PaperWindow supplies content and event
/// callbacks, but host lifetime can no longer be partially cleared across unrelated fields.
/// </summary>
internal sealed class EdgeCapsuleHost : IDisposable
{
    private const int WmNcHitTest = 0x0084;
    private static readonly IntPtr HtTransparent = new(-1);
    private static readonly DoubleCollection DashedStrokePattern = CreateFrozenDashPattern();
    private static readonly DropShadowEffect NormalChromeShadow = CreateFrozenChromeShadow(blurRadius: 5, shadowDepth: 1, opacity: 0.11);
    private static readonly DropShadowEffect EmptyChromeShadow = CreateFrozenChromeShadow(blurRadius: 4, shadowDepth: 0.5, opacity: 0.035);
    private readonly EdgeCapsuleHostOptions _options;
    private EdgeCapsuleHostCallbacks? _callbacks;
    private Brush _paperBrush;
    private Brush _paperBorderBrush;
    private Brush _iconBrush;
    private Brush _hoverBrush;
    private Brush _textBrush;
    private Brush _weakTextBrush;
    private CapsuleIconKind _iconKind;
    private string _emptyVisualMode;
    private bool _distinguishEmptyEnabled;
    private bool _surfaceHoverOrActive;
    private bool _pointerInsideContentOrClose;
    private double _maximumCloseWidth;
    private double _appliedCloseWidth;
    private EdgeCapsuleEdge? _appliedEdge;
    private EdgeCapsuleEdge? _dashedGeometryEdge;
    private double _dashedGeometryWidth = double.NaN;
    private Action<ContextMenu>? _prepareContextMenu;
    private EdgeCapsulePresentationFrame _appliedFrame = EdgeCapsulePresentationFrame.Hidden;
    private EdgeCapsuleCaptureLossReason _contentCaptureLossReason;
    private int _nativeMetricsVersion;
    private int _appliedNativeMetricsVersion;
    private bool _disposed;
    private Window Window { get; }
    private Grid Root { get; }
    private Grid VisualSurface { get; }
    private Border Chrome { get; }
    private Border TopRim { get; }
    private Border SpineCrease { get; }
    private Path DashedBorder { get; }
    private Border Outline { get; }
    private Grid Shell { get; }
    private Border ContentArea { get; }
    private Grid ContentGrid { get; }
    private Viewbox Icon { get; }
    private Border TagBadge { get; }
    private TextBlock TagText { get; }
    private Border CloseArea { get; }
    private Viewbox CloseGlyph { get; }
    private TextBlock Label { get; }
    private string _currentTag = "";

    private static DoubleCollection CreateFrozenDashPattern()
    {
        var dashes = new DoubleCollection { 3.4, 2.4 };
        dashes.Freeze();
        return dashes;
    }

    private static DropShadowEffect CreateFrozenChromeShadow(double blurRadius, double shadowDepth, double opacity)
    {
        var effect = new DropShadowEffect
        {
            BlurRadius = blurRadius,
            ShadowDepth = shadowDepth,
            Direction = 270,
            Opacity = opacity
        };
        effect.Freeze();
        return effect;
    }

    private EdgeCapsuleHost(
        EdgeCapsuleHostOptions options,
        Window window,
        Grid root,
        Grid visualSurface,
        Border chrome,
        Border topRim,
        Border spineCrease,
        Path dashedBorder,
        Border outline,
        Grid shell,
        Border contentArea,
        Grid contentGrid,
        Viewbox icon,
        Border tagBadge,
        TextBlock tagText,
        Border closeArea,
        Viewbox closeGlyph,
        TextBlock label)
    {
        _options = options;
        _paperBrush = options.PaperBrush;
        _paperBorderBrush = options.PaperBorderBrush;
        _iconBrush = options.IconBrush;
        _hoverBrush = options.HoverBrush;
        _textBrush = options.StrongTextBrush;
        _weakTextBrush = options.TextBrush;
        _iconKind = options.IconKind;
        _emptyVisualMode = options.EmptyVisualMode;
        _distinguishEmptyEnabled = options.DistinguishEmptyEnabled;
        Window = window;
        Root = root;
        VisualSurface = visualSurface;
        Chrome = chrome;
        TopRim = topRim;
        SpineCrease = spineCrease;
        DashedBorder = dashedBorder;
        Outline = outline;
        Shell = shell;
        ContentArea = contentArea;
        ContentGrid = contentGrid;
        Icon = icon;
        TagBadge = tagBadge;
        TagText = tagText;
        CloseArea = closeArea;
        CloseGlyph = closeGlyph;
        Label = label;
    }

    public bool IsVisible => !_disposed && Window.IsVisible;
    public Dispatcher Dispatcher => Window.Dispatcher;

    public void AttachNativeHooks(HwndSourceHook hook, Action deactivated)
    {
        if (_disposed)
        {
            return;
        }
        var window = Window;
        window.SourceInitialized += (_, _) =>
        {
            WindowNative.ApplyNoActivateStyle(window);
            if (PresentationSource.FromVisual(window) is HwndSource source)
            {
                source.AddHook(OnNativeMessage);
                source.AddHook(hook);
            }
        };
        window.Deactivated += (_, _) => deactivated();
    }

    /// <summary>
    /// The only docked-surface effect entry. The native HWND owns stable expanded capacity while
    /// the real, wall-aligned visual surface follows frame.Bounds. Horizontal animation therefore
    /// changes only one WPF tree and never races a native resize.
    /// </summary>
    public bool Apply(EdgeCapsulePresentationFrame frame)
    {
        if (_disposed || !frame.IsUsable)
        {
            return false;
        }
        var window = Window;
        var root = Root;

        if (!frame.Visible)
        {
            if (window.IsVisible)
            {
                window.Hide();
            }
            if (Math.Abs(window.Opacity - 1) > 0.001)
            {
                window.Opacity = 1;
            }
            if (Math.Abs(root.Opacity - 1) > 0.001)
            {
                root.Opacity = 1;
            }
            if (root.IsHitTestVisible)
            {
                root.IsHitTestVisible = false;
            }
            _appliedFrame = EdgeCapsulePresentationFrame.Hidden;
            return true;
        }

        Debug.Assert(
            frame.Surface != EdgeCapsuleSurfaceKind.FloatingFree,
            "FloatingFree is rendered by EdgeCapsuleDragWindow, never the docked host.");
        Debug.Assert(
            frame.HostBounds.Width >= frame.Bounds.Width &&
            frame.HostBounds.Top == frame.Bounds.Top &&
            frame.HostBounds.Bottom == frame.Bounds.Bottom &&
            (frame.Edge == EdgeCapsuleEdge.Left
                ? frame.HostBounds.Left == frame.Bounds.Left
                : frame.HostBounds.Right == frame.Bounds.Right),
            "The visible capsule must fit inside a host pinned to the same wall.");
        var previousFrame = _appliedFrame;
        var nativeMetricsVersion = _nativeMetricsVersion;
        var nativeMetricsChanged = _appliedNativeMetricsVersion != nativeMetricsVersion;
        var firstShow = !window.IsVisible;
        var refreshNativeLayout = firstShow || nativeMetricsChanged || !previousFrame.Visible;
        var edgeChanged = firstShow ||
            !previousFrame.Visible ||
            previousFrame.Edge != frame.Edge;
        var visualSurfaceChanged = nativeMetricsChanged ||
            edgeChanged ||
            previousFrame.Bounds.Width != frame.Bounds.Width ||
            previousFrame.Bounds.Height != frame.Bounds.Height ||
            Math.Abs(previousFrame.DpiScaleX - frame.DpiScaleX) > 0.001 ||
            Math.Abs(previousFrame.DpiScaleY - frame.DpiScaleY) > 0.001;
        var segmentLayoutChanged = visualSurfaceChanged ||
            previousFrame.BodyWindowWidthDevice != frame.BodyWindowWidthDevice ||
            Math.Abs(previousFrame.MaximumCloseWidthDip - frame.MaximumCloseWidthDip) > 0.001;
        var closeSegmentModeChanged = firstShow ||
            !previousFrame.Visible ||
            previousFrame.CloseSegmentActsAsContent != frame.CloseSegmentActsAsContent;
        var nativeHandoff = previousFrame.Visible && (
            previousFrame.Edge != frame.Edge ||
            previousFrame.WallDeviceX != frame.WallDeviceX ||
            Math.Abs(previousFrame.DpiScaleX - frame.DpiScaleX) > 0.001 ||
            Math.Abs(previousFrame.DpiScaleY - frame.DpiScaleY) > 0.001);
        var nativeBoundsChanged = firstShow ||
            !previousFrame.Visible ||
            previousFrame.HostBounds != frame.HostBounds ||
            !WindowNative.TryGetWindowDeviceBounds(window, out var actualHostBounds) ||
            actualHostBounds != frame.HostBounds;

        if (firstShow || nativeHandoff)
        {
            // A monitor/edge/DPI transfer must never display the destination layout on the source
            // wall. Reveal it only after the native move and immediate metrics checks both succeed.
            window.Opacity = 0;
        }
        if (nativeBoundsChanged && !WindowNative.TrySetWindowDeviceBounds(window, frame.HostBounds))
        {
            ResetForFreshApply();
            return false;
        }

        // Move the HWND before changing edge-specific columns and corners. If the native move is
        // rejected or superseded by a per-monitor DPI hand-off, the old monitor must never display
        // a visual tree that has already been flipped for the destination edge.
        if (edgeChanged)
        {
            ApplyFixedLayout(frame.Edge);
        }
        if (visualSurfaceChanged)
        {
            ApplyVisualSurface(frame);
        }
        if (closeSegmentModeChanged)
        {
            ApplyCloseSegmentMode(frame);
        }
        if (segmentLayoutChanged)
        {
            var closeWidth = EdgeCapsuleGeometry.CloseWidthForAppliedDeviceWidth(
                frame.Bounds.Width,
                frame.BodyWindowWidthDevice,
                frame.DpiScaleX,
                frame.MaximumCloseWidthDip);
            ApplySegmentWidths(
                frame,
                closeWidth,
                frame.MaximumCloseWidthDip,
                frame.IsHitTestVisible);
        }
        else if (previousFrame.IsHitTestVisible != frame.IsHitTestVisible ||
            closeSegmentModeChanged)
        {
            CloseArea.IsHitTestVisible = frame.IsHitTestVisible &&
                _maximumCloseWidth > 0 &&
                (frame.CloseSegmentActsAsContent
                    ? _appliedCloseWidth > 0
                    : _appliedCloseWidth >= _maximumCloseWidth - 0.5);
        }

        _appliedFrame = frame;
        if (firstShow)
        {
            window.Show();
            if (!WindowNative.TrySetWindowDeviceBounds(window, frame.HostBounds))
            {
                // Show succeeded but the post-Show placement did not. Make the surface transparent
                // immediately so the half-committed edge layout never remains visible; the next
                // apply treats its frame as fresh and retries the full path.
                ResetForFreshApply();
                return false;
            }
        }

        if (refreshNativeLayout)
        {
            // Width/Height can retain the same DIP values while the HWND changes DPI. Explicitly
            // invalidate the WPF tree so the real surface is arranged against the new client area;
            // otherwise the unused fixed-host capacity can appear as a gap at the screen wall.
            RefreshNativeMetricsLayout();
        }
        if (!WindowNative.TryGetWindowDeviceBounds(window, out var settledHostBounds) ||
            settledHostBounds != frame.HostBounds)
        {
            // Windows/WPF may supersede SetWindowPos during WM_DPICHANGED or display removal. Never
            // leave an edge-flipped visual tree visible on the old monitor; retry from a hidden host.
            ResetForFreshApply();
            return false;
        }
        if (_nativeMetricsVersion != nativeMetricsVersion)
        {
            // SetWindowPos can synchronously enter WM_DPICHANGED. Replay the frame with the new
            // generation instead of marking the old DPI layout as committed.
            ResetForFreshApply();
            return false;
        }

        var contentOpacity = Math.Clamp(frame.ContentOpacity, 0, 1);
        if (Math.Abs(root.Opacity - contentOpacity) > 0.001)
        {
            root.Opacity = contentOpacity;
        }
        if (root.IsHitTestVisible != frame.IsHitTestVisible)
        {
            root.IsHitTestVisible = frame.IsHitTestVisible;
        }
        var outlineVisibility = frame.OutlineVisible
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (Outline.Visibility != outlineVisibility)
        {
            Outline.Visibility = outlineVisibility;
        }
        var opacity = Math.Clamp(frame.Opacity, 0, 1);
        if (Math.Abs(window.Opacity - opacity) > 0.001)
        {
            window.Opacity = opacity;
        }
        var surfaceHoverOrActive = frame.Surface is EdgeCapsuleSurfaceKind.DockedHovered or EdgeCapsuleSurfaceKind.DockedActive;
        if (_surfaceHoverOrActive != surfaceHoverOrActive)
        {
            _surfaceHoverOrActive = surfaceHoverOrActive;
            ApplyEmptyVisualPresentation();
        }
        _appliedNativeMetricsVersion = nativeMetricsVersion;
        return true;
    }

    public bool ConfirmPresentationSettled(EdgeCapsulePresentationFrame frame)
    {
        var settled = !_disposed &&
            frame.Visible &&
            Window.IsVisible &&
            _appliedFrame == frame &&
            _appliedNativeMetricsVersion == _nativeMetricsVersion &&
            MatchesNativePresentationLayout(frame);
        if (!settled && !_disposed)
        {
            // The floating cover is about to be released. Never expose an HWND whose outer bounds
            // or WPF client layout was rewritten after Apply; the debounced display pass restores it.
            ResetForFreshApply();
        }
        return settled;
    }

    public void InvalidateNativeMetrics()
    {
        if (_disposed)
        {
            return;
        }

        unchecked
        {
            _nativeMetricsVersion++;
        }
    }

    private void RefreshNativeMetricsLayout()
    {
        VisualSurface.InvalidateMeasure();
        VisualSurface.InvalidateArrange();
        Root.InvalidateMeasure();
        Root.InvalidateArrange();
        Root.UpdateLayout();
    }

    private bool MatchesNativePresentationLayout(EdgeCapsulePresentationFrame frame)
    {
        if (_disposed ||
            !Window.IsVisible ||
            !WindowNative.TryGetWindowDeviceBounds(Window, out var actualBounds) ||
            actualBounds != frame.HostBounds)
        {
            return false;
        }

        var dpi = VisualTreeHelper.GetDpi(Window);
        if (Math.Abs(dpi.DpiScaleX - frame.DpiScaleX) > 0.001 ||
            Math.Abs(dpi.DpiScaleY - frame.DpiScaleY) > 0.001)
        {
            return false;
        }
        if (!double.IsFinite(VisualSurface.ActualWidth) ||
            !double.IsFinite(VisualSurface.ActualHeight) ||
            VisualSurface.ActualWidth <= 0 ||
            VisualSurface.ActualHeight <= 0)
        {
            return false;
        }

        var surfaceWidth = (int)Math.Round(
            VisualSurface.ActualWidth * dpi.DpiScaleX,
            MidpointRounding.AwayFromZero);
        var surfaceHeight = (int)Math.Round(
            VisualSurface.ActualHeight * dpi.DpiScaleY,
            MidpointRounding.AwayFromZero);
        return Math.Abs(surfaceWidth - frame.Bounds.Width) <= 1 &&
            Math.Abs(surfaceHeight - frame.Bounds.Height) <= 1;
    }

    private void ResetForFreshApply()
    {
        // Keep an already-visible HWND alive so a floating drag does not lose the mouse capture
        // owned by its content element. Opacity 0 plus a hidden applied frame makes the full fixed
        // host click-through while the Presenter retries it as a fresh visual transaction.
        Window.Opacity = 0;
        Root.Opacity = 1;
        Root.IsHitTestVisible = false;
        _appliedFrame = EdgeCapsulePresentationFrame.Hidden;
    }

    private bool ContainsScreenPoint(DeviceScreenPoint point)
    {
        if (_disposed || !Window.IsVisible || !_appliedFrame.IsHitTestVisible)
        {
            return false;
        }

        // The frame carries the physical body/close rectangle and excludes both the transparent
        // host reserve and the shadow margin. Pointer intent never uses the larger HWND rectangle.
        return EdgeCapsuleGeometry.Contains(_appliedFrame.InteractiveBounds, point);
    }

    private IntPtr OnNativeMessage(
        IntPtr hwnd,
        int msg,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (msg != WmNcHitTest)
        {
            return IntPtr.Zero;
        }

        var packed = lParam.ToInt64();
        var point = new DeviceScreenPoint(
            unchecked((short)(packed & 0xffff)),
            unchecked((short)((packed >> 16) & 0xffff)));
        if (ContainsScreenPoint(point))
        {
            return IntPtr.Zero;
        }

        // The fixed host reserves the fully expanded rectangle. Pixels outside the current real
        // capsule are only a transparent composition canvas and must behave as if no HWND exists.
        handled = true;
        return HtTransparent;
    }

    public static EdgeCapsuleHost Create(EdgeCapsuleHostOptions options)
    {
        var root = new Grid
        {
            Background = null,
            ClipToBounds = false,
            Opacity = 1
        };
        var visualSurface = new Grid
        {
            Background = null,
            ClipToBounds = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true
        };
        root.Children.Add(visualSurface);
        var topRim = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(2, 0, 2, 0),
            Background = Theme.PaperRimBrush,
            IsHitTestVisible = false
        };
        var spineCrease = new Border
        {
            Width = 1.5,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Theme.CapsuleSpineBrush,
            Opacity = 0.65,
            IsHitTestVisible = false
        };
        var dashedBorder = new Path
        {
            Stroke = Theme.EmptyCapsuleDashedBorderBrush,
            StrokeThickness = 1.15,
            StrokeDashArray = DashedStrokePattern,
            StrokeDashCap = PenLineCap.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        var chromeDecor = new Grid
        {
            IsHitTestVisible = false,
            Children = { topRim, spineCrease, dashedBorder }
        };
        var chrome = new Border
        {
            Margin = new Thickness(options.WindowChromeMargin),
            CornerRadius = new CornerRadius(options.ChromeCornerRadius),
            BorderThickness = new Thickness(1),
            Background = options.PaperBrush,
            BorderBrush = options.PaperBorderBrush,
            SnapsToDevicePixels = true,
            Child = chromeDecor,
            Effect = NormalChromeShadow
        };
        Panel.SetZIndex(chrome, 0);
        visualSurface.Children.Add(chrome);

        var shell = new Grid
        {
            Width = double.NaN,
            Height = options.BodyHeight,
            Margin = new Thickness(options.WindowChromeMargin),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent
        };
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });

        var contentArea = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(options.InnerCornerRadius, 0, 0, options.InnerCornerRadius),
            Cursor = Cursors.Hand
        };
        var contentGrid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(options.LeftPadding, 0, 0, 0)
        };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = PaperIcons.Create(
            PaperIcons.ForCapsuleKind(options.IconKind, options.EmptyVisualMode != EmptyCapsuleVisualModes.Off),
            Math.Max(11.5, options.IconFontSize),
            options.IconBrush);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        contentGrid.Children.Add(icon);

        var tagText = new TextBlock
        {
            Foreground = options.StrongTextBrush,
            FontFamily = options.UiFontFamily,
            FontSize = Math.Max(9.5, Math.Round(options.LabelFontSize - 1.5, 1)),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var tagBadge = new Border
        {
            Background = Theme.Tint((byte)(Theme.IsDark ? 52 : 32)),
            BorderBrush = Theme.Tint((byte)(Theme.IsDark ? 128 : 92)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4.5, 0.5, 4.5, 0.5),
            Margin = new Thickness(options.IconGap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            SnapsToDevicePixels = true,
            Child = tagText
        };
        Grid.SetColumn(tagBadge, 1);
        contentGrid.Children.Add(tagBadge);

        var label = new TextBlock
        {
            Foreground = options.TextBrush,
            FontFamily = options.UiFontFamily,
            FontSize = options.LabelFontSize,
            FontWeight = options.LabelFontWeight,
            Margin = new Thickness(options.IconGap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(label, 2);
        contentGrid.Children.Add(label);
        contentArea.Child = contentGrid;
        Grid.SetColumn(contentArea, 0);
        shell.Children.Add(contentArea);

        var closeGlyph = PaperIcons.Create(
            PaperIconGlyph.CloseCross,
            Math.Max(10.5, options.IconFontSize - 1.5),
            options.TextBrush);
        closeGlyph.HorizontalAlignment = HorizontalAlignment.Center;
        closeGlyph.VerticalAlignment = VerticalAlignment.Center;
        var closeArea = new Border
        {
            Width = 0,
            Opacity = 0,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(0),
            Cursor = Cursors.Hand,
            ToolTip = options.CloseToolTip,
            IsHitTestVisible = false,
            Child = closeGlyph
        };
        Grid.SetColumn(closeArea, 1);
        shell.Children.Add(closeArea);
        Panel.SetZIndex(shell, 10);
        visualSurface.Children.Add(shell);

        var outlineMargin = options.WindowChromeMargin - options.OutlineThickness + options.OutlineOverlap;
        var outline = new Border
        {
            Margin = new Thickness(outlineMargin),
            CornerRadius = new CornerRadius(
                options.ChromeCornerRadius + options.OutlineThickness - options.OutlineOverlap),
            BorderThickness = new Thickness(options.OutlineThickness),
            BorderBrush = options.OutlineBrush,
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true
        };
        Panel.SetZIndex(outline, 20);
        visualSurface.Children.Add(outline);

        var window = new Window
        {
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            FontFamily = options.UiFontFamily,
            Language = options.Language,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Topmost = options.Topmost,
            Content = root
        };
        AppTypography.ApplyTextRendering(window);
        AppTypography.ApplyTextRendering(tagText);
        AppTypography.ApplyTextRendering(label);

        var host = new EdgeCapsuleHost(
            options,
            window,
            root,
            visualSurface,
            chrome,
            topRim,
            spineCrease,
            dashedBorder,
            outline,
            shell,
            contentArea,
            contentGrid,
            icon,
            tagBadge,
            tagText,
            closeArea,
            closeGlyph,
            label);
        host.ApplyEmptyVisualPresentation();
        return host;
    }

    public void AttachInput(EdgeCapsuleHostCallbacks callbacks)
    {
        if (_disposed || _callbacks != null)
        {
            return;
        }

        _callbacks = callbacks;
        var shell = Shell;
        var content = ContentArea;
        var close = CloseArea;
        var closeGlyph = CloseGlyph;

        void BeginContentPointer(MouseButtonEventArgs e)
        {
            callbacks.PointerPressed(PointerScreenPosition(e));
            content.CaptureMouse();
            e.Handled = true;
        }

        void CompleteContentPointer(MouseButtonEventArgs e)
        {
            if (!callbacks.PointerReleased(PointerScreenPosition(e)))
            {
                return;
            }
            if (content.IsMouseCaptured)
            {
                content.ReleaseMouseCapture();
            }
            e.Handled = true;
        }

        content.MouseEnter += (_, _) =>
        {
            content.Background = _hoverBrush;
            if (_appliedFrame.CloseSegmentActsAsContent)
            {
                close.Background = _hoverBrush;
            }
            SetPointerInsideContentOrClose(true);
        };
        content.MouseLeave += (_, _) =>
        {
            content.Background = Brushes.Transparent;
            if (_appliedFrame.CloseSegmentActsAsContent)
            {
                close.Background = Brushes.Transparent;
            }
            SetPointerInsideContentOrClose(close.IsMouseOver);
        };
        content.ContextMenuOpening += (_, _) =>
        {
            if (content.ContextMenu != null)
            {
                _prepareContextMenu?.Invoke(content.ContextMenu);
            }
        };
        close.ContextMenuOpening += (_, _) =>
        {
            if (close.ContextMenu != null)
            {
                _prepareContextMenu?.Invoke(close.ContextMenu);
            }
        };
        shell.MouseEnter += (_, _) => callbacks.PointerInvalidated();
        shell.MouseLeave += (_, _) => callbacks.PointerInvalidated();
        Window.PreviewMouseWheel += (_, e) =>
        {
            if (e.Delta == 0 || callbacks.WheelScrolled == null)
            {
                return;
            }

            var notches = -Math.Sign(e.Delta) * Math.Max(1, Math.Abs(e.Delta) / 120);
            callbacks.WheelScrolled(notches);
            e.Handled = true;
        };
        content.PreviewMouseLeftButtonDown += (_, e) => BeginContentPointer(e);
        content.PreviewMouseMove += (_, e) =>
        {
            e.Handled = callbacks.PointerMoved(
                PointerScreenPosition(e),
                e.LeftButton == MouseButtonState.Pressed);
        };
        content.PreviewMouseLeftButtonUp += (_, e) => CompleteContentPointer(e);
        content.LostMouseCapture += (_, _) =>
        {
            var reason = _contentCaptureLossReason;
            _contentCaptureLossReason = EdgeCapsuleCaptureLossReason.Unplanned;
            var action = callbacks.CaptureLost(new EdgeCapsuleCaptureLoss(
                Mouse.LeftButton == MouseButtonState.Pressed,
                reason));
            if (action == EdgeCapsuleCaptureAction.Recapture && content.IsVisible && content.IsEnabled)
            {
                content.CaptureMouse();
            }
        };

        close.MouseEnter += (_, _) =>
        {
            SetPointerInsideContentOrClose(true);
            if (_appliedFrame.CloseSegmentActsAsContent)
            {
                content.Background = _hoverBrush;
                close.Background = _hoverBrush;
                return;
            }
            content.Background = Brushes.Transparent;
            close.Background = _hoverBrush;
            PaperIcons.SetBrush(closeGlyph, _textBrush);
        };
        close.MouseLeave += (_, _) =>
        {
            SetPointerInsideContentOrClose(content.IsMouseOver);
            if (_appliedFrame.CloseSegmentActsAsContent)
            {
                content.Background = Brushes.Transparent;
                close.Background = Brushes.Transparent;
                return;
            }
            close.Background = Brushes.Transparent;
            PaperIcons.SetBrush(closeGlyph, _weakTextBrush);
            close.Opacity = Math.Clamp(_appliedCloseWidth / Math.Max(1, _maximumCloseWidth), 0, 1);
        };
        close.MouseLeftButtonDown += (_, e) =>
        {
            if (_appliedFrame.CloseSegmentActsAsContent)
            {
                BeginContentPointer(e);
                return;
            }
            close.Opacity = 0.72;
            e.Handled = true;
        };
        close.MouseLeftButtonUp += (_, e) =>
        {
            if (_appliedFrame.CloseSegmentActsAsContent)
            {
                CompleteContentPointer(e);
                return;
            }
            callbacks.CloseInvoked();
            e.Handled = true;
        };
    }

    public void SetContextMenu(ContextMenu contextMenu, Action<ContextMenu>? prepareOnOpen = null)
    {
        if (!_disposed)
        {
            _prepareContextMenu = prepareOnOpen;
            ContentArea.ContextMenu = contextMenu;
            CloseArea.ContextMenu = _appliedFrame.CloseSegmentActsAsContent
                ? contextMenu
                : null;
        }
    }

    private void SetPointerInsideContentOrClose(bool inside)
    {
        if (_pointerInsideContentOrClose == inside)
        {
            return;
        }

        _pointerInsideContentOrClose = inside;
        ApplyEmptyVisualPresentation();
    }

    public bool IsTopmost => !_disposed && Window.Topmost;

    public void ReleaseContentPointer()
    {
        if (!_disposed && ContentArea.IsMouseCaptured)
        {
            ContentArea.ReleaseMouseCapture();
        }
    }

    public EdgeCapsuleNativeDragOutcome TransferContentPointerToNativeDrag(
        Func<EdgeCapsuleNativeDragOutcome> runNativeDrag)
    {
        if (_disposed || !ContentArea.IsMouseCaptured)
        {
            return runNativeDrag();
        }

        _contentCaptureLossReason = EdgeCapsuleCaptureLossReason.NativeDragTransfer;
        try
        {
            // RunNativeDrag releases Win32 capture immediately before entering the caption move
            // loop. Keeping WPF capture until then leaves no gap where a fast MouseUp can be lost.
            return runNativeDrag();
        }
        finally
        {
            _contentCaptureLossReason = EdgeCapsuleCaptureLossReason.Unplanned;
        }
    }

    public void SetLabel(string label, string toolTip, string tag = "")
    {
        if (!_disposed)
        {
            Label.Text = label;
            Label.ToolTip = toolTip;
            _currentTag = PaperTitles.CleanTag(tag);
            TagText.Text = _currentTag;
            TagBadge.ToolTip = toolTip;
            ApplyTagPresentation();
        }
    }

    private void ApplyTagPresentation()
    {
        var hasTag = !string.IsNullOrEmpty(_currentTag);
        TagBadge.Visibility = hasTag ? Visibility.Visible : Visibility.Collapsed;
        var leftEdge = _appliedEdge == EdgeCapsuleEdge.Left;
        TagBadge.Margin = !hasTag
            ? new Thickness(0)
            : leftEdge
                ? new Thickness(0, 0, _options.IconGap, 0)
                : new Thickness(_options.IconGap, 0, 0, 0);
    }

    public void ApplyToolTipSetting(bool enabled)
    {
        if (!_disposed)
        {
            ToolTipPreferences.Apply(Window, enabled);
        }
    }

    public void UpdateTypography(
        FontFamily uiFontFamily,
        FontFamily symbolFontFamily,
        System.Windows.Markup.XmlLanguage language,
        double iconFontSize,
        double labelFontSize,
        FontWeight labelFontWeight,
        double closeGlyphFontSize)
    {
        if (_disposed)
        {
            return;
        }
        Window.FontFamily = uiFontFamily;
        Window.Language = language;
        AppTypography.ApplyTextRendering(Window);
        AppTypography.ApplyTextRendering(TagText);
        AppTypography.ApplyTextRendering(Label);
        var iconSize = Math.Max(11.5, iconFontSize);
        Icon.Width = iconSize;
        Icon.Height = iconSize;
        TagText.FontFamily = uiFontFamily;
        TagText.FontSize = Math.Max(9.5, Math.Round(labelFontSize - 1.5, 1));
        Label.FontFamily = uiFontFamily;
        Label.FontSize = labelFontSize;
        Label.FontWeight = labelFontWeight;
        var closeSize = Math.Max(10.5, iconFontSize - 1.5);
        CloseGlyph.Width = closeSize;
        CloseGlyph.Height = closeSize;
    }

    public void SetTopmost(bool topmost, IntPtr insertAfter)
    {
        if (_disposed)
        {
            return;
        }
        Window.Topmost = topmost;
        if (Window.IsVisible)
        {
            WindowNative.ApplyTopmostZOrder(Window, topmost, insertAfter);
        }
    }

    internal bool TryGetAppliedPresentation(out EdgeCapsulePresentationFrame presentation)
    {
        presentation = _appliedFrame;
        return !_disposed;
    }

    public DeviceScreenPoint ScreenOrigin()
    {
        if (_disposed)
        {
            return default;
        }
        if (_appliedFrame.Visible && !_appliedFrame.Bounds.IsEmpty)
        {
            return new DeviceScreenPoint(
                _appliedFrame.Bounds.Left,
                _appliedFrame.Bounds.Top);
        }
        return DeviceScreenPoint.FromPoint(Window.PointToScreen(new Point(0, 0)));
    }

    public bool ContainsWindowScreenPoint(Point screenPoint)
    {
        return ContainsScreenPoint(DeviceScreenPoint.FromPoint(screenPoint));
    }

    public bool TryGetMonitorGeometry(string? deviceName, out MonitorGeometry geometry)
    {
        if (_disposed)
        {
            geometry = default;
            return false;
        }
        return WindowWorkAreaHelper.TryGetMonitorGeometryForDevice(deviceName, Window, out geometry);
    }

    public DpiScale Dpi => !_disposed
        ? VisualTreeHelper.GetDpi(Window)
        : new DpiScale(1, 1);

    public void BringToFrontNoActivate()
    {
        if (!_disposed)
        {
            WindowNative.BringToFrontNoActivate(Window);
        }
    }

    private DeviceScreenPoint PointerScreenPosition(MouseEventArgs e)
    {
        if (!_disposed && PresentationSource.FromVisual(Shell) != null)
        {
            return DeviceScreenPoint.FromPoint(Shell.PointToScreen(e.GetPosition(Shell)));
        }
        return default;
    }

    public void UpdateTheme(
        Brush paperBrush,
        Brush paperBorderBrush,
        Brush outlineBrush,
        Brush hoverBrush,
        Brush iconBrush,
        Brush strongTextBrush,
        Brush weakTextBrush,
        string iconText,
        double iconFontSize,
        CapsuleIconKind iconKind = CapsuleIconKind.Note,
        string? emptyVisualMode = null,
        bool? distinguishEmptyEnabled = null)
    {
        if (_disposed)
        {
            return;
        }
        _paperBrush = paperBrush;
        _paperBorderBrush = paperBorderBrush;
        _iconBrush = iconBrush;
        _hoverBrush = hoverBrush;
        _textBrush = strongTextBrush;
        _weakTextBrush = weakTextBrush;
        _iconKind = iconKind;
        if (emptyVisualMode != null)
        {
            _emptyVisualMode = emptyVisualMode;
        }
        if (distinguishEmptyEnabled.HasValue)
        {
            _distinguishEmptyEnabled = distinguishEmptyEnabled.Value;
        }
        TopRim.Background = Theme.PaperRimBrush;
        Outline.BorderBrush = outlineBrush;
        TagBadge.Background = Theme.Tint((byte)(Theme.IsDark ? 52 : 32));
        TagBadge.BorderBrush = Theme.Tint((byte)(Theme.IsDark ? 128 : 92));
        TagText.Foreground = strongTextBrush;
        _ = iconText;
        var iconSize = Math.Max(11.5, iconFontSize);
        Icon.Width = iconSize;
        Icon.Height = iconSize;
        PaperIcons.SetBrush(CloseGlyph, weakTextBrush);
        ApplyEmptyVisualPresentation();
    }

    public void UpdateEmptyVisualState(
        CapsuleIconKind iconKind,
        string emptyVisualMode,
        bool distinguishEmptyEnabled)
    {
        if (_disposed)
        {
            return;
        }

        _iconKind = iconKind;
        _emptyVisualMode = emptyVisualMode;
        _distinguishEmptyEnabled = distinguishEmptyEnabled;
        ApplyEmptyVisualPresentation();
    }

    private void ApplyEmptyVisualPresentation()
    {
        if (_disposed)
        {
            return;
        }

        var edge = _appliedEdge ?? EdgeCapsuleEdge.Right;
        var solidBorderThickness = edge == EdgeCapsuleEdge.Left
            ? new Thickness(0, 1, 1, 1)
            : new Thickness(1, 1, 0, 1);
        var emphasized = _surfaceHoverOrActive || _pointerInsideContentOrClose;
        var isEmptyVisual = _emptyVisualMode != EmptyCapsuleVisualModes.Off;

        PaperIcons.SetGlyph(Icon, PaperIcons.ForCapsuleKind(_iconKind, isEmptyVisual));

        if (_emptyVisualMode == EmptyCapsuleVisualModes.Mist)
        {
            DashedBorder.Visibility = Visibility.Collapsed;
            Chrome.BorderThickness = solidBorderThickness;
            SpineCrease.Background = Theme.CapsuleSpineBrush;
            if (emphasized)
            {
                Chrome.Background = _paperBrush;
                Chrome.BorderBrush = _paperBorderBrush;
                Chrome.Effect = NormalChromeShadow;
                TopRim.Opacity = 1.0;
                SpineCrease.Opacity = 0.45;
                Label.Foreground = _weakTextBrush;
                PaperIcons.SetBrush(Icon, _iconBrush);
                TagBadge.Opacity = 1.0;
            }
            else
            {
                Chrome.Background = Theme.EmptyCapsuleMistPaperBrush;
                Chrome.BorderBrush = Theme.EmptyCapsuleMistBorderBrush;
                Chrome.Effect = EmptyChromeShadow;
                TopRim.Opacity = 0.28;
                SpineCrease.Opacity = 0.14;
                Label.Foreground = Theme.EmptyCapsuleMistTextBrush;
                PaperIcons.SetBrush(Icon, Theme.EmptyCapsuleMistIconBrush);
                TagBadge.Opacity = 0.68;
            }
            return;
        }

        if (_emptyVisualMode == EmptyCapsuleVisualModes.Dashed)
        {
            Chrome.BorderThickness = new Thickness(0);
            Chrome.BorderBrush = Brushes.Transparent;
            DashedBorder.Stroke = Theme.EmptyCapsuleDashedBorderBrush;
            DashedBorder.Visibility = Visibility.Visible;
            Chrome.Effect = EmptyChromeShadow;
            TopRim.Opacity = 0.22;
            SpineCrease.Background = Theme.CapsuleSpineBrush;
            SpineCrease.Opacity = 0.0;
            if (emphasized)
            {
                Chrome.Background = _paperBrush;
                Label.Foreground = _weakTextBrush;
                PaperIcons.SetBrush(Icon, _iconBrush);
                TagBadge.Opacity = 1.0;
            }
            else
            {
                Chrome.Background = Theme.EmptyCapsuleDashedPaperBrush;
                Label.Foreground = Theme.EmptyCapsuleDashedTextBrush;
                PaperIcons.SetBrush(Icon, Theme.EmptyCapsuleDashedIconBrush);
                TagBadge.Opacity = 0.78;
            }
            UpdateDashedBorderGeometry(edge);
            return;
        }

        DashedBorder.Visibility = Visibility.Collapsed;
        Chrome.BorderThickness = solidBorderThickness;
        Chrome.Background = _paperBrush;
        Chrome.BorderBrush = _paperBorderBrush;
        Chrome.Effect = NormalChromeShadow;
        TopRim.Opacity = 1.0;
        TagBadge.Opacity = 1.0;
        if (_distinguishEmptyEnabled)
        {
            Label.Foreground = Theme.CapsuleFilledTextBrush;
            PaperIcons.SetBrush(Icon, Theme.CapsuleFilledIconBrush);
            SpineCrease.Background = Theme.CapsuleFilledSpineBrush;
            SpineCrease.Opacity = 0.88;
        }
        else
        {
            Label.Foreground = _weakTextBrush;
            PaperIcons.SetBrush(Icon, _iconBrush);
            SpineCrease.Background = Theme.CapsuleSpineBrush;
            SpineCrease.Opacity = 0.65;
        }
    }

    private void UpdateDashedBorderGeometry(EdgeCapsuleEdge edge)
    {
        if (DashedBorder.Visibility != Visibility.Visible)
        {
            return;
        }

        var surfaceWidth = VisualSurface.Width;
        if (!double.IsFinite(surfaceWidth) || surfaceWidth <= _options.WindowChromeMargin + 2)
        {
            return;
        }

        var chromeWidth = Math.Round(surfaceWidth - _options.WindowChromeMargin, 2);
        var chromeHeight = _options.BodyHeight;
        if (chromeWidth <= 4 || chromeHeight <= 4)
        {
            return;
        }

        if (_dashedGeometryEdge == edge && Math.Abs(_dashedGeometryWidth - chromeWidth) < 0.05)
        {
            return;
        }

        var inset = 0.6;
        var radius = Math.Min(_options.ChromeCornerRadius, Math.Min(chromeWidth, chromeHeight) / 2.0);
        var arcRadius = Math.Max(0.5, radius - inset);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            if (edge == EdgeCapsuleEdge.Left)
            {
                ctx.BeginFigure(new Point(0, inset), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(chromeWidth - radius, inset), isStroked: true, isSmoothJoin: true);
                ctx.ArcTo(
                    new Point(chromeWidth - inset, radius),
                    new Size(arcRadius, arcRadius),
                    0,
                    isLargeArc: false,
                    SweepDirection.Clockwise,
                    isStroked: true,
                    isSmoothJoin: true);
                ctx.LineTo(new Point(chromeWidth - inset, chromeHeight - radius), isStroked: true, isSmoothJoin: true);
                ctx.ArcTo(
                    new Point(chromeWidth - radius, chromeHeight - inset),
                    new Size(arcRadius, arcRadius),
                    0,
                    isLargeArc: false,
                    SweepDirection.Clockwise,
                    isStroked: true,
                    isSmoothJoin: true);
                ctx.LineTo(new Point(0, chromeHeight - inset), isStroked: true, isSmoothJoin: false);
            }
            else
            {
                ctx.BeginFigure(new Point(chromeWidth, inset), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(radius, inset), isStroked: true, isSmoothJoin: true);
                ctx.ArcTo(
                    new Point(inset, radius),
                    new Size(arcRadius, arcRadius),
                    0,
                    isLargeArc: false,
                    SweepDirection.Counterclockwise,
                    isStroked: true,
                    isSmoothJoin: true);
                ctx.LineTo(new Point(inset, chromeHeight - radius), isStroked: true, isSmoothJoin: true);
                ctx.ArcTo(
                    new Point(radius, chromeHeight - inset),
                    new Size(arcRadius, arcRadius),
                    0,
                    isLargeArc: false,
                    SweepDirection.Counterclockwise,
                    isStroked: true,
                    isSmoothJoin: true);
                ctx.LineTo(new Point(chromeWidth, chromeHeight - inset), isStroked: true, isSmoothJoin: false);
            }
        }
        geometry.Freeze();
        DashedBorder.Data = geometry;
        _dashedGeometryEdge = edge;
        _dashedGeometryWidth = chromeWidth;
    }

    private void ApplyFixedLayout(EdgeCapsuleEdge edge)
    {
        if (_appliedEdge == edge)
        {
            return;
        }
        if (_disposed)
        {
            return;
        }

        var options = _options;
        var leftEdge = edge == EdgeCapsuleEdge.Left;
        ApplyContentOrder(edge, options);
        var outlineMargin = options.WindowChromeMargin - options.OutlineThickness + options.OutlineOverlap;
        var bodyCorner = EdgeCorner(edge, options.ChromeCornerRadius);
        var outlineCorner = EdgeCorner(
            edge,
            options.ChromeCornerRadius + options.OutlineThickness - options.OutlineOverlap);

        Chrome.Margin = leftEdge
            ? new Thickness(0, options.WindowChromeMargin, options.WindowChromeMargin, options.WindowChromeMargin)
            : new Thickness(options.WindowChromeMargin, options.WindowChromeMargin, 0, options.WindowChromeMargin);
        Chrome.HorizontalAlignment = HorizontalAlignment.Stretch;
        Chrome.VerticalAlignment = VerticalAlignment.Top;
        Chrome.Width = double.NaN;
        Chrome.Height = options.BodyHeight;
        Chrome.CornerRadius = bodyCorner;
        Chrome.BorderThickness = leftEdge
            ? new Thickness(0, 1, 1, 1)
            : new Thickness(1, 1, 0, 1);
        SpineCrease.HorizontalAlignment = leftEdge
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Right;
        TopRim.Margin = leftEdge
            ? new Thickness(0, 0, 6, 0)
            : new Thickness(6, 0, 0, 0);

        Shell.Margin = leftEdge
            ? new Thickness(0, options.WindowChromeMargin, options.WindowChromeMargin, options.WindowChromeMargin)
            : new Thickness(options.WindowChromeMargin, options.WindowChromeMargin, 0, options.WindowChromeMargin);
        Shell.HorizontalAlignment = HorizontalAlignment.Stretch;
        Shell.VerticalAlignment = VerticalAlignment.Top;
        Shell.Width = double.NaN;
        Shell.Height = options.BodyHeight;

        Outline.Margin = leftEdge
            ? new Thickness(0, outlineMargin, outlineMargin, outlineMargin)
            : new Thickness(outlineMargin, outlineMargin, 0, outlineMargin);
        Outline.HorizontalAlignment = HorizontalAlignment.Stretch;
        Outline.VerticalAlignment = VerticalAlignment.Top;
        Outline.Width = double.NaN;
        Outline.Height = Math.Max(0, options.BodyHeight + options.WindowChromeMargin * 2 - outlineMargin * 2);
        Outline.CornerRadius = outlineCorner;
        Outline.BorderThickness = leftEdge
            ? new Thickness(0, options.OutlineThickness, options.OutlineThickness, options.OutlineThickness)
            : new Thickness(options.OutlineThickness, options.OutlineThickness, 0, options.OutlineThickness);

        ApplySegmentCorners(edge, options.InnerCornerRadius);
        _appliedEdge = edge;
        ApplyEmptyVisualPresentation();
    }

    private void ApplyVisualSurface(EdgeCapsulePresentationFrame frame)
    {
        var surface = VisualSurface;
        surface.HorizontalAlignment = frame.Edge == EdgeCapsuleEdge.Left
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Right;
        surface.Width = frame.Bounds.Width / Math.Max(1, frame.DpiScaleX);
        surface.Height = frame.Bounds.Height / Math.Max(1, frame.DpiScaleY);
        UpdateDashedBorderGeometry(frame.Edge);
    }

    private void ApplyCloseSegmentMode(EdgeCapsulePresentationFrame frame)
    {
        var actsAsContent = frame.CloseSegmentActsAsContent;
        CloseGlyph.Visibility = actsAsContent ? Visibility.Collapsed : Visibility.Visible;
        CloseArea.ToolTip = actsAsContent ? null : _options.CloseToolTip;
        CloseArea.ContextMenu = actsAsContent ? ContentArea.ContextMenu : null;
        ContentArea.Background = Brushes.Transparent;
        CloseArea.Background = Brushes.Transparent;
    }

    private void ApplySegmentWidths(
        EdgeCapsulePresentationFrame frame,
        double width,
        double maximumWidth,
        bool enableHitTest)
    {
        if (_disposed)
        {
            return;
        }

        width = Math.Clamp(width, 0, maximumWidth);
        _maximumCloseWidth = maximumWidth;
        _appliedCloseWidth = width;
        var bodyWindowWidthDip = frame.BodyWindowWidthDevice / Math.Max(1, frame.DpiScaleX);
        var contentWidth = Math.Max(0, bodyWindowWidthDip - _options.WindowChromeMargin);
        if (frame.Edge == EdgeCapsuleEdge.Left)
        {
            Shell.ColumnDefinitions[0].Width = new GridLength(width);
            Shell.ColumnDefinitions[1].Width = new GridLength(contentWidth);
        }
        else
        {
            Shell.ColumnDefinitions[0].Width = new GridLength(contentWidth);
            Shell.ColumnDefinitions[1].Width = new GridLength(width);
        }
        CloseArea.Width = double.NaN;
        CloseArea.Opacity = frame.CloseSegmentActsAsContent
            ? 1
            : maximumWidth <= 0 ? 0 : width / maximumWidth;
        CloseArea.IsHitTestVisible =
            enableHitTest && maximumWidth > 0 &&
            (frame.CloseSegmentActsAsContent
                ? width > 0
                : width >= maximumWidth - 0.5);
    }

    private void ApplyContentOrder(EdgeCapsuleEdge edge, EdgeCapsuleHostOptions options)
    {
        var leftEdge = edge == EdgeCapsuleEdge.Left;
        ContentArea.Cursor = Cursors.Hand;
        Grid.SetColumn(ContentArea, leftEdge ? 1 : 0);
        Grid.SetColumnSpan(ContentArea, 1);
        Grid.SetColumn(CloseArea, leftEdge ? 0 : 1);

        ContentGrid.Margin = leftEdge
            ? new Thickness(0, 0, options.LeftPadding, 0)
            : new Thickness(options.LeftPadding, 0, 0, 0);
        if (ContentGrid.ColumnDefinitions.Count >= 3)
        {
            ContentGrid.ColumnDefinitions[0].Width = leftEdge
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto;
            ContentGrid.ColumnDefinitions[1].Width = GridLength.Auto;
            ContentGrid.ColumnDefinitions[2].Width = leftEdge
                ? GridLength.Auto
                : new GridLength(1, GridUnitType.Star);
        }
        Grid.SetColumn(Icon, leftEdge ? 2 : 0);
        Icon.HorizontalAlignment = leftEdge ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Grid.SetColumn(TagBadge, 1);
        Grid.SetColumn(Label, leftEdge ? 0 : 2);
        Label.Margin = leftEdge
            ? new Thickness(0, 0, options.IconGap, 0)
            : new Thickness(options.IconGap, 0, 0, 0);
        Label.TextAlignment = leftEdge ? TextAlignment.Right : TextAlignment.Left;
        ApplyTagPresentation();
    }

    private void ApplySegmentCorners(EdgeCapsuleEdge edge, double radius)
    {
        if (_disposed)
        {
            return;
        }

        ContentArea.CornerRadius = edge == EdgeCapsuleEdge.Left
            ? new CornerRadius(0, radius, radius, 0)
            : new CornerRadius(radius, 0, 0, radius);
        CloseArea.CornerRadius = new CornerRadius(0);
    }

    private static CornerRadius EdgeCorner(EdgeCapsuleEdge edge, double radius) =>
        edge == EdgeCapsuleEdge.Left
            ? new CornerRadius(0, radius, radius, 0)
            : new CornerRadius(radius, 0, 0, radius);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Window.Content = null;
        Window.Close();
        _callbacks = null;
        _appliedEdge = null;
    }
}
