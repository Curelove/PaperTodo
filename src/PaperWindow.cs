using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Control = System.Windows.Controls.Control;
using Cursor = System.Windows.Input.Cursor;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBox = System.Windows.MessageBox;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using Separator = System.Windows.Controls.Separator;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using TextBox = System.Windows.Controls.TextBox;
using VerticalAlignment = System.Windows.VerticalAlignment;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfPath = System.Windows.Shapes.Path;

namespace PaperTodo;

public sealed partial class PaperWindow : Window
{
    [GeneratedRegex(@"^\s*[-*+]\s+\[(?: |x|X)\]\s*")]
    private static partial Regex TodoCheckboxCleanRegex();

    [GeneratedRegex(@"^\s*[-*+]\s+")]
    private static partial Regex TodoBulletCleanRegex();

    [GeneratedRegex(@"^\s*\d+[\.)、．]\s*")]
    private static partial Regex TodoNumberCleanRegex();

    [GeneratedRegex(@"^\s*[☐☑✓✔]\s*")]
    private static partial Regex TodoGlyphCleanRegex();
    private readonly PaperData _paper;
    private readonly AppController _controller;
    private bool _isShellBuilt;

    private Grid _windowHost = null!;
    private Border _paperChrome = null!;
    private readonly Grid _containerGrid = new();
    private readonly Grid _shell = new();
    private readonly ScaleTransform _shellScale = new(1.0, 1.0);
    private Canvas? _dragLayer;
    private StackPanel? _todoPanel;
    private Button? _paperIconButton;
    private Button? _newTodoButton;
    private Button? _newNoteButton;
    private Button? _openMarkdownButton;
    private Button? _linkNoteButton;
    private Grid? _topBar;
    private Grid? _topBarTitleArea;
    private Border? _topBarTitleHost;
    private Border? _topBarTagButton;
    private TextBlock? _topBarTagText;
    private StackPanel? _topBarButtonsHost;
    private StackPanel? _topBarActionButtonsHost;
    private TextBlock? _titleText;
    private TextBox? _titleEditBox;
    private TextBlock? _textZoomIndicator;
    private UIElement? _noteBodyElement;
    private Border? _capsuleLeftArea;
    private Border? _capsuleTagBadge;
    private TextBlock? _capsuleTagText;
    private Border? _activeDropRow;
    private Border? _dropIndicatorLine;
    private Border? _appendArea;
    private Border? _linkedNoteDropRow;
    private bool _closeForReal;
    // Tracks only the hidden owner that PaperTodo applies for window-switcher hiding.
    private bool _windowSwitcherHiddenOwnerApplied;
    private IntPtr _windowSwitcherHiddenOwner;
    private string? _pendingFocusItemId;
    private readonly Dictionary<string, TodoTextBox> _todoEditors = new();
    private readonly List<Border> _todoRows = new();
    private TodoDragState? _todoDrag;
    private NoteLinkDragState? _noteLinkDrag;
    private MarkdownTextBox? _noteBox;
    private readonly List<WeakReference<ContextMenu>> _themedContextMenus = new();
    private bool _paperContextMenuOpening;
    private int _paperContextMenuOpeningVersion;
    private bool _paperContextMenuRefreshPending;
    private Action? _showNotePreview;
    private readonly List<List<PaperItem>> _undoStack = new();
    private bool _updatingTopBarResponsiveLayout;
    private readonly List<List<PaperItem>> _redoStack = new();
    private const int MaxUndoDepth = 100;
    private string? _activeOriginalItemId;
    private string? _activeOriginalText;
    private bool _suppressTodoBackspaceUntilKeyUp;
    private Button? _closeButton;
    private Grid _capsuleShell = null!;
    private EdgeCapsuleHost? _edgeCapsuleHost;
    // Cross-edge dragging owns a separate top-level window. The docked slot host never changes
    // into a floating pill, so its edge columns/corners cannot leak across a drag transition.
    private EdgeCapsuleDragWindow? _deepCapsuleFloatingDragHost;
    private IntPtr _mainWindowFullscreenAvoidanceWindow;
    private IntPtr _deepCapsuleFloatingFullscreenAvoidanceWindow;
    private DeepCapsuleContextMenuSession _deepCapsuleContextMenuSession = null!;
    private Border? _capsuleCloseArea;
    private Viewbox? _capsuleIconView;
    private Viewbox? _capsuleCloseIconView;
    private System.Windows.Shapes.Rectangle? _capsuleDashedBorder;
    private Border? _paperTopRim;
    private bool _lastOnFullscreenMonitor;
    private bool _liveIsEmpty;
    private bool _isNormalCapsuleHovered;
    private int _paperContextMenuRevision = 1;
    private ContextMenu? _deepCapsuleSlotContextMenu;
    private TranslateTransform? _capsuleCloseGlyphOffset;
    private TextBlock _capsuleLabelText = null!;
    private bool _suppressGeometrySave;
    private int _collapseTransitionGeneration;
    private double _startTransitionWidth;
    private double _startTransitionHeight;
    private double _targetTransitionWidth;
    private double _targetTransitionHeight;
    private double _transitionBaseWidth;
    private double _transitionBaseHeight;
    private bool _isEditingTitle;
    private bool _suppressTitleEditFromCurrentClick;
    private Rect? _snappedPresentationBoundsForRestore;
    private bool _collapsedFromMaximized;
    private int _themeAnimationGeneration;
    private int _clearDoneGeneration;
    private int _todoRowsGeneration;
    private const double DeepCapsuleExpandedEdgeInset = EdgeCapsuleLayout.ExpandedEdgeInset;
    private const double DeepCapsuleTopMargin = EdgeCapsuleLayout.TopMargin;
    private const double DeepCapsuleStartTopMargin = EdgeCapsuleLayout.StartTopMargin;
    private static double DeepCapsuleGap => EdgeCapsuleLayout.Gap;
    private const double WindowChromeMargin = EdgeCapsuleLayout.WindowChromeMargin;
    private const double WindowChromeInset = WindowChromeMargin * 2;
    // Grow top bar with overall font scale, but only half as much as full FitChrome (shell zoom).
    private static double TitleBarHeight
    {
        get
        {
            const double normal = PaperLayoutDefaults.TopBarHeight;
            var scale = AppTypography.ScaleFactor;
            if (scale <= 1.0)
            {
                return normal;
            }

            var fullScaled = Math.Ceiling(normal * scale);
            return normal + (fullScaled - normal) * 0.5;
        }
    }
    private const int CollapseShellFadeMilliseconds = 70;
    private const int CollapseResizeMilliseconds = 150;
    private const int ExpandAnimationMilliseconds = 220;
    // Expand cross-fade: the capsule pill fades out first, then the paper shell fades in after it.
    private const int ExpandCapsuleFadeOutMilliseconds = 80;
    private const int ExpandShellFadeInMilliseconds = 140;
    private const double ExpandedChromeCornerRadius = RadiusShell;
    private const double CapsuleChromeCornerRadius = EdgeCapsuleLayout.CornerRadius; // 胶囊圆角，自成一套，不纳入圆角阶梯
    private const double CapsuleInnerCornerRadius = EdgeCapsuleLayout.CornerRadius;   // 左区 / 关闭按钮的内圆角，与药丸外圆角同档

    // 胶囊态内部度量。布局（leftStack/标签）与宽度计算（CapsuleShellWidth）共用同一组值，
    // 否则二者不一致会让壳体与内容错位。整体偏紧凑，减少图标/文字四周的死白。
    private const double CapsuleNormalMinWidth = 76;
    private const double CapsuleLeftPadding = 6;
    private const double CapsuleIconGap = 4;
    private const double CapsuleCloseWidth = 14;
    private const double CapsuleNormalCloseWidth = 21;
    private const double CapsuleRightPadding = 6;
    private double CapsuleIconFontSize => AppTypography.Scale(13);
    private double CapsuleLabelFontSize => VisualTextSizes.FontSize(12, _controller.State.CapsuleTextSize);
    private double CapsuleTagFontSize => Math.Max(9.5, Math.Round(CapsuleLabelFontSize - 1.5, 1));
    private FontFamily CapsuleLabelFontFamily =>
        AppTypography.FontFamilyFor(content: false, bold: _controller.State.CapsuleTextBold);
    private FontWeight CapsuleLabelFontWeight =>
        AppTypography.FontWeightFor(_controller.State.CapsuleTextBold);
    private static Brush CapsuleTagBgBrush => Theme.Tint((byte)(Theme.IsDark ? 52 : 32));
    private static Brush CapsuleTagHoverBgBrush => Theme.Tint((byte)(Theme.IsDark ? 72 : 48));
    private static Brush CapsuleTagBorderBrush => Theme.Tint((byte)(Theme.IsDark ? 128 : 92));
    private static Brush EmptyTagBgBrush => Theme.Tint((byte)(Theme.IsDark ? 20 : 12));
    private static Brush EmptyTagBorderBrush => Theme.Tint((byte)(Theme.IsDark ? 48 : 34));
    private double TitleFontSize => VisualTextSizes.FontSize(12, _controller.State.TitleTextSize);
    private FontFamily TitleFontFamily =>
        AppTypography.FontFamilyForTitle(_controller.State.TitleTextBold);
    private FontWeight TitleFontWeight =>
        AppTypography.FontWeightFor(_controller.State.TitleTextBold);
    private double TitleLineHeight => Math.Ceiling(TitleFontSize + 2);
    private const double TopBarCollisionGap = 2.0;
    private const double TitleBarDragThreshold = 1.0;
    private const double CapsuleCloseGlyphNormalOffset = -1;
    private const double DeepCapsuleSlotOutlineThickness = 2;
    private const double DeepCapsuleSlotOutlineOverlap = 1;
    private const double DeepCapsuleReorderDragExtraThreshold = 4;
    private const double DeepCapsuleCrossQueueDragUnlockDistance = 56;
    private const double DeepCapsuleCrossQueueDragScaleFrom = 0.97;
    private const int DeepCapsuleCrossQueueDragMorphMilliseconds = 90;
    private const int DeepCapsuleDockingHandoffMilliseconds = 160;
    private const int DeepCapsuleDockingRevealMilliseconds = 80;
    // 圆角阶梯：所有元素只从这四档取值，避免散落的随手圆角。
    // 小元素（勾选框）/ 控件（按钮、徽标、行）/ 块（菜单、面板）/ 外壳（纸片、顶栏）。
    private const double RadiusSmall = 4;
    private const double RadiusControl = 8;
    private const double RadiusBlock = 12;
    private const double RadiusShell = 16;
    private static readonly object NoteRenderTraceLock = new();

    public bool IsDeepCapsulePlaced => _paper.IsCollapsed && HasDeepCapsuleSlotPlacement;
    internal bool IsShellBuilt => _isShellBuilt;
    public bool IsDeepCapsuleSlotVisible => _edgeCapsuleHost?.IsVisible == true;
    public bool HasVisibleSurface =>
        (IsVisible && WindowState != WindowState.Minimized) ||
        IsDeepCapsuleSlotVisible;
    public bool HasExpandedPaperSurface =>
        IsVisible &&
        WindowState != WindowState.Minimized &&
        !_paper.IsCollapsed;
    public bool IsCollapseAllRetracted => IsDeepCapsuleRetractedIntoMaster;
    public bool HasExpandedDeepCapsuleSlotReservation => EdgeCapsuleSlot is
        EdgeCapsuleSlotState.ExpandedReserved or
        EdgeCapsuleSlotState.RetractedExpanded or
        EdgeCapsuleSlotState.RetractingExpanded;
    internal bool IsDeepCapsuleLeavingQueue => IsDeepCapsuleSlotRetracting;
    public bool OccupiesDeepCapsuleSlot => _paper.IsVisible && HasDeepCapsuleSlotPlacement;
    // The short reveal is the commit boundary of the same cross-HWND drag transaction. Keep
    // queue/display rearrangement deferred until the verified docked surface owns presentation.
    public bool IsDeepCapsuleReorderDragInProgress =>
        IsDeepCapsuleReordering || IsDeepCapsuleDockingReveal;
    public bool SuppressGeometrySave => _suppressGeometrySave;
    // Ordinary collapsed capsules are the main PaperWindow and should still save X/Y.
    // Deep capsules use the slot-host window for docked geometry, so the hidden/parked
    // main window must not overwrite ordinary paper geometry. When the slot is hidden
    // while expanded, collapse settles before the queue reattaches it; its edge origin
    // still identifies that short return path even though no slot is attached yet.
    public bool UsesNonPaperGeometry => _paper.IsCollapsed &&
        (HasDeepCapsuleSlotPlacement ||
         (_controller.State.UseCapsuleMode &&
          _controller.State.UseDeepCapsuleMode &&
          ExpandedFromDeepCapsuleEdge));
    public bool ShouldSaveDeepCapsuleExpandedGeometry => ExpandedFromDeepCapsuleEdge && !_paper.IsCollapsed && _paper.IsVisible;
    public double DesiredCapsuleWindowWidth => CapsuleWindowWidth();
    public double DeepCapsuleRestingVisibleWidth => HoldsDeepCapsuleSlotWhileExpanded
        ? ExpandedDeepCapsuleVisibleWidth()
        : DeepCapsuleVisibleWidth();

    private enum TodoFocusPlacement
    {
        End,
        Start
    }

    private void ClearCapsuleInteractionKeyboardFocus()
    {
        var focusHandle = WindowNative.KeyboardFocusWindow;
        if (focusHandle != IntPtr.Zero &&
            focusHandle == WindowNative.ForegroundWindow &&
            _controller.IsActiveExpandedPaperWindowHandle(focusHandle))
        {
            return;
        }

        WindowNative.ClearCurrentThreadKeyboardFocus();
    }

    private sealed class TodoDragState
    {
        public TodoDragState(
            string itemId,
            Border sourceRow,
            FrameworkElement handle,
            Point startPoint,
            Point mouseOffsetInRow)
        {
            ItemId = itemId;
            SourceRow = sourceRow;
            Handle = handle;
            StartPoint = startPoint;
            MouseOffsetInRow = mouseOffsetInRow;
        }

        public string ItemId { get; }
        public Border SourceRow { get; }
        public FrameworkElement Handle { get; }
        public Point StartPoint { get; }
        public bool IsDragging { get; set; }
        public string? TargetId { get; set; }
        public DropPlacement TargetPlacement { get; set; } = DropPlacement.After;
        public bool DropAtEnd { get; set; }

        public Border? Ghost { get; set; }
        public Point MouseOffsetInRow { get; }
        public double RestingOpacity { get; set; } = 1.0;
    }

    private sealed class NoteLinkDragState
    {
        public NoteLinkDragState(FrameworkElement handle, DeviceScreenPoint startScreenPoint)
        {
            Handle = handle;
            StartScreenPoint = startScreenPoint;
        }

        public FrameworkElement Handle { get; }
        public DeviceScreenPoint StartScreenPoint { get; }
        public bool IsDragging { get; set; }
        public Window? Ghost { get; set; }
        public IntPtr FullscreenAvoidanceWindow { get; set; }
        // Show() of the top-level ghost can steal capture and re-enter LostMouseCapture → End.
        public bool SuppressCaptureLossEnd { get; set; }
    }

    private enum DropPlacement
    {
        Before,
        After
    }

    private static Brush PaperBrush => Theme.PaperBrush;
    private static Brush PaperBorderBrush => Theme.PaperBorderBrush;
    private static Brush TextBrush => Theme.TextBrush;
    private static Brush WeakTextBrush => Theme.WeakTextBrush;
    private static Brush BrightWeakTextBrush => Theme.BrightWeakTextBrush;
    private static Brush HoverBrush => Theme.HoverBrush;
    private static Brush MenuHoverBrush => Theme.HoverBrush;

    // 以下半透明叠加色全部从当前主题的 Tint / Danger 基色派生，
    // 切换配色族（暖纸 / 墨 / 林 / 霞）时自动跟随，无需各自维护 Light/Dark 对。
    private static Brush DropIndicatorBgBrush => Theme.Tint(12);
    private static Brush DropIndicatorBrush => Theme.Tint(180);
    private static Brush AppendDropBrush => Theme.Tint(34);
    private static Brush AppendBorderBrush => Theme.Tint(45);
    private static Brush AppendBgBrush => Theme.Tint(12);
    private static Brush AppendHoverBgBrush => Theme.Tint(26);
    private static Brush NoteLinkTargetBgBrush => Theme.Tint((byte)(Theme.IsDark ? 36 : 28));
    private static Brush NoteLinkTargetBorderBrush => Theme.Tint(150);
    private static Brush LinkedNoteNormalBgBrush => Theme.Tint((byte)(Theme.IsDark ? 28 : 18));
    private static Brush LinkedNoteLightBgBrush => Theme.Tint((byte)(Theme.IsDark ? 48 : 34));
    private static Brush LinkedNoteMediumBgBrush => Theme.Tint((byte)(Theme.IsDark ? 78 : 58));
    private static Brush LinkedNoteActiveTextBrush => Theme.TextBrush;

    private static Brush CheckBoxBorderBrush => Theme.CheckBoxBorderBrush;

    private static Brush TrashBgBrush => Theme.Danger((byte)(Theme.IsDark ? 16 : 12));
    private static Brush TrashBorderBrush => Theme.Danger(50);
    private static Brush TrashTextBrush => Theme.DangerBrush;
    private static Brush TrashHoverBgBrush => Theme.Danger((byte)(Theme.IsDark ? 32 : 26));
    private static Brush TrashHoverBorderBrush => Theme.DangerBrush;

    private static Brush TitleBarBrush => Theme.Tint((byte)(Theme.IsDark ? 18 : 12));
    private static Brush TitleBarDividerBrush => Theme.Tint((byte)(Theme.IsDark ? 34 : 28));
    private const string PinOutlineHeadPathData = "M 7.5,4.25 H 16.5 V 5.75 H 15.5 V 12.05 L 17.6,14.15 V 15.35 H 6.4 V 14.15 L 8.5,12.05 V 5.75 H 7.5 Z";
    private const string PinNeedlePathData = "M 10.85,15.35 H 13.15 V 22.1 L 12,23.25 L 10.85,22.1 Z";
    private const int TodoMoveAnimationMilliseconds = 150;

    private static readonly ControlTemplate SharedContextMenuTemplate = BuildContextMenuTemplate();
    private static readonly Style SharedCompactMenuItemStyle = BuildCompactMenuItemStyle();
    private static readonly DoubleCollection NormalCapsuleDashedPattern = CreateFrozenNormalCapsuleDashPattern();
    private static readonly DropShadowEffect ExpandedChromeShadow = CreateFrozenPaperChromeShadow(blurRadius: 14, opacity: 0.22, shadowDepth: 2);
    private static readonly DropShadowEffect TransitionChromeShadow = CreateFrozenPaperChromeShadow(blurRadius: 6, opacity: 0.16, shadowDepth: 1.5);
    private static readonly DropShadowEffect CapsuleChromeShadow = CreateFrozenPaperChromeShadow(blurRadius: 8, opacity: 0.12, shadowDepth: 1);
    private static readonly DropShadowEffect EmptyCapsuleChromeShadow = CreateFrozenPaperChromeShadow(blurRadius: 5, opacity: 0.04, shadowDepth: 0.5);
    private static readonly BitmapCache FormTransitionBitmapCache = CreateFrozenTransitionBitmapCache();

