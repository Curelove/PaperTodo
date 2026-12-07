using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PaperTodo;

/// <summary>
/// Click-through, non-activating topmost bookmark edge strip shown when a docked capsule queue
/// is concealed over a fullscreen application.
/// </summary>
internal sealed class FullscreenEdgeStripWindow : Window
{
    private const double WindowWidthDip = 8.0;
    private const double StripThicknessDip = 4.5;
    private const double MinHeightDip = 52.0;
    private const double MaxHeightDip = 220.0;

    private readonly Border _stripBorder;
    private readonly Border _accentNotch;
    private EdgeCapsuleEdge _edge = EdgeCapsuleEdge.Right;
    private bool _breathingActive;
    private double _currentIdleOpacity = 0.4;

    public FullscreenEdgeStripWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Width = WindowWidthDip;
        Height = 96;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        IsHitTestVisible = false;
        Focusable = false;

        _accentNotch = new Border
        {
            Width = 1.6,
            Height = 20,
            CornerRadius = new CornerRadius(1),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.85
        };

        _stripBorder = new Border
        {
            Width = StripThicknessDip,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = _accentNotch
        };

        var root = new Grid
        {
            Background = System.Windows.Media.Brushes.Transparent,
            IsHitTestVisible = false,
            Children = { _stripBorder }
        };

        Content = root;
        ApplyTheme();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowNative.ApplyClickThroughToolWindowStyle(this);
        _ = WindowNative.ApplyTopmostZOrder(this, topmost: true, IntPtr.Zero);
    }

    public void ApplyTheme()
    {
        _stripBorder.Background = Theme.FullscreenStripBrush;
        _stripBorder.BorderBrush = Theme.FullscreenStripBorderBrush;
        _accentNotch.Background = Theme.FullscreenStripAccentBrush;
        UpdateEdgeVisualAlignment();
    }

    public void Present(
        MonitorGeometry monitor,
        EdgeCapsuleEdge edge,
        double anchorTopDip,
        double queueSpanDip,
        int idleOpacityPercent,
        bool pulseArrival)
    {
        _edge = edge;
        UpdateEdgeVisualAlignment();

        var clampedPercent = FullscreenStripOpacities.Normalize(idleOpacityPercent);
        if (clampedPercent <= 0)
        {
            HideStrip();
            return;
        }

        _currentIdleOpacity = Math.Clamp(clampedPercent / 100.0, 0.05, 1.0);
        var stripHeightDip = Math.Clamp(queueSpanDip * 0.62, MinHeightDip, MaxHeightDip);
        var monitorHeightDip = Math.Max(MinHeightDip, monitor.LocalWorkAreaDip.Height);
        var topOffsetDip = Math.Clamp(
            anchorTopDip + Math.Max(0, (Math.Min(queueSpanDip, monitorHeightDip) - stripHeightDip) * 0.18),
            12.0,
            Math.Max(12.0, monitorHeightDip - stripHeightDip - 12.0));

        var scaleX = monitor.DpiScaleX > 0 ? monitor.DpiScaleX : 1.0;
        var scaleY = monitor.DpiScaleY > 0 ? monitor.DpiScaleY : 1.0;
        var pxWidth = Math.Max(2, (int)Math.Round(WindowWidthDip * scaleX));
        var pxHeight = Math.Max(24, (int)Math.Round(stripHeightDip * scaleY));
        var pxTop = monitor.WorkArea.Top + (int)Math.Round(topOffsetDip * scaleY);
        var pxLeft = edge == EdgeCapsuleEdge.Left
            ? monitor.WorkArea.Left
            : monitor.WorkArea.Right - pxWidth;

        var deviceBounds = new DeviceScreenRect(pxLeft, pxTop, pxLeft + pxWidth, pxTop + pxHeight);
        if (!IsVisible)
        {
            _stripBorder.BeginAnimation(OpacityProperty, null);
            _breathingActive = false;
            _stripBorder.Opacity = 0;
            Show();
        }

        WindowNative.ApplyClickThroughToolWindowStyle(this);
        _ = WindowNative.TrySetWindowDeviceBounds(this, deviceBounds);
        _ = WindowNative.ApplyTopmostZOrder(this, topmost: true, IntPtr.Zero);

        UpdateStripOpacityAnimation(pulseArrival);
    }

    public void HideStrip()
    {
        _stripBorder.BeginAnimation(OpacityProperty, null);
        _breathingActive = false;
        if (IsVisible)
        {
            Hide();
        }
    }

    private void UpdateEdgeVisualAlignment()
    {
        if (_edge == EdgeCapsuleEdge.Left)
        {
            _stripBorder.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            _stripBorder.CornerRadius = new CornerRadius(0, 3, 3, 0);
            _stripBorder.BorderThickness = new Thickness(0, 1, 1, 1);
        }
        else
        {
            _stripBorder.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            _stripBorder.CornerRadius = new CornerRadius(3, 0, 0, 3);
            _stripBorder.BorderThickness = new Thickness(1, 1, 0, 1);
        }
    }

    private void UpdateStripOpacityAnimation(bool pulseArrival)
    {
        if (!AnimationHelper.IsEnabled)
        {
            _stripBorder.BeginAnimation(OpacityProperty, null);
            _breathingActive = false;
            _stripBorder.Opacity = _currentIdleOpacity;
            return;
        }

        if (pulseArrival)
        {
            _breathingActive = false;
            var peak = Math.Min(0.95, _currentIdleOpacity + 0.30);
            _stripBorder.BeginAnimation(OpacityProperty, null);
            _stripBorder.Opacity = _currentIdleOpacity;
            var arrival = new DoubleAnimation(peak, _currentIdleOpacity, TimeSpan.FromMilliseconds(AnimationHelper.ScaleDurationMs(360)))
            {
                EasingFunction = AnimationHelper.SmoothEase,
                FillBehavior = FillBehavior.Stop
            };
            arrival.Completed += (_, _) =>
            {
                if (IsVisible && AnimationHelper.IsRich)
                {
                    StartRichBreathing();
                }
            };
            _stripBorder.BeginAnimation(OpacityProperty, arrival);
            return;
        }

        if (AnimationHelper.IsRich)
        {
            if (!_breathingActive)
            {
                StartRichBreathing();
            }
            return;
        }

        _breathingActive = false;
        AnimationHelper.FadeTo(_stripBorder, _currentIdleOpacity, 180);
    }

    private void StartRichBreathing()
    {
        if (!IsVisible || !AnimationHelper.IsRich)
        {
            return;
        }

        _breathingActive = true;
        var low = Math.Max(0.04, _currentIdleOpacity - 0.08);
        var high = Math.Min(0.95, _currentIdleOpacity + 0.08);
        _stripBorder.Opacity = _currentIdleOpacity;
        var breath = new DoubleAnimation(low, high, TimeSpan.FromMilliseconds(2400))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _stripBorder.BeginAnimation(OpacityProperty, breath);
    }
}
