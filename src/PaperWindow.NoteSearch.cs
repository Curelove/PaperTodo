using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace PaperTodo;

public sealed partial class PaperWindow
{
    private const int LargeNoteSearchDebounceThreshold = 80_000;
    private const int VkF = 0x46;
    private const int VkF3 = 0x72;

    private Grid? _noteBodyContainer;
    private Grid? _noteBodySlot;
    private Border? _noteSearchHost;
    private FrameworkElement? _noteSearchLeadingIcon;
    private TextBox? _noteSearchInputBox;
    private TextBlock? _noteSearchPlaceholderText;
    private TextBlock? _noteSearchCountText;
    private Button? _noteSearchCaseButton;
    private Button? _noteSearchPrevButton;
    private Button? _noteSearchNextButton;
    private Button? _noteSearchCloseButton;

    private DispatcherTimer? _noteSearchDebounceTimer;
    private bool _noteSearchPendingScroll;
    private bool _isNoteSearchOpen;
    private bool _noteSearchMatchCase;
    private bool _noteSearchReturnToEditor;
    private bool _suppressNoteSearchTextChanged;
    private int[] _noteSearchMatchOffsets = Array.Empty<int>();
    private int _noteSearchActiveIndex = -1;
    private Action? _showNoteEditor;

    internal bool IsNoteSearchOpen => _isNoteSearchOpen;

    private UIElement BuildNoteBodyContainer(UIElement initialNoteBody)
    {
        var container = _noteBodyContainer = new Grid();
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var searchBar = BuildNoteSearchBar();
        Grid.SetRow(searchBar, 0);
        Panel.SetZIndex(searchBar, 30);
        container.Children.Add(searchBar);

        var bodySlot = _noteBodySlot = new Grid();
        Panel.SetZIndex(initialNoteBody, 1);
        bodySlot.Children.Add(initialNoteBody);
        Grid.SetRow(bodySlot, 1);
        container.Children.Add(bodySlot);

        return container;
    }

    private Border BuildNoteSearchBar()
    {
        var host = _noteSearchHost = new Border
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(8, 2, 8, 3),
            Padding = new Thickness(7, 2.5, 4, 2.5),
            CornerRadius = new CornerRadius(RadiusBlock),
            BorderThickness = new Thickness(1),
            Background = Theme.SearchBarBackgroundBrush,
            BorderBrush = PaperBorderBrush,
            SnapsToDevicePixels = true
        };

        var row = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var searchIcon = _noteSearchLeadingIcon = CreateSearchMagnifierGlyph();
        searchIcon.Margin = new Thickness(0, 0, 5, 0);
        searchIcon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(searchIcon, 0);
        row.Children.Add(searchIcon);

        var inputHost = new Grid
        {
            MinWidth = 36,
            VerticalAlignment = VerticalAlignment.Center
        };

        var placeholder = _noteSearchPlaceholderText = new TextBlock
        {
            Text = Strings.Get("NoteSearchPlaceholder"),
            Foreground = WeakTextBrush,
            FontFamily = AppTypography.UiFontFamily,
            FontSize = AppTypography.Scale(11.5),
            Opacity = 0.72,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsHitTestVisible = false
        };

