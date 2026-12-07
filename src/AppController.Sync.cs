using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PaperTodo.Sync;
using Application = System.Windows.Application;

namespace PaperTodo;

public sealed partial class AppController
{
    private CrossSyncService? _crossSync;
    private bool _applyingRemoteSync;

    internal CrossSyncService CrossSync =>
        _crossSync ??= InitializeCrossSyncService();

    private CrossSyncService InitializeCrossSyncService()
    {
        var svc = new CrossSyncService(AppDataDirectory.Current);
        svc.RemoteChangesReceived += OnRemoteSyncChangesReceived;
        svc.StatusChanged += OnCrossSyncStatusChanged;
        svc.LedgerChanged += OnCrossSyncLedgerChanged;
        return svc;
    }

    private void StartCrossSyncIfEnabled()
    {
        if (IsExiting) return;
        CrossSync.StartIfEnabled(State);
    }

    private void StopCrossSync()
    {
        var svc = _crossSync;
        _crossSync = null;
        if (svc == null) return;
        svc.RemoteChangesReceived -= OnRemoteSyncChangesReceived;
        svc.StatusChanged -= OnCrossSyncStatusChanged;
        svc.LedgerChanged -= OnCrossSyncLedgerChanged;
        svc.Dispose();
    }

    private void NotifyCrossSyncStateSaved()
    {
        if (_applyingRemoteSync || IsExiting || _crossSync == null)
        {
            return;
        }

        _crossSync.NotifyLocalStateChanged(State);
    }

    private void NotifyCrossSyncPaperDeleted(PaperData paper)
    {
        if (_applyingRemoteSync || IsExiting || _crossSync == null)
        {
            return;
        }

        _crossSync.NotifyLocalPaperDeleted(paper);
    }