    private static DoubleCollection CreateFrozenNormalCapsuleDashPattern()
    {
        var dashes = new DoubleCollection { 3.4, 2.4 };
        dashes.Freeze();
        return dashes;
    }

    private static DropShadowEffect CreateFrozenPaperChromeShadow(double blurRadius, double opacity, double shadowDepth)
    {
        var effect = new DropShadowEffect
        {
            BlurRadius = blurRadius,
            ShadowDepth = shadowDepth,
            Opacity = opacity
        };
        effect.Freeze();
        return effect;
    }

    private static BitmapCache CreateFrozenTransitionBitmapCache()
    {
        var cache = new BitmapCache
        {
            RenderAtScale = 1.0,
            SnapsToDevicePixels = false
        };
        cache.Freeze();
        return cache;
    }
    private Style? _todoCheckBoxStyle;
    private double _todoCheckBoxStyleScale = double.NaN;

    private static ControlTemplate BuildContextMenuTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(RadiusBlock));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ItemsPresenter));
        border.AppendChild(presenter);

        return new ControlTemplate(typeof(ContextMenu))
        {
            VisualTree = border
        };
    }

    private static Style BuildCompactMenuItemStyle()
    {
        var style = new Style(typeof(MenuItem));

        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 4, 10, 4)));
        style.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("TextBrushKey")));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0.0));

        var root = new FrameworkElementFactory(typeof(Grid));

        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bd";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(RadiusControl));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var contentPanel = new FrameworkElementFactory(typeof(DockPanel));
        contentPanel.SetValue(DockPanel.LastChildFillProperty, true);

        var arrow = new FrameworkElementFactory(typeof(TextBlock));
        arrow.Name = "SubmenuArrow";
        arrow.SetValue(TextBlock.TextProperty, "›");
        arrow.SetValue(TextBlock.MarginProperty, new Thickness(10, 0, 0, 0));
        arrow.SetValue(TextBlock.ForegroundProperty, new DynamicResourceExtension("WeakTextBrushKey"));
        arrow.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        arrow.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        arrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        arrow.SetValue(DockPanel.DockProperty, Dock.Right);
        contentPanel.AppendChild(arrow);

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentSourceProperty, "Header");
        content.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        contentPanel.AppendChild(content);

        border.AppendChild(contentPanel);
        root.AppendChild(border);

        var popup = new FrameworkElementFactory(typeof(Popup));
        popup.Name = "PART_Popup";
        popup.SetValue(Popup.AllowsTransparencyProperty, true);
        popup.SetValue(Popup.FocusableProperty, false);
        popup.SetValue(Popup.PlacementProperty, PlacementMode.Right);
        popup.SetValue(Popup.PopupAnimationProperty, PopupAnimation.Fade);
        popup.SetBinding(Popup.IsOpenProperty, new System.Windows.Data.Binding("IsSubmenuOpen") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        popup.SetBinding(Popup.PlacementTargetProperty, new System.Windows.Data.Binding { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });

        var popupBorder = new FrameworkElementFactory(typeof(Border));
        popupBorder.SetValue(Border.BackgroundProperty, new DynamicResourceExtension("PaperBrushKey"));
        popupBorder.SetValue(Border.BorderBrushProperty, new DynamicResourceExtension("PaperBorderBrushKey"));
        popupBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        popupBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        popupBorder.SetValue(Border.PaddingProperty, new Thickness(4));
        popupBorder.SetValue(FrameworkElement.MinWidthProperty, 176.0);

        var popupItems = new FrameworkElementFactory(typeof(ItemsPresenter));
        popupItems.SetValue(KeyboardNavigation.DirectionalNavigationProperty, KeyboardNavigationMode.Cycle);
        popupBorder.AppendChild(popupItems);
        popup.AppendChild(popupBorder);
        root.AppendChild(popup);

        var template = new ControlTemplate(typeof(MenuItem))
        {
            VisualTree = root
        };

        var hover = new Trigger
        {
            Property = WpfMenuItem.IsHighlightedProperty,
            Value = true
        };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("HoverBrushKey"), "Bd"));

        var disabled = new Trigger
        {
            Property = UIElement.IsEnabledProperty,
            Value = false
        };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.72));

        var hasItems = new Trigger
        {
            Property = ItemsControl.HasItemsProperty,
            Value = true
        };
        hasItems.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "SubmenuArrow"));

        template.Triggers.Add(hover);
        template.Triggers.Add(disabled);
        template.Triggers.Add(hasItems);

        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static Style BuildIconButtonStyle()
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("WeakTextBrushKey")));
        style.Setters.Add(new Setter(Control.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(Control.FontFamilyProperty, AppTypography.SymbolFontFamily));
        style.Setters.Add(new Setter(Control.FontSizeProperty, AppTypography.Scale(13)));
        style.Setters.Add(new Setter(Control.FocusableProperty, false));

        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bd";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(RadiusControl));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);

        var template = new ControlTemplate(typeof(Button))
        {
            VisualTree = border
        };

        var mouseOver = new Trigger
        {
            Property = UIElement.IsMouseOverProperty,
            Value = true
        };
        mouseOver.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("HoverBrushKey")));
        mouseOver.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("TextBrushKey")));

        var pressed = new Trigger
        {
            Property = ButtonBase.IsPressedProperty,
            Value = true
        };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.7));

        template.Triggers.Add(mouseOver);
        template.Triggers.Add(pressed);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));

        return style;
    }

    private Style CurrentTodoCheckBoxStyle()
    {
        if (_todoCheckBoxStyle == null ||
            Math.Abs(_todoCheckBoxStyleScale - AppTypography.ScaleFactor) > 0.001)
        {
            _todoCheckBoxStyle = BuildCustomCheckBoxStyle();
            _todoCheckBoxStyleScale = AppTypography.ScaleFactor;
        }

        return _todoCheckBoxStyle;
    }

    private static Style BuildCustomCheckBoxStyle()
    {
        var style = new Style(typeof(CheckBox));
        var checkBoxSize = AppTypography.Scale(16);

        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, checkBoxSize));
        style.Setters.Add(new Setter(FrameworkElement.HeightProperty, checkBoxSize));
        style.Setters.Add(new Setter(Control.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(UIElement.SnapsToDevicePixelsProperty, true));
        style.Setters.Add(new Setter(FrameworkElement.UseLayoutRoundingProperty, true));

        var grid = new FrameworkElementFactory(typeof(Grid));

        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "CheckBorder";
        border.SetValue(FrameworkElement.WidthProperty, checkBoxSize);
        border.SetValue(FrameworkElement.HeightProperty, checkBoxSize);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(AppTypography.Scale(1.5)));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(AppTypography.Scale(RadiusSmall)));
        border.SetValue(Border.BorderBrushProperty, new DynamicResourceExtension("CheckBoxBorderBrushKey"));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(UIElement.SnapsToDevicePixelsProperty, true);
        grid.AppendChild(border);

        var path = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        path.Name = "CheckMark";
        path.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 3,7.5 L 6.5,11 L 13,4"));
        path.SetValue(System.Windows.Shapes.Path.StrokeProperty, new DynamicResourceExtension("PaperBrushKey"));
        path.SetValue(System.Windows.Shapes.Path.StrokeThicknessProperty, 2.0);
        path.SetValue(System.Windows.Shapes.Path.StrokeStartLineCapProperty, PenLineCap.Round);
        path.SetValue(System.Windows.Shapes.Path.StrokeEndLineCapProperty, PenLineCap.Round);
        path.SetValue(System.Windows.Shapes.Path.StrokeLineJoinProperty, PenLineJoin.Round);
        path.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        path.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        path.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        path.SetValue(
            FrameworkElement.LayoutTransformProperty,
            new ScaleTransform(AppTypography.ScaleFactor, AppTypography.ScaleFactor));
        path.SetValue(UIElement.SnapsToDevicePixelsProperty, true);
        grid.AppendChild(path);

        var template = new ControlTemplate(typeof(CheckBox))
        {
            VisualTree = grid
        };

        var checkedTrigger = new Trigger
        {
            Property = ToggleButton.IsCheckedProperty,
            Value = true
        };
        checkedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("CheckBoxActiveBrushKey"), "CheckBorder"));
        checkedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.Transparent, "CheckBorder"));
        checkedTrigger.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(0), "CheckBorder"));
        checkedTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "CheckMark"));

        var hoverTrigger = new MultiTrigger();
        hoverTrigger.Conditions.Add(new Condition { Property = UIElement.IsMouseOverProperty, Value = true });
        hoverTrigger.Conditions.Add(new Condition { Property = ToggleButton.IsCheckedProperty, Value = false });
        hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("CheckBoxUncheckedHoverBorderBrushKey"), "CheckBorder"));
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("CheckBoxUncheckedHoverBgKey"), "CheckBorder"));

        var hoverCheckedTrigger = new MultiTrigger();
        hoverCheckedTrigger.Conditions.Add(new Condition { Property = UIElement.IsMouseOverProperty, Value = true });
        hoverCheckedTrigger.Conditions.Add(new Condition { Property = ToggleButton.IsCheckedProperty, Value = true });
        hoverCheckedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("CheckBoxActiveHoverBrushKey"), "CheckBorder"));
        hoverCheckedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.Transparent, "CheckBorder"));
        hoverCheckedTrigger.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(0), "CheckBorder"));

        template.Triggers.Add(checkedTrigger);
        template.Triggers.Add(hoverTrigger);
        template.Triggers.Add(hoverCheckedTrigger);

        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    public PaperWindow(
        PaperData paper,
        AppController controller,
        bool deferShellConstruction = false)
    {
        _paper = paper;
        _controller = controller;
        _deepCapsuleContextMenuSession = new DeepCapsuleContextMenuSession(
            controller,
            paper.Id,
            Dispatcher,
            IsPointInsideDeepCapsuleOwnerSurface,
            OnDeepCapsuleContextMenuOpenChanged);
        InitializePaperPresentationState();
        _liveIsEmpty = _controller.IsPaperEmpty(_paper);

        ConfigureWindow();
        if (deferShellConstruction)
        {
            UpdateToolTipSetting();
        }
        else
        {
            EnsureShellBuilt();
        }

        Loaded += (_, _) =>
        {
            SaveGeometryIfAllowed();
            // Finish taskbar / Alt+Tab shell registration before ShowPaper's Render-priority
            // reveal. Reapplying it at Background priority after the fade has started makes
            // Windows rebuild each visible paper frame, which appears as a startup flash.
            Dispatcher.BeginInvoke(
                (Action)ApplyDeferredStartupSystemVisibility,
                System.Windows.Threading.DispatcherPriority.Normal);
        };
        LocationChanged += (_, _) => HandleWindowGeometryChanged();
        SizeChanged += (_, _) =>
        {
            HandleWindowGeometryChanged();
            UpdateTopBarResponsiveLayout();
        };
        DpiChanged += (_, _) => _noteBox?.RefreshImageDecodeForCurrentDpi();
        StateChanged += (_, _) =>
        {
            RefreshSnappedPresentation(forceApply: true);
            if (_paper.Type != PaperTypes.Note)
            {
                return;
            }

            if (WindowState == WindowState.Minimized)
            {
                ReleaseHiddenNoteImages();
            }
            else if (IsVisible)
            {
                PrepareForShow();
            }
        };
        PreviewMouseMove += OnWindowPreviewMouseMove;
        PreviewMouseWheel += OnWindowPreviewMouseWheel;
        PreviewMouseLeftButtonUp += OnWindowPreviewMouseLeftButtonUp;
        ContextMenuOpening += (_, _) => BeginPaperContextMenuOpening();
        LostMouseCapture += OnLostMouseCapture;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewKeyUp += OnWindowPreviewKeyUp;
        InputMethod.SetIsInputMethodSuspended(this, true);
        SourceInitialized += (_, _) =>
        {
            ApplySystemVisibility(reapplyTaskbarShellState: true);
            SyncFullscreenActivationPolicy();
            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(OnWindowMessage);
            }

            RefreshEffectiveTopmost();
        };
        Activated += (_, _) =>
        {
            _controller.RefreshFloatingSurfaceZOrder();
            TryRestoreMaximizedStateAfterExpand();
        };
        Deactivated += (_, _) => AbortAllInteractions(InteractionAbortReason.Deactivated);
        Closing += OnClosing;
        Closed += (_, _) => CompletePaperWindowClose();

        if (_paper.Type == PaperTypes.Note)
        {
            PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (_noteBox != null && (_noteBox.IsFocused || _noteBox.IsKeyboardFocusWithin))
                {
                    var clicked = e.OriginalSource as DependencyObject;
                    if (!IsDescendantOf(clicked, _noteBox) &&
                        (_noteSearchHost == null || !IsDescendantOf(clicked, _noteSearchHost)))
                    {
                        ExitNoteEditor();
                    }
                }
            };
        }
    }

    internal void EnsureShellBuilt()
    {
        if (_isShellBuilt || IsClosed)
        {
            return;
        }

        Dispatcher.VerifyAccess();
        BuildShell();
        _isShellBuilt = true;
        UpdateToolTipSetting();
    }

    private void HandleWindowGeometryChanged()
    {
        SaveGeometryIfAllowed();
        var onFullscreenMonitor = _controller.IsWindowOnFullscreenMonitor(this);
        var monitorFullscreenChanged = _lastOnFullscreenMonitor != onFullscreenMonitor;
        if (monitorFullscreenChanged)
        {
            if (!onFullscreenMonitor && _controller.IsFullscreenTypingWindow(this))
            {
                _controller.ExitFullscreenTypingSession(this);
            }
            else
            {
                SyncFullscreenActivationPolicy();
            }
        }

        if (_mainWindowFullscreenAvoidanceWindow != _controller.FullscreenAvoidanceWindowFor(this) ||
            monitorFullscreenChanged)
        {
            RefreshEffectiveTopmost();
        }
    }

    internal void SyncFullscreenActivationPolicy()
    {
        if (IsClosed)
        {
            return;
        }

        var preventActivate = _controller.ShouldGuardWindowActivationForFullscreen(this) &&
            !_controller.IsFullscreenTypingWindow(this);
        WindowNative.SetNoActivateStyle(this, preventActivate);
    }

    private bool HasActiveTextInputFocus()
    {
        if (_isEditingTitle && _titleEditBox?.IsKeyboardFocusWithin == true)
        {
            return true;
        }

        if (_isNoteSearchOpen && _noteSearchInputBox?.IsKeyboardFocusWithin == true)
        {
            return true;
        }

        if (_paper.Type == PaperTypes.Note &&
            _noteBox is { IsPreviewMode: false, IsKeyboardFocusWithin: true })
        {
            return true;
        }

        if (_paper.Type == PaperTypes.Todo)
        {
            foreach (var editor in _todoEditors.Values)
            {
                if (editor.IsKeyboardFocusWithin)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsCursorOverEditableTextInput()
    {
        if (_paper.IsCollapsed)
        {
            return false;
        }

        var over = Mouse.DirectlyOver as DependencyObject;
        if (over == null)
        {
            return false;
        }

        if (_isEditingTitle && _titleEditBox != null && IsDescendantOf(over, _titleEditBox))
        {
            return true;
        }

        if (_noteSearchInputBox != null && IsDescendantOf(over, _noteSearchInputBox))
        {
            return true;
        }

        if (_appendArea != null && IsDescendantOf(over, _appendArea) && _todoDrag == null)
        {
            return true;
        }

        if (_noteBox != null &&
            IsDescendantOf(over, _noteBox) &&
            !IsScrollBarInteractionSource(over, _noteBox))
        {
            return true;
        }

        var current = over;
        while (current != null)
        {
            if (current is TodoTextBox)
            {
                return true;
            }
            current = GetSafeParent(current);
        }

        return false;
    }

    public void CloseForReal(bool saveBeforeClose = true)
    {
        if (IsClosed)
        {
            return;
        }

        BeginPaperWindowClose();
        CloseExpandedDeepCapsuleSlotHostForReal();

        if (saveBeforeClose)
        {
            // Force save before closing to prevent data loss if user edited within the last 450ms.
            _controller.SaveNow();
        }

        _closeForReal = true;
        Close();
    }

    public void UpdateToolTipSetting()
    {
        ToolTipPreferences.Apply(this, _controller.State.EnableToolTips);
        _edgeCapsuleHost?.ApplyToolTipSetting(_controller.State.EnableToolTips);
    }

    public void UpdateWindowSwitcherVisibility()
    {
        if (_controller.State.HidePapersFromWindowSwitcher)
        {
            WindowNative.ApplyWindowSwitcherVisibility(
                this,
                visible: false,
                ref _windowSwitcherHiddenOwner);
            _windowSwitcherHiddenOwnerApplied = true;
            return;
        }

        if (_windowSwitcherHiddenOwnerApplied)
        {
            WindowNative.ApplyWindowSwitcherVisibility(
                this,
                visible: true,
                ref _windowSwitcherHiddenOwner);
            _windowSwitcherHiddenOwnerApplied = false;
        }
    }

    public void UpdateTaskbarVisibility(bool reapplyShellState = false)
    {
        var shouldShow = ShouldShowInTaskbar();
        if (reapplyShellState && !shouldShow && !ShowInTaskbar && !_controller.HasAnyFullscreenMonitor)
        {
            ShowInTaskbar = true;
        }

        ShowInTaskbar = shouldShow;
    }

    public void ApplySystemVisibility(bool reapplyTaskbarShellState = false)
    {
        if (_controller.State.HidePapersFromWindowSwitcher)
        {
            UpdateTaskbarVisibility(reapplyTaskbarShellState);
            UpdateWindowSwitcherVisibility();
            return;
        }

        UpdateWindowSwitcherVisibility();
        UpdateTaskbarVisibility(reapplyTaskbarShellState);
    }

    private void ApplyDeferredStartupSystemVisibility()
    {
        // A cold edge expansion can precede Loaded's deferred refresh. Its first frame
        // already has the correct shell styles; the transition owns taskbar completion.
        if (IsPaperFormTransitioning)
        {
            return;
        }
        var shouldShowInTaskbar = ShouldShowInTaskbar();
        ApplySystemVisibility(reapplyTaskbarShellState: ShowInTaskbar != shouldShowInTaskbar || !shouldShowInTaskbar);
    }

    private bool ShouldShowInTaskbar(bool? collapsed = null)
    {
        return !_controller.State.HidePapersFromWindowSwitcher &&
            !_controller.State.HidePapersFromTaskbar &&
            !(collapsed ?? _paper.IsCollapsed);
    }

    private bool TryGetHiddenResizeHitTest(IntPtr hwnd, IntPtr lParam, out int hitTest)
    {
        hitTest = 0;
        if (ResizeGripModes.Normalize(_controller.State.ResizeGripMode) != ResizeGripModes.Hidden ||
            _paper.IsCollapsed ||
            IsPaperFormTransitioning ||
            WindowState != WindowState.Normal ||
            (ResizeMode != ResizeMode.CanResize && ResizeMode != ResizeMode.CanResizeWithGrip) ||
            !GetWindowRect(hwnd, out var bounds))
        {
            return false;
        }

        // WM_NCHITTEST packs signed screen coordinates into lParam. Preserve the sign so
        // monitors to the left or above the primary display hit-test correctly.
        var packedPosition = lParam.ToInt64();
        var pointerX = unchecked((short)(packedPosition & 0xFFFF));
        var pointerY = unchecked((short)((packedPosition >> 16) & 0xFFFF));

        if (pointerX < bounds.Left ||
            pointerX >= bounds.Right ||
            pointerY < bounds.Top ||
            pointerY >= bounds.Bottom)
        {
            return false;
        }

        var dpi = GetDpiForWindow(hwnd);
        var dpiScale = dpi > 0 ? dpi / 96.0 : 1.0;
        var resizeBorder = Math.Max(1.0, WindowChromeMargin * dpiScale);
        var nearLeft = pointerX < bounds.Left + resizeBorder;
        var nearRight = pointerX >= bounds.Right - resizeBorder;
        var nearTop = pointerY < bounds.Top + resizeBorder;
        var nearBottom = pointerY >= bounds.Bottom - resizeBorder;

        if (nearTop && nearLeft)
        {
            hitTest = HtTopLeft;
        }
        else if (nearTop && nearRight)
        {
            hitTest = HtTopRight;
        }
        else if (nearBottom && nearLeft)
        {
            hitTest = HtBottomLeft;
        }
        else if (nearBottom && nearRight)
        {
            hitTest = HtBottomRight;
        }
        else if (nearLeft)
        {
            hitTest = HtLeft;
        }
        else if (nearRight)
        {
            hitTest = HtRight;
        }
        else if (nearTop)
        {
            hitTest = HtTop;
        }
        else if (nearBottom)
        {
            hitTest = HtBottom;
        }

        return hitTest != 0;
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseActivate &&
            _controller.ShouldGuardWindowActivationForFullscreen(this))
        {
            if (_controller.IsFullscreenTypingWindow(this) || IsCursorOverEditableTextInput())
            {
                _controller.EnterFullscreenTypingSession(this);
            }
            else
            {
                WindowNative.SetNoActivateStyle(this, noActivate: true);
                handled = true;
                return new IntPtr(MaNoActivate);
            }
        }

        // Note preview may have no WPF keyboard-focus target; use the existing HWND hook too.
        if (!handled && TryHandleWindowCloseKey(msg, wParam, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }
        // Keep restore/maximize on the default system path; only native minimization is blocked.
        if (msg == WmSysCommand && (wParam.ToInt64() & SystemCommandMask) == ScMinimize)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmNcHitTest && TryGetHiddenResizeHitTest(hwnd, lParam, out var resizeHitTest))
        {
            handled = true;
            return new IntPtr(resizeHitTest);
        }

        if ((msg == 0x0007 || (msg == 0x0281 && wParam != IntPtr.Zero) || msg == 0x010D) &&
            _paper.Type == PaperTypes.Note &&
            _noteBox is { IsPreviewMode: false } activeNoteBox)
        {
            activeNoteBox.EnsureImeReady();
        }

        if (!handled && TryHandleNoteSearchWindowKey(msg, wParam, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        // PreviewKeyDown needs a WPF keyboard-focus target. Note preview deliberately
        // makes the editor non-focusable, so an active paper can receive WM_KEYDOWN
        // without producing a routed key event. Handle Escape at the HWND boundary and
        // reuse the same collapse path as focused editors.
        if (msg == WmKeyDown &&
            wParam.ToInt32() == VkEscape &&
            Keyboard.Modifiers == ModifierKeys.None &&
            TryCollapseExpandedPaperFromEscape())
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg is WmDpiChanged or WmDisplayChange or WmSettingChange)
        {
            if (IsDeepCapsuleReordering || IsDeepCapsuleDockingReveal)
            {
                _controller.DeferDisplayMetricsRefreshUntilDeepCapsuleDragEnds();
            }
            else
            {
                _controller.ScheduleDisplayMetricsRefresh();
            }
        }

        if (msg == WmWindowPosChanged)
        {
            RefreshSnappedPresentation();
        }

        if (msg == WmGetMinMaxInfo)
        {
            try
            {
                var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                var dpi = GetDpiForWindow(hwnd);
                var dpiScale = dpi > 0 ? dpi / 96.0 : 1.0;
                mmi.MinTrackSize = new MutablePoint
                {
                    X = Math.Max(mmi.MinTrackSize.X, (int)Math.Ceiling(MinWidth * dpiScale)),
                    Y = Math.Max(mmi.MinTrackSize.Y, (int)Math.Ceiling(MinHeight * dpiScale))
                };

                // Clamp maximize bounds to the work area so the window doesn't cover the taskbar.
                // This hook must also preserve WPF's minimum tracking size because handled=true
                // prevents the framework from applying MinWidth/MinHeight afterward.
                var monitor = MonitorFromWindow(hwnd, 2);
                if (monitor != IntPtr.Zero)
                {
                    var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                    if (GetMonitorInfo(monitor, ref info))
                    {
                        var wa = info.WorkArea;
                        var mon = info.Monitor;

                        // If work area equals monitor (auto-hide taskbar), use full screen to avoid gap
                        bool isAutoHide = (wa.Left == mon.Left && wa.Top == mon.Top &&
                                           wa.Right == mon.Right && wa.Bottom == mon.Bottom);

                        var rect = isAutoHide ? mon : wa;
                        mmi.MaxSize = new MutablePoint { X = rect.Right - rect.Left, Y = rect.Bottom - rect.Top };
                        mmi.MaxPosition = new MutablePoint { X = rect.Left - mon.Left, Y = rect.Top - mon.Top };
                    }
                }

                Marshal.StructureToPtr(mmi, lParam, true);
                handled = true;
            }
            catch
            {
                // Ignore malformed lParam or marshal failures; WPF's default behavior is acceptable.
            }
        }

        return IntPtr.Zero;
    }

    // Snap-completed presentation patch:
    // When the OS docks the window to a monitor tile (drag-to-edge or Win+arrow), make the
    // paper fill the tile edge-to-edge: suppress the drop shadow AND collapse the 8px
    // transparent chrome margin + corner radius. Leaving the margin in place reads as a
    // dark seam around the snapped paper (the shadow lives inside that margin, and the
    // rounded corners leak the wallpaper behind). Maximize is different: the system
    // over-expands a maximized window by its resize border, which already pushes the
    // margin off-screen — keep it as the offset.
    private bool _isSnappedPresentation;


    private void RefreshSnappedPresentation(bool forceApply = false)
    {
        if (_paperChrome == null)
        {
            return;
        }

        var snapped = !_paper.IsCollapsed &&
            !IsPaperFormTransitioning &&
            LooksSnappedNow();

        if (snapped == _isSnappedPresentation)
        {
            // Callers at transition boundaries force a re-apply because the transition
            // itself rewrites Margin/CornerRadius/Effect while the guards were up.
            if (forceApply)
            {
                ApplyPaperChromePresentation();
            }

            return;
        }

        if (snapped)
        {
            if (TryGetCurrentSnapTileBounds(out var bounds))
            {
                _snappedPresentationBoundsForRestore = bounds;
            }

            _isSnappedPresentation = true;
            ApplyPaperChromePresentation();
            SaveGeometryIfAllowed();
            return;
        }

        if (IsVisible && !_paper.IsCollapsed && !IsPaperFormTransitioning)
        {
            _snappedPresentationBoundsForRestore = null;
        }

        _isSnappedPresentation = false;
        ApplyPaperChromePresentation();
    }

    // Central authority for the paper chrome's snap/form presentation: Effect, Margin and
    // CornerRadius. Any code that changes these based on paper form (expanded vs capsule)
    // or snap state should go through here so the inputs can't disagree with each other.
    // Historical bug: two call sites (SetCollapsedState) mutated an existing DropShadowEffect
    // in-place via `if (Effect is DropShadowEffect s)`. Once snap can set Effect=null,
    // that check silently no-ops and the capsule ends up with expanded-shape shadow (or none).
    private void ApplyPaperChromePresentation()
    {
        if (_paperChrome == null)
        {
            return;
        }

        var snappedExpanded = _isSnappedPresentation && !_paper.IsCollapsed;

        // Snapped presentation: make the paper fill the tile edge-to-edge (no shadow, no
        // margin, square corners). Works for Normal-state tiles (half/quarter) and Maximized.
        if (snappedExpanded)
        {
            if (_capsuleDashedBorder != null)
            {
                _capsuleDashedBorder.Visibility = Visibility.Collapsed;
            }
            _paperChrome.Effect = null;
            _paperChrome.BeginAnimation(Border.MarginProperty, null);
            _paperChrome.Margin = new Thickness(0);
            _paperChrome.BorderThickness = new Thickness(1);
            _paperChrome.CornerRadius = new CornerRadius(0);
            RestorePaperChromeThemeReferences();
            return;
        }

        // Floating or capsule: restore shadow, margin, and form-appropriate corner radius.
        var isCapsule = _paper.IsCollapsed && _controller.State.UseCapsuleMode;
        var targetCorner = PaperChromeCornerRadiusForState(isCapsule);
        _paperChrome.BeginAnimation(Border.MarginProperty, null);
        _paperChrome.Margin = new Thickness(WindowChromeMargin);
        _paperChrome.CornerRadius = targetCorner;

        if (isCapsule && !IsPaperFormTransitioning)
        {
            var emptyMode = EffectiveEmptyCapsuleVisualMode();
            if (emptyMode == EmptyCapsuleVisualModes.Mist)
            {
                if (_capsuleDashedBorder != null)
                {
                    _capsuleDashedBorder.Visibility = Visibility.Collapsed;
                }
                _paperChrome.BorderThickness = new Thickness(1);
                if (_isNormalCapsuleHovered)
                {
                    RestorePaperChromeThemeReferences();
                    _paperChrome.Effect = CapsuleChromeShadow;
                }
                else
                {
                    _paperChrome.Background = Theme.EmptyCapsuleMistPaperBrush;
                    _paperChrome.BorderBrush = Theme.EmptyCapsuleMistBorderBrush;
                    _paperChrome.Effect = EmptyCapsuleChromeShadow;
                }
                return;
            }

            if (emptyMode == EmptyCapsuleVisualModes.Dashed)
            {
                _paperChrome.BorderThickness = new Thickness(0);
                _paperChrome.BorderBrush = Brushes.Transparent;
                _paperChrome.Background = _isNormalCapsuleHovered
                    ? PaperBrush
                    : Theme.EmptyCapsuleDashedPaperBrush;
                _paperChrome.Effect = EmptyCapsuleChromeShadow;
                if (_capsuleDashedBorder != null)
                {
                    _capsuleDashedBorder.Stroke = Theme.EmptyCapsuleDashedBorderBrush;
                    _capsuleDashedBorder.Visibility = Visibility.Visible;
                }
                return;
            }
        }

        if (_capsuleDashedBorder != null)
        {
            _capsuleDashedBorder.Visibility = Visibility.Collapsed;
        }
        _paperChrome.BorderThickness = new Thickness(1);
        RestorePaperChromeThemeReferences();
        _paperChrome.Effect = IsPaperFormTransitioning
            ? TransitionChromeShadow
            : isCapsule
                ? CapsuleChromeShadow
                : ExpandedChromeShadow;
    }

    private bool LooksSnappedNow()
    {
        if (WindowState == WindowState.Minimized)
        {
            return false;
        }

        if (WindowState == WindowState.Maximized)
        {
            return true;
        }

        var workArea = WindowWorkAreaHelper.WorkAreaFor(this);
        if (workArea.IsEmpty)
        {
            return false;
        }

        if (WindowNative.TryGetVisibleFrameScreenBounds(this, out var visibleFrameRect) &&
            TryGetSnapTileBounds(visibleFrameRect, workArea, out _))
        {
            return true;
        }

        // WM_WINDOWPOSCHANGED arrives before WPF syncs Left/Top/Width/Height (that happens in
        // the WM_MOVE/WM_SIZE that DefWindowProc raises afterwards, and never while maximized),
        // so the DPs still hold the pre-snap rect here. Half/quarter snaps are a single
        // SetWindowPos with no follow-up message, so judging by the DPs stays one move behind
        // forever — read the live hwnd rect instead.
        if (!TryGetWindowRectDip(out var windowRect))
        {
            return false;
        }

        var chromeRect = new Rect(
            windowRect.Left + WindowChromeMargin,
            windowRect.Top + WindowChromeMargin,
            Math.Max(0, windowRect.Width - WindowChromeInset),
            Math.Max(0, windowRect.Height - WindowChromeInset));

        return MatchesSnapTile(windowRect, workArea) || MatchesSnapTile(chromeRect, workArea);
    }

    // The current hwnd rect (GetWindowRect, physical pixels) converted into this window's DIP
    // space via the same per-monitor transform WorkAreaFor uses, so both rects stay comparable
    // on mixed-DPI monitor setups.
    private bool TryGetWindowRectDip(out Rect rect)
    {
        rect = Rect.Empty;

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var native))
        {
            return false;
        }

        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
        {
            return false;
        }

        var transform = target.TransformFromDevice;
        rect = new Rect(
            transform.Transform(new Point(native.Left, native.Top)),
            transform.Transform(new Point(native.Right, native.Bottom)));
        return true;
    }

    private static bool MatchesSnapTile(Rect rect, Rect workArea)
    {
        return TryGetSnapTileBounds(rect, workArea, out _);
    }

    private bool TryGetCurrentSnapTileBounds(out Rect bounds)
    {
        bounds = Rect.Empty;
        if (WindowState == WindowState.Minimized)
        {
            return false;
        }

        var workArea = WindowWorkAreaHelper.WorkAreaFor(this);
        if (workArea.IsEmpty)
        {
            return false;
        }

        if (WindowState == WindowState.Maximized)
        {
            bounds = workArea;
            return true;
        }

        if (WindowNative.TryGetVisibleFrameScreenBounds(this, out var visibleFrameRect) &&
            TryGetSnapTileBounds(visibleFrameRect, workArea, out bounds))
        {
            return true;
        }

        if (!TryGetWindowRectDip(out var windowRect))
        {
            return false;
        }

        if (TryGetSnapTileBounds(windowRect, workArea, out bounds))
        {
            return true;
        }

        var chromeRect = new Rect(
            windowRect.Left + WindowChromeMargin,
            windowRect.Top + WindowChromeMargin,
            Math.Max(0, windowRect.Width - WindowChromeInset),
            Math.Max(0, windowRect.Height - WindowChromeInset));

        return TryGetSnapTileBounds(chromeRect, workArea, out bounds);
    }

    internal bool TryGetSnappedPresentationBoundsForGeometrySave(out Rect bounds)
    {
        bounds = Rect.Empty;
        if (!_paper.IsCollapsed &&
            (_isSnappedPresentation || WindowState == WindowState.Maximized) &&
            TryGetCurrentSnapTileBounds(out bounds))
        {
            _snappedPresentationBoundsForRestore = bounds;
            return true;
        }

        return false;
    }

    internal bool TryGetRememberedSnapTileBoundsForRestore(out Rect bounds)
    {
        bounds = Rect.Empty;
        if (_paper.IsCollapsed || _snappedPresentationBoundsForRestore is not Rect remembered)
        {
            return false;
        }

        // The remembered snap tile was captured in this window's DIP space. Keep the
        // restore-time validation in the same coordinate space; re-resolving from the rect
        // uses system-DPI coordinates and can reject valid tiles on mixed-DPI monitors.
        var workArea = WindowWorkAreaHelper.WorkAreaFor(this);
        return TryGetSnapTileBounds(remembered, workArea, out bounds);
    }

    internal void RestoreSnapTilePresentation(Rect visibleTarget)
    {
        if (_paper.IsCollapsed)
        {
            return;
        }

        _isSnappedPresentation = true;
        _snappedPresentationBoundsForRestore = visibleTarget;
        ApplyPaperChromePresentation();
        MoveWindowWithoutGeometrySave(() =>
        {
            Left = RoundToDevicePixelX(visibleTarget.Left);
            Top = RoundToDevicePixelY(visibleTarget.Top);
            Width = RoundToDevicePixelX(Math.Max(MinWidth, visibleTarget.Width));
            Height = RoundToDevicePixelY(Math.Max(MinHeight, visibleTarget.Height));
        });
        UpdateLayout();
        AlignVisibleFrameToBounds(visibleTarget);
        _isSnappedPresentation = true;
        ApplyPaperChromePresentation();
    }

    internal void AlignVisibleFrameToBounds(Rect visibleTarget)
    {
        if (!WindowNative.TryGetVisibleFrameScreenBounds(this, out var visibleBounds) ||
            visibleBounds.IsEmpty)
        {
            return;
        }

        var dx = visibleTarget.Left - visibleBounds.Left;
        var dy = visibleTarget.Top - visibleBounds.Top;
        var dw = visibleTarget.Width - visibleBounds.Width;
        var dh = visibleTarget.Height - visibleBounds.Height;
        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && Math.Abs(dw) < 0.5 && Math.Abs(dh) < 0.5)
        {
            return;
        }

        MoveWindowWithoutGeometrySave(() =>
        {
            Left = RoundToDevicePixelX(Left + dx);
            Top = RoundToDevicePixelY(Top + dy);
            Width = RoundToDevicePixelX(Math.Max(MinWidth, Width + dw));
            Height = RoundToDevicePixelY(Math.Max(MinHeight, Height + dh));
        });
        RefreshSnappedPresentation(forceApply: true);
    }

    private static bool TryGetSnapTileBounds(Rect rect, Rect workArea, out Rect bounds)
    {
        bounds = Rect.Empty;
        if (rect.IsEmpty || workArea.IsEmpty)
        {
            return false;
        }

        const double tolerance = WindowChromeInset + 4.0;
        // A window must occupy at least this fraction of a work-area dimension before a mere
        // edge graze counts as a snapped tile — keeps small free-floating windows out.
        const double minSpanRatio = 0.20;
        var wa = workArea;
        bool nearLeft = Math.Abs(rect.Left - wa.Left) <= tolerance;
        bool nearTop = Math.Abs(rect.Top - wa.Top) <= tolerance;
        bool nearRight = Math.Abs(rect.Right - wa.Right) <= tolerance;
        bool nearBottom = Math.Abs(rect.Bottom - wa.Bottom) <= tolerance;

        bool fullWidth = nearLeft && nearRight && Math.Abs(rect.Width - wa.Width) <= tolerance;
        bool fullHeight = nearTop && nearBottom && Math.Abs(rect.Height - wa.Height) <= tolerance;
        bool horizontallyContained = rect.Left >= wa.Left - tolerance && rect.Right <= wa.Right + tolerance;
        bool centerThirdColumn =
            !nearLeft &&
            !nearRight &&
            horizontallyContained &&
            Math.Abs(rect.Left - (wa.Left + wa.Width / 3)) <= tolerance &&
            Math.Abs(rect.Right - (wa.Left + wa.Width * 2 / 3)) <= tolerance;
        bool centerHalfColumn =
            !nearLeft &&
            !nearRight &&
            horizontallyContained &&
            Math.Abs(rect.Left - (wa.Left + wa.Width / 4)) <= tolerance &&
            Math.Abs(rect.Right - (wa.Left + wa.Width * 3 / 4)) <= tolerance;

        // Maximized / full-area tile.
        if (fullWidth && fullHeight)
        {
            bounds = wa;
            return true;
        }

        // Edge columns may use any width after the divider is dragged. Interior columns are
        // limited to Windows 11's standard equal-thirds and 25/50/25 center tiles so an
        // arbitrary full-height floating window is not mistaken for a Snap Layout member.
        if (fullHeight &&
            ((nearLeft ^ nearRight) || centerThirdColumn || centerHalfColumn) &&
            rect.Width >= wa.Width * minSpanRatio)
        {
            var left = nearLeft ? wa.Left : Math.Clamp(rect.Left, wa.Left, wa.Right);
            var right = nearRight ? wa.Right : Math.Clamp(rect.Right, wa.Left, wa.Right);
            if (right - left >= tolerance)
            {
                bounds = new Rect(new Point(left, wa.Top), new Point(right, wa.Bottom));
                return true;
            }
        }

        // Row tile: spans the full width and is docked to exactly one horizontal edge, at any
        // height. Capture the actual occupied height.
        if (fullWidth && (nearTop ^ nearBottom) && rect.Height >= wa.Height * minSpanRatio)
        {
            var top = nearTop ? wa.Top : Math.Clamp(rect.Top, wa.Top, wa.Bottom);
            var bottom = nearBottom ? wa.Bottom : Math.Clamp(rect.Bottom, wa.Top, wa.Bottom);
            if (bottom - top >= tolerance)
            {
                bounds = new Rect(new Point(wa.Left, top), new Point(wa.Right, bottom));
                return true;
            }
        }

        // Standard stacked corner tiles are half-height and either half-width or one-third
        // width (the latter appears beside a 2/3 main column). Keep the ratio gates instead of
        // accepting any corner-adjacent floating window.
        bool halfWidth = Math.Abs(rect.Width - wa.Width / 2) <= tolerance;
        bool thirdWidth = Math.Abs(rect.Width - wa.Width / 3) <= tolerance;
        bool halfHeight = Math.Abs(rect.Height - wa.Height / 2) <= tolerance;
        if ((halfWidth || thirdWidth) && halfHeight && (nearLeft ^ nearRight) && (nearTop ^ nearBottom))
        {
            var left = nearLeft ? wa.Left : Math.Clamp(rect.Left, wa.Left, wa.Right);
            var right = nearRight ? wa.Right : Math.Clamp(rect.Right, wa.Left, wa.Right);
            var top = nearTop ? wa.Top : Math.Clamp(rect.Top, wa.Top, wa.Bottom);
            var bottom = nearBottom ? wa.Bottom : Math.Clamp(rect.Bottom, wa.Top, wa.Bottom);
            if (right - left >= tolerance && bottom - top >= tolerance)
            {
                bounds = new Rect(new Point(left, top), new Point(right, bottom));
                return true;
            }
        }

        return false;
    }

    private static DropShadowEffect CreatePaperChromeShadow(
        double blurRadius = 14,
        double opacity = 0.22,
        double shadowDepth = 2)
    {
        return new DropShadowEffect
        {
            BlurRadius = blurRadius,
            ShadowDepth = shadowDepth,
            Opacity = opacity
        };
    }

    public void CancelPendingVisibilityTransitions()
    {
        BeginAnimation(Window.OpacityProperty, null);
        Opacity = 1.0;

        _edgeCapsule.CancelTransition();

        if (IsDeepCapsuleSlotRetracting)
        {
            if (!_paper.IsCollapsed &&
                _controller.State.UseCapsuleMode &&
                _controller.State.UseDeepCapsuleMode &&
                _edgeCapsuleHost?.IsVisible == true)
            {
                ChangeEdgeCapsulePaperForm(
                    EdgeCapsulePaperForm.Expanded,
                    reserveWhileExpanded: true);
            }
            else
            {
                DetachEdgeCapsuleFromQueue();
            }
        }

        FlushEdgeCapsulePresentation(EdgeCapsuleTransitionReason.State);
    }

    private void ConfigureWindow()
    {
        InitializeThemeResources();
        Title = _controller.PaperTitleText(_paper);
        ShowInTaskbar = ShouldShowInTaskbar();
        WindowStartupLocation = WindowStartupLocation.Manual;

        Left = _paper.X;
        Top = _paper.Y;

        if (_paper.IsCollapsed && _controller.State.UseCapsuleMode)
        {
            Width = CapsuleWindowWidth();
            Height = PaperLayoutDefaults.CapsuleHeight;
            MinWidth = CapsuleWindowWidth();
            MinHeight = PaperLayoutDefaults.CapsuleHeight;
            ResizeMode = ResizeMode.NoResize;
        }
        else
        {
            Width = _paper.Width;
            Height = _paper.Height;
            MinWidth = PaperLayoutDefaults.MinWidth;
            MinHeight = PaperLayoutDefaults.MinHeight;
            ResizeMode = ResizeMode.CanResizeWithGrip;
        }

        RefreshEffectiveTopmost();
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        FontFamily = AppTypography.UiFontFamily;
        FontSize = AppTypography.Scale(12);
        Language = AppTypography.Language;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        AppTypography.ApplyTextRendering(this);
    }

    private void InitializeThemeResources()
    {
        Resources["PaperBrushKey"] = PaperBrush;
        Resources["PaperBorderBrushKey"] = PaperBorderBrush;
        Resources["PaperRimBrushKey"] = Theme.PaperRimBrush;
        Resources["TextBrushKey"] = TextBrush;
        Resources["WeakTextBrushKey"] = WeakTextBrush;
        Resources["HoverBrushKey"] = HoverBrush;
        Resources["DropIndicatorBrushKey"] = DropIndicatorBrush;
        Resources["AppendDropBrushKey"] = AppendDropBrush;
        Resources["MenuHoverBrushKey"] = MenuHoverBrush;
        Resources["TitleBarBrushKey"] = TitleBarBrush;
        Resources["TitleBarDividerBrushKey"] = TitleBarDividerBrush;

        Resources["CheckBoxBorderBrushKey"] = CheckBoxBorderBrush;
        Resources["CheckBoxActiveBrushKey"] = Theme.ActiveBrush;
        Resources["CheckBoxUncheckedHoverBorderBrushKey"] = Theme.CheckBoxHoverBorderBrush;
        Resources["CheckBoxUncheckedHoverBgKey"] = Theme.CheckBoxUncheckedHoverBgBrush;
        Resources["CheckBoxActiveHoverBrushKey"] = Theme.CheckBoxActiveHoverBrush;
    }

    public void UpdateTheme()
    {
        var oldPaperColor = TryGetSolidColor(_paperChrome?.Background, out var capturedPaperColor)
            ? capturedPaperColor
            : (Color?)null;
        var oldBorderColor = TryGetSolidColor(_paperChrome?.BorderBrush, out var capturedBorderColor)
            ? capturedBorderColor
            : (Color?)null;

        _themeAnimationGeneration++;
        var themeAnimationGeneration = _themeAnimationGeneration;

        InitializeThemeResources();
        RefreshThemedContextMenus();

        var canAnimateTheme = AnimationHelper.IsEnabled &&
            _paperChrome != null &&
            !_paper.IsCollapsed &&
            oldPaperColor.HasValue &&
            oldBorderColor.HasValue &&
            TryGetSolidColor(Resources["PaperBrushKey"] as Brush, out var newPaperColor) &&
            TryGetSolidColor(Resources["PaperBorderBrushKey"] as Brush, out var newBorderColor);

        // 主题动画只能使用临时本地画刷；完成后必须恢复动态资源绑定。
        if (AnimationHelper.IsEnabled && _paperChrome != null)
        {
            if (canAnimateTheme)
            {
                var pendingAnimations = 0;

                void MarkThemeAnimationComplete()
                {
                    pendingAnimations--;
                    if (pendingAnimations <= 0 && themeAnimationGeneration == _themeAnimationGeneration)
                    {
                        RestorePaperChromeThemeReferences();
                    }
                }

                pendingAnimations++;
                AnimatePaperChromeBrush(
                    oldPaperColor!.Value,
                    newPaperColor,
                    brush => _paperChrome.Background = brush,
                    MarkThemeAnimationComplete);

                pendingAnimations++;
                AnimatePaperChromeBrush(
                    oldBorderColor!.Value,
                    newBorderColor,
                    brush => _paperChrome.BorderBrush = brush,
                    MarkThemeAnimationComplete);
            }
            else
            {
                RestorePaperChromeThemeReferences();
            }
        }
        else
        {
            RestorePaperChromeThemeReferences();
        }

        RefreshPaperTitle();
        RefreshPaperIconButton();
        RefreshNoteLinkButton();
        UpdateTextZoom();
        if (_paper.IsCollapsed && _paperChrome != null)
        {
            ApplyPaperChromePresentation();
        }
        UpdateDeepCapsuleSlotHostTheme();

        if (_paper.Type == PaperTypes.Note)
        {
            UpdateNoteSearchTheme();
            if (_noteBox != null)
            {
                _noteBox.RefreshVisualStyle();
            }

        }
        else
        {
            RebuildTodoRows(CurrentFocusedTodoItemId());
        }
    }

    public void UpdateTypography()
    {
        FontFamily = AppTypography.UiFontFamily;
        FontSize = AppTypography.Scale(12);
        Language = AppTypography.Language;
        AppTypography.ApplyTextRendering(this);

        if (_titleText != null)
        {
            _titleText.FontFamily = TitleFontFamily;
            _titleText.FontSize = TitleFontSize;
            _titleText.FontWeight = TitleFontWeight;
            _titleText.MinHeight = TitleLineHeight + 1;
        }

        if (_titleEditBox != null)
        {
            _titleEditBox.FontFamily = TitleFontFamily;
            _titleEditBox.FontSize = TitleFontSize;
            _titleEditBox.FontWeight = TitleFontWeight;
            _titleEditBox.MinHeight = TitleLineHeight + 1;
        }

        if (_topBar != null)
        {
            _topBar.Height = TitleBarHeight;
        }

        if (_openMarkdownButton?.Content is Viewbox openMdIcon)
        {
            var sz = AppTypography.Scale(13);
            openMdIcon.Width = sz;
            openMdIcon.Height = sz;
        }

        if (_linkNoteButton?.Content is Viewbox linkIcon)
        {
            var sz = AppTypography.Scale(13.5);
            linkIcon.Width = sz;
            linkIcon.Height = sz;
        }

        if (_newTodoButton?.Content is Viewbox newTodoIcon)
        {
            var sz = AppTypography.Scale(13.5);
            newTodoIcon.Width = sz;
            newTodoIcon.Height = sz;
        }

        if (_newNoteButton?.Content is Viewbox newNoteIcon)
        {
            var sz = AppTypography.Scale(13.5);
            newNoteIcon.Width = sz;
            newNoteIcon.Height = sz;
        }

        if (_closeButton != null)
        {
            if (_closeButton.Content is Viewbox closeIcon)
            {
                var sz = AppTypography.Scale(12.5);
                closeIcon.Width = sz;
                closeIcon.Height = sz;
            }
            _closeButton.Margin = new Thickness(AppTypography.Scale(1), 0, AppTypography.Scale(1), 0);
        }

        if (_textZoomIndicator != null)
        {
            _textZoomIndicator.FontSize = AppTypography.Scale(10.5);
        }

        if (_noteBox != null)
        {
            _noteBox.RefreshTypography();
        }
        UpdateNoteSearchTypography();

        if (_paper.Type == PaperTypes.Todo)
        {
            RebuildTodoRows(CurrentFocusedTodoItemId());
        }

        if (_capsuleIconView != null)
        {
            var sz = Math.Max(11.5, CapsuleIconFontSizeForCurrentPaper());
            _capsuleIconView.Width = sz;
            _capsuleIconView.Height = sz;
        }

        if (_capsuleLabelText != null)
        {
            _capsuleLabelText.FontFamily = CapsuleLabelFontFamily;
            _capsuleLabelText.FontSize = CapsuleLabelFontSize;
            _capsuleLabelText.FontWeight = CapsuleLabelFontWeight;
        }

        if (_capsuleCloseIconView != null)
        {
            var sz = Math.Max(10.5, CapsuleIconFontSizeForCurrentPaper() - 1.5);
            _capsuleCloseIconView.Width = sz;
            _capsuleCloseIconView.Height = sz;
        }

        _edgeCapsuleHost?.UpdateTypography(
            CapsuleLabelFontFamily,
            AppTypography.SymbolFontFamily,
            AppTypography.Language,
            CapsuleIconFontSizeForCurrentPaper(),
            CapsuleLabelFontSize,
            CapsuleLabelFontWeight,
            AppTypography.Scale(18));
        RefreshThemedContextMenus();

        RefreshPaperTitle();
        RefreshNoteLinkButton();
        UpdateTopBarResponsiveLayout();
        ApplyCurrentCollapsedCapsuleWidth();
    }

    private void ApplyCurrentCollapsedCapsuleWidth()
    {
        if (!_paper.IsCollapsed || IsPaperFormTransitioning)
        {
            return;
        }

        var previousWidth = double.IsFinite(Width) && Width > 0 ? Width : ActualWidth;
        var width = CapsuleWindowWidth();
        var workArea = WindowWorkAreaHelper.WorkAreaFor(this);
        var preserveRightEdge = !HasDeepCapsuleSlotPlacement &&
            double.IsFinite(Left) &&
            previousWidth > 0 &&
            !workArea.IsEmpty &&
            Math.Abs(workArea.Right - (Left + previousWidth)) <= WindowChromeMargin + 2;

        MoveWindowWithoutGeometrySave(() =>
        {
            if (preserveRightEdge)
            {
                Left = RoundToDevicePixelX(Left + previousWidth - width);
            }

            MinWidth = width;
            Width = width;
        });
    }

    private static bool TryGetSolidColor(Brush? brush, out Color color)
    {
        if (brush is SolidColorBrush solidBrush)
        {
            color = solidBrush.Color;
            return true;
        }

        color = default;
        return false;
    }

    private void AnimatePaperChromeBrush(Color from, Color to, Action<SolidColorBrush> assignBrush, Action onComplete)
    {
        var scaledMs = AnimationHelper.ScaleDurationMs(260, 45);
        if (scaledMs <= 0)
        {
            onComplete();
            return;
        }

        var transitionBrush = new SolidColorBrush(from);
        assignBrush(transitionBrush);

        var animation = new System.Windows.Media.Animation.ColorAnimation(to, TimeSpan.FromMilliseconds(scaledMs))
        {
            EasingFunction = AnimationHelper.SmoothEase
        };
        animation.Completed += (_, _) => onComplete();
        transitionBrush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
    }

    private void RestorePaperChromeThemeReferences()
    {
        if (_paperChrome == null)
        {
            return;
        }

        _paperChrome.SetResourceReference(Border.BackgroundProperty, "PaperBrushKey");
        _paperChrome.SetResourceReference(Border.BorderBrushProperty, "PaperBorderBrushKey");
    }

    private void BuildShell()
    {
        _windowHost = new Grid
        {
            Background = Brushes.Transparent,
            ClipToBounds = false
        };
        Content = _windowHost;

        _paperChrome = new Border
        {
            Margin = new Thickness(WindowChromeMargin),
            CornerRadius = PaperChromeCornerRadiusForState(_paper.IsCollapsed && _controller.State.UseCapsuleMode),
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            Effect = ExpandedChromeShadow
        };
        _paperChrome.SetResourceReference(Border.BackgroundProperty, "PaperBrushKey");
        _paperChrome.SetResourceReference(Border.BorderBrushProperty, "PaperBorderBrushKey");

        _capsuleDashedBorder = new System.Windows.Shapes.Rectangle
        {
            Margin = new Thickness(WindowChromeMargin),
            RadiusX = CapsuleChromeCornerRadius,
            RadiusY = CapsuleChromeCornerRadius,
            Stroke = Theme.EmptyCapsuleDashedBorderBrush,
            StrokeThickness = 1.15,
            StrokeDashArray = NormalCapsuleDashedPattern,
            StrokeDashCap = PenLineCap.Round,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        Panel.SetZIndex(_capsuleDashedBorder, 5);

        // Chrome-level drag gesture: when users click the chrome background itself (top margin
        // area in snapped state, or transparent margin in floating state), initiate title bar
        // drag. This covers the gap where top.Margin creates a dead zone at the window's edge.
        _paperChrome.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == _paperChrome || e.OriginalSource == _windowHost || e.OriginalSource == _shell)
            {
                BeginTitleBarDragGesture(_paperChrome, e);
            }
        };
        _paperChrome.PreviewMouseMove += (_, e) =>
        {
            if (e.OriginalSource == _paperChrome || e.OriginalSource == _windowHost || e.OriginalSource == _shell)
            {
                UpdateTitleBarDragGesture(_paperChrome, e);
            }
        };
        _paperChrome.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource == _paperChrome || e.OriginalSource == _windowHost || e.OriginalSource == _shell)
            {
                EndTitleBarDragGesture(_paperChrome);
            }
        };
        _paperChrome.LostMouseCapture += (_, _) => EndTitleBarDragGesture(_paperChrome);

        _windowHost.Children.Add(_paperChrome);
        if (_capsuleDashedBorder != null)
        {
            _windowHost.Children.Add(_capsuleDashedBorder);
        }

        _containerGrid.Background = Brushes.Transparent;
        _containerGrid.ClipToBounds = false;
        _containerGrid.RenderTransform = _shellScale;
        _containerGrid.RenderTransformOrigin = new Point(0, 0);
        _paperChrome.Child = _containerGrid;

        _shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _containerGrid.Children.Add(_shell);

        _paperTopRim = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(12, 0, 12, 0),
            IsHitTestVisible = false
        };
        _paperTopRim.SetResourceReference(Border.BackgroundProperty, "PaperRimBrushKey");
        Panel.SetZIndex(_paperTopRim, 500);
        _containerGrid.Children.Add(_paperTopRim);

        BuildTopBar();
        BuildBody();
        BuildDragLayer();

        BuildCapsuleShell();
        AttachCapsuleShellToWindowHost();

        if (_paper.IsCollapsed && _controller.State.UseCapsuleMode)
        {
            _shell.Visibility = Visibility.Collapsed;
            _shell.Opacity = 0;
            _capsuleShell.Visibility = Visibility.Visible;
            _capsuleShell.Opacity = 1;
        }
        else
        {
            _shell.Visibility = Visibility.Visible;
            _shell.Opacity = 1;
            _capsuleShell.Visibility = Visibility.Collapsed;
            _capsuleShell.Opacity = 0;
        }

        AttachLazyPaperContextMenu(_paperChrome, forDeepCapsuleSlot: false);
        UpdateTextZoom();
        ApplyPaperChromePresentation();
    }

    private void AttachCapsuleShellToWindowHost()
    {
        _capsuleShell.BeginAnimation(UIElement.OpacityProperty, null);
        _capsuleShell.Margin = new Thickness(WindowChromeMargin);
        _capsuleShell.HorizontalAlignment = HorizontalAlignment.Left;
        _capsuleShell.VerticalAlignment = VerticalAlignment.Top;
        Panel.SetZIndex(_capsuleShell, 10);
        if (!_windowHost.Children.Contains(_capsuleShell))
        {
            _windowHost.Children.Add(_capsuleShell);
        }
    }

    private void BuildDragLayer()
    {
        _dragLayer = new Canvas
        {
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
            ClipToBounds = false
        };

        Grid.SetRowSpan(_dragLayer, 3);
        Panel.SetZIndex(_dragLayer, 1000);
        _shell.Children.Add(_dragLayer);
    }

    private void BeginTitleBarDragGesture(FrameworkElement dragSource, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        EndTitleBarDragGesture();
        _titleBarDragSession = new TitleBarDragSession(dragSource, e.GetPosition(this));
        dragSource.CaptureMouse();
        e.Handled = true;
    }

    private void UpdateTitleBarDragGesture(FrameworkElement dragSource, MouseEventArgs e)
    {
        var session = _titleBarDragSession;
        if (session == null || !ReferenceEquals(session.Source, dragSource))
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTitleBarDragGesture(dragSource);
            return;
        }

        var current = e.GetPosition(this);
        if (Math.Abs(current.X - session.StartPosition.X) < TitleBarDragThreshold &&
            Math.Abs(current.Y - session.StartPosition.Y) < TitleBarDragThreshold)
        {
            return;
        }

        EndTitleBarDragGesture(dragSource);
        WindowNative.BeginWindowCaptionDrag(this);
        e.Handled = true;
    }

    private void EndTitleBarDragGesture(FrameworkElement dragSource)
    {
        if (_titleBarDragSession == null || !ReferenceEquals(_titleBarDragSession.Source, dragSource))
        {
            return;
        }

        EndTitleBarDragGesture();
    }

    private void EndTitleBarDragGesture()
    {
        var session = _titleBarDragSession;
        _titleBarDragSession = null;
        if (session?.Source.IsMouseCaptured == true)
        {
            session.Source.ReleaseMouseCapture();
        }
    }

    private void BuildTopBar()
    {
        var top = _topBar = new Grid
        {
            Height = TitleBarHeight,
            Margin = new Thickness(3, 3, 6, 0),
            Background = Brushes.Transparent
        };

        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        top.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var source = e.OriginalSource as DependencyObject;
            if (_isEditingTitle && !IsTitleEditBoxEventSource(source))
            {
                CommitTitleEdit();
                _suppressTitleEditFromCurrentClick = true;
                Dispatcher.BeginInvoke(
                    (Action)(() => _suppressTitleEditFromCurrentClick = false),
                    System.Windows.Threading.DispatcherPriority.Input);
            }

            if (!IsTitleEditBoxEventSource(source))
            {
                ExitNoteEditor();
            }
        };
        top.MouseLeftButtonDown += (_, e) =>
        {
            if (IsTitleEditBoxEventSource(e.OriginalSource as DependencyObject))
            {
                return;
            }

            if (e.ChangedButton == MouseButton.Left && e.ClickCount == 1)
            {
                BeginTitleBarDragGesture(top, e);
            }
        };
        top.PreviewMouseMove += (_, e) => UpdateTitleBarDragGesture(top, e);
        top.PreviewMouseLeftButtonUp += (_, _) => EndTitleBarDragGesture(top);
        top.LostMouseCapture += (_, _) => EndTitleBarDragGesture(top);

        var titleArea = _topBarTitleArea = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        titleArea.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleArea.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleArea.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleArea.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _paperIconButton = IconButton("", _paper.AlwaysOnTop ? Strings.Get("Unpin") : Strings.Get("Pin"));
        _paperIconButton.Width = 23;
        _paperIconButton.HorizontalAlignment = HorizontalAlignment.Left;
        _paperIconButton.VerticalAlignment = VerticalAlignment.Center;
        _paperIconButton.Click += (_, _) => ToggleTopmost();
        _paperIconButton.MouseEnter += (_, _) => _paperIconButton.Opacity = 1.0;
        _paperIconButton.MouseLeave += (_, _) => RefreshPaperIconButton();
        RefreshPaperIconButton();

        Grid.SetColumn(_paperIconButton, 0);
        titleArea.Children.Add(_paperIconButton);

        var titleHost = _topBarTitleHost = new Border
        {
            Margin = new Thickness(0, 1, 4, 1),
            Padding = new Thickness(4, 0, 5, 0),
            CornerRadius = new CornerRadius(RadiusControl),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.IBeam,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            MinWidth = 38,
            MaxWidth = 86,
            ToolTip = Strings.Get("ToolTipEditTitle")
        };
        titleHost.SetResourceReference(Border.BorderBrushProperty, "TitleBarDividerBrushKey");

        var titleEditLayer = new Grid
        {
            MinWidth = 30,
            MaxWidth = 76,
            MinHeight = TitleLineHeight + 1,
            VerticalAlignment = VerticalAlignment.Center
        };

        _titleText = new TextBlock
        {
            Foreground = TextBrush,
            FontFamily = TitleFontFamily,
            FontSize = TitleFontSize,
            MinHeight = TitleLineHeight + 1,
            FontWeight = TitleFontWeight,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.IBeam
        };

        _titleEditBox = new TextBox
        {
            Visibility = Visibility.Collapsed,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = TextBrush,
            CaretBrush = TextBrush,
            FontFamily = TitleFontFamily,
            FontSize = TitleFontSize,
            MinHeight = TitleLineHeight + 1,
            FontWeight = TitleFontWeight,
            // UTF-16 unit guard at the hard full-width cap (20). Commit still clamps to the
            // user setting (2–20) via PaperTitles.CleanCustomTitle so IME is not rewritten mid-edit.
            MaxLength = PaperTitles.MaxTitleLength,
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FocusVisualStyle = null
        };
        _titleEditBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitTitleEdit();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                EndTitleEdit(commit: false);
                e.Handled = true;
            }
        };
        _titleEditBox.LostKeyboardFocus += (_, _) =>
        {
            if (_isEditingTitle)
            {
                CommitTitleEdit();
            }
        };

        titleEditLayer.Children.Add(_titleText);
        titleEditLayer.Children.Add(_titleEditBox);
        titleHost.Child = titleEditLayer;
        titleHost.MouseEnter += (_, _) => titleHost.Background = HoverBrush;
        titleHost.MouseLeave += (_, _) => titleHost.Background = Brushes.Transparent;
        titleHost.MouseLeftButtonDown += (_, e) =>
        {
            if (_suppressTitleEditFromCurrentClick)
            {
                _suppressTitleEditFromCurrentClick = false;
                e.Handled = true;
                return;
            }

            if (_isEditingTitle && IsTitleEditBoxEventSource(e.OriginalSource as DependencyObject))
            {
                return;
            }

            BeginTitleEdit();
            e.Handled = true;
        };

        Grid.SetColumn(titleHost, 1);
        titleArea.Children.Add(titleHost);

        var topBarTagText = _topBarTagText = new TextBlock
        {
            FontFamily = AppTypography.UiFontFamily,
            FontSize = Math.Max(9.5, AppTypography.Scale(10.5)),
            VerticalAlignment = VerticalAlignment.Center
        };
        AppTypography.ApplyTextRendering(topBarTagText);
        var topBarTagButton = _topBarTagButton = new Border
        {
            Margin = new Thickness(0, 1, 6, 1),
            Padding = new Thickness(5, 1, 5, 1),
            CornerRadius = new CornerRadius(RadiusSmall),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            Child = topBarTagText
        };
        topBarTagButton.MouseEnter += (_, _) =>
        {
            var hasTag = !string.IsNullOrWhiteSpace(_paper.Tag);
            topBarTagButton.Background = hasTag ? CapsuleTagHoverBgBrush : HoverBrush;
            topBarTagButton.Opacity = 1.0;
        };
        topBarTagButton.MouseLeave += (_, _) => RefreshTopBarTagButton();
        topBarTagButton.MouseLeftButtonDown += (_, e) =>
        {
            if (_isEditingTitle)
            {
                CommitTitleEdit();
            }
            OpenTopBarTagMenu();
            e.Handled = true;
        };
        topBarTagButton.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle && !string.IsNullOrWhiteSpace(_paper.Tag))
            {
                _controller.SetPaperTag(_paper, "");
                e.Handled = true;
            }
        };

        Grid.SetColumn(topBarTagButton, 2);
        titleArea.Children.Add(topBarTagButton);

        RefreshPaperTitle();

        Grid.SetColumn(titleArea, 0);
        top.Children.Add(titleArea);

        var buttons = _topBarButtonsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var actionButtons = _topBarActionButtonsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        buttons.Children.Add(actionButtons);

        _newTodoButton = IconButton(
            PaperIcons.Create(PaperIconGlyph.TopNewTodo, AppTypography.Scale(13.5)),
            Strings.Get("ToolTipNewTodoPaper"));
        _newTodoButton.Click += (_, _) => _controller.CreatePaper(PaperTypes.Todo, show: true, _paper);

        _newNoteButton = IconButton(
            PaperIcons.Create(PaperIconGlyph.TopNewNote, AppTypography.Scale(13.5)),
            Strings.Get("ToolTipNewNotePaper"));
        _newNoteButton.Click += (_, _) => _controller.CreatePaper(PaperTypes.Note, show: true, _paper);

        if (_paper.Type == PaperTypes.Todo)
        {
            _linkNoteButton = IconButton(
                PaperIcons.Create(PaperIconGlyph.LinkTargetOff, AppTypography.Scale(13.5)),
                Strings.Get("ToolTipDragNoteToTodo"));
            _linkNoteButton.Width = 24;
            _linkNoteButton.Cursor = Cursors.Cross;
            _linkNoteButton.PreviewMouseLeftButtonDown += (_, e) => BeginNoteLinkMouseGesture(_linkNoteButton, e);
            _linkNoteButton.PreviewMouseMove += (_, e) => UpdateNoteLinkMouseGesture(e);
            _linkNoteButton.PreviewMouseLeftButtonUp += (_, e) => EndNoteLinkMouseGestureFromMouseUp(e);
            _linkNoteButton.LostMouseCapture += (_, _) =>
            {
                var state = _noteLinkDrag;
                if (state?.SuppressCaptureLossEnd == true)
                {
                    return;
                }

                // Ghost Show() may steal capture while the button is still down; re-capture so
                // the drag does not tear down mid-gesture (same class of bug as capsule floating drag).
                if (state != null &&
                    Mouse.LeftButton == MouseButtonState.Pressed &&
                    state.Handle.IsVisible &&
                    state.Handle.IsEnabled)
                {
                    state.Handle.CaptureMouse();
                    return;
                }

                EndNoteLinkMouseGesture(commit: false);
            };
            RefreshNoteLinkButton();
            actionButtons.Children.Add(_linkNoteButton);

        }

        if (_paper.Type == PaperTypes.Note)
        {
            _linkNoteButton = IconButton(
                PaperIcons.Create(PaperIconGlyph.LinkTargetOff, AppTypography.Scale(13.5)),
                Strings.Get("ToolTipDragNoteToTodo"));
            _linkNoteButton.Width = 24;
            _linkNoteButton.Cursor = Cursors.Cross;
            _linkNoteButton.PreviewMouseLeftButtonDown += (_, e) => BeginNoteLinkMouseGesture(_linkNoteButton, e);
            _linkNoteButton.PreviewMouseMove += (_, e) => UpdateNoteLinkMouseGesture(e);
            _linkNoteButton.PreviewMouseLeftButtonUp += (_, e) => EndNoteLinkMouseGestureFromMouseUp(e);
            _linkNoteButton.LostMouseCapture += (_, _) =>
            {
                var state = _noteLinkDrag;
                if (state?.SuppressCaptureLossEnd == true)
                {
                    return;
                }

                // Ghost Show() may steal capture while the button is still down; re-capture so
                // the drag does not tear down mid-gesture (same class of bug as capsule floating drag).
                if (state != null &&
                    Mouse.LeftButton == MouseButtonState.Pressed &&
                    state.Handle.IsVisible &&
                    state.Handle.IsEnabled)
                {
                    state.Handle.CaptureMouse();
                    return;
                }

                EndNoteLinkMouseGesture(commit: false);
            };
            RefreshNoteLinkButton();
            actionButtons.Children.Add(_linkNoteButton);

            _openMarkdownButton = IconButton(
                PaperIcons.Create(PaperIconGlyph.ExternalOpen, AppTypography.Scale(13)),
                OpenMarkdownEditorToolTip());
            _openMarkdownButton.Width = 25;
            _openMarkdownButton.Click += (_, _) => OpenMarkdownInDefaultEditor();
            actionButtons.Children.Add(_openMarkdownButton);
        }

        _closeButton = IconButton(
            PaperIcons.Create(PaperIconGlyph.CloseCross, AppTypography.Scale(12.5)),
            Strings.Get("ToolTipHideThisPaper"));
        _closeButton.Margin = new Thickness(AppTypography.Scale(1), 0, AppTypography.Scale(1), 0);
        _closeButton.Click += (_, _) =>
        {
            if (CanDisplayAsCapsule())
            {
                SetCollapsedState(true);
            }
            else
            {
                _controller.HidePaper(_paper);
            }
        };
        RefreshCloseButton();

        actionButtons.Children.Add(_newTodoButton);
        actionButtons.Children.Add(_newNoteButton);
        buttons.Children.Add(_closeButton);
        UpdateTopBarNewPaperButtons();

        Grid.SetColumn(buttons, 1);
        top.Children.Add(buttons);

        var topHost = new Border
        {
            Margin = new Thickness(0, 0, 0, 1.5),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(RadiusShell, RadiusShell, 0, 0),
            Child = top
        };
        _windowCloseTitleBar = topHost;
        topHost.SetResourceReference(Border.BackgroundProperty, "TitleBarBrushKey");
        topHost.SetResourceReference(Border.BorderBrushProperty, "TitleBarDividerBrushKey");
        topHost.MouseLeftButtonDown += (_, e) => BeginTitleBarDragGesture(topHost, e);
        topHost.PreviewMouseMove += (_, e) => UpdateTitleBarDragGesture(topHost, e);
        topHost.PreviewMouseLeftButtonUp += (_, _) => EndTitleBarDragGesture(topHost);
        topHost.LostMouseCapture += (_, _) => EndTitleBarDragGesture(topHost);

        Grid.SetRow(topHost, 0);
        _shell.Children.Add(topHost);
        Dispatcher.BeginInvoke(
            (Action)UpdateTopBarResponsiveLayout,
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    internal void RefreshAssociationButton()
    {
        RefreshNoteLinkButton();
    }

    private void RefreshNoteLinkButton()
    {
        if (_linkNoteButton == null)
        {
            return;
        }

        var enabled = _controller.State.EnableTodoNoteLinks;
        var isLinked = enabled && _controller.IsNoteLinkedToAnyTodo(_paper);
        _linkNoteButton.Visibility =
            enabled ? Visibility.Visible : Visibility.Collapsed;
        var targetGlyph = isLinked ? PaperIconGlyph.LinkTargetOn : PaperIconGlyph.LinkTargetOff;
        if (_linkNoteButton.Content is Viewbox existingIcon)
        {
            PaperIcons.SetGlyph(existingIcon, targetGlyph);
        }
        else
        {
            _linkNoteButton.Content = PaperIcons.Create(targetGlyph, AppTypography.Scale(13.5));
        }
        _linkNoteButton.Cursor = Cursors.Cross;
        if (isLinked)
        {
            _linkNoteButton.Foreground = Theme.ActiveBrush;
        }
        else
        {
            _linkNoteButton.ClearValue(Control.ForegroundProperty);
        }
        _linkNoteButton.ToolTip = Strings.Get("ToolTipDragNoteToTodo");

        UpdateTopBarResponsiveLayout();
    }

    private void UpdateTopBarResponsiveLayout()
    {
        if (_updatingTopBarResponsiveLayout ||
            _topBar == null ||
            _topBarTitleArea == null ||
            _topBarTitleHost == null ||
            _topBarButtonsHost == null ||
            _topBarActionButtonsHost == null ||
            _paperIconButton == null ||
            _closeButton == null ||
            _paper.IsCollapsed)
        {
            return;
        }

        var availableWidth = _topBar.ActualWidth;
        if (!double.IsFinite(availableWidth) || availableWidth <= 0)
        {
            return;
        }

        _updatingTopBarResponsiveLayout = true;
        try
        {
            var leftButtonWidth = TopBarOuterWidth(_paperIconButton);
            var titleChildMinimumWidth =
                (_topBarTitleHost.Child as FrameworkElement)?.MinWidth ?? 0;
            var titleMinimumWidth =
                Math.Max(
                    Math.Max(0, _topBarTitleHost.MinWidth),
                    Math.Max(0, titleChildMinimumWidth) +
                    _topBarTitleHost.Padding.Left +
                    _topBarTitleHost.Padding.Right) +
                _topBarTitleHost.Margin.Left +
                _topBarTitleHost.Margin.Right;
            var actionButtonsWidth = VisibleTopBarActionButtonsWidth();
            var persistentButtonsWidth = TopBarOuterWidth(_closeButton);
            var tagButtonWidth = _topBarTagButton != null ? TopBarOuterWidth(_topBarTagButton) : 0;

            var hideTagButton =
                leftButtonWidth +
                titleMinimumWidth +
                tagButtonWidth +
                TopBarCollisionGap +
                actionButtonsWidth +
                persistentButtonsWidth >
                availableWidth;

            var hideRightButtons =
                leftButtonWidth +
                titleMinimumWidth +
                TopBarCollisionGap +
                actionButtonsWidth +
                persistentButtonsWidth >
                availableWidth;

            var hideTitle =
                hideRightButtons &&
                leftButtonWidth +
                titleMinimumWidth +
                TopBarCollisionGap +
                persistentButtonsWidth >
                availableWidth;

            if (hideTitle && _isEditingTitle)
            {
                CommitTitleEdit();
            }

            if (_topBarTagButton != null)
            {
                _topBarTagButton.Visibility = hideTagButton
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }
            _topBarActionButtonsHost.Visibility = hideRightButtons
                ? Visibility.Collapsed
                : Visibility.Visible;
            _topBarTitleHost.Visibility = hideTitle
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        finally
        {
            _updatingTopBarResponsiveLayout = false;
        }
    }

    private double VisibleTopBarActionButtonsWidth()
    {
        if (_topBarActionButtonsHost == null)
        {
            return 0;
        }

        var width = 0.0;
        foreach (var child in _topBarActionButtonsHost.Children)
        {
            if (child is FrameworkElement element &&
                element.Visibility == Visibility.Visible)
            {
                width += TopBarOuterWidth(element);
            }
        }
        return width;
    }

    private static double TopBarOuterWidth(FrameworkElement element)
    {
        var width = element.Width;
        if (!double.IsFinite(width) || width < 0)
        {
            width = element.ActualWidth;
        }
        if (!double.IsFinite(width) || width < 0)
        {
            width = element.MinWidth;
        }
        return Math.Max(0, width) +
            element.Margin.Left +
            element.Margin.Right;
    }

    private void BeginNoteLinkMouseGesture(FrameworkElement handle, MouseButtonEventArgs e)
    {
        if (!_controller.State.EnableTodoNoteLinks ||
            _paper.Type is not (PaperTypes.Note or PaperTypes.Todo))
        {
            return;
        }

        _noteLinkDrag = new NoteLinkDragState(
            handle,
            DeviceScreenPoint.FromPoint(PointToScreen(e.GetPosition(this))));
        handle.CaptureMouse();
        e.Handled = true;
    }

    private void UpdateNoteLinkMouseGesture(MouseEventArgs e)
    {
        var state = _noteLinkDrag;
        if (state == null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            // Only the explicit MouseUp handler may commit a link.
            EndNoteLinkMouseGesture(commit: false);
            e.Handled = true;
            return;
        }

        var currentScreenPoint = DeviceScreenPoint.FromPoint(PointToScreen(e.GetPosition(this)));
        if (!state.IsDragging)
        {
            if (!WindowWorkAreaHelper.ExceedsDragThreshold(
                    state.StartScreenPoint,
                    currentScreenPoint,
                    this))
            {
                return;
            }

            state.IsDragging = true;
            state.Handle.Opacity = 0.82;
            Mouse.OverrideCursor = Cursors.Cross;
            ExitNoteEditor();
            _controller.BeginNoteLinkDrag(_paper);

            // Showing a top-level ghost can steal capture and re-enter LostMouseCapture → End,
            // which nulls Ghost on the same state object. Suppress teardown while establishing it.
            state.SuppressCaptureLossEnd = true;
            try
            {
                var ghost = CreateNoteLinkDragGhost();
                state.Ghost = ghost;
                ghost.Show();
                ghost.UpdateLayout();
                if (Mouse.LeftButton == MouseButtonState.Pressed &&
                    !state.Handle.IsMouseCaptured)
                {
                    state.Handle.CaptureMouse();
                }
            }
            catch
            {
                CloseNoteLinkDragGhost(state);
                EndNoteLinkMouseGesture(commit: false);
                e.Handled = true;
                return;
            }
            finally
            {
                state.SuppressCaptureLossEnd = false;
                if (_noteLinkDrag == state &&
                    Mouse.LeftButton == MouseButtonState.Pressed &&
                    !state.Handle.IsMouseCaptured)
                {
                    state.Handle.CaptureMouse();
                }
            }

            if (_noteLinkDrag != state || state.Ghost == null)
            {
                e.Handled = true;
                return;
            }
        }

        MoveNoteLinkDragGhost(state, currentScreenPoint.ToPoint());
        if (_noteLinkDrag == state)
        {
            _controller.UpdateNoteLinkDrag(_paper, currentScreenPoint.ToPoint());
        }
        e.Handled = true;
    }

    private void EndNoteLinkMouseGestureFromMouseUp(MouseButtonEventArgs e)
    {
        var state = _noteLinkDrag;
        if (state == null)
        {
            return;
        }

        EndNoteLinkMouseGesture(commit: state.IsDragging);
        e.Handled = true;
    }

    private void EndNoteLinkMouseGesture(bool commit)
    {
        var state = _noteLinkDrag;
        if (state == null)
        {
            return;
        }

        if (state.SuppressCaptureLossEnd)
        {
            return;
        }

        _noteLinkDrag = null;

        if (state.Handle.IsMouseCaptured)
        {
            state.Handle.ReleaseMouseCapture();
        }

        CloseNoteLinkDragGhost(state);
        state.Handle.Opacity = 1.0;
        Mouse.OverrideCursor = null;
        _controller.EndNoteLinkDrag(_paper, commit && state.IsDragging);
    }

    private Window CreateNoteLinkDragGhost()
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        var ghostIcon = PaperIcons.Create(
            PaperIcons.ForCapsuleKind(CurrentCapsuleIconKind()),
            AppTypography.Scale(13),
            TextBrush);
        ghostIcon.VerticalAlignment = VerticalAlignment.Center;
        stack.Children.Add(ghostIcon);

        stack.Children.Add(new TextBlock
        {
            Text = _controller.PaperCapsuleTitle(_paper),
            Foreground = TextBrush,
            FontFamily = AppTypography.UiFontFamily,
            FontSize = AppTypography.Scale(12),
            Margin = new Thickness(6, 0, 0, 0),
            MaxWidth = 150,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        var root = new Border
        {
            Padding = new Thickness(9, 5, 10, 5),
            CornerRadius = new CornerRadius(RadiusControl),
            Background = PaperBrush,
            BorderBrush = NoteLinkTargetBorderBrush,
            BorderThickness = new Thickness(1),
            Opacity = 0.86,
            Child = stack,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                BlurRadius = 16,
                ShadowDepth = 2,
                Opacity = 0.22
            }
        };

        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            IsHitTestVisible = false,
            Content = root
        };
        AppTypography.ApplyTextRendering(window);
        return window;
    }

    private void MoveNoteLinkDragGhost(NoteLinkDragState state, Point screenPoint)
    {
        // Capture a local reference: EndNoteLinkMouseGesture may null state.Ghost mid-call if a
        // nested capture-loss teardown runs while we are positioning the window.
        var ghost = state.Ghost;
        if (ghost == null)
        {
            return;
        }

        var mousePoint = screenPoint;
        var handle = state.Handle;
        if (handle.IsLoaded)
        {
            var source = PresentationSource.FromVisual(handle);
            if (source?.CompositionTarget != null)
            {
                mousePoint = source.CompositionTarget.TransformFromDevice.Transform(screenPoint);
            }
            else
            {
                var dpi = VisualTreeHelper.GetDpi(handle);
                if (dpi.DpiScaleX > 0 && dpi.DpiScaleY > 0)
                {
                    mousePoint = new Point(screenPoint.X / dpi.DpiScaleX, screenPoint.Y / dpi.DpiScaleY);
                }
            }
        }

        var width = ghost.ActualWidth > 1 ? ghost.ActualWidth : ghost.Width;
        var height = ghost.ActualHeight > 1 ? ghost.ActualHeight : ghost.Height;
        if (double.IsNaN(width) || double.IsInfinity(width) || width <= 1)
        {
            width = 120;
        }
        if (double.IsNaN(height) || double.IsInfinity(height) || height <= 1)
        {
            height = 28;
        }

        try
        {
            ghost.Left = mousePoint.X - (width / 2);
            ghost.Top = mousePoint.Y - (height / 2);
            RefreshNoteLinkDragGhostTopmost(state);
        }
        catch
        {
            // Ghost may have been closed by a nested gesture teardown.
        }
    }

    private void RefreshNoteLinkDragGhostTopmost(NoteLinkDragState state)
    {
        var ghost = state.Ghost;
        if (ghost == null)
        {
            return;
        }

        var avoidanceWindow = _controller.FullscreenAvoidanceWindowFor(ghost);
        if (state.FullscreenAvoidanceWindow == avoidanceWindow)
        {
            return;
        }

        state.FullscreenAvoidanceWindow = avoidanceWindow;
        var topmost = avoidanceWindow == IntPtr.Zero;
        ghost.Topmost = topmost;
        if (ghost.IsVisible)
        {
            WindowNative.ApplyTopmostZOrder(ghost, topmost, avoidanceWindow);
        }
    }

    private static void CloseNoteLinkDragGhost(NoteLinkDragState state)
    {
        if (state.Ghost == null)
        {
            return;
        }

        try
        {
            state.Ghost.Close();
        }
        catch
        {
            // Drag feedback is disposable UI.
        }

        state.Ghost = null;
    }

    private void BuildBody()
    {
        if (_paper.Type == PaperTypes.Note)
        {
            var noteBody = BuildNoteBody();
            _noteBodyElement = noteBody;
            var container = BuildNoteBodyContainer(noteBody);
            Grid.SetRow(container, 1);
            _shell.Children.Add(container);
            BuildTextZoomOverlay();
            return;
        }

        var todoBody = BuildTodoBody();
        Grid.SetRow(todoBody, 1);
        _shell.Children.Add(todoBody);
    }

    private void BuildTextZoomOverlay()
    {
        var zoomHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 12, 7),
            Padding = new Thickness(6, 1, 6, 1),
            CornerRadius = new CornerRadius(RadiusControl),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = Strings.Get("ToolTipResetTextZoom"),
            Visibility = Visibility.Collapsed
        };

        _textZoomIndicator = new TextBlock
        {
            Foreground = WeakTextBrush,
            FontSize = AppTypography.Scale(10.5),
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.55,
            VerticalAlignment = VerticalAlignment.Center
        };

        zoomHost.Child = _textZoomIndicator;
        zoomHost.MouseEnter += (_, _) =>
        {
            zoomHost.Background = HoverBrush;
            _textZoomIndicator.Foreground = TextBrush;
            _textZoomIndicator.Opacity = 1.0;
        };
        zoomHost.MouseLeave += (_, _) =>
        {
            zoomHost.Background = Brushes.Transparent;
            _textZoomIndicator.Foreground = WeakTextBrush;
            _textZoomIndicator.Opacity = 0.55;
        };
        zoomHost.MouseLeftButtonUp += (_, e) =>
        {
            _controller.SetPaperTextZoom(_paper, 1.0);
            e.Handled = true;
        };

        Panel.SetZIndex(zoomHost, 20);
        if (_noteBodySlot != null)
        {
            _noteBodySlot.Children.Add(zoomHost);
        }
        else
        {
            Grid.SetRow(zoomHost, 1);
            _shell.Children.Add(zoomHost);
        }
    }

    private ContextMenu AttachLazyPaperContextMenu(FrameworkElement owner, bool forDeepCapsuleSlot)
    {
        var menu = CreateLazyPaperContextMenu(forDeepCapsuleSlot);
        owner.ContextMenu = menu;
        owner.ContextMenuOpening += (_, _) =>
        {
            if (ReferenceEquals(owner.ContextMenu, menu))
            {
                EnsurePaperContextMenuPopulated(menu, forDeepCapsuleSlot);
            }
        };
        return menu;
    }

    private ContextMenu CreateLazyPaperContextMenu(bool forDeepCapsuleSlot)
    {
        var menu = CreateContextMenu();
        menu.Tag = (forDeepCapsuleSlot, 0);
        return menu;
    }

    private void EnsurePaperContextMenuPopulated(ContextMenu menu, bool forDeepCapsuleSlot)
    {
        if (menu.Tag is ValueTuple<bool, int> state &&
            state.Item1 == forDeepCapsuleSlot &&
            state.Item2 == _paperContextMenuRevision &&
            menu.Items.Count > 0)
        {
            return;
        }

        menu.Items.Clear();
        PopulatePaperContextMenuItems(menu, forDeepCapsuleSlot);
        UpdateContextMenuTheme(menu);
        menu.Tag = (forDeepCapsuleSlot, _paperContextMenuRevision);
    }

    private ContextMenu BuildPaperContextMenu(bool forDeepCapsuleSlot = false)
    {
        var menu = CreateLazyPaperContextMenu(forDeepCapsuleSlot);
        EnsurePaperContextMenuPopulated(menu, forDeepCapsuleSlot);
        return menu;
    }

    private void PopulatePaperContextMenuItems(ContextMenu menu, bool forDeepCapsuleSlot = false)
    {
        menu.Items.Add(MenuHeader(Strings.Get("MenuQuick")));
        menu.Items.Add(MenuItem(Strings.Get("MenuNewTodoPaper"), (_, _) => _controller.CreatePaper(PaperTypes.Todo, show: true, _paper)));
        menu.Items.Add(MenuItem(Strings.Get("MenuNewNotePaper"), (_, _) => _controller.CreatePaper(PaperTypes.Note, show: true, _paper)));
        menu.Items.Add(MenuItem(Strings.Get("TraySettings"), (_, _) => _controller.OpenSettingsWindow()));

        menu.Items.Add(MenuSeparator());
        menu.Items.Add(MenuHeader(_controller.PaperCapsuleTitle(_paper)));

        if (_paper.Type == PaperTypes.Todo)
        {
            menu.Items.Add(MenuItem(Strings.Get("MenuClearDone"), (_, _) => ClearDoneItems()));
        }
        else if (_paper.Type == PaperTypes.Note)
        {
            if (!_paper.IsCollapsed && !forDeepCapsuleSlot)
            {
                menu.Items.Add(MenuItem(
                    Strings.Get("MenuFindInNote"),
                    (_, _) => OpenNoteSearch()));
            }
            // 3.2 has no pluggable paper-body structure. Keep the note action direct.
            menu.Items.Add(MenuItem(
                OpenMarkdownEditorToolTip(),
                (_, _) => OpenMarkdownInDefaultEditor()));
        }

        if (CanDisplayAsCapsule())
        {
            var isScriptCapsule = IsScriptCapsule();
            if (isScriptCapsule && (_paper.IsCollapsed || forDeepCapsuleSlot))
            {
                menu.Items.Add(MenuItem(Strings.Get("ScriptCapsuleEditMenu"), (_, _) => OpenCapsuleForEditing()));
            }
            else if (_paper.IsCollapsed)
            {
                menu.Items.Add(MenuItem(
                    Strings.Get("MenuRestoreWindow"),
                    (_, _) => OpenCapsuleForEditing()));
            }
            else
            {
                menu.Items.Add(MenuItem(Strings.Get("MenuCollapseToCapsule"), (_, _) => SetCollapsedState(true)));
            }
        }

        AppendPaperTagMenuItems(menu);
        AppendPaperExportMenuItems(menu);

        menu.Items.Add(MenuSeparator());
        menu.Items.Add(MenuItem(Strings.Get("MenuHide"), (_, _) => _controller.HidePaper(_paper)));
        menu.Items.Add(MenuItem(
            Strings.Get("MenuDelete"),
            (_, _) => DeletePaperFromPaperMenu(),
            isDanger: true));
    }

    private void AppendPaperExportMenuItems(ContextMenu menu)
    {
        menu.Items.Add(MenuSeparator());
        var exportMenu = new WpfMenuItem
        {
            Header = Strings.Get("MenuExport"),
            Style = SharedCompactMenuItemStyle
        };
        exportMenu.Items.Add(MenuItem(
            Strings.Get("MenuExportCurrentMd"),
            (_, _) => _controller.ExportPapersInteractive(PaperExportScope.CurrentPaper, PaperExportFormat.Markdown, _paper)));
        exportMenu.Items.Add(MenuItem(
            Strings.Get("MenuExportCurrentHtml"),
            (_, _) => _controller.ExportPapersInteractive(PaperExportScope.CurrentPaper, PaperExportFormat.Html, _paper)));
        exportMenu.Items.Add(MenuSeparator());
        exportMenu.Items.Add(MenuItem(
            Strings.Get("MenuExportAllNotesMd"),
            (_, _) => _controller.ExportPapersInteractive(PaperExportScope.AllNotes, PaperExportFormat.Markdown)));
        exportMenu.Items.Add(MenuItem(
            Strings.Get("MenuExportAllNotesHtml"),
            (_, _) => _controller.ExportPapersInteractive(PaperExportScope.AllNotes, PaperExportFormat.Html)));
        exportMenu.Items.Add(MenuItem(
            Strings.Get("MenuExportAllTodosMd"),
            (_, _) => _controller.ExportPapersInteractive(PaperExportScope.AllTodos, PaperExportFormat.Markdown)));
        exportMenu.Items.Add(MenuItem(
            Strings.Get("MenuExportAllTodosHtml"),
            (_, _) => _controller.ExportPapersInteractive(PaperExportScope.AllTodos, PaperExportFormat.Html)));
        exportMenu.Items.Add(MenuSeparator());
        exportMenu.Items.Add(MenuItem(
            Strings.Get("MenuExportAllPapersMd"),
            (_, _) => _controller.ExportPapersInteractive(PaperExportScope.AllPapers, PaperExportFormat.Markdown)));
        exportMenu.Items.Add(MenuItem(
            Strings.Get("MenuExportAllPapersHtml"),
            (_, _) => _controller.ExportPapersInteractive(PaperExportScope.AllPapers, PaperExportFormat.Html)));
        menu.Items.Add(exportMenu);
    }

    private void AppendPaperTagMenuItems(ContextMenu menu)
    {
        menu.Items.Add(MenuSeparator());
        var currentTag = PaperTitles.CleanTag(_paper.Tag);
        menu.Items.Add(MenuHeader(
            string.IsNullOrEmpty(currentTag)
                ? Strings.Get("MenuTagSection")
                : Strings.Format("MenuTagSectionCurrent", currentTag)));

        foreach (var savedTag in _controller.State.SavedPaperTags)
        {
            var tagValue = PaperTitles.CleanTag(savedTag);
            if (string.IsNullOrEmpty(tagValue))
            {
                continue;
            }

            var isCurrent = string.Equals(currentTag, tagValue, StringComparison.Ordinal);
            var itemHeader = isCurrent ? $"✓ {tagValue}" : tagValue;
            menu.Items.Add(MenuItem(
                itemHeader,
                (_, _) => _controller.SetPaperTag(_paper, isCurrent ? "" : tagValue)));
        }

        if (!string.IsNullOrEmpty(currentTag))
        {
            menu.Items.Add(MenuItem(
                Strings.Get("MenuClearPaperTag"),
                (_, _) => _controller.SetPaperTag(_paper, "")));
        }

        menu.Items.Add(MenuItem(
            Strings.Get("MenuManagePaperTags"),
            (_, _) => ShowTagManagerDialog()));
    }

    private void OpenTopBarTagMenu()
    {
        if (_topBarTagButton == null)
        {
            return;
        }

        var menu = CreateContextMenu();
        var currentTag = PaperTitles.CleanTag(_paper.Tag);
        menu.Items.Add(MenuHeader(
            string.IsNullOrEmpty(currentTag)
                ? Strings.Get("MenuTagSection")
                : Strings.Format("MenuTagSectionCurrent", currentTag)));

        foreach (var savedTag in _controller.State.SavedPaperTags)
        {
            var tagValue = PaperTitles.CleanTag(savedTag);
            if (string.IsNullOrEmpty(tagValue))
            {
                continue;
            }

            var isCurrent = string.Equals(currentTag, tagValue, StringComparison.Ordinal);
            var itemHeader = isCurrent ? $"✓ {tagValue}" : tagValue;
            menu.Items.Add(MenuItem(
                itemHeader,
                (_, _) => _controller.SetPaperTag(_paper, isCurrent ? "" : tagValue)));
        }

        if (!string.IsNullOrEmpty(currentTag))
        {
            menu.Items.Add(MenuSeparator());
            menu.Items.Add(MenuItem(
                Strings.Get("MenuClearPaperTag"),
                (_, _) => _controller.SetPaperTag(_paper, "")));
        }

        menu.Items.Add(MenuSeparator());
        menu.Items.Add(MenuItem(
            Strings.Get("MenuManagePaperTags"),
            (_, _) => ShowTagManagerDialog()));

        menu.PlacementTarget = _topBarTagButton;
        menu.Placement = PlacementMode.Bottom;
        BeginPaperContextMenuOpening();
        menu.IsOpen = true;
    }

    private void ToggleTopmost()
    {
        _paper.AlwaysOnTop = !_paper.AlwaysOnTop;
        RefreshEffectiveTopmost();
        RefreshPaperIconButton();
        _controller.MarkDirty();
    }

    internal bool CanRetryFullscreenAvoidance(IntPtr expectedTarget)
    {
        return _controller.IsRunning &&
            _windowLifecycle == PaperWindowLifecycleState.Alive &&
            _paper.IsVisible && IsVisible && !Topmost &&
            (_paper.AlwaysOnTop || (_controller.State.UseCapsuleMode && _paper.IsCollapsed)) &&
            _controller.FullscreenAvoidanceWindowFor(this) == expectedTarget;
    }

    internal void RefreshEffectiveTopmost()
    {
        var avoidanceWindow = _controller.FullscreenAvoidanceWindowFor(this);
        var onFullscreenMonitor = _controller.IsWindowOnFullscreenMonitor(this);
        _mainWindowFullscreenAvoidanceWindow = avoidanceWindow;
        _lastOnFullscreenMonitor = onFullscreenMonitor;
        var shouldBeTopmost = _paper.AlwaysOnTop ||
            (_controller.State.UseCapsuleMode && _paper.IsCollapsed) ||
            (avoidanceWindow == IntPtr.Zero && onFullscreenMonitor);
        var effectiveTopmost = shouldBeTopmost && avoidanceWindow == IntPtr.Zero;
        Topmost = effectiveTopmost;
        if (IsVisible && (shouldBeTopmost || WindowNative.IsTopmost(this)))
        {
            WindowNative.ApplyTopmostZOrder(this, effectiveTopmost, avoidanceWindow);
        }

        RefreshDeepCapsuleSlotTopmost();
        if (_noteLinkDrag is { Ghost: { } noteLinkGhost } noteLinkDrag)
        {
            var ghostAvoidanceWindow = _controller.FullscreenAvoidanceWindowFor(noteLinkGhost);
            noteLinkDrag.FullscreenAvoidanceWindow = ghostAvoidanceWindow;
            var ghostTopmost = ghostAvoidanceWindow == IntPtr.Zero;
            noteLinkGhost.Topmost = ghostTopmost;
            if (noteLinkGhost.IsVisible)
            {
                WindowNative.ApplyTopmostZOrder(
                    noteLinkGhost,
                    ghostTopmost,
                    ghostAvoidanceWindow);
            }
        }
    }

    internal void RefreshDeepCapsuleSlotTopmost()
    {
        var queueAvoidanceWindow = _controller.FullscreenAvoidanceWindowForQueue(
            _paper.CapsuleMonitorDeviceName);
        var slotShouldBeTopmost = !_controller.SuppressDeepCapsuleTopmostForContextMenu &&
            queueAvoidanceWindow == IntPtr.Zero;
        _edgeCapsuleHost?.SetTopmost(
            slotShouldBeTopmost,
            queueAvoidanceWindow);

        if (_deepCapsuleFloatingDragHost is { } floatingHost)
        {
            var floatingAvoidanceWindow = _controller.FullscreenAvoidanceWindowFor(floatingHost);
            _deepCapsuleFloatingFullscreenAvoidanceWindow = floatingAvoidanceWindow;
            var floatingShouldBeTopmost = !_controller.SuppressDeepCapsuleTopmostForContextMenu &&
                floatingAvoidanceWindow == IntPtr.Zero;
            floatingHost.Topmost = floatingShouldBeTopmost;
            if (floatingHost.IsVisible)
            {
                WindowNative.ApplyTopmostZOrder(
                    floatingHost,
                    floatingShouldBeTopmost,
                    floatingAvoidanceWindow);
            }
        }
    }

    private void RefreshPaperIconButton()
    {
        if (_paperIconButton == null)
        {
            return;
        }

        _paperIconButton.ToolTip = _paper.AlwaysOnTop ? Strings.Get("Unpin") : Strings.Get("Pin");
        _paperIconButton.Content = CreateTopmostPinIcon(_paperIconButton, _paper.AlwaysOnTop);
        _paperIconButton.Opacity = 1.0;
        _paperIconButton.Foreground = _paper.AlwaysOnTop ? Theme.ActiveBrush : WeakTextBrush;
    }

    public void RefreshPaperTitle()
    {
        var title = _controller.PaperTitleText(_paper);
        Title = title;

        if (_titleText != null)
        {
            _titleText.Text = title;
            _titleText.ToolTip = Strings.Get("ToolTipEditTitle");
            _titleText.Foreground = TextBrush;
        }

        if (_titleEditBox != null)
        {
            _titleEditBox.Foreground = TextBrush;
            _titleEditBox.CaretBrush = TextBrush;
        }

        RefreshTopBarTagButton();
        RefreshCapsuleLabel();
        RefreshPaperContextMenus();
        UpdateTopBarResponsiveLayout();
    }

    private void RefreshTopBarTagButton()
    {
        if (_topBarTagButton == null || _topBarTagText == null)
        {
            return;
        }

        var tag = PaperTitles.CleanTag(_paper.Tag);
        var hasTag = !string.IsNullOrEmpty(tag);
        _topBarTagText.FontFamily = AppTypography.UiFontFamily;
        _topBarTagText.FontSize = Math.Max(9.5, AppTypography.Scale(10.5));
        if (hasTag)
        {
            _topBarTagText.Text = tag;
            _topBarTagText.Foreground = TextBrush;
            _topBarTagText.FontWeight = FontWeights.SemiBold;
            _topBarTagButton.Background = CapsuleTagBgBrush;
            _topBarTagButton.BorderBrush = CapsuleTagBorderBrush;
            _topBarTagButton.Opacity = 1.0;
            _topBarTagButton.ToolTip = Strings.Format("ToolTipPaperTagActive", tag);
        }
        else
        {
            _topBarTagText.Text = Strings.Get("TopBarAddTagBadge");
            _topBarTagText.Foreground = WeakTextBrush;
            _topBarTagText.FontWeight = FontWeights.Normal;
            _topBarTagButton.Background = EmptyTagBgBrush;
            _topBarTagButton.BorderBrush = EmptyTagBorderBrush;
            _topBarTagButton.Opacity = 0.78;
            _topBarTagButton.ToolTip = Strings.Get("ToolTipPaperTagEmpty");
        }
    }

    private void BeginTitleEdit()
    {
        if (_windowLifecycle != PaperWindowLifecycleState.Alive ||
            !_paper.IsVisible ||
            _titleText == null ||
            _titleEditBox == null)
        {
            return;
        }

        if (_isEditingTitle)
        {
            _controller.EnterFullscreenTypingSession(this);
            if (IsVisible && !IsActive)
            {
                Activate();
            }
            _titleEditBox.Focus();
            return;
        }

        if (!CanBeginTitleEditNow())
        {
            QueueTitleEditAfterWindowIsExpanded();
            return;
        }

        ExitNoteEditor();
        _isEditingTitle = true;
        _titleEditBox.Text = _controller.PaperTitleText(_paper);
        _titleText.Visibility = Visibility.Collapsed;
        _titleEditBox.Visibility = Visibility.Visible;
        _controller.EnterFullscreenTypingSession(this);
        if (IsVisible && !IsActive)
        {
            Activate();
        }
        _titleEditBox.Focus();
        _titleEditBox.SelectAll();
    }

    private bool IsTitleEditBoxEventSource(DependencyObject? source)
    {
        return _titleEditBox != null && IsDescendantOf(source, _titleEditBox);
    }

    private void CommitTitleEdit()
    {
        EndTitleEdit(commit: true);
    }

    private void EndTitleEdit(bool commit)
    {
        if (_titleText == null || _titleEditBox == null)
        {
            return;
        }

        if (!_isEditingTitle)
        {
            return;
        }

        var editedTitle = _titleEditBox.Text;
        _isEditingTitle = false;
        _titleEditBox.Visibility = Visibility.Collapsed;
        _titleText.Visibility = Visibility.Visible;

        if (commit)
        {
            _controller.UpdatePaperTitle(_paper, editedTitle);
        }
        else
        {
            RefreshPaperTitle();
        }

        if (!HasActiveTextInputFocus())
        {
            _controller.ExitFullscreenTypingSession(this);
        }
    }

    private bool CanBeginTitleEditNow()
    {
        return IsVisible &&
            !_paper.IsCollapsed &&
            !IsPaperFormTransitioning &&
            Width > DesiredCapsuleWindowWidth + 8 &&
            Height > PaperLayoutDefaults.CapsuleHeight + 8;
    }

    private void QueueTitleEditAfterWindowIsExpanded()
    {
        if (_windowLifecycle != PaperWindowLifecycleState.Alive || !_paper.IsVisible)
        {
            return;
        }

        var generation = ++_titleEditIntentGeneration;
        if (_paper.IsCollapsed)
        {
            ExpandForProgrammaticOpen();
        }
        else
        {
            EnsureExpandedSurfaceGeometry(alignToDockedEdge: true);
        }

        var delay = Math.Max(ExpandAnimationMilliseconds, CollapseResizeMilliseconds) + 30;
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(delay)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (generation != _titleEditIntentGeneration ||
                _windowLifecycle != PaperWindowLifecycleState.Alive ||
                IsClosed ||
                !_paper.IsVisible ||
                !CanBeginTitleEditNow())
            {
                return;
            }

            Dispatcher.BeginInvoke(
                (Action)(() =>
                {
                    if (generation == _titleEditIntentGeneration &&
                        _windowLifecycle == PaperWindowLifecycleState.Alive &&
                        _paper.IsVisible &&
                        CanBeginTitleEditNow())
                    {
                        BeginTitleEdit();
                    }
                }),
                System.Windows.Threading.DispatcherPriority.Input);
        };
        timer.Start();
    }

    public void UpdateTopBarNewPaperButtons()
    {
        if (_newTodoButton != null)
        {
            _newTodoButton.Visibility = _controller.State.ShowTopBarNewTodoButton ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_newNoteButton != null)
        {
            _newNoteButton.Visibility = _controller.State.ShowTopBarNewNoteButton ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_openMarkdownButton != null)
        {
            _openMarkdownButton.Visibility = _controller.State.ShowTopBarExternalOpenButton ? Visibility.Visible : Visibility.Collapsed;
        }

        RefreshNoteLinkButton();
        UpdateTopBarResponsiveLayout();
    }

    private void ConfirmAndDeletePaper()
    {
        if (ShowDeletePaperDialog())
        {
            _controller.DeletePaper(_paper);
        }
    }

    private void DeletePaperFromPaperMenu()
    {
        if (_controller.IsPaperEmpty(_paper))
        {
            _controller.DeletePaper(_paper);
            return;
        }

        ConfirmAndDeletePaper();
    }

    private bool ShowDeletePaperDialog()
    {
        // A startup-restored deep capsule may have a built shell but no shown PaperWindow.
        var canOwnDialog = IsVisible && PresentationSource.FromVisual(this) is HwndSource;

        var dialog = new Window
        {
            Title = Strings.Get("DeletePaperTitle"),
            Width = 300,
            Height = 178,
            MinWidth = 300,
            MinHeight = 178,
            WindowStartupLocation = canOwnDialog
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = Topmost
        };
        if (canOwnDialog)
        {
            dialog.Owner = this;
        }

        AppTypography.ApplyTextRendering(dialog);

        var root = new Border
        {
            CornerRadius = new CornerRadius(RadiusShell),
            BorderBrush = PaperBorderBrush,
            BorderThickness = new Thickness(1),
            Background = PaperBrush,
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
            Text = Strings.Get("DeletePaperQuestion"),
            Foreground = TextBrush,
            FontSize = AppTypography.Scale(16),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        };

        var message = new TextBlock
        {
            Text = Strings.Get("DeletePaperBody"),
            Foreground = WeakTextBrush,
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

        var delete = DialogButton(Strings.Get("MenuDelete"), isDanger: true);
        delete.Click += (_, _) => dialog.DialogResult = true;

        buttons.Children.Add(delete);

        var cancel = DialogButton(Strings.Get("CommonCancel"), isDanger: false);
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(8, 0, 0, 0);
        cancel.Click += (_, _) => dialog.DialogResult = false;

        buttons.Children.Add(cancel);

        Grid.SetRow(title, 0);
        Grid.SetRow(message, 1);
        Grid.SetRow(buttons, 2);

        layout.Children.Add(title);
        layout.Children.Add(message);
        layout.Children.Add(buttons);

        root.Child = layout;
        dialog.Content = root;

        return dialog.ShowDialog() == true;
    }

    private void ShowTagManagerDialog()
    {
        var canOwnDialog = IsVisible && PresentationSource.FromVisual(this) is HwndSource;

        var dialog = new Window
        {
            Title = Strings.Get("TagDialogTitle"),
            Width = 340,
            MinWidth = 340,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = canOwnDialog
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            FontFamily = AppTypography.UiFontFamily,
            Language = AppTypography.Language,
            Topmost = Topmost || _edgeCapsuleHost?.IsTopmost == true || true
        };
        if (canOwnDialog)
        {
            dialog.Owner = this;
        }

        InputMethod.SetIsInputMethodSuspended(dialog, false);
        AppTypography.ApplyTextRendering(dialog);

        var root = new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(RadiusShell),
            BorderBrush = PaperBorderBrush,
            BorderThickness = new Thickness(1),
            Background = PaperBrush,
            Padding = new Thickness(18),
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 2,
                Opacity = 0.22
            }
        };

        var layout = new StackPanel
        {
            Orientation = Orientation.Vertical
        };

        var title = new TextBlock
        {
            Text = Strings.Get("TagDialogTitle"),
            Foreground = TextBrush,
            FontSize = AppTypography.Scale(15.5),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        };
        layout.Children.Add(title);

        var subtitle = new TextBlock
        {
            Text = Strings.Get("TagDialogSubtitle"),
            Foreground = WeakTextBrush,
            FontSize = AppTypography.Scale(12),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        layout.Children.Add(subtitle);

        var inputGrid = new Grid
        {
            Margin = new Thickness(0, 0, 0, 14)
        };
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var inputBorder = new Border
        {
            CornerRadius = new CornerRadius(RadiusControl),
            BorderBrush = PaperBorderBrush,
            BorderThickness = new Thickness(1),
            Background = Theme.Tint((byte)(Theme.IsDark ? 20 : 12)),
            Padding = new Thickness(8, 5, 8, 5)
        };

        var inputLayer = new Grid();
        var hintText = new TextBlock
        {
            Text = Strings.Get("TagDialogInputHint"),
            Foreground = WeakTextBrush,
            FontSize = AppTypography.Scale(12.5),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.72
        };

        var tagInputBox = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = TextBrush,
            CaretBrush = TextBrush,
            FontFamily = AppTypography.UiFontFamily,
            FontSize = AppTypography.Scale(13),
            MaxLength = PaperTitles.MaxTagLength,
            VerticalContentAlignment = VerticalAlignment.Center,
            FocusVisualStyle = null
        };
        InputMethod.SetIsInputMethodSuspended(tagInputBox, false);
        InputMethod.SetIsInputMethodEnabled(tagInputBox, true);
        tagInputBox.TextChanged += (_, _) =>
        {
            hintText.Visibility = string.IsNullOrEmpty(tagInputBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        };

        inputLayer.Children.Add(hintText);
        inputLayer.Children.Add(tagInputBox);
        inputBorder.Child = inputLayer;
        Grid.SetColumn(inputBorder, 0);
        inputGrid.Children.Add(inputBorder);

        var addAndApplyButton = DialogButton(Strings.Get("TagDialogAddAndApply"), isDanger: false);
        addAndApplyButton.Margin = new Thickness(8, 0, 0, 0);
        addAndApplyButton.Padding = new Thickness(12, 6, 12, 6);

        void CommitInputTag()
        {
            var cleaned = PaperTitles.CleanTag(tagInputBox.Text);
            if (string.IsNullOrEmpty(cleaned))
            {
                return;
            }

            _controller.AddSavedPaperTag(cleaned, applyToPaper: _paper);
            dialog.DialogResult = true;
        }

        addAndApplyButton.Click += (_, _) => CommitInputTag();
        tagInputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                CommitInputTag();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                dialog.DialogResult = false;
                e.Handled = true;
            }
        };

        Grid.SetColumn(addAndApplyButton, 1);
        inputGrid.Children.Add(addAndApplyButton);
        layout.Children.Add(inputGrid);

        var savedHeader = new TextBlock
        {
            Text = Strings.Get("TagDialogSavedSection"),
            Foreground = WeakTextBrush,
            FontSize = AppTypography.Scale(12),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        layout.Children.Add(savedHeader);

        var chipsWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 12)
        };
        layout.Children.Add(chipsWrap);

        var footerGrid = new Grid
        {
            Margin = new Thickness(0, 4, 0, 0)
        };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var clearCurrentButton = DialogButton(Strings.Get("MenuClearPaperTag"), isDanger: false);
        clearCurrentButton.Padding = new Thickness(12, 6, 12, 6);
        clearCurrentButton.Click += (_, _) =>
        {
            _controller.SetPaperTag(_paper, "");
            dialog.DialogResult = true;
        };
        Grid.SetColumn(clearCurrentButton, 0);
        footerGrid.Children.Add(clearCurrentButton);

        var doneButton = DialogButton(Strings.Get("CommonDone"), isDanger: false);
        doneButton.IsCancel = true;
        doneButton.Padding = new Thickness(16, 6, 16, 6);
        doneButton.Click += (_, _) => dialog.DialogResult = false;
        Grid.SetColumn(doneButton, 2);
        footerGrid.Children.Add(doneButton);

        void RebuildSavedTagChips()
        {
            chipsWrap.Children.Clear();
            var currentTag = PaperTitles.CleanTag(_paper.Tag);
            clearCurrentButton.Visibility = string.IsNullOrEmpty(currentTag)
                ? Visibility.Collapsed
                : Visibility.Visible;

            if (_controller.State.SavedPaperTags.Count == 0)
            {
                chipsWrap.Children.Add(new TextBlock
                {
                    Text = Strings.Get("TagDialogNoSavedTags"),
                    Foreground = WeakTextBrush,
                    FontSize = AppTypography.Scale(12),
                    Margin = new Thickness(0, 2, 0, 2)
                });
                return;
            }

            foreach (var savedTag in _controller.State.SavedPaperTags.ToList())
            {
                var tagValue = PaperTitles.CleanTag(savedTag);
                if (string.IsNullOrEmpty(tagValue))
                {
                    continue;
                }

                var isCurrent = string.Equals(currentTag, tagValue, StringComparison.Ordinal);
                var chipBorder = new Border
                {
                    CornerRadius = new CornerRadius(RadiusControl),
                    BorderThickness = new Thickness(1),
                    BorderBrush = isCurrent ? Theme.ActiveBrush : CapsuleTagBorderBrush,
                    Background = isCurrent ? CapsuleTagBgBrush : EmptyTagBgBrush,
                    Margin = new Thickness(0, 0, 6, 6),
                    SnapsToDevicePixels = true
                };

                var chipStack = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };

                var applyArea = new Border
                {
                    Background = Brushes.Transparent,
                    Padding = new Thickness(8, 4, 5, 4),
                    CornerRadius = new CornerRadius(RadiusControl, 0, 0, RadiusControl),
                    Cursor = Cursors.Hand,
                    Child = new TextBlock
                    {
                        Text = isCurrent ? $"✓ {tagValue}" : tagValue,
                        Foreground = TextBrush,
                        FontSize = AppTypography.Scale(12.5),
                        FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                applyArea.MouseEnter += (_, _) => applyArea.Background = HoverBrush;
                applyArea.MouseLeave += (_, _) => applyArea.Background = Brushes.Transparent;
                applyArea.MouseLeftButtonUp += (_, e) =>
                {
                    _controller.SetPaperTag(_paper, isCurrent ? "" : tagValue);
                    dialog.DialogResult = true;
                    e.Handled = true;
                };

                var removeText = new TextBlock
                {
                    Text = "×",
                    Foreground = WeakTextBrush,
                    FontFamily = AppTypography.SymbolFontFamily,
                    FontSize = AppTypography.Scale(13),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                var removeArea = new Border
                {
                    Background = Brushes.Transparent,
                    Padding = new Thickness(5, 4, 7, 4),
                    CornerRadius = new CornerRadius(0, RadiusControl, RadiusControl, 0),
                    Cursor = Cursors.Hand,
                    ToolTip = Strings.Format("TagDialogDeleteSavedTagToolTip", tagValue),
                    Child = removeText
                };
                removeArea.MouseEnter += (_, _) =>
                {
                    removeArea.Background = TrashHoverBgBrush;
                    removeText.Foreground = TrashTextBrush;
                };
                removeArea.MouseLeave += (_, _) =>
                {
                    removeArea.Background = Brushes.Transparent;
                    removeText.Foreground = WeakTextBrush;
                };
                removeArea.MouseLeftButtonUp += (_, e) =>
                {
                    _controller.RemoveSavedPaperTag(tagValue);
                    RebuildSavedTagChips();
                    e.Handled = true;
                };

                chipStack.Children.Add(applyArea);
                chipStack.Children.Add(removeArea);
                chipBorder.Child = chipStack;
                chipsWrap.Children.Add(chipBorder);
            }
        }

        RebuildSavedTagChips();
        layout.Children.Add(footerGrid);
        root.Child = layout;
        dialog.Content = root;
        dialog.Loaded += (_, _) =>
        {
            tagInputBox.Focus();
            Keyboard.Focus(tagInputBox);
        };

        dialog.ShowDialog();
    }

    private static Button DialogButton(string text, bool isDanger)
    {
        var background = isDanger
            ? Theme.DangerBrush
            : Theme.Tint(28);

        var foreground = isDanger ? PaperBrush : TextBrush;
        var hover = isDanger
            ? Theme.DangerHoverBrush
            : Theme.Tint(46);

        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 7, 16, 7)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.BackgroundProperty, background));
        style.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
        style.Setters.Add(new Setter(Control.FontSizeProperty, AppTypography.Scale(13)));
        style.Setters.Add(new Setter(Control.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 72.0));

        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Bd";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(RadiusControl));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);

        var template = new ControlTemplate(typeof(Button))
        {
            VisualTree = border
        };

        var mouseOver = new Trigger
        {
            Property = UIElement.IsMouseOverProperty,
            Value = true
        };
        mouseOver.Setters.Add(new Setter(Control.BackgroundProperty, hover));

        var pressed = new Trigger
        {
            Property = ButtonBase.IsPressedProperty,
            Value = true
        };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.82));

        template.Triggers.Add(mouseOver);
        template.Triggers.Add(pressed);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));

        return new Button
        {
            Content = text,
            Style = style
        };
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        EndNoteLinkMouseGesture(commit: false);
        if (_closeForReal)
        {
            WindowNative.DetachAndReleaseWindowSwitcherOwner(this, ref _windowSwitcherHiddenOwner);
            _windowSwitcherHiddenOwnerApplied = false;
            CloseExpandedDeepCapsuleSlotHostForReal();
            return;
        }

        e.Cancel = true;
        _controller.HidePaper(_paper);
    }

    private void OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_todoDrag != null && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            EndTodoMouseDrag(commit: false);
        }
    }

    private static DependencyObject? GetSafeParent(DependencyObject current)
    {
        if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
        {
            return VisualTreeHelper.GetParent(current);
        }

        if (current is FrameworkContentElement fce)
        {
            return fce.Parent;
        }

        if (current is ContentElement ce)
        {
            return ContentOperations.GetParent(ce);
        }

        return null;
    }

    private static Button IconButton(object content, string tooltip)
    {
        return new Button
        {
            Content = content,
            ToolTip = tooltip,
            Width = 28,
            Height = 24,
            Margin = new Thickness(1, 0, 1, 0),
            Style = BuildIconButtonStyle()
        };
    }

    private static FrameworkElement CreateTopmostPinIcon(Button owner, bool pinned)
    {
        var canvas = new Canvas
        {
            Width = 24,
            Height = 24,
            SnapsToDevicePixels = true
        };

        if (pinned)
        {
            var head = new WpfPath
            {
                Data = Geometry.Parse(PinOutlineHeadPathData),
                StrokeThickness = 2.15,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                SnapsToDevicePixels = true
            };
            head.SetBinding(System.Windows.Shapes.Shape.FillProperty, CreateForegroundBinding(owner));
            head.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, CreateForegroundBinding(owner));
            canvas.Children.Add(head);

            var needle = new WpfPath
            {
                Data = Geometry.Parse(PinNeedlePathData),
                SnapsToDevicePixels = true
            };
            needle.SetBinding(System.Windows.Shapes.Shape.FillProperty, CreateForegroundBinding(owner));
            canvas.Children.Add(needle);
        }
        else
        {
            var head = new WpfPath
            {
                Data = Geometry.Parse(PinOutlineHeadPathData),
                StrokeThickness = 2.15,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                SnapsToDevicePixels = true
            };
            head.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, CreateForegroundBinding(owner));
            canvas.Children.Add(head);

            var needle = new WpfPath
            {
                Data = Geometry.Parse(PinNeedlePathData),
                SnapsToDevicePixels = true
            };
            needle.SetBinding(System.Windows.Shapes.Shape.FillProperty, CreateForegroundBinding(owner));
            canvas.Children.Add(needle);
        }

        return new Viewbox
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
    }

    private static System.Windows.Data.Binding CreateForegroundBinding(Button owner)
    {
        return new System.Windows.Data.Binding(nameof(Control.Foreground))
        {
            Source = owner
        };
    }

    private ContextMenu CreateContextMenu()
    {
        var menu = new ContextMenu
        {
            Padding = new Thickness(4, 4, 4, 4),
            FontFamily = AppTypography.UiFontFamily,
            Language = AppTypography.Language,
            FontSize = AppTypography.Scale(13),
            HasDropShadow = true,
            Template = SharedContextMenuTemplate
        };
        AppTypography.ApplyTextRendering(menu);
        UpdateContextMenuTheme(menu);
        menu.Opened += (_, _) =>
        {
            if (_controller.State.Theme == "system")
            {
                Theme.Invalidate();
            }

            UpdateContextMenuTheme(menu);
            if (AnimationHelper.IsEnabled && !AnimationHelper.IsSubtle)
            {
                menu.Opacity = 0;
                AnimationHelper.FadeIn(menu, 115);
            }
        };
        menu.Closed += (_, _) => Dispatcher.BeginInvoke(
            (Action)FlushPendingPaperContextMenuRefresh,
            System.Windows.Threading.DispatcherPriority.Background);

        menu.Resources.Add(typeof(MenuItem), SharedCompactMenuItemStyle);
        RegisterThemedContextMenu(menu);
        return menu;
    }

    private bool IsPaperContextMenuInteractionActive =>
        _paperContextMenuOpening || HasOpenOwnedContextMenu();

    private bool HasOpenOwnedContextMenu()
    {
        for (var i = _themedContextMenus.Count - 1; i >= 0; i--)
        {
            if (_themedContextMenus[i].TryGetTarget(out var menu))
            {
                if (menu.IsOpen)
                {
                    return true;
                }
            }
            else
            {
                _themedContextMenus.RemoveAt(i);
            }
        }

        return false;
    }

    private void BeginPaperContextMenuOpening()
    {
        _paperContextMenuOpening = true;
        var version = ++_paperContextMenuOpeningVersion;
        Dispatcher.BeginInvoke(
            (Action)(() =>
            {
                if (version != _paperContextMenuOpeningVersion)
                {
                    return;
                }

                _paperContextMenuOpening = false;
                FlushPendingPaperContextMenuRefresh();
            }),
            System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void RegisterThemedContextMenu(ContextMenu menu)
    {
        for (var i = _themedContextMenus.Count - 1; i >= 0; i--)
        {
            if (!_themedContextMenus[i].TryGetTarget(out _))
            {
                _themedContextMenus.RemoveAt(i);
            }
        }

        _themedContextMenus.Add(new WeakReference<ContextMenu>(menu));
    }

    private void RefreshThemedContextMenus()
    {
        for (var i = _themedContextMenus.Count - 1; i >= 0; i--)
        {
            if (_themedContextMenus[i].TryGetTarget(out var menu))
            {
                UpdateContextMenuTheme(menu);
                menu.FontFamily = AppTypography.UiFontFamily;
                menu.FontSize = AppTypography.Scale(13);
                menu.Language = AppTypography.Language;
                AppTypography.ApplyTextRendering(menu);
                foreach (var header in menu.Items.OfType<MenuItem>().Where(item => !item.IsEnabled))
                {
                    header.FontSize = AppTypography.Scale(12);
                }
            }
            else
            {
                _themedContextMenus.RemoveAt(i);
            }
        }
    }

    private static void UpdateContextMenuTheme(ContextMenu menu)
    {
        menu.Resources["PaperBrushKey"] = PaperBrush;
        menu.Resources["PaperBorderBrushKey"] = PaperBorderBrush;
        menu.Resources["TextBrushKey"] = TextBrush;
        menu.Resources["WeakTextBrushKey"] = WeakTextBrush;
        menu.Resources["HoverBrushKey"] = HoverBrush;
        menu.Resources["MenuHoverBrushKey"] = MenuHoverBrush;
        menu.Resources["DangerTextBrushKey"] = TrashTextBrush;
        menu.Background = PaperBrush;
        menu.BorderBrush = PaperBorderBrush;
        menu.Foreground = TextBrush;
    }

    private static Separator MenuSeparator()
    {
        return new Separator
        {
            Margin = new Thickness(8, 3, 8, 3),
            Opacity = 0.38
        };
    }

    private static MenuItem MenuHeader(string header)
    {
        var item = new MenuItem
        {
            Header = header,
            IsEnabled = false,
            Padding = new Thickness(8, 2, 10, 2),
            Background = Brushes.Transparent,
            FontSize = AppTypography.Scale(12),
            FontWeight = FontWeights.SemiBold
        };
        item.SetResourceReference(Control.ForegroundProperty, "WeakTextBrushKey");
        return item;
    }

    private static MenuItem MenuItem(
        string header,
        RoutedEventHandler click,
        bool isDanger = false)
    {
        var item = new MenuItem
        {
            Header = header,
            Padding = new Thickness(8, 4, 10, 4),
            Background = Brushes.Transparent
        };
        item.SetResourceReference(
            Control.ForegroundProperty,
            isDanger ? "DangerTextBrushKey" : "TextBrushKey");
        item.Click += click;
        return item;
    }

    public static readonly DependencyProperty TransitionProgressProperty =
        DependencyProperty.Register(
            nameof(TransitionProgress),
            typeof(double),
            typeof(PaperWindow),
            new PropertyMetadata(0.0, OnTransitionProgressChanged));

    public double TransitionProgress
    {
        get => (double)GetValue(TransitionProgressProperty);
        set => SetValue(TransitionProgressProperty, value);
    }

    private static void OnTransitionProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PaperWindow window)
        {
            window.UpdateTransitionVisuals((double)e.NewValue);
        }
    }

    private void UpdateTransitionVisuals(double progress)
    {
        if (!IsPaperFormTransitioning)
        {
            return;
        }

        var currentProgress = double.IsNaN(progress) || double.IsInfinity(progress)
            ? 0.0
            : Math.Clamp(progress, 0.0, 1.0);

        var visualWidth = _startTransitionWidth + (_targetTransitionWidth - _startTransitionWidth) * currentProgress;
        var visualHeight = _startTransitionHeight + (_targetTransitionHeight - _startTransitionHeight) * currentProgress;
        var visualChromeWidth = Math.Max(1.0, visualWidth - WindowChromeInset);
        var visualChromeHeight = Math.Max(1.0, visualHeight - WindowChromeInset);
        var baseChromeWidth = Math.Max(1.0, _transitionBaseWidth - WindowChromeInset);
        var baseChromeHeight = Math.Max(1.0, _transitionBaseHeight - WindowChromeInset);

        _paperChrome.HorizontalAlignment = HorizontalAlignment.Left;
        _paperChrome.VerticalAlignment = VerticalAlignment.Top;
        _paperChrome.Width = visualChromeWidth;
        _paperChrome.Height = visualChromeHeight;
        if (!ReferenceEquals(_shell.CacheMode, FormTransitionBitmapCache))
        {
            _shell.CacheMode = FormTransitionBitmapCache;
        }
        _shellScale.ScaleX = Math.Max(0.01, visualChromeWidth / baseChromeWidth);
        _shellScale.ScaleY = Math.Max(0.01, visualChromeHeight / baseChromeHeight);
        UpdateTransitionCornerRadius(visualChromeWidth, visualChromeHeight, baseChromeWidth, baseChromeHeight);
    }

    private void ResetTransitionVisuals()
    {
        if (_shell.CacheMode != null)
        {
            _shell.CacheMode = null;
        }
        _paperChrome.Width = double.NaN;
        _paperChrome.Height = double.NaN;
        _paperChrome.HorizontalAlignment = HorizontalAlignment.Stretch;
        _paperChrome.VerticalAlignment = VerticalAlignment.Stretch;
        _shellScale.ScaleX = 1.0;
        _shellScale.ScaleY = 1.0;
        // Restore the full chrome presentation (corner radius, margin, shadow) for the
        // current form + snap state instead of just the corner radius.
        ApplyPaperChromePresentation();
    }

    private void UpdateTransitionCornerRadius(
        double visualChromeWidth,
        double visualChromeHeight,
        double baseChromeWidth,
        double baseChromeHeight)
    {
        var visualChromeMin = Math.Min(visualChromeWidth, visualChromeHeight);
        var expandedChromeMin = Math.Max(1.0, Math.Min(baseChromeWidth, baseChromeHeight));
        var capsuleChromeMin = Math.Max(
            1.0,
            Math.Min(
                PaperLayoutDefaults.CapsuleWidth - WindowChromeInset,
                PaperLayoutDefaults.CapsuleHeight - WindowChromeInset));
        var compactRange = Math.Max(1.0, expandedChromeMin - capsuleChromeMin);
        var compactness = Math.Clamp((expandedChromeMin - visualChromeMin) / compactRange, 0.0, 1.0);
        var compactVisualRadius = Math.Min(CapsuleChromeCornerRadius, visualChromeMin / 2.0);
        var desiredVisualRadius = ExpandedChromeCornerRadius + (compactVisualRadius - ExpandedChromeCornerRadius) * compactness;

        _paperChrome.CornerRadius = new CornerRadius(desiredVisualRadius);
    }

    private static CornerRadius PaperChromeCornerRadiusForState(bool collapsed)
    {
        return new CornerRadius(collapsed ? CapsuleChromeCornerRadius : ExpandedChromeCornerRadius);
    }

    private double CapsuleWindowWidth()
    {
        return Math.Max(CapsuleNormalMinWidth, CapsuleShellWidth() + WindowChromeInset);
    }

    private double CapsuleShellWidth()
    {
        return Math.Ceiling(
            CapsuleLeftPadding +
            MeasureCapsuleIconWidth() +
            MeasureCapsuleTagWidth() +
            CapsuleIconGap +
            MeasureCapsuleTitleWidth() +
            CapsuleNormalCloseWidth +
            CapsuleRightPadding);
    }

    private double MeasureCapsuleTagWidth(double? pixelsPerDip = null)
    {
        var tag = PaperTitles.CleanTag(_paper.Tag);
        if (string.IsNullOrEmpty(tag))
        {
            return 0;
        }

        var textWidth = MeasureCapsuleTextWidth(
            tag,
            CapsuleTagFontSize,
            FontWeights.SemiBold,
            CapsuleLabelFontFamily,
            pixelsPerDip);
        // 4.5px left + 4.5px right padding + 2px border + 1px subpixel guard + CapsuleIconGap
        return Math.Ceiling(textWidth + 12.0) + CapsuleIconGap;
    }

    // The pill window clamps to a minimum width (CapsuleWidth), so for short titles the pill is
    // wider than the raw content. The shell must always fill the pill interior, otherwise it is
    // left-aligned inside the pill and the close button's rounded right corner floats off the
    // pill's actual curve. Pill interior = window width minus the chrome margin on both sides.
    private double CapsuleShellLayoutWidth()
    {
        return Math.Max(CapsuleShellWidth(), CapsuleWindowWidth() - WindowChromeInset);
    }

    private double MeasureCapsuleTitleWidth(bool limitForDeepCapsule = false, double? pixelsPerDip = null)
    {
        var title = _controller.PaperCapsuleTitle(_paper);
        if (limitForDeepCapsule)
        {
            title = LimitTextElements(title, _controller.State.DeepCapsuleTitleMeasureCharacterLimit);
        }

        return MeasureCapsuleTextWidth(
            title,
            CapsuleLabelFontSize,
            CapsuleLabelFontWeight,
            CapsuleLabelFontFamily,
            pixelsPerDip);
    }

    private static string LimitTextElements(string text, int limit)
    {
        if (limit <= 0 || string.IsNullOrEmpty(text))
        {
            return text;
        }

        var indexes = StringInfo.ParseCombiningCharacters(text);
        return indexes.Length <= limit ? text : text[..indexes[limit]];
    }

    // The capsule icon glyph (✓ / ✎) is not a fixed box — its rendered advance width depends
    // on the font and weight. Measure it with the same SemiBold weight it renders at.
    private double MeasureCapsuleIconWidth(double? pixelsPerDip = null)
    {
        _ = pixelsPerDip;
        return Math.Ceiling(Math.Max(11.5, CapsuleIconFontSizeForCurrentPaper()));
    }

    // Single source of truth for "how wide does this text actually render". Uses the same
    // font family and weight the capsule icon/label are bound to, so
    // measurement and rendering never disagree — digits and halfwidth chars get their true
    // advance width.
    private double MeasureCapsuleTextWidth(
        string text,
        double fontSize,
        FontWeight weight,
        FontFamily fontFamily,
        double? pixelsPerDip = null)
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
                WeakTextBrush,
                null,
                AppTypography.TextFormattingMode,
                pixelsPerDip ?? VisualTreeHelper.GetDpi(this).PixelsPerDip);
            return formatted.WidthIncludingTrailingWhitespace;
        }
        catch
        {
            return text.Length * fontSize;
        }
    }

    private double RoundToDevicePixelX(double value)
    {
        return RoundToDevicePixel(value, VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    private double RoundToDevicePixelY(double value)
    {
        return RoundToDevicePixel(value, VisualTreeHelper.GetDpi(this).DpiScaleY);
    }

    private static double RoundToDevicePixel(double value, double scale)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || scale <= 0)
        {
            return value;
        }

        return Math.Round(value * scale, MidpointRounding.AwayFromZero) / scale;
    }

    private void SaveGeometryIfAllowed()
    {
        if (IsPaperFormTransitioning || SuppressGeometrySave)
        {
            return;
        }

        if (_isSnappedPresentation &&
            !_paper.IsCollapsed &&
            !(_controller.State.RememberDeepCapsuleExpandedPosition &&
              ShouldSaveDeepCapsuleExpandedGeometry &&
              WindowState != WindowState.Maximized))
        {
            return;
        }

        _controller.UpdateGeometry(_paper, this);
    }

    internal void SaveGeometryForCurrentPresentation()
    {
        SaveGeometryIfAllowed();
    }

    internal void HideWithoutGeometrySave()
    {
        MoveWindowWithoutGeometrySave(Hide);
    }

    private void MoveWindowWithoutGeometrySave(Action move)
    {
        var wasSuppressing = _suppressGeometrySave;
        _suppressGeometrySave = true;
        try
        {
            move();
        }
        finally
        {
            _suppressGeometrySave = wasSuppressing;
        }
    }

}
