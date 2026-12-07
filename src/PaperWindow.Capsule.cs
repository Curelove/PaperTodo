using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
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
using Separator = System.Windows.Controls.Separator;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using TextBox = System.Windows.Controls.TextBox;
using VerticalAlignment = System.Windows.VerticalAlignment;
using WpfMenuItem = System.Windows.Controls.MenuItem;

namespace PaperTodo;

public sealed partial class PaperWindow
{
    private enum CapsulePointerState
    {
        Idle,
        PendingClick,
        NativeMoving
    }

    private sealed record CapsulePointerSession(DeviceScreenPoint PointerDownScreenPosition);

    private CapsulePointerState _capsulePointerState;
    private CapsulePointerSession? _capsulePointerSession;

    private bool CanDisplayAsCapsule()
    {
        return _controller.CanPaperDisplayAsCapsule(_paper);
    }

    private void RefreshCloseButton()
    {
        if (_closeButton == null)
        {
            return;
        }

        var canCollapse = CanDisplayAsCapsule();
        var targetGlyph = canCollapse ? PaperIconGlyph.CollapseMinus : PaperIconGlyph.CloseCross;
        if (_closeButton.Content is Viewbox existing)
        {
            PaperIcons.SetGlyph(existing, targetGlyph);
        }
        else
        {
            _closeButton.Content = PaperIcons.Create(targetGlyph, AppTypography.Scale(12.5));
        }
        _closeButton.ToolTip = canCollapse
            ? Strings.Get("ToolTipCollapseToCapsule")
            : Strings.Get("ToolTipHideThisPaper");
        _closeButton.Cursor = Cursors.Hand;
    }

    internal void RefreshTagMenusFromController()
    {
        RefreshPaperContextMenus();
    }

    private void RefreshPaperContextMenus()
    {
        if (IsPaperContextMenuInteractionActive)
        {
            _paperContextMenuRefreshPending = true;
            return;
        }

        _paperContextMenuRefreshPending = false;
        unchecked
        {
            _paperContextMenuRevision++;
        }
    }

    private void FlushPendingPaperContextMenuRefresh()
    {
        if (_windowLifecycle != PaperWindowLifecycleState.Alive)
        {
            _paperContextMenuRefreshPending = false;
            return;
        }

        if (!_paperContextMenuRefreshPending || IsPaperContextMenuInteractionActive)
        {
            return;
        }

        RefreshPaperContextMenus();
    }

    public void UpdateCapsuleMode()
    {
        RefreshCloseButton();
        if (!CanDisplayAsCapsule() && _paper.IsCollapsed)
        {
            RestoreFromCapsuleAfterEligibilityLoss();
        }
        else
        {
            RefreshEffectiveTopmost();
        }

        if (_isShellBuilt)
        {
            RefreshPaperContextMenus();
            UpdateTextZoom();
        }
    }

    public void RefreshCapsuleEligibility()
    {
        RefreshCloseButton();
        if (!CanDisplayAsCapsule() && _paper.IsCollapsed)
        {
            RestoreFromCapsuleAfterEligibilityLoss();
            return;
        }

        if (_isShellBuilt)
        {
            RefreshPaperContextMenus();
        }
    }

    private void RestoreFromCapsuleAfterEligibilityLoss()
    {
        var wasDeepCapsulePlaced = HasDeepCapsuleSlotPlacement;
        if (wasDeepCapsulePlaced)
        {
            ShowMainWindowForDeepCapsuleActivation();
        }

        SetCollapsedState(false, animate: true, alignExpandedToDockedEdge: wasDeepCapsulePlaced);
    }

    private bool IsDistinguishEmptyCapsuleEnabled() =>
        EmptyCapsuleVisualModes.Normalize(_controller.State.EmptyCapsuleVisualMode) != EmptyCapsuleVisualModes.Off;

    private string EffectiveEmptyCapsuleVisualMode()
    {
        var configured = EmptyCapsuleVisualModes.Normalize(_controller.State.EmptyCapsuleVisualMode);
        if (configured == EmptyCapsuleVisualModes.Off || IsCurrentScriptCapsule() || !_liveIsEmpty)
        {
            return EmptyCapsuleVisualModes.Off;
        }

        return configured;
    }

    internal void RefreshCapsuleEmptyStateIfChanged()
    {
        var isEmpty = _controller.IsPaperEmpty(_paper);
        if (isEmpty == _liveIsEmpty)
        {
            return;
        }

        _liveIsEmpty = isEmpty;
        ApplyCapsuleEmptyVisuals();
    }

    public void UpdateEmptyCapsuleVisualMode()
    {
        _liveIsEmpty = _controller.IsPaperEmpty(_paper);
        ApplyCapsuleEmptyVisuals();
    }

    private void ApplyCapsuleEmptyVisuals()
    {
        ApplyNormalCapsuleEmptyVisuals();
        if (_paper.IsCollapsed && _paperChrome != null)
        {
            ApplyPaperChromePresentation();
        }

        _edgeCapsuleHost?.UpdateEmptyVisualState(
            CurrentCapsuleIconKind(),
            EffectiveEmptyCapsuleVisualMode(),
            IsDistinguishEmptyCapsuleEnabled());
    }