    private void OnCrossSyncStatusChanged(CrossSyncConnectionState state, string detail)
    {
        if (IsExiting) return;
        Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
        {
            if (!IsExiting && _settingsWindow != null && _settingsPage == SettingsPage.Sync)
            {
                RefreshSettingsWindowContent();
            }
        }));
    }

    private void OnCrossSyncLedgerChanged()
    {
        if (IsExiting) return;
        Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
        {
            if (!IsExiting && _settingsWindow != null && _settingsPage == SettingsPage.Sync)
            {
                RefreshSettingsWindowContent();
            }
        }));
    }

    private void OnRemoteSyncChangesReceived(RemoteSyncChanges changes)
    {
        if (IsExiting) return;
        Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
        {
            if (!IsExiting)
            {
                ApplyRemoteSyncChangesOnUiThread(changes);
            }
        }));
    }

    private void ApplyRemoteSyncChangesOnUiThread(RemoteSyncChanges changes)
    {
        var wasApplying = _applyingRemoteSync;
        var wasSuppressingDirty = _suppressDirty;
        _applyingRemoteSync = true;
        _suppressDirty = true;

        var anyMutated = false;
        var needArrangeCapsules = false;

        try
        {
            if (changes.UpdatedSavedTags != null)
            {
                State.SavedPaperTags = changes.UpdatedSavedTags
                    .Select(PaperTitles.CleanTag)
                    .Where(t => !string.IsNullOrEmpty(t))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                State.SavedPaperTagsInitialized = true;
                anyMutated = true;
            }

            foreach (var paperId in changes.TrashedOrPurgedPaperIds)
            {
                var existing = State.Papers.FirstOrDefault(p => p.Id == paperId);
                if (existing == null) continue;

                existing.IsVisible = false;
                NextVisibilityAnimationVersion(existing.Id);
                if (_windows.TryGetValue(existing.Id, out var win))
                {
                    win.CloseForReal(saveBeforeClose: false);
                    _windows.Remove(existing.Id);
                }

                State.Papers.RemoveAll(p => p.Id == paperId);
                _visibilityAnimationVersions.Remove(paperId);
                ClearTodoLinksToNote(paperId);
                anyMutated = true;
                needArrangeCapsules = true;
            }

            var arrivalMode = SyncArrivalModes.Normalize(CrossSync.ConfigSnapshot.NewPaperArrivalMode);

            foreach (var remote in changes.UpsertedPapers)
            {
                var existing = State.Papers.FirstOrDefault(p => p.Id == remote.Id);
                if (existing != null)
                {
                    // Strictly update CONTENT & portable metadata only — NEVER overwrite PC screen
                    // geometry, monitor assignment, collapsed state, or desktop topmost flag.
                    var typeChanged = !string.Equals(existing.Type, remote.Type, StringComparison.Ordinal);
                    existing.Type = remote.Type == PaperTypes.Todo ? PaperTypes.Todo : PaperTypes.Note;
                    existing.Title = remote.Title ?? "";
                    existing.Tag = PaperTitles.CleanTag(remote.Tag);

                    if (existing.Type == PaperTypes.Note)
                    {
                        existing.Content = remote.Content ?? "";
                    }
                    else
                    {
                        MergeTodoItemsPreservingPcLinks(existing, remote.Items);
                    }

                    if (!string.IsNullOrEmpty(existing.Tag) && !State.SavedPaperTags.Contains(existing.Tag, StringComparer.Ordinal))
                    {
                        State.SavedPaperTags.Add(existing.Tag);
                    }

                    // Respect explicit desktop visibility toggle from mobile without popping up full windows.
                    var visibilityChanged = existing.IsVisible != remote.PcVisible;
                    if (visibilityChanged)
                    {
                        existing.IsVisible = remote.PcVisible;
                        if (existing.IsVisible)
                        {
                            // Keep safely collapsed as edge capsule when revived from mobile so it never steals focus.
                            if (State.UseCapsuleMode)
                            {
                                existing.IsCollapsed = true;
                            }

                            GetOrCreatePaperWindow(existing, deferShellConstruction: true);
                        }
                        else if (_windows.ContainsKey(existing.Id))
                        {
                            HidePaper(existing);
                        }

                        needArrangeCapsules = true;
                    }
                    else if (_windows.TryGetValue(existing.Id, out var existingWin))
                    {
                        if (typeChanged)
                        {
                            existingWin.CloseForReal(saveBeforeClose: false);
                            _windows.Remove(existing.Id);
                            if (existing.IsVisible)
                            {
                                GetOrCreatePaperWindow(existing, deferShellConstruction: existing.IsCollapsed);
                                needArrangeCapsules = true;
                            }
                        }
                        else
                        {
                            existingWin.ApplyRemoteSyncUpdate();
                        }
                    }

                    anyMutated = true;
                }
                else
                {
                    if (State.Papers.Count >= MaxPaperCount)
                    {
                        continue;
                    }

                    var arriveAsEdgeCapsule = arrivalMode == SyncArrivalModes.EdgeCapsule && remote.PcVisible;
                    var newPaper = new PaperData
                    {
                        Id = remote.Id,
                        Type = remote.Type == PaperTypes.Todo ? PaperTypes.Todo : PaperTypes.Note,
                        Title = remote.Title ?? "",
                        Tag = PaperTitles.CleanTag(remote.Tag),
                        Content = remote.Type == PaperTypes.Note ? (remote.Content ?? "") : "",
                        Width = remote.Type == PaperTypes.Note ? PaperLayoutDefaults.NoteDefaultWidth : PaperLayoutDefaults.TodoDefaultWidth,
                        Height = remote.Type == PaperTypes.Note ? PaperLayoutDefaults.NoteDefaultHeight : PaperLayoutDefaults.TodoDefaultHeight,
                        IsVisible = arriveAsEdgeCapsule,
                        IsCollapsed = State.UseCapsuleMode,
                        CapsuleSide = DeepCapsuleSides.Normalize(State.DeepCapsuleSide),
                        CapsuleMonitorDeviceName = WindowWorkAreaHelper.NormalizeQueueMonitorDeviceName(State.DeepCapsuleMonitorDeviceName)
                    };

                    if (newPaper.Type == PaperTypes.Todo)
                    {
                        MergeTodoItemsPreservingPcLinks(newPaper, remote.Items);
                    }

                    if (!string.IsNullOrEmpty(newPaper.Tag) && !State.SavedPaperTags.Contains(newPaper.Tag, StringComparer.Ordinal))
                    {
                        State.SavedPaperTags.Add(newPaper.Tag);
                    }

                    PlacePaperInWorkArea(newPaper, EdgeCapsuleLayout.WorkAreaForQueue(newPaper.CapsuleMonitorDeviceName), State.Papers.Count);
                    State.Papers.Add(newPaper);

                    if (arriveAsEdgeCapsule)
                    {
                        // Silently dock into edge capsule stack without activating or stealing focus.
                        var win = GetOrCreatePaperWindow(newPaper, deferShellConstruction: true);
                        if (!State.UseCapsuleMode || !State.UseDeepCapsuleMode)
                        {
                            win.ShowWithoutActivationIfPossible();
                        }

                        needArrangeCapsules = true;
                    }

                    anyMutated = true;
                }
            }
        }
        finally
        {
            _suppressDirty = wasSuppressingDirty;
            _applyingRemoteSync = wasApplying;
        }

        if (anyMutated)
        {
            if (needArrangeCapsules)
            {
                ArrangeDeepCapsules(animate: State.EnableAnimations);
            }

            RefreshTrayMenu();
            // Persist locally without bouncing back to remote sync.
            _applyingRemoteSync = true;
            try
            {
                SaveNow();
            }
            finally
            {
                _applyingRemoteSync = false;
            }
        }
    }

    private static void MergeTodoItemsPreservingPcLinks(PaperData target, IReadOnlyList<SyncTodoItemPayload>? incomingItems)
    {
        var existingById = target.Items
            .Where(i => !string.IsNullOrEmpty(i.Id))
            .GroupBy(i => i.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var next = new List<PaperItem>(incomingItems?.Count ?? 0);
        if (incomingItems != null)
        {
            var ordered = incomingItems.OrderBy(i => i.Order).ToList();
            for (var idx = 0; idx < ordered.Count; idx++)
            {
                var src = ordered[idx];
                var id = string.IsNullOrWhiteSpace(src.Id) ? Guid.NewGuid().ToString("N") : src.Id;
                existingById.TryGetValue(id, out var prev);
                next.Add(new PaperItem
                {
                    Id = id,
                    Text = src.Text ?? "",
                    Done = src.Done,
                    Order = idx,
                    LinkedNoteId = prev?.LinkedNoteId,
                    LinkedPath = prev?.LinkedPath,
                    LinkedPathIsDirectory = prev?.LinkedPathIsDirectory
                });
            }
        }

        target.Items = next;
    }

    private void RestorePaperFromSyncTrashOnUiThread(string paperId)
    {
        var restored = CrossSync.RestoreFromTrash(paperId);
        if (restored == null) return;
        ApplyRemoteSyncChangesOnUiThread(new RemoteSyncChanges([restored], Array.Empty<string>(), null));
        RefreshSettingsWindowContent();
    }

    private UIElement BuildSyncSettingsPage()
    {
        var cfg = CrossSync.ConfigSnapshot;
        var connState = CrossSync.ConnectionState;
        var trashed = CrossSync.GetTrashedEntries();

        var columns = new Grid
        {
            Margin = new Thickness(0, 0, 4, 0)
        };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftCol = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
        var rightCol = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };

        // Left Column: Connection & Pairing
        leftCol.Children.Add(SettingsSectionLabel(Strings.Get("SettingsSyncSectionPairing")));

        // Status pill
        var (statusLabel, statusDotColor) = connState switch
        {
            CrossSyncConnectionState.Connected => (Strings.Get("SyncStatusConnected"), Color.FromRgb(0x16, 0xA3, 0x4A)),
            CrossSyncConnectionState.Connecting => (Strings.Get("SyncStatusConnecting"), Color.FromRgb(0xD9, 0x77, 0x06)),
            CrossSyncConnectionState.Reconnecting => (Strings.Get("SyncStatusReconnecting"), Color.FromRgb(0xD9, 0x77, 0x06)),
            CrossSyncConnectionState.Error => (Strings.Get("SyncStatusError"), Color.FromRgb(0xDC, 0x26, 0x26)),
            _ => (Strings.Get("SyncStatusDisabled"), Color.FromRgb(0x8A, 0x81, 0x78))
        };

        var statusPill = new Border
        {
            Background = Theme.Tint((byte)(Theme.IsDark ? 24 : 14)),
            BorderBrush = TrayBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 4, 0, 8)
        };
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        statusRow.Children.Add(new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(statusDotColor),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        statusRow.Children.Add(new TextBlock
        {
            Text = $"{statusLabel}  ·  {Strings.Format("SyncPaperSummary", State.Papers.Count, trashed.Count)}",
            Foreground = TrayTextBrush,
            FontSize = AppTypography.Scale(11.5),
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        statusPill.Child = statusRow;
        leftCol.Children.Add(statusPill);

        leftCol.Children.Add(WrapWithHint(
            SettingsToggle(
                Strings.Get("SettingsSyncEnable"),
                cfg.Enabled,
                () =>
                {
                    CrossSync.SetEnabled(!cfg.Enabled, State);
                    RefreshSettingsWindowContent();
                }),
            "TipSyncEnable"));

        // Arrival mode selector
        leftCol.Children.Add(WrapWithHint(
            SettingsFieldLabel(Strings.Get("SettingsSyncArrivalMode"), topMargin: 8),
            "TipSyncArrivalMode"));
        var arrivalSegments = new[]
        {
            (SyncArrivalModes.EdgeCapsule, Strings.Get("SyncArrivalEdgeCapsule")),
            (SyncArrivalModes.Hidden, Strings.Get("SyncArrivalHidden"))
        };
        leftCol.Children.Add(CreateSegmentSelector(
            arrivalSegments,
            SyncArrivalModes.Normalize(cfg.NewPaperArrivalMode),
            mode =>
            {
                CrossSync.SetNewPaperArrivalMode(mode);
                RefreshSettingsWindowContent();
            }));

        // Pairing QR Card
        var pairingUri = CrossSync.GetPairingUri();
        var qrFrame = new Border
        {
            Background = Brushes.White,
            BorderBrush = TrayBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 12, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var qrImage = new Image
        {
            Width = 148,
            Height = 148,
            Stretch = Stretch.Uniform,
            Source = QrCodeRenderer.CreateQrImage(pairingUri, Brushes.Black, Brushes.White, quietZoneModules: 3)
        };
        RenderOptions.SetBitmapScalingMode(qrImage, BitmapScalingMode.NearestNeighbor);
        qrFrame.Child = qrImage;
        leftCol.Children.Add(qrFrame);

        leftCol.Children.Add(new TextBlock
        {
            Text = Strings.Get("SyncQrHint"),
            Foreground = TrayWeakTextBrush,
            FontSize = AppTypography.Scale(11),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var actionWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        actionWrap.Children.Add(BuildSyncActionButton(Strings.Get("SyncCopyPairingCode"), () =>
        {
            try { Clipboard.SetText(CrossSync.GetPairingUri()); } catch { }
            _trayIcon?.ShowBalloonTip(
                Strings.Get("SettingsSync"),
                Strings.Get("SyncPairingCopied"),
                Hardcodet.Wpf.TaskbarNotification.BalloonIcon.Info);
        }));
        actionWrap.Children.Add(BuildSyncActionButton(Strings.Get("SyncPastePairingCode"), () =>
        {
            var text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
            if (CrossSync.ApplyPairingCode(text, State))
            {
                RefreshSettingsWindowContent();
                _trayIcon?.ShowBalloonTip(
                    Strings.Get("SettingsSync"),
                    Strings.Get("SyncPairingImported"),
                    Hardcodet.Wpf.TaskbarNotification.BalloonIcon.Info);
            }
            else
            {
                _trayIcon?.ShowBalloonTip(
                    Strings.Get("SettingsSync"),
                    Strings.Get("SyncPairingInvalid"),
                    Hardcodet.Wpf.TaskbarNotification.BalloonIcon.Warning);
            }
        }));
        actionWrap.Children.Add(BuildSyncActionButton(Strings.Get("SyncNowButton"), () =>
        {
            CrossSync.RequestImmediateFullSync(State);
            RefreshSettingsWindowContent();
        }));
        actionWrap.Children.Add(BuildSyncActionButton(Strings.Get("SyncResetKeyButton"), () =>
        {
            CrossSync.RegeneratePairingCredentials(State);
            RefreshSettingsWindowContent();
        }));
        leftCol.Children.Add(actionWrap);

        // Right Column: Backups, 30-day Sync Trash & Activity
        rightCol.Children.Add(SettingsSectionLabel(Strings.Get("SettingsSyncDataSafety")));

        var backupRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
        backupRow.Children.Add(BuildSyncActionButton(Strings.Get("SyncOpenBackupsButton"), OpenTieredBackupFolder));
        backupRow.Children.Add(BuildSyncActionButton(Strings.Get("SyncRunBackupNowButton"), () =>
        {
            _ = TieredBackups.RunScheduledCheckAsync();
            _trayIcon?.ShowBalloonTip(
                Strings.Get("SettingsSyncDataSafety"),
                Strings.Get("SyncBackupTriggered"),
                Hardcodet.Wpf.TaskbarNotification.BalloonIcon.Info);
        }));
        rightCol.Children.Add(backupRow);

        rightCol.Children.Add(new TextBlock
        {
            Text = Strings.Get("SyncBackupExplain"),
            Foreground = TrayWeakTextBrush,
            FontSize = AppTypography.Scale(11),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });

        // 30-day Sync Trash section
        rightCol.Children.Add(SettingsSectionLabel(Strings.Format("SettingsSyncTrashHeader", trashed.Count)));
        if (trashed.Count == 0)
        {
            rightCol.Children.Add(new TextBlock
            {
                Text = Strings.Get("SyncTrashEmpty"),
                Foreground = TrayWeakTextBrush,
                FontSize = AppTypography.Scale(11),
                Margin = new Thickness(0, 4, 0, 10)
            });
        }
        else
        {
            var trashBox = new StackPanel { Margin = new Thickness(0, 4, 0, 10) };
            foreach (var entry in trashed.Take(6))
            {
                var snap = entry.Snapshot!;
                var title = PaperTitles.CleanCustomTitle(snap.Title);
                if (string.IsNullOrEmpty(title))
                {
                    var firstLine = (snap.Content ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
                    title = string.IsNullOrEmpty(firstLine)
                        ? (snap.Type == PaperTypes.Todo ? Strings.Get("DefaultTodoTitle") : Strings.Get("DefaultNoteTitle"))
                        : (firstLine.Length > 18 ? firstLine[..18] + "…" : firstLine);
                }

                var rowGrid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var lbl = new TextBlock
                {
                    Text = title,
                    Foreground = TrayTextBrush,
                    FontSize = AppTypography.Scale(11.5),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(lbl, 0);
                rowGrid.Children.Add(lbl);

                var restoreId = entry.Id;
                var restoreBtn = BuildSyncActionButton(Strings.Get("SyncTrashRestore"), () => RestorePaperFromSyncTrashOnUiThread(restoreId), compact: true);
                Grid.SetColumn(restoreBtn, 1);
                rowGrid.Children.Add(restoreBtn);

                var purgeBtn = BuildSyncActionButton(Strings.Get("SyncTrashPurge"), () =>
                {
                    CrossSync.PurgeFromTrash(restoreId);
                    RefreshSettingsWindowContent();
                }, compact: true);
                Grid.SetColumn(purgeBtn, 2);
                rowGrid.Children.Add(purgeBtn);

                trashBox.Children.Add(rowGrid);
            }
            rightCol.Children.Add(trashBox);
        }

        // Recent activity log
        rightCol.Children.Add(SettingsSectionLabel(Strings.Get("SettingsSyncActivityHeader")));
        var logLines = CrossSync.RecentActivity.Take(6).ToList();
        var logText = logLines.Count == 0 ? Strings.Get("SyncActivityNone") : string.Join(Environment.NewLine, logLines);
        var logCard = new Border
        {
            Background = Theme.Tint((byte)(Theme.IsDark ? 20 : 10)),
            BorderBrush = TrayBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 4, 0, 0),
            Child = new TextBlock
            {
                Text = logText,
                Foreground = TrayWeakTextBrush,
                FontSize = AppTypography.Scale(10.5),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16
            }
        };
        rightCol.Children.Add(logCard);

        var divider = new Border
        {
            Width = 1,
            Background = Theme.Tint((byte)(Theme.IsDark ? 36 : 24)),
            Margin = new Thickness(0, 4, 0, 4)
        };

        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(divider, 1);
        Grid.SetColumn(rightCol, 2);
        columns.Children.Add(leftCol);
        columns.Children.Add(divider);
        columns.Children.Add(rightCol);

        return columns;
    }

    private Button BuildSyncActionButton(string label, Action onClick, bool compact = false)
    {
        var btn = new Button
        {
            Content = label,
            Padding = compact ? new Thickness(7, 2.5, 7, 2.5) : new Thickness(10, 4.5, 10, 4.5),
            Margin = compact ? new Thickness(4, 0, 0, 0) : new Thickness(0, 0, 6, 6),
            FontSize = AppTypography.Scale(compact ? 11 : 11.5),
            Foreground = TrayTextBrush,
            Background = Theme.Tint((byte)(Theme.IsDark ? 34 : 20)),
            BorderBrush = TrayBorderBrush,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Focusable = false,
            Style = BuildDialogButtonStyle()
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
