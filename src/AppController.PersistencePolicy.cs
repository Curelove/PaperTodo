using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Win32;

namespace PaperTodo;

public sealed partial class AppController
{
    private DispatcherTimer? _stateBackupTimer;
    private DispatcherTimer? _tieredBackupTimer;
    private DispatcherTimer? _tieredBackupInitialTimer;
    private TieredBackupManager? _tieredBackupManager;

    internal TieredBackupManager TieredBackups =>
        _tieredBackupManager ??= new TieredBackupManager(AppDataDirectory.Current, _imageStore);

    internal void StartStateBackupPolicy()
    {
        if (IsExiting || _stateBackupTimer != null)
        {
            return;
        }

        TryRefreshStateBackup();

        _stateBackupTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromHours(6)
        };
        _stateBackupTimer.Tick += OnStateBackupTimerTick;
        _stateBackupTimer.Start();

        _tieredBackupInitialTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(90)
        };
        _tieredBackupInitialTimer.Tick += OnTieredBackupInitialTick;
        _tieredBackupInitialTimer.Start();

        _tieredBackupTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(10)
        };
        _tieredBackupTimer.Tick += OnTieredBackupTimerTick;
        _tieredBackupTimer.Start();
    }

    private void OnTieredBackupInitialTick(object? sender, EventArgs e)
    {
        var timer = _tieredBackupInitialTimer;
        _tieredBackupInitialTimer = null;
        if (timer != null)
        {
            timer.Stop();
            timer.Tick -= OnTieredBackupInitialTick;
        }

        if (!IsExiting)
        {
            _ = TieredBackups.RunScheduledCheckAsync();
        }
    }

    private void OnTieredBackupTimerTick(object? sender, EventArgs e)
    {
        if (IsExiting)
        {
            StopStateBackupPolicy();
            return;
        }

        _ = TieredBackups.RunScheduledCheckAsync();
    }

    public void OpenTieredBackupFolder()
    {
        try
        {
            var dir = TieredBackups.BackupDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    public void ExportPapersInteractive(
        PaperExportScope scope,
        PaperExportFormat format,
        PaperData? currentPaper = null)
    {
        if (IsExiting)
        {
            return;
        }

        foreach (var window in _windows.Values.ToList())
        {
            window.CommitPendingEditsForSave();
        }

        List<PaperData> targets = scope switch
        {
            PaperExportScope.CurrentPaper => currentPaper != null ? [currentPaper] : [],
            PaperExportScope.AllNotes => State.Papers.Where(p => p.Type == PaperTypes.Note).ToList(),
            PaperExportScope.AllTodos => State.Papers.Where(p => p.Type == PaperTypes.Todo).ToList(),
            _ => State.Papers.ToList()
        };

        if (targets.Count == 0)
        {
            _trayIcon?.ShowBalloonTip(
                Strings.Get("MenuExport"),
                Strings.Get("ExportEmptyScopeMessage"),
                BalloonIcon.Info);
            return;
        }

        var isSingle = scope == PaperExportScope.CurrentPaper;
        var suggested = PaperExporter.SuggestedFileName(scope, format, currentPaper, PaperTitleText);
        var dialog = new SaveFileDialog
        {
            FileName = suggested,
            OverwritePrompt = true,
            AddExtension = true,
            Filter = isSingle
                ? (format == PaperExportFormat.Html
                    ? "HTML (*.html)|*.html"
                    : "Markdown (*.md)|*.md")
                : "ZIP Archive (*.zip)|*.zip"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        try
        {
            if (isSingle)
            {
                PaperExporter.ExportSinglePaper(targets[0], format, dialog.FileName, PaperTitleText, _imageStore);
            }
            else
            {
                PaperExporter.ExportBatchZip(targets, format, dialog.FileName, PaperTitleText, _imageStore);
            }

            _trayIcon?.ShowBalloonTip(
                Strings.Get("MenuExport"),
                Strings.Format("ExportSuccessMessage", Path.GetFileName(dialog.FileName)),
                BalloonIcon.Info);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                Strings.Get("ExportFailureTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnStateBackupTimerTick(object? sender, EventArgs e)
    {
        if (IsExiting)
        {
            StopStateBackupPolicy();
            return;
        }

        TryRefreshStateBackup();
    }

    private void TryRefreshStateBackup()
    {
        try
        {
            _store.TryRefreshBackupFromPrimary();
        }
        catch
        {
            // Backup refresh is an independent safety layer. A failed snapshot must never stop
            // normal primary autosave or make startup/long-running sessions unusable.
        }
    }

    private void StopStateBackupPolicy()
    {
        var initTimer = _tieredBackupInitialTimer;
        _tieredBackupInitialTimer = null;
        if (initTimer != null)
        {
            initTimer.Stop();
            initTimer.Tick -= OnTieredBackupInitialTick;
        }

        var tieredTimer = _tieredBackupTimer;
        _tieredBackupTimer = null;
        if (tieredTimer != null)
        {
            tieredTimer.Stop();
            tieredTimer.Tick -= OnTieredBackupTimerTick;
        }

        var timer = _stateBackupTimer;
        _stateBackupTimer = null;
        if (timer == null)
        {
            return;
        }

        timer.Stop();
        timer.Tick -= OnStateBackupTimerTick;
    }

    internal void ExitForSystemShutdown()
    {
        if (IsExiting)
        {
            return;
        }

        // Autosave already owns normal runtime durability. Do not start a new final state save
        // while Windows is ending the session. A save already in flight may finish naturally.
        BeginRuntimeShutdown();
        DisposeRuntimeResources();
        _lifecycleState = AppLifecycleState.Disposed;
        (Application.Current as App)?.PrepareForTerminalShutdown();

        try
        {
            Application.Current.Shutdown();
        }
        catch
        {
            // Windows is already ending the session; cleanup must not delay shutdown.
        }
    }
}
