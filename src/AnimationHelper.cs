using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PaperTodo;

public static class AnimationHelper
{
    public static readonly IEasingFunction SmoothEase = new CubicEase { EasingMode = EasingMode.EaseOut };
    public static readonly IEasingFunction QuickEase = new QuadraticEase { EasingMode = EasingMode.EaseOut };
    public static readonly IEasingFunction GentleSpringEase = new BackEase { Amplitude = 0.16, EasingMode = EasingMode.EaseOut };
    public static readonly IEasingFunction SnapEase = new BackEase { Amplitude = 0.28, EasingMode = EasingMode.EaseOut };

    public static string CurrentLevel
    {
        get
        {
            var state = AppController.Current?.State;
            if (state == null)
            {
                return MotionLevels.Standard;
            }

            return MotionLevels.IsValid(state.MotionLevel)
                ? state.MotionLevel!
                : MotionLevels.FromLegacy(state.EnableAnimations);
        }
    }

    public static bool IsEnabled => CurrentLevel != MotionLevels.Off;
    public static bool IsRich => CurrentLevel == MotionLevels.Rich;
    public static bool IsSubtle => CurrentLevel == MotionLevels.Subtle;
    public static IEasingFunction PrimaryEase => IsRich ? GentleSpringEase : (IsSubtle ? QuickEase : SmoothEase);

    public static int ScaleDurationMs(double baseMs, int minMs = 45)
    {
        if (baseMs <= 0)
        {
            return 0;
        }

        return CurrentLevel switch
        {
            MotionLevels.Off => 0,
            MotionLevels.Subtle => Math.Max(minMs, (int)Math.Round(baseMs * 0.56)),
            MotionLevels.Rich => Math.Max(minMs, (int)Math.Round(baseMs * 1.18)),
            _ => Math.Max(minMs, (int)Math.Round(baseMs))
        };
    }

    // 确保元素有 RenderTransform（TransformGroup 包含 ScaleTransform 和 TranslateTransform）
    public static void EnsureTransform(UIElement element)
    {
        if (element.RenderTransform is TransformGroup group &&
            group.Children.Count >= 2 &&
            group.Children[0] is ScaleTransform &&
            group.Children[1] is TranslateTransform)
        {
            return;
        }

        var existingTransform = element.RenderTransform;
        var transforms = new TransformCollection
        {
            new ScaleTransform(1, 1),
            new TranslateTransform(0, 0)
        };
        if (existingTransform != null && !ReferenceEquals(existingTransform, Transform.Identity))
        {
            transforms.Add(existingTransform);
        }
        element.RenderTransform = new TransformGroup
        {
            Children = transforms
        };
        element.RenderTransformOrigin = new Point(0.5, 0.5);
    }

    public static ScaleTransform GetScaleTransform(UIElement element)
    {
        EnsureTransform(element);
        return ((TransformGroup)element.RenderTransform).Children[0] as ScaleTransform
               ?? new ScaleTransform(1, 1);
    }

    public static TranslateTransform GetTranslateTransform(UIElement element)
    {
        EnsureTransform(element);
        return ((TransformGroup)element.RenderTransform).Children[1] as TranslateTransform
               ?? new TranslateTransform(0, 0);
    }

    // 淡入
    public static void FadeIn(UIElement element, double duration = 200, EventHandler? onComplete = null)
    {
        FadeTo(element, 1, duration, QuickEase, onComplete);
    }

    // 淡出
    public static void FadeOut(UIElement element, double duration = 150, EventHandler? onComplete = null)
    {
        FadeTo(element, 0, duration, QuickEase, onComplete);
    }

    // 淡化到指定透明度；最终值写回基础属性，避免动画结束后继续覆盖交互状态。
    public static void FadeTo(
        UIElement element,
        double opacity,
        double duration = 200,
        IEasingFunction? easing = null,
        EventHandler? onComplete = null)
    {
        var scaled = ScaleDurationMs(duration, 35);
        AnimateDouble(element, UIElement.OpacityProperty, opacity, scaled, easing ?? QuickEase, onComplete);
    }

    // 缩放到指定比例
    public static void ScaleTo(UIElement element, double scale, double duration = 200, IEasingFunction? easing = null)
    {
        var transform = GetScaleTransform(element);
        var scaled = ScaleDurationMs(duration);
        var ease = IsSubtle ? QuickEase : (easing ?? PrimaryEase);
        AnimateDouble(transform, ScaleTransform.ScaleXProperty, scale, scaled, ease);
        AnimateDouble(transform, ScaleTransform.ScaleYProperty, scale, scaled, ease);
    }