    private void ApplyNormalCapsuleEmptyVisuals()
    {
        var emptyMode = EffectiveEmptyCapsuleVisualMode();
        var distinguishEnabled = IsDistinguishEmptyCapsuleEnabled();
        var isEmptyVisual = emptyMode != EmptyCapsuleVisualModes.Off;
        var emphasized = _isNormalCapsuleHovered;

        if (_capsuleIconView != null)
        {
            PaperIcons.SetGlyph(_capsuleIconView, PaperIcons.ForCapsuleKind(CurrentCapsuleIconKind(), isEmptyVisual));
            var sz = Math.Max(11.5, CapsuleIconFontSizeForCurrentPaper());
            _capsuleIconView.Width = sz;
            _capsuleIconView.Height = sz;
            var iconBrush = emptyMode switch
            {
                EmptyCapsuleVisualModes.Mist => emphasized ? BrightWeakTextBrush : Theme.EmptyCapsuleMistIconBrush,
                EmptyCapsuleVisualModes.Dashed => emphasized ? BrightWeakTextBrush : Theme.EmptyCapsuleDashedIconBrush,
                _ => distinguishEnabled ? Theme.CapsuleFilledIconBrush : BrightWeakTextBrush
            };
            PaperIcons.SetBrush(_capsuleIconView, iconBrush);
        }

        if (_capsuleLabelText != null)
        {
            _capsuleLabelText.Foreground = emptyMode switch
            {
                EmptyCapsuleVisualModes.Mist => emphasized ? WeakTextBrush : Theme.EmptyCapsuleMistTextBrush,
                EmptyCapsuleVisualModes.Dashed => emphasized ? WeakTextBrush : Theme.EmptyCapsuleDashedTextBrush,
                _ => distinguishEnabled ? Theme.CapsuleFilledTextBrush : WeakTextBrush
            };
        }

        if (_capsuleTagBadge != null)
        {
            _capsuleTagBadge.Opacity = emptyMode switch
            {
                EmptyCapsuleVisualModes.Mist => emphasized ? 1.0 : 0.68,
                EmptyCapsuleVisualModes.Dashed => emphasized ? 1.0 : 0.78,
                _ => 1.0
            };
        }
    }

    private void SetNormalCapsuleHovered(bool hovered)
    {
        if (_isNormalCapsuleHovered == hovered)
        {
            return;
        }

        _isNormalCapsuleHovered = hovered;
        ApplyNormalCapsuleEmptyVisuals();
        if (_paper.IsCollapsed && _paperChrome != null)
        {
            ApplyPaperChromePresentation();
        }
    }

    private void RefreshCapsuleLabel()
    {
        _liveIsEmpty = _controller.IsPaperEmpty(_paper);
        if (_capsuleLabelText != null)
        {
            var tooltip = _controller.PaperTooltipText(_paper);
            _capsuleLabelText.Text = _controller.PaperCapsuleTitle(_paper);
            _capsuleLabelText.ToolTip = tooltip;
            if (_capsuleTagBadge != null && _capsuleTagText != null)
            {
                var tag = PaperTitles.CleanTag(_paper.Tag);
                var hasTag = !string.IsNullOrEmpty(tag);
                _capsuleTagText.Text = tag;
                _capsuleTagText.Foreground = TextBrush;
                _capsuleTagText.FontFamily = CapsuleLabelFontFamily;
                _capsuleTagText.FontSize = CapsuleTagFontSize;
                _capsuleTagBadge.Background = CapsuleTagBgBrush;
                _capsuleTagBadge.BorderBrush = CapsuleTagBorderBrush;
                _capsuleTagBadge.ToolTip = tooltip;
                _capsuleTagBadge.Visibility = hasTag ? Visibility.Visible : Visibility.Collapsed;
            }
            ApplyNormalCapsuleEmptyVisuals();
            if (_capsuleShell != null)
            {
                _capsuleShell.Width = CapsuleShellLayoutWidth();
            }
            ApplyCurrentCollapsedCapsuleWidth();
            UpdateCapsuleClosePlacement();
        }

        RefreshDeepCapsuleSlotLabel();
    }

    private void RefreshDeepCapsuleSlotLabel()
    {
        if (_edgeCapsuleHost == null)
        {
            return;
        }

        _edgeCapsuleHost.SetLabel(
            _controller.PaperCapsuleTitle(_paper),
            _controller.PaperTooltipText(_paper),
            _paper.Tag);
        _edgeCapsuleHost.UpdateEmptyVisualState(
            CurrentCapsuleIconKind(),
            EffectiveEmptyCapsuleVisualMode(),
            IsDistinguishEmptyCapsuleEnabled());
        ScheduleDeepCapsuleSlotMeasureRefresh();
    }

    private void UpdateCapsuleClosePlacement()
    {
        if (_capsuleCloseArea != null)
        {
            _capsuleCloseArea.Width = CapsuleNormalCloseWidth;
            _capsuleCloseArea.Margin = new Thickness(0);
        }

        if (_capsuleCloseGlyphOffset != null)
        {
            _capsuleCloseGlyphOffset.X = CapsuleCloseGlyphNormalOffset;
        }

        if (_capsuleShell != null)
        {
            _capsuleShell.Width = CapsuleShellLayoutWidth();
        }
    }

    private DeviceScreenPoint CapsulePointerScreenPosition(MouseEventArgs e)
    {
        if (_capsuleShell != null && PresentationSource.FromVisual(_capsuleShell) != null)
        {
            return DeviceScreenPoint.FromPoint(_capsuleShell.PointToScreen(e.GetPosition(_capsuleShell)));
        }

        return DeviceScreenPoint.FromPoint(PointToScreen(e.GetPosition(this)));
    }