        var inputBox = _noteSearchInputBox = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = TextBrush,
            CaretBrush = TextBrush,
            FontFamily = AppTypography.UiFontFamily,
            FontSize = AppTypography.Scale(11.5),
            MaxLength = 500,
            Padding = new Thickness(0, 1, 0, 1),
            VerticalContentAlignment = VerticalAlignment.Center,
            FocusVisualStyle = null
        };
        // PaperWindow suspends WPF's default IME store at the window root for AvalonEdit's custom
        // IMM32 bridge; re-enable WPF TSF input explicitly on this standard TextBox so Chinese
        // Pinyin and Japanese/Korean IME composition work cleanly inside the search bar.
        InputMethod.SetIsInputMethodSuspended(inputBox, false);
        InputMethod.SetIsInputMethodEnabled(inputBox, true);

        inputBox.GotKeyboardFocus += (_, _) => UpdateNoteSearchChromeVisuals();
        inputBox.LostKeyboardFocus += (_, _) => UpdateNoteSearchChromeVisuals();
        inputBox.TextChanged += (_, _) =>
        {
            placeholder.Visibility = string.IsNullOrEmpty(inputBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (_suppressNoteSearchTextChanged || !_isNoteSearchOpen)
            {
                return;
            }

            ScheduleOrExecuteNoteSearch(scrollToMatch: true);
        };

        inputBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Return)
            {
                if (Keyboard.Modifiers == ModifierKeys.Shift)
                {
                    FindPreviousNoteMatch(selectInEditor: false);
                    e.Handled = true;
                }
                else if (Keyboard.Modifiers == ModifierKeys.None)
                {
                    FindNextNoteMatch(selectInEditor: false);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.None)
            {
                FindNextNoteMatch(selectInEditor: false);
                e.Handled = true;
            }
            else if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.None)
            {
                FindPreviousNoteMatch(selectInEditor: false);
                e.Handled = true;
            }
        };

        inputHost.Children.Add(placeholder);
        inputHost.Children.Add(inputBox);
        Grid.SetColumn(inputHost, 1);
        row.Children.Add(inputHost);

        var countText = _noteSearchCountText = new TextBlock
        {
            Foreground = WeakTextBrush,
            FontFamily = AppTypography.UiFontFamily,
            FontSize = AppTypography.Scale(10.5),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 3, 0),
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(countText, 2);
        row.Children.Add(countText);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var caseButton = _noteSearchCaseButton = CreateNoteSearchActionButton(
            content: new TextBlock
            {
                Text = "Aa",
                FontFamily = AppTypography.UiFontFamily,
                FontSize = AppTypography.Scale(10.5),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            },
            toolTip: Strings.Get("ToolTipNoteSearchMatchCase"),
            width: 22);
        caseButton.Click += (_, _) =>
        {
            _noteSearchMatchCase = !_noteSearchMatchCase;
            UpdateNoteSearchCaseButtonVisuals();
            FlushNoteSearchDebounce();
            ExecuteNoteSearch(scrollToMatch: true, preferForwardFromAnchor: true);
        };

        var prevButton = _noteSearchPrevButton = CreateNoteSearchActionButton(
            content: CreateSearchVectorIcon("M 3.2,8.2 L 6.5,4.8 L 9.8,8.2"),
            toolTip: Strings.Get("ToolTipNoteSearchPrevious"),
            width: 20);
        prevButton.Click += (_, _) =>
            FindPreviousNoteMatch(selectInEditor: _noteBox?.IsKeyboardFocusWithin == true);

        var nextButton = _noteSearchNextButton = CreateNoteSearchActionButton(
            content: CreateSearchVectorIcon("M 3.2,4.8 L 6.5,8.2 L 9.8,4.8"),
            toolTip: Strings.Get("ToolTipNoteSearchNext"),
            width: 20);
        nextButton.Click += (_, _) =>
            FindNextNoteMatch(selectInEditor: _noteBox?.IsKeyboardFocusWithin == true);

        var closeButton = _noteSearchCloseButton = CreateNoteSearchActionButton(
            content: CreateSearchVectorIcon("M 3.8,3.8 L 9.2,9.2 M 9.2,3.8 L 3.8,9.2"),
            toolTip: Strings.Get("ToolTipNoteSearchClose"),
            width: 20);
        closeButton.Click += (_, _) => CloseNoteSearch(restoreFocus: true);

        actions.Children.Add(caseButton);
        actions.Children.Add(prevButton);
        actions.Children.Add(nextButton);
        actions.Children.Add(closeButton);

        Grid.SetColumn(actions, 3);
        row.Children.Add(actions);

        host.Child = row;
        host.SizeChanged += (_, _) => UpdateNoteSearchResponsiveLayout();
        UpdateNoteSearchCaseButtonVisuals();
        UpdateNoteSearchChromeVisuals();
        return host;
    }

    private Button CreateNoteSearchActionButton(UIElement content, string toolTip, double width)
    {
        var button = new Button
        {
            Width = width,
            Height = 20,
            Margin = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Focusable = false,
            FocusVisualStyle = null,
            ToolTip = toolTip,
            Content = content
        };

        var template = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "BtnBorder";
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(RadiusControl));
        borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        borderFactory.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);
        template.VisualTree = borderFactory;
        button.Template = template;

        button.MouseEnter += (_, _) => RefreshNoteSearchActionButtonVisual(button);
        button.MouseLeave += (_, _) => RefreshNoteSearchActionButtonVisual(button);
        RefreshNoteSearchActionButtonVisual(button);
        return button;
    }

    private void RefreshNoteSearchActionButtonVisual(Button button)
    {
        var isCaseActive = ReferenceEquals(button, _noteSearchCaseButton) && _noteSearchMatchCase;
        var isHover = button.IsMouseOver;

        if (isCaseActive)
        {
            button.Background = HoverBrush;
            button.BorderBrush = Theme.ActiveBrush;
        }
        else if (isHover)
        {
            button.Background = HoverBrush;
            button.BorderBrush = Brushes.Transparent;
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
        }

        var foreground = isCaseActive || isHover ? TextBrush : WeakTextBrush;
        if (button.Content is TextBlock tb)
        {
            tb.Foreground = isCaseActive ? Theme.ActiveBrush : foreground;
        }
        else if (button.Content is Path path)
        {
            path.Stroke = foreground;
        }
    }

    private FrameworkElement CreateSearchMagnifierGlyph()
    {
        var path = new Path
        {
            Width = 12,
            Height = 12,
            Stretch = Stretch.None,
            Stroke = WeakTextBrush,
            StrokeThickness = 1.35,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Geometry.Parse("M 5.2,1.6 A 3.6,3.6 0 1 1 5.19,1.6 Z M 7.9,7.9 L 10.8,10.8"),
            IsHitTestVisible = false
        };
        return path;
    }

    private Path CreateSearchVectorIcon(string geometryData)
    {
        return new Path
        {
            Width = 13,
            Height = 13,
            Stretch = Stretch.None,
            Stroke = WeakTextBrush,
            StrokeThickness = 1.35,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = Geometry.Parse(geometryData),
            IsHitTestVisible = false
        };
    }

    private void UpdateNoteSearchResponsiveLayout()
    {
        if (_noteSearchHost == null)
        {
            return;
        }

        var width = _noteSearchHost.ActualWidth;
        if (!double.IsFinite(width) || width <= 0)
        {
            return;
        }

        if (_noteSearchCaseButton != null)
        {
            _noteSearchCaseButton.Visibility = width < 205 ? Visibility.Collapsed : Visibility.Visible;
        }

        if (_noteSearchLeadingIcon != null)
        {
            _noteSearchLeadingIcon.Visibility = width < 180 ? Visibility.Collapsed : Visibility.Visible;
        }

        var hideNavArrows = width < 150;
        if (_noteSearchPrevButton != null)
        {
            _noteSearchPrevButton.Visibility = hideNavArrows ? Visibility.Collapsed : Visibility.Visible;
        }
        if (_noteSearchNextButton != null)
        {
            _noteSearchNextButton.Visibility = hideNavArrows ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    internal void OpenNoteSearch()
    {
        if (_paper.Type != PaperTypes.Note ||
            _paper.IsCollapsed ||
            IsPaperFormTransitioning ||
            _windowLifecycle != PaperWindowLifecycleState.Alive)
        {
            return;
        }

        EnsureShellBuilt();
        if (_noteSearchHost == null || _noteSearchInputBox == null)
        {
            return;
        }

        var wasOpen = _isNoteSearchOpen;
        if (!wasOpen)
        {
            _noteSearchReturnToEditor = _noteBox != null &&
                !_noteBox.IsPreviewMode &&
                _noteBox.IsKeyboardFocusWithin;
            _isNoteSearchOpen = true;
            _noteSearchHost.Visibility = Visibility.Visible;
            if (AnimationHelper.IsEnabled)
            {
                _noteSearchHost.Opacity = 0;
                AnimationHelper.GetTranslateTransform(_noteSearchHost).Y = -5;
                AnimationHelper.FadeIn(_noteSearchHost, 145);
                AnimationHelper.TranslateTo(_noteSearchHost, 0, 0, 155, AnimationHelper.PrimaryEase);
            }
            else
            {
                _noteSearchHost.Opacity = 1;
            }
            _noteBodyContainer?.UpdateLayout();
        }

        if (_noteBox is { SelectionLength: > 0, Document: not null } box)
        {
            var maxSelectionSeed = Math.Min(box.SelectionLength, 250);
            var clampedStart = Math.Clamp(box.SelectionStart, 0, box.Document.TextLength);
            var clampedLen = Math.Clamp(maxSelectionSeed, 0, box.Document.TextLength - clampedStart);
            if (clampedLen > 0)
            {
                var selected = box.Document.GetText(clampedStart, clampedLen);
                if (!string.IsNullOrEmpty(selected) &&
                    selected.IndexOfAny(['\r', '\n']) < 0 &&
                    !string.Equals(selected, _noteSearchInputBox.Text, StringComparison.Ordinal))
                {
                    _suppressNoteSearchTextChanged = true;
                    _noteSearchInputBox.Text = selected;
                    _suppressNoteSearchTextChanged = false;
                }
            }
        }

        FlushNoteSearchDebounce();
        ExecuteNoteSearch(scrollToMatch: true, preferForwardFromAnchor: true);

        _controller.EnterFullscreenTypingSession(this);
        if (!IsActive)
        {
            Activate();
        }

        InputMethod.SetIsInputMethodSuspended(_noteSearchInputBox, false);
        InputMethod.SetIsInputMethodEnabled(_noteSearchInputBox, true);
        _noteSearchInputBox.Focus();
        Keyboard.Focus(_noteSearchInputBox);
        _noteSearchInputBox.SelectAll();
        UpdateNoteSearchChromeVisuals();
    }

    internal void CloseNoteSearch(bool restoreFocus = true)
    {
        StopNoteSearchDebounce();

        if (!_isNoteSearchOpen && (_noteSearchHost == null || _noteSearchHost.Visibility != Visibility.Visible))
        {
            _noteBox?.ClearSearchHighlights();
            return;
        }

        _isNoteSearchOpen = false;
        var shouldRestoreEditor = restoreFocus &&
            (_noteSearchReturnToEditor || (_noteBox != null && !_noteBox.IsPreviewMode));
        var activeOffset = _noteSearchActiveIndex >= 0 && _noteSearchActiveIndex < _noteSearchMatchOffsets.Length
            ? _noteSearchMatchOffsets[_noteSearchActiveIndex]
            : (int?)null;

        _noteSearchReturnToEditor = false;
        _noteSearchMatchOffsets = Array.Empty<int>();
        _noteSearchActiveIndex = -1;

        if (_noteSearchHost != null)
        {
            _noteSearchHost.Visibility = Visibility.Collapsed;
        }

        _noteBox?.ClearSearchHighlights();
        UpdateNoteSearchStatusVisuals();
        UpdateNoteSearchChromeVisuals();

        if (!restoreFocus || _windowLifecycle != PaperWindowLifecycleState.Alive || _paper.IsCollapsed)
        {
            if (!HasActiveTextInputFocus())
            {
                _controller.ExitFullscreenTypingSession(this);
            }
            return;
        }

        if (shouldRestoreEditor && _noteBox != null)
        {
            _controller.EnterFullscreenTypingSession(this);
            _showNoteEditor?.Invoke();
            if (activeOffset.HasValue)
            {
                var target = Math.Clamp(activeOffset.Value, 0, _noteBox.DocumentTextLength);
                _noteBox.CaretIndex = target;
                _noteBox.Select(target, 0);
            }
            _noteBox.FocusEditor();
        }
        else
        {
            Keyboard.ClearFocus();
            _showNotePreview?.Invoke();
            if (!HasActiveTextInputFocus())
            {
                _controller.ExitFullscreenTypingSession(this);
            }
        }
    }

    internal void FindNextNoteMatch(bool selectInEditor = false)
    {
        if (!_isNoteSearchOpen)
        {
            return;
        }

        FlushNoteSearchDebounce();
        var count = _noteSearchMatchOffsets.Length;
        if (count <= 0 || _noteBox == null)
        {
            return;
        }

        _noteSearchActiveIndex = _noteSearchActiveIndex < 0
            ? 0
            : (_noteSearchActiveIndex + 1) % count;
        _noteBox.SetActiveSearchMatchIndex(_noteSearchActiveIndex);
        _noteBox.ScrollToSearchMatch(
            _noteSearchMatchOffsets[_noteSearchActiveIndex],
            CurrentNoteSearchQueryLength(),
            selectInEditor);
        UpdateNoteSearchStatusVisuals();
    }

    internal void FindPreviousNoteMatch(bool selectInEditor = false)
    {
        if (!_isNoteSearchOpen)
        {
            return;
        }

        FlushNoteSearchDebounce();
        var count = _noteSearchMatchOffsets.Length;
        if (count <= 0 || _noteBox == null)
        {
            return;
        }

        _noteSearchActiveIndex = _noteSearchActiveIndex <= 0
            ? count - 1
            : _noteSearchActiveIndex - 1;
        _noteBox.SetActiveSearchMatchIndex(_noteSearchActiveIndex);
        _noteBox.ScrollToSearchMatch(
            _noteSearchMatchOffsets[_noteSearchActiveIndex],
            CurrentNoteSearchQueryLength(),
            selectInEditor);
        UpdateNoteSearchStatusVisuals();
    }

    private void NotifyNoteTextChangedForSearch()
    {
        if (!_isNoteSearchOpen)
        {
            return;
        }

        ScheduleOrExecuteNoteSearch(scrollToMatch: false);
    }

    private void ReattachNoteSearchToCurrentBox()
    {
        if (!_isNoteSearchOpen || _noteBox == null)
        {
            return;
        }

        FlushNoteSearchDebounce();
        ExecuteNoteSearch(scrollToMatch: false, preferForwardFromAnchor: true);
    }

    private void ScheduleOrExecuteNoteSearch(bool scrollToMatch)
    {
        var docLength = _noteBox?.DocumentTextLength ?? 0;
        if (docLength < LargeNoteSearchDebounceThreshold)
        {
            StopNoteSearchDebounce();
            ExecuteNoteSearch(scrollToMatch, preferForwardFromAnchor: true);
            return;
        }

        _noteSearchPendingScroll |= scrollToMatch;
        if (_noteSearchDebounceTimer == null)
        {
            _noteSearchDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(65)
            };
            _noteSearchDebounceTimer.Tick += (_, _) => FlushNoteSearchDebounce();
        }

        _noteSearchDebounceTimer.Stop();
        _noteSearchDebounceTimer.Start();
    }

    private void FlushNoteSearchDebounce()
    {
        if (_noteSearchDebounceTimer is not { IsEnabled: true })
        {
            return;
        }

        var scroll = _noteSearchPendingScroll;
        _noteSearchPendingScroll = false;
        _noteSearchDebounceTimer.Stop();
        if (_isNoteSearchOpen)
        {
            ExecuteNoteSearch(scrollToMatch: scroll, preferForwardFromAnchor: true);
        }
    }

    private void StopNoteSearchDebounce()
    {
        _noteSearchPendingScroll = false;
        _noteSearchDebounceTimer?.Stop();
    }

    private void ExecuteNoteSearch(bool scrollToMatch, bool preferForwardFromAnchor)
    {
        var box = _noteBox;
        var query = _noteSearchInputBox?.Text ?? "";
        if (!_isNoteSearchOpen || box == null || string.IsNullOrEmpty(query))
        {
            _noteSearchMatchOffsets = Array.Empty<int>();
            _noteSearchActiveIndex = -1;
            box?.ClearSearchHighlights();
            UpdateNoteSearchStatusVisuals();
            UpdateNoteSearchChromeVisuals();
            return;
        }

        var anchorOffset = _noteSearchActiveIndex >= 0 && _noteSearchActiveIndex < _noteSearchMatchOffsets.Length
            ? _noteSearchMatchOffsets[_noteSearchActiveIndex]
            : Math.Clamp(box.CaretOffset, 0, box.DocumentTextLength);

        var matches = MarkdownTextBox.FindSearchMatchOffsets(box.Text, query, _noteSearchMatchCase);
        _noteSearchMatchOffsets = matches;

        if (matches.Length == 0)
        {
            _noteSearchActiveIndex = -1;
            box.ClearSearchHighlights();
            UpdateNoteSearchStatusVisuals();
            UpdateNoteSearchChromeVisuals();
            return;
        }

        _noteSearchActiveIndex = MarkdownTextBox.FindNearestSearchMatchIndex(
            matches,
            anchorOffset,
            preferForwardFromAnchor);

        box.SetSearchHighlights(matches, query.Length, _noteSearchActiveIndex);
        if (scrollToMatch && _noteSearchActiveIndex >= 0)
        {
            box.ScrollToSearchMatch(
                matches[_noteSearchActiveIndex],
                query.Length,
                selectInEditor: false);
        }

        UpdateNoteSearchStatusVisuals();
        UpdateNoteSearchChromeVisuals();
    }

    private int CurrentNoteSearchQueryLength()
        => _noteSearchInputBox?.Text?.Length ?? 0;

    private void UpdateNoteSearchStatusVisuals()
    {
        if (_noteSearchCountText == null)
        {
            return;
        }

        var query = _noteSearchInputBox?.Text ?? "";
        if (!_isNoteSearchOpen || string.IsNullOrEmpty(query))
        {
            _noteSearchCountText.Text = "";
            _noteSearchCountText.ToolTip = null;
            _noteSearchCountText.Visibility = Visibility.Collapsed;
            return;
        }

        _noteSearchCountText.Visibility = Visibility.Visible;
        if (_noteSearchMatchOffsets.Length == 0)
        {
            _noteSearchCountText.Text = Strings.Get("NoteSearchNoMatches");
            _noteSearchCountText.Foreground = Theme.DangerBrush;
            _noteSearchCountText.ToolTip = Strings.Get("ToolTipNoteSearchNoMatches");
        }
        else
        {
            var displayIndex = Math.Clamp(_noteSearchActiveIndex + 1, 1, _noteSearchMatchOffsets.Length);
            _noteSearchCountText.Text = Strings.Format(
                "NoteSearchCountFormat",
                displayIndex,
                _noteSearchMatchOffsets.Length);
            _noteSearchCountText.Foreground = WeakTextBrush;
            _noteSearchCountText.ToolTip = null;
        }
    }

    private void UpdateNoteSearchCaseButtonVisuals()
    {
        if (_noteSearchCaseButton != null)
        {
            RefreshNoteSearchActionButtonVisual(_noteSearchCaseButton);
        }
    }

    private void UpdateNoteSearchChromeVisuals()
    {
        if (_noteSearchHost == null)
        {
            return;
        }

        _noteSearchHost.Background = Theme.SearchBarBackgroundBrush;
        var hasNoMatchWarning = _isNoteSearchOpen &&
            !string.IsNullOrEmpty(_noteSearchInputBox?.Text) &&
            _noteSearchMatchOffsets.Length == 0;

        if (hasNoMatchWarning)
        {
            _noteSearchHost.BorderBrush = Theme.Danger(155);
        }
        else if (_noteSearchInputBox?.IsKeyboardFocusWithin == true)
        {
            _noteSearchHost.BorderBrush = Theme.CapsuleFocusBorderBrush;
        }
        else
        {
            _noteSearchHost.BorderBrush = PaperBorderBrush;
        }
    }

    private void UpdateNoteSearchTheme()
    {
        if (_noteSearchHost == null)
        {
            return;
        }

        if (_noteSearchLeadingIcon is Path leadingPath)
        {
            leadingPath.Stroke = WeakTextBrush;
        }

        if (_noteSearchPlaceholderText != null)
        {
            _noteSearchPlaceholderText.Foreground = WeakTextBrush;
        }

        if (_noteSearchInputBox != null)
        {
            _noteSearchInputBox.Foreground = TextBrush;
            _noteSearchInputBox.CaretBrush = TextBrush;
        }

        if (_noteSearchCaseButton != null)
        {
            RefreshNoteSearchActionButtonVisual(_noteSearchCaseButton);
        }
        if (_noteSearchPrevButton != null)
        {
            RefreshNoteSearchActionButtonVisual(_noteSearchPrevButton);
        }
        if (_noteSearchNextButton != null)
        {
            RefreshNoteSearchActionButtonVisual(_noteSearchNextButton);
        }
        if (_noteSearchCloseButton != null)
        {
            RefreshNoteSearchActionButtonVisual(_noteSearchCloseButton);
        }

        UpdateNoteSearchStatusVisuals();
        UpdateNoteSearchChromeVisuals();
    }

    private void UpdateNoteSearchTypography()
    {
        if (_noteSearchPlaceholderText != null)
        {
            _noteSearchPlaceholderText.FontFamily = AppTypography.UiFontFamily;
            _noteSearchPlaceholderText.FontSize = AppTypography.Scale(11.5);
        }

        if (_noteSearchInputBox != null)
        {
            _noteSearchInputBox.FontFamily = AppTypography.UiFontFamily;
            _noteSearchInputBox.FontSize = AppTypography.Scale(11.5);
        }

        if (_noteSearchCountText != null)
        {
            _noteSearchCountText.FontFamily = AppTypography.UiFontFamily;
            _noteSearchCountText.FontSize = AppTypography.Scale(10.5);
        }

        if (_noteSearchCaseButton?.Content is TextBlock caseText)
        {
            caseText.FontFamily = AppTypography.UiFontFamily;
            caseText.FontSize = AppTypography.Scale(10.5);
        }
    }

    private bool TryHandleNoteSearchWindowKey(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != WmKeyDown ||
            _windowLifecycle != PaperWindowLifecycleState.Alive ||
            _paper.Type != PaperTypes.Note ||
            _paper.IsCollapsed ||
            IsPaperFormTransitioning)
        {
            return false;
        }

        var vk = wParam.ToInt32();
        var modifiers = Keyboard.Modifiers;

        if (vk == VkF && modifiers == ModifierKeys.Control)
        {
            var isRepeat = (lParam.ToInt64() & (1L << 30)) != 0;
            if (!isRepeat)
            {
                OpenNoteSearch();
            }
            return true;
        }

        if (!_isNoteSearchOpen)
        {
            return false;
        }

        if (vk == VkF3 && (modifiers == ModifierKeys.None || modifiers == ModifierKeys.Shift))
        {
            var selectInEditor = _noteBox?.IsKeyboardFocusWithin == true;
            if (modifiers == ModifierKeys.Shift)
            {
                FindPreviousNoteMatch(selectInEditor);
            }
            else
            {
                FindNextNoteMatch(selectInEditor);
            }
            return true;
        }

        if (vk == VkEscape && modifiers == ModifierKeys.None)
        {
            if (_isEditingTitle && _titleEditBox?.IsKeyboardFocusWithin == true)
            {
                EndTitleEdit(commit: false);
                return true;
            }

            if (_noteBox?.HasSelectedImageReference == true)
            {
                _noteBox.ClearImageSelection();
                return true;
            }

            CloseNoteSearch(restoreFocus: true);
            return true;
        }

        return false;
    }

    private bool TryHandleNoteSearchPreviewKeyDown(KeyEventArgs e)
    {
        if (_windowLifecycle != PaperWindowLifecycleState.Alive ||
            _paper.Type != PaperTypes.Note ||
            _paper.IsCollapsed ||
            IsPaperFormTransitioning)
        {
            return false;
        }

        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.F && modifiers == ModifierKeys.Control)
        {
            if (!e.IsRepeat)
            {
                OpenNoteSearch();
            }
            return true;
        }

        if (!_isNoteSearchOpen)
        {
            return false;
        }

        if (e.Key == Key.F3 && (modifiers == ModifierKeys.None || modifiers == ModifierKeys.Shift))
        {
            var selectInEditor = _noteBox?.IsKeyboardFocusWithin == true;
            if (modifiers == ModifierKeys.Shift)
            {
                FindPreviousNoteMatch(selectInEditor);
            }
            else
            {
                FindNextNoteMatch(selectInEditor);
            }
            return true;
        }

        if (e.Key == Key.Escape && modifiers == ModifierKeys.None)
        {
            if (_isEditingTitle && _titleEditBox?.IsKeyboardFocusWithin == true)
            {
                return false;
            }

            if (_noteBox?.HasSelectedImageReference == true)
            {
                return false;
            }

            CloseNoteSearch(restoreFocus: true);
            return true;
        }

        return false;
    }
}