    // 平移到指定位置
    public static void TranslateTo(UIElement element, double x, double y, double duration = 200, IEasingFunction? easing = null, EventHandler? onComplete = null)
    {
        var transform = GetTranslateTransform(element);
        var scaled = ScaleDurationMs(duration);
        var ease = IsSubtle ? QuickEase : (easing ?? PrimaryEase);
        AnimateDouble(transform, TranslateTransform.XProperty, x, scaled, ease);
        AnimateDouble(transform, TranslateTransform.YProperty, y, scaled, ease, onComplete);
    }

    // 颜色过渡
    public static void TransitionColor(Brush brush, Color toColor, double duration = 300)
    {
        if (brush is not SolidColorBrush solidBrush || solidBrush.IsFrozen) return;

        var scaled = ScaleDurationMs(duration);
        if (scaled <= 0)
        {
            solidBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            solidBrush.Color = toColor;
            return;
        }

        var anim = new ColorAnimation(toColor, TimeSpan.FromMilliseconds(scaled))
        {
            EasingFunction = SmoothEase
        };
        solidBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
    }

    // 取消所有动画
    public static void StopAllAnimations(UIElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (element.RenderTransform is TransformGroup group)
        {
            foreach (var transform in group.Children)
            {
                if (transform is ScaleTransform st)
                {
                    st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                }
                else if (transform is TranslateTransform tt)
                {
                    tt.BeginAnimation(TranslateTransform.XProperty, null);
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                }
            }
        }
    }

    // 快速弹跳（用于强调）
    public static void QuickBounce(UIElement element, double scale = 1.03, double duration = 100)
    {
        if (!IsEnabled || IsSubtle)
        {
            return;
        }

        var adjustedScale = IsRich ? 1.0 + ((scale - 1.0) * 1.25) : scale;
        var scaled = ScaleDurationMs(duration, 40);
        var transform = GetScaleTransform(element);
        BounceDouble(transform, ScaleTransform.ScaleXProperty, adjustedScale, scaled);
        BounceDouble(transform, ScaleTransform.ScaleYProperty, adjustedScale, scaled);
    }

    private static void AnimateDouble(
        DependencyObject target,
        DependencyProperty property,
        double value,
        double duration,
        IEasingFunction easing,
        EventHandler? onComplete = null)
    {
        var from = (double)target.GetValue(property);
        var animatable = (IAnimatable)target;
        animatable.BeginAnimation(property, null);
        target.SetValue(property, value);

        if (duration <= 0 || Math.Abs(from - value) < 0.0005)
        {
            onComplete?.Invoke(target, EventArgs.Empty);
            return;
        }

        var animation = new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(duration))
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        if (onComplete != null) animation.Completed += onComplete;
        animatable.BeginAnimation(property, animation);
    }

    private static void BounceDouble(Animatable target, DependencyProperty property, double scale, double duration)
    {
        var baseValue = (double)target.GetAnimationBaseValue(property);
        target.BeginAnimation(property, null);

        var animation = new DoubleAnimation(baseValue, scale, TimeSpan.FromMilliseconds(duration))
        {
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        target.BeginAnimation(property, animation);
    }

    // 闪烁高亮（用于撤销提示）
    public static void FlashHighlight(Border element, Color highlightColor, double duration = 120)
    {
        var scaled = ScaleDurationMs(duration, 45);
        if (scaled <= 0)
        {
            return;
        }

        var originalBg = element.Background;
        var highlightBrush = new SolidColorBrush(Colors.Transparent);
        element.Background = highlightBrush;

        var flashAnim = new ColorAnimation
        {
            From = Colors.Transparent,
            To = Color.FromArgb((byte)(highlightColor.A * 0.4), highlightColor.R, highlightColor.G, highlightColor.B),
            Duration = TimeSpan.FromMilliseconds(scaled),
            AutoReverse = true,
            EasingFunction = new QuadraticEase()
        };
        flashAnim.Completed += (s, e) => element.Background = originalBg;

        highlightBrush.BeginAnimation(SolidColorBrush.ColorProperty, flashAnim);
    }
}