    private void BeginCapsulePointerInteraction(DeviceScreenPoint pointerDownScreenPosition)
    {
        if (_capsulePointerState != CapsulePointerState.Idle)
        {
            CancelCapsulePointerInteraction();
        }

        _capsulePointerSession = new CapsulePointerSession(pointerDownScreenPosition);
        _capsulePointerState = CapsulePointerState.PendingClick;
    }

    private void SetCapsulePointerState(CapsulePointerState state)
    {
        if (state != CapsulePointerState.Idle && _capsulePointerSession == null)
        {
            throw new InvalidOperationException($"Capsule pointer state {state} requires a session.");
        }

        _capsulePointerState = state;
        if (state == CapsulePointerState.Idle)
        {
            _capsulePointerSession = null;
        }
    }

    private void CancelCapsulePointerInteraction()
    {
        if (_capsulePointerState == CapsulePointerState.Idle)
        {
            return;
        }

        SetCapsulePointerState(CapsulePointerState.Idle);
        if (_capsuleLeftArea?.IsMouseCaptured == true)
        {
            _capsuleLeftArea.ReleaseMouseCapture();
        }
    }

    private void BuildCapsuleShell()
    {
        _capsuleShell = new Grid
        {
            Width = CapsuleShellLayoutWidth(),
            Height = 30,
            Background = Brushes.Transparent
        };
        _capsuleShell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _capsuleShell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftArea = new Border
        {
            Background = Brushes.Transparent,
            // Concentric with the capsule pill's left end.
            CornerRadius = new CornerRadius(CapsuleInnerCornerRadius, 0, 0, CapsuleInnerCornerRadius),
            Cursor = Cursors.Hand
        };

        var leftStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            // Hug the left edge (with a small inset) instead of centering, so the icon
            // doesn't float in the middle of the left area with dead space beside it.
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(CapsuleLeftPadding, 0, 0, 0)
        };

        var iconView = PaperIcons.Create(
            PaperIcons.ForCapsuleKind(CurrentCapsuleIconKind()),
            Math.Max(11.5, CapsuleIconFontSizeForCurrentPaper()),
            BrightWeakTextBrush);
        iconView.VerticalAlignment = VerticalAlignment.Center;
        _capsuleIconView = iconView;
        leftStack.Children.Add(iconView);

        var capsuleTagText = new TextBlock
        {
            Foreground = TextBrush,
            FontFamily = CapsuleLabelFontFamily,
            FontSize = CapsuleTagFontSize,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        AppTypography.ApplyTextRendering(capsuleTagText);
        var capsuleTagBadge = new Border
        {
            Background = CapsuleTagBgBrush,
            BorderBrush = CapsuleTagBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(RadiusSmall),
            Padding = new Thickness(4.5, 0.5, 4.5, 0.5),
            Margin = new Thickness(CapsuleIconGap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            SnapsToDevicePixels = true,
            Child = capsuleTagText
        };
        _capsuleTagText = capsuleTagText;
        _capsuleTagBadge = capsuleTagBadge;
        leftStack.Children.Add(capsuleTagBadge);

        _capsuleLabelText = new TextBlock
        {
            Foreground = WeakTextBrush,
            // Explicit font so the rendered title matches the measured width.
            FontFamily = CapsuleLabelFontFamily,
            FontSize = CapsuleLabelFontSize,
            FontWeight = CapsuleLabelFontWeight,
            Margin = new Thickness(CapsuleIconGap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        RefreshCapsuleLabel();
        leftStack.Children.Add(_capsuleLabelText);

        leftArea.Child = leftStack;

        leftArea.MouseEnter += (_, _) =>
        {
            leftArea.Background = HoverBrush;
            SetNormalCapsuleHovered(true);
        };
        leftArea.MouseLeave += (_, _) =>
        {
            leftArea.Background = Brushes.Transparent;
            SetNormalCapsuleHovered(_capsuleCloseArea?.IsMouseOver == true);
        };

        leftArea.PreviewMouseLeftButtonDown += (s, e) =>
        {
            BeginCapsulePointerInteraction(CapsulePointerScreenPosition(e));
            leftArea.CaptureMouse();
            e.Handled = true;
        };

        leftArea.PreviewMouseMove += (s, e) =>
        {
            if (_capsulePointerState != CapsulePointerState.PendingClick ||
                _capsulePointerSession == null)
            {
                return;
            }

            var currentScreenPos = CapsulePointerScreenPosition(e);
            if (WindowWorkAreaHelper.ExceedsDragThreshold(
                    _capsulePointerSession.PointerDownScreenPosition,
                    currentScreenPos,
                    this))
            {
                SetCapsulePointerState(CapsulePointerState.NativeMoving);

                leftArea.ReleaseMouseCapture();
                leftArea.Background = Brushes.Transparent;
                leftArea.Cursor = Cursors.SizeAll;

                try
                {
                    _collapsedFromMaximized = false;
                    DragMove();
                }
                catch (InvalidOperationException)
                {
                    // Ignore if mouse state changed unexpectedly
                }
                finally
                {
                    SetCapsulePointerState(CapsulePointerState.Idle);
                    leftArea.Cursor = Cursors.Hand;
                    ClearCapsuleInteractionKeyboardFocus();
                }

                e.Handled = true;
            }
        };

        leftArea.PreviewMouseLeftButtonUp += (s, e) =>
        {
            if (_capsulePointerState == CapsulePointerState.PendingClick)
            {
                SetCapsulePointerState(CapsulePointerState.Idle);
                leftArea.ReleaseMouseCapture();

                try
                {
                    ActivateFromCollapsedCapsule();
                }
                finally
                {
                    ClearCapsuleInteractionKeyboardFocus();
                }
                e.Handled = true;
            }
        };

        leftArea.LostMouseCapture += (s, e) =>
        {
            if (_capsulePointerState == CapsulePointerState.PendingClick)
            {
                SetCapsulePointerState(CapsulePointerState.Idle);
            }
        };

        AttachLazyPaperContextMenu(leftArea, forDeepCapsuleSlot: false);
        _capsuleLeftArea = leftArea;

        Grid.SetColumn(leftArea, 0);
        _capsuleShell.Children.Add(leftArea);

        var closeGlyphOffset = new TranslateTransform(0, 0);
        var closeGlyph = PaperIcons.Create(
            PaperIconGlyph.CloseCross,
            Math.Max(10.5, CapsuleIconFontSizeForCurrentPaper() - 1.5),
            WeakTextBrush);
        closeGlyph.HorizontalAlignment = HorizontalAlignment.Center;
        closeGlyph.VerticalAlignment = VerticalAlignment.Center;
        closeGlyph.RenderTransform = closeGlyphOffset;
        _capsuleCloseIconView = closeGlyph;
        _capsuleCloseGlyphOffset = closeGlyphOffset;

        var capsuleClose = new Border
        {
            Width = CapsuleNormalCloseWidth,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent,
            // Concentric with the capsule pill's right edge.
            CornerRadius = new CornerRadius(0, CapsuleInnerCornerRadius, CapsuleInnerCornerRadius, 0),
            Cursor = Cursors.Hand,
            ToolTip = Strings.Get("ToolTipHideThisPaper"),
            Child = closeGlyph
        };
        _capsuleCloseArea = capsuleClose;
        AttachLazyPaperContextMenu(capsuleClose, forDeepCapsuleSlot: false);
        UpdateCapsuleClosePlacement();
        capsuleClose.MouseEnter += (_, _) =>
        {
            leftArea.Background = Brushes.Transparent;
            capsuleClose.Background = HoverBrush;
            PaperIcons.SetBrush(closeGlyph, TextBrush);
            SetNormalCapsuleHovered(true);
        };
        capsuleClose.MouseLeave += (_, _) =>
        {
            capsuleClose.Background = Brushes.Transparent;
            PaperIcons.SetBrush(closeGlyph, WeakTextBrush);
            capsuleClose.Opacity = 1.0;
            SetNormalCapsuleHovered(leftArea.IsMouseOver);
        };
        capsuleClose.MouseLeftButtonDown += (_, e) =>
        {
            capsuleClose.Opacity = 0.72;
            e.Handled = true;
        };
        capsuleClose.MouseLeftButtonUp += (_, e) =>
        {
            capsuleClose.Opacity = 1.0;
            _controller.HidePaper(_paper);
            ClearCapsuleInteractionKeyboardFocus();
            e.Handled = true;
        };

        Grid.SetColumn(capsuleClose, 1);
        _capsuleShell.Children.Add(capsuleClose);
    }

    public void SetCollapsedState(
        bool collapsed,
        bool animate = true,
        bool saveGeometry = true,
        bool alignExpandedToDockedEdge = false,
        bool activateOnExpand = false)
        => SetCollapsedStateCore(
            collapsed,
            animate,
            saveGeometry,
            alignExpandedToDockedEdge,
            activateOnExpand,
            programmaticOrigin: null);

    private void SetCollapsedStateCore(
        bool collapsed,
        bool animate,
        bool saveGeometry,
        bool alignExpandedToDockedEdge,
        bool activateOnExpand,
        ProgrammaticPaperExpansionOrigin? programmaticOrigin)
    {
        if (_windowLifecycle != PaperWindowLifecycleState.Alive ||
            (!collapsed && activateOnExpand && !_paper.IsVisible))
        {
            return;
        }
        EnsureShellBuilt();
        animate = animate && AnimationHelper.IsEnabled;

        if (collapsed && !CanDisplayAsCapsule())
        {
            if (_paper.IsCollapsed)
            {
                SetCollapsedState(false, animate, saveGeometry, alignExpandedToDockedEdge);
            }
            else
            {
                RefreshCloseButton();
                RefreshPaperContextMenus();
            }
            return;
        }

        if (_paper.IsCollapsed == collapsed)
        {
            return;
        }

        double? interruptedVisualWidth = null;
        double? interruptedVisualHeight = null;
        if (IsPaperFormTransitioning)
        {
            // Capture the actually rendered chrome, not the top-level Window size. During a
            // collapse the HWND remains expanded while the chrome is scaled toward the capsule;
            // using Window.Width here made a reversed transition jump to an endpoint first.
            interruptedVisualWidth = IsFiniteWindowCoordinate(_paperChrome.Width)
                ? _paperChrome.Width + WindowChromeInset
                : Width;
            interruptedVisualHeight = IsFiniteWindowCoordinate(_paperChrome.Height)
                ? _paperChrome.Height + WindowChromeInset
                : Height;
            double currentShellOpacity = _shell.Opacity;
            double currentCapsuleOpacity = _capsuleShell.Opacity;

            _shell.Opacity = currentShellOpacity;
            _capsuleShell.Opacity = currentCapsuleOpacity;

            // Clear ongoing animations safely
            BeginAnimation(TransitionProgressProperty, null);
            _shell.BeginAnimation(UIElement.OpacityProperty, null);
            _capsuleShell.BeginAnimation(UIElement.OpacityProperty, null);
            ResetTransitionVisuals();

            _shell.Width = double.NaN;
            _shell.Height = double.NaN;
        }

        PrepareForFormTransition();
        BeginPaperFormTransition(collapsed);
        var transitionGeneration = ++_collapseTransitionGeneration;
        var shouldRestoreCollapseStartPosition = collapsed &&
            IsVisible &&
            WindowState == WindowState.Normal &&
            IsFiniteWindowCoordinate(Left) &&
            IsFiniteWindowCoordinate(Top);
        var collapseStartLeft = shouldRestoreCollapseStartPosition ? Left : 0;
        var collapseStartTop = shouldRestoreCollapseStartPosition ? Top : 0;

        var capsuleWidth = CapsuleWindowWidth();
        double targetWidth = collapsed ? capsuleWidth : _paper.Width;
        double targetHeight = collapsed ? PaperLayoutDefaults.CapsuleHeight : _paper.Height;
        var usesDeepCapsuleMode = _paper.IsVisible && _controller.State.UseCapsuleMode && _controller.State.UseDeepCapsuleMode;
        var arrangeDeepCapsulesAfterCollapse = collapsed && usesDeepCapsuleMode;
        if (collapsed)
        {
            var wasMaximized = WindowState == WindowState.Maximized;
            var wasSnapped = _isSnappedPresentation;
            if (saveGeometry &&
                usesDeepCapsuleMode &&
                _controller.State.RememberDeepCapsuleExpandedPosition &&
                CanDisplayAsCapsule() &&
                !interruptedVisualWidth.HasValue &&
                IsVisible &&
                WindowState != WindowState.Minimized &&
                !wasMaximized)
            {
                _controller.UpdateDeepCapsuleExpandedGeometry(_paper, this);
            }
            // Reversing an expansion before its restore completes must retain the original
            // maximized intent, including a restore deferred while another app has focus.
            _collapsedFromMaximized |= wasMaximized;
            // Collapsing ends the snap relationship: a collapsed paper is a free capsule, so it
            // should expand back to its own recorded paper size — NOT re-snap. So we do not
            // remember the snap tile for restore here (only maximized windows are restored, via
            // _collapsedFromMaximized). Clearing the snapped flag also lets geometry save resume.
            EndSnapRelationshipForCollapse();
            // Both maximized AND Windows-snapped windows keep a native "restore rect". After we
            // shrink the WPF window to a capsule, that native memory still says "paper-sized", so
            // the next DragMove would make Windows un-snap/un-maximize the tiny capsule back to
            // full size mid-drag. Clear the native state now (SW_RESTORE). Suppress geometry save
            // so the transient restored rect isn't written over the paper's saved size.
            if (wasMaximized || wasSnapped)
            {
                MoveWindowWithoutGeometrySave(() =>
                {
                    WindowNative.RestoreNativeWindow(this);
                    if (wasMaximized)
                    {
                        WindowState = WindowState.Normal;
                    }
                });
            }
        }

        var wasDeepCapsulePlaced = HasDeepCapsuleSlotPlacement;
        var expandingFromDeepCapsuleEdge = !collapsed && usesDeepCapsuleMode && wasDeepCapsulePlaced;
        var arrangeDeepCapsulesAfterExpand = expandingFromDeepCapsuleEdge;
        var keepDeepCapsuleSlotReservation = !collapsed
            && expandingFromDeepCapsuleEdge
            && usesDeepCapsuleMode
            && _controller.State.ShowDeepCapsuleWhileExpanded
            && CanDisplayAsCapsule();
        var returningToHiddenDeepCapsuleSlot = collapsed
            && usesDeepCapsuleMode
            && ExpandedFromDeepCapsuleEdge
            && !_controller.State.ShowDeepCapsuleWhileExpanded;
        PaperRestoreGeometry? rememberedDeepCapsuleExpandedGeometry = null;
        // An explicit open origin outranks edge history; edge-driven expansion still restores it.
        if (programmaticOrigin == null &&
            expandingFromDeepCapsuleEdge &&
            _controller.TryGetRememberedDeepCapsuleExpandedGeometry(_paper, targetWidth, targetHeight, out var rememberedGeometry))
        {
            rememberedDeepCapsuleExpandedGeometry = rememberedGeometry;
            targetWidth = rememberedGeometry.WidthDip;
            targetHeight = rememberedGeometry.HeightDip;
        }
        double finalTargetWidth = rememberedDeepCapsuleExpandedGeometry?.WidthDip ?? RoundToDevicePixelX(targetWidth);
        double finalTargetHeight = rememberedDeepCapsuleExpandedGeometry?.HeightDip ?? RoundToDevicePixelY(targetHeight);

        _paper.IsCollapsed = collapsed;
        var expandedWidth = collapsed ? RoundToDevicePixelX(Width) : finalTargetWidth;
        var expandedHeight = collapsed ? RoundToDevicePixelY(Height) : finalTargetHeight;
        if (animate)
        {
            _transitionBaseWidth = expandedWidth;
            _transitionBaseHeight = expandedHeight;
            _startTransitionWidth = interruptedVisualWidth ?? (collapsed ? expandedWidth : capsuleWidth);
            _startTransitionHeight = interruptedVisualHeight ?? (collapsed ? expandedHeight : PaperLayoutDefaults.CapsuleHeight);
            _targetTransitionWidth = collapsed ? finalTargetWidth : expandedWidth;
            _targetTransitionHeight = collapsed ? finalTargetHeight : expandedHeight;

            // Prepare the first shape before native movement can change DPI and run layout.
            // Otherwise a full-sized paper can render before the capsule-sized start frame.
            _shell.Width = Math.Max(0, expandedWidth - WindowChromeInset);
            _shell.Height = Math.Max(0, expandedHeight - WindowChromeInset);
            TransitionProgress = 0.0;
            UpdateTransitionVisuals(0.0);
            if (!collapsed)
            {
                _shell.Opacity = 0.0;
                _capsuleShell.Opacity = 1.0;
            }
        }

        if (animate && !collapsed && activateOnExpand)
        {
            // The initial capsule-sized shape is ready. Take the user's activation before
            // queue handoff or native placement can publish the first expansion frame.
            TryActivateAfterCapsuleInteraction(transitionGeneration);
            // Activated handlers can synchronously hide, close or reverse this transition.
            // Continuing afterwards would start a stale animation for an obsolete action.
            if (transitionGeneration != _collapseTransitionGeneration ||
                _windowLifecycle != PaperWindowLifecycleState.Alive || !IsPaperFormTransitioning)
            {
                return;
            }
        }

        if (!collapsed)
        {
            ChangeEdgeCapsulePaperForm(
                EdgeCapsulePaperForm.Expanded,
                keepDeepCapsuleSlotReservation);
            if (_controller.State.ShowDeepCapsuleWhileExpanded &&
                _controller.CanPaperDisplayAsCapsule(_paper) &&
                (expandingFromDeepCapsuleEdge || _controller.State.UseDeepCapsuleMode))
            {
                MarkEdgeCapsuleOpenedFromEdge();
            }
            if (programmaticOrigin is { } targetPlacement)
            {
                MoveWindowWithoutGeometrySave(() => MoveMainWindowToProgrammaticExpansionOrigin(targetPlacement));
            }
            else if (alignExpandedToDockedEdge || expandingFromDeepCapsuleEdge)
            {
                var requiredEdgeInset = keepDeepCapsuleSlotReservation
                    ? ExpandedDeepCapsuleVisibleWidth() + DeepCapsuleGap
                    : 0;
                MoveWindowWithoutGeometrySave(() =>
                {
                    if (rememberedDeepCapsuleExpandedGeometry is not PaperRestoreGeometry rememberedPlacement ||
                        !TryApplyRememberedDeepCapsuleExpandedGeometry(rememberedPlacement))
                    {
                        AlignExpandedToDockedEdge(finalTargetWidth, finalTargetHeight, requiredEdgeInset);
                    }
                });
            }
            if (arrangeDeepCapsulesAfterExpand)
            {
                if (keepDeepCapsuleSlotReservation && HasDeepCapsuleSlotPlacement)
                {
                    RequestEdgeCapsulePresentation(
                        animate,
                        EdgeCapsuleTransitionReason.State,
                        EdgeCapsuleLayout.HorizontalResizeMilliseconds);
                }
                else
                {
                    _controller.ArrangeDeepCapsules(animate: true);
                }
            }
        }
        else
        {
            if (wasDeepCapsulePlaced)
            {
                if (ChangeEdgeCapsulePaperForm(
                        EdgeCapsulePaperForm.Collapsed,
                        reserveWhileExpanded: false))
                {
                    RequestEdgeCapsulePresentation(
                        animate,
                        EdgeCapsuleTransitionReason.State,
                        EdgeCapsuleLayout.HorizontalResizeMilliseconds);
                }
            }
            if (usesDeepCapsuleMode && !wasDeepCapsulePlaced && !returningToHiddenDeepCapsuleSlot)
            {
                _controller.ArrangeDeepCapsules(animate: false);
            }
        }

        RefreshEffectiveTopmost();
        // Keep the same native surface through the form animation. Changing taskbar
        // membership here can make WPF hide/show its old cached bitmap before layout settles.
        // Hidden preparation, completion and cancellation update membership instead.
        _controller.MarkDirty();

        if (collapsed)
        {
            RefreshCapsuleLabel();
            _capsuleShell.Visibility = Visibility.Visible;
        }
        else
        {
            _shell.Visibility = Visibility.Visible;

            // Restore note images before the expand fade so i: markers are not briefly exposed
            // while rendering is still suspended from the prior collapsed state.
            if (_paper.Type == PaperTypes.Note)
            {
                PrepareForShow();
            }

            if (_paper.Type == PaperTypes.Todo)
            {
                RebuildTodoRows();
            }
        }

        // Shadow/margin/corner selection is form-aware and snap-aware; centralize it so a
        // null Effect (snap suppression) can't make the local `is DropShadowEffect` update
        // silently no-op and leave the wrong shadow parameters on the capsule/expanded form.
        ApplyPaperChromePresentation();
        RestoreCollapseStartPositionIfNeeded(shouldRestoreCollapseStartPosition, collapseStartLeft, collapseStartTop);

        if (animate)
        {
            if (!collapsed)
            {
                Width = expandedWidth;
                Height = expandedHeight;
            }

            var easeOut = AnimationHelper.PrimaryEase;
            var collapseFadeMs = AnimationHelper.ScaleDurationMs(CollapseShellFadeMilliseconds, 30);
            var collapseResizeMs = AnimationHelper.ScaleDurationMs(CollapseResizeMilliseconds, 55);
            var expandCapsuleFadeMs = AnimationHelper.ScaleDurationMs(ExpandCapsuleFadeOutMilliseconds, 30);
            var expandShellFadeMs = AnimationHelper.ScaleDurationMs(ExpandShellFadeInMilliseconds, 50);
            var expandTotalMs = AnimationHelper.ScaleDurationMs(ExpandAnimationMilliseconds, 70);

            var progressAnim = new System.Windows.Media.Animation.DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(collapsed ? collapseResizeMs : expandTotalMs),
                BeginTime = collapsed ? TimeSpan.FromMilliseconds(collapseFadeMs) : TimeSpan.Zero,
                EasingFunction = easeOut
            };

            if (collapsed)
            {
                _shell.Opacity = 1.0;
                _capsuleShell.Opacity = 0.0;

                var fadeOutShell = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = 1.0,
                    To = 0.0,
                    Duration = TimeSpan.FromMilliseconds(collapseFadeMs),
                    EasingFunction = AnimationHelper.SmoothEase
                };
                _shell.BeginAnimation(UIElement.OpacityProperty, fadeOutShell);

                var fadeInCapsule = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = 0.0,
                    To = 1.0,
                    Duration = TimeSpan.FromMilliseconds(collapseResizeMs),
                    BeginTime = TimeSpan.FromMilliseconds(collapseFadeMs),
                    EasingFunction = AnimationHelper.SmoothEase
                };
                _capsuleShell.BeginAnimation(UIElement.OpacityProperty, fadeInCapsule);
            }
            else
            {
                _shell.Opacity = 0.0;

                _capsuleShell.Opacity = 1.0;

                var fadeOutCapsule = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = 1.0,
                    To = 0.0,
                    Duration = TimeSpan.FromMilliseconds(expandCapsuleFadeMs),
                    EasingFunction = AnimationHelper.SmoothEase
                };
                _capsuleShell.BeginAnimation(UIElement.OpacityProperty, fadeOutCapsule);

                var fadeInShell = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = 0.0,
                    To = 1.0,
                    Duration = TimeSpan.FromMilliseconds(expandShellFadeMs),
                    BeginTime = TimeSpan.FromMilliseconds(expandCapsuleFadeMs),
                    EasingFunction = AnimationHelper.SmoothEase
                };
                _shell.BeginAnimation(UIElement.OpacityProperty, fadeInShell);
            }

            progressAnim.Completed += (s, e) =>
            {
                if (transitionGeneration != _collapseTransitionGeneration ||
                    _windowLifecycle != PaperWindowLifecycleState.Alive)
                {
                    return;
                }

                // 1. Set local values before clearing animations to prevent snapping/flicker
                TransitionProgress = 1.0;
                UpdateTransitionVisuals(1.0);

                if (collapsed)
                {
                    _shell.Opacity = 0.0;
                    _capsuleShell.Opacity = 1.0;
                    _shell.Visibility = Visibility.Collapsed;
                }
                else
                {
                    _capsuleShell.Opacity = 0.0;
                    _capsuleShell.Visibility = Visibility.Collapsed;
                    _shell.Opacity = 1.0;
                }

                if (collapsed)
                {
                    MinWidth = capsuleWidth;
                    MinHeight = PaperLayoutDefaults.CapsuleHeight;
                    ResizeMode = ResizeMode.NoResize;
                }
                else
                {
                    MinWidth = PaperLayoutDefaults.MinWidth;
                    MinHeight = PaperLayoutDefaults.MinHeight;
                    ResizeMode = ResizeMode.CanResizeWithGrip;
                }

                Width = finalTargetWidth;
                Height = finalTargetHeight;
                // Re-measure at the final window size before removing the visual scale.
                UpdateLayout();

                // 2. Clear animations
                BeginAnimation(TransitionProgressProperty, null);
                _shell.BeginAnimation(UIElement.OpacityProperty, null);
                _capsuleShell.BeginAnimation(UIElement.OpacityProperty, null);
                ResetTransitionVisuals();

                // 3. Unlock shell layout
                _shell.Width = double.NaN;
                _shell.Height = double.NaN;

                CompletePaperFormTransition(collapsed);
                ApplyCurrentCollapsedCapsuleWidth();
                // Re-judge snap state and force re-apply: transition-time position messages
                // were guarded off, and ResetTransitionVisuals rewrote the corner radius.
                RefreshSnappedPresentation(forceApply: true);
                if (saveGeometry)
                {
                    _controller.UpdateGeometry(_paper, this);
                }
                if (arrangeDeepCapsulesAfterCollapse)
                {
                    _controller.ArrangeDeepCapsules(animate: true);
                    ClearEdgeCapsuleOpenOrigin();
                    HideMainWindowForDeepCapsuleRest();
                }
                if (!collapsed)
                {
                    TryRestoreMaximizedStateAfterExpand();
                }
                UpdateTaskbarVisibility();
            };

            BeginAnimation(TransitionProgressProperty, progressAnim);
        }
        else
        {
            BeginAnimation(TransitionProgressProperty, null);
            _shell.BeginAnimation(UIElement.OpacityProperty, null);
            _capsuleShell.BeginAnimation(UIElement.OpacityProperty, null);
            ResetTransitionVisuals();

            TransitionProgress = 0.0;

            if (collapsed)
            {
                _shell.Visibility = Visibility.Collapsed;
                _shell.Opacity = 0;
                _capsuleShell.Visibility = Visibility.Visible;
                _capsuleShell.Opacity = 1;

                MinWidth = capsuleWidth;
                MinHeight = PaperLayoutDefaults.CapsuleHeight;
                ResizeMode = ResizeMode.NoResize;
            }
            else
            {
                _shell.Visibility = Visibility.Visible;
                _shell.Opacity = 1;
                _capsuleShell.Visibility = Visibility.Collapsed;
                _capsuleShell.Opacity = 0;

                MinWidth = PaperLayoutDefaults.MinWidth;
                MinHeight = PaperLayoutDefaults.MinHeight;
                ResizeMode = ResizeMode.CanResizeWithGrip;
            }

            _shell.Width = double.NaN;
            _shell.Height = double.NaN;

            Width = finalTargetWidth;
            Height = finalTargetHeight;

            CompletePaperFormTransition(collapsed);
            ApplyCurrentCollapsedCapsuleWidth();
            // Same as the animated path: re-judge and force re-apply after the transition
            // rewrote the chrome visuals.
            RefreshSnappedPresentation(forceApply: true);
            if (saveGeometry)
            {
                _controller.UpdateGeometry(_paper, this);
            }
            if (arrangeDeepCapsulesAfterCollapse)
            {
                _controller.ArrangeDeepCapsules(animate: true);
                ClearEdgeCapsuleOpenOrigin();
                HideMainWindowForDeepCapsuleRest();
            }
            if (!collapsed)
            {
                TryRestoreMaximizedStateAfterExpand();
            }
            UpdateTaskbarVisibility();
            if (!collapsed && activateOnExpand)
            {
                TryActivateAfterCapsuleInteraction(transitionGeneration);
            }
        }

        RefreshPaperContextMenus();
        _controller.RefreshTodoRowsForLinkedNote(_paper.Id);

        if (!collapsed && activateOnExpand)
        {
            QueueRestoreFocusAfterExpandInteraction(transitionGeneration);
        }
    }

    private bool IsCurrentExpandInteraction(int transitionGeneration)
    {
        return transitionGeneration == _collapseTransitionGeneration &&
            _windowLifecycle == PaperWindowLifecycleState.Alive &&
            _paper.IsVisible && !_paper.IsCollapsed && IsVisible &&
            _controller.FullscreenAvoidanceWindowFor(this) == IntPtr.Zero;
    }

    private bool TryActivateAfterCapsuleInteraction(int transitionGeneration)
    {
        if (!IsCurrentExpandInteraction(transitionGeneration))
        {
            return false;
        }

        if (_controller.ShouldGuardWindowActivationForFullscreen(this))
        {
            SyncFullscreenActivationPolicy();
            RefreshEffectiveTopmost();
            WindowNative.BringToFrontNoActivate(this);
            return false;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        // A NOACTIVATE edge host can leave WPF IsActive stale. The system foreground HWND
        // is the authority, and only this synchronous explicit interaction may change it.
        if (WindowNative.ForegroundWindow != handle)
        {
            base.Activate();
            if (!IsCurrentExpandInteraction(transitionGeneration))
            {
                return false;
            }
            if (WindowNative.ForegroundWindow != handle)
            {
                WindowNative.TrySetForegroundWindow(handle);
            }
        }

        if (!IsCurrentExpandInteraction(transitionGeneration) || WindowNative.ForegroundWindow != handle)
        {
            return false;
        }
        Focus();
        return true;
    }

    private void QueueRestoreFocusAfterExpandInteraction(int transitionGeneration)
    {
        // Mouse-up clears native keyboard focus after this method returns. Restore only
        // focus while this interaction still owns foreground; never queue a new activation.
        Dispatcher.BeginInvoke(
            (Action)(() =>
            {
                if (!IsCurrentExpandInteraction(transitionGeneration) ||
                    WindowNative.ForegroundWindow != new WindowInteropHelper(this).Handle)
                {
                    return;
                }

                Focus();
            }),
            System.Windows.Threading.DispatcherPriority.Send);
    }

    // WPF maximization activates its HWND even when ShowActivated is false. Restore only
    // while this paper owns foreground; otherwise the existing capture survives until the
    // user activates the expanded paper again. No delayed callback may acquire foreground.
    private void TryRestoreMaximizedStateAfterExpand()
    {
        if (!_collapsedFromMaximized ||
            !_controller.IsRunning ||
            _windowLifecycle != PaperWindowLifecycleState.Alive ||
            IsPaperFormTransitioning ||
            _paper.IsCollapsed || !_paper.IsVisible || !IsVisible ||
            _controller.FullscreenAvoidanceWindowFor(this) != IntPtr.Zero ||
            WindowNative.ForegroundWindow != new WindowInteropHelper(this).Handle)
        {
            return;
        }

        // Clear before changing native state: maximization can synchronously raise Activated.
        _collapsedFromMaximized = false;
        MoveWindowWithoutGeometrySave(() => WindowState = WindowState.Maximized);
    }

    // A collapsed paper is a free capsule. Clear both the active snap presentation and the
    // delayed hide/show restore cache so a later ShowPaper cannot resurrect the old tile.
    private void EndSnapRelationshipForCollapse()
    {
        _snappedPresentationBoundsForRestore = null;
        _isSnappedPresentation = false;
    }

    private void RestoreCollapseStartPositionIfNeeded(bool shouldRestore, double startLeft, double startTop)
    {        if (!shouldRestore ||
            !IsFiniteWindowCoordinate(Left) ||
            !IsFiniteWindowCoordinate(Top))
        {
            return;
        }

        const double tolerance = 0.5;
        if (Math.Abs(Left - startLeft) <= tolerance &&
            Math.Abs(Top - startTop) <= tolerance)
        {
            return;
        }

        MoveWindowWithoutGeometrySave(() =>
        {
            Left = startLeft;
            Top = startTop;
        });
    }

    private static bool IsFiniteWindowCoordinate(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value);
    }

}
