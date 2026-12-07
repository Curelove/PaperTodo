using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using Application = System.Windows.Application;

namespace PaperTodo;

public partial class App : Application
{
    private const long MaxCrashLogBytes = 100 * 1024;
    private static readonly HashSet<string> SharedDesktopRuntimeAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "System.Windows.Forms",
        "System.Drawing",
        "System.Drawing.Common",
        "PresentationFramework",
        "PresentationCore",
        "WindowsBase",
        "WindowsFormsIntegration",
        "System.Xaml",
        "UIAutomationTypes",
        "UIAutomationProvider",
        "UIAutomationClient",
        "ReachFramework",
        "DirectWriteForwarder",
        "System.Windows.Controls.Ribbon",
        "Microsoft.VisualBasic.Forms"
    };
    private readonly object _singleInstanceCommandGate = new();
    private readonly Queue<IReadOnlyList<string>> _pendingSingleInstanceCommands = new();
    private AppController? _controller;
    private bool _singleInstanceCommandsReady;
    private SingleInstanceHelper? _singleInstance;
    private int _handlingGlobalException;
    private int _terminalShutdownPrepared;
    private volatile bool _isShuttingDownCleanly;

    protected override async void OnStartup(StartupEventArgs e)
    {
        var startupCommand = StartupCommand.Parse(e.Args);
        if (!string.IsNullOrWhiteSpace(startupCommand.IsolatedDataDirectory))
        {
            AppDataDirectory.ConfigureIsolatedOverride(startupCommand.IsolatedDataDirectory);
        }
        ApplyStartupCultureOverride(startupCommand.DefaultLanguage);

        // Register global unhandled exception handlers
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

        var (mutexName, pipeName) = ResolveSingleInstanceNames();
        _singleInstance = new SingleInstanceHelper(mutexName, pipeName);
        if (!_singleInstance.TryAcquire())
        {
            _singleInstance.SignalPrimaryInstance(e.Args);
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            Environment.Exit(0);
            return;
        }

        // Listen as soon as this process owns the mutex. Commands received while
        // the controller is loading stay queued until startup is fully complete.
        _singleInstance.StartListener(HandleSingleInstanceCommand);

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        try
        {
            // Store builds use a different writable data root. On the first packaged launch,
            // offer a one-time import from an existing portable data folder after the single-
            // instance mutex is owned, so LMDB/data files cannot be copied from a live old process.
            if (startupCommand.Kind != StartupCommandKind.Exit &&
                StoreDataMigration.TryMigrateBeforeController())
            {
                // The initial language probe ran before migration. Re-read the imported setting
                // so the very first Store launch already uses the user's previous UI language.
                ApplyStartupCultureOverride(startupCommand.DefaultLanguage);
            }

            _controller = new AppController();
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
            MessageBox.Show(
                Strings.Format("AppStartupFailureMessage", ex.Message),
                Strings.Get("AppStartupFailureTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            _singleInstance?.Dispose();
            _singleInstance = null;

            Shutdown();
            return;
        }

        if (startupCommand.Kind == StartupCommandKind.Exit)
        {
            _controller.ExecuteStartupCommand(startupCommand);
            return;
        }

        SessionEnding += (s, args) => _controller?.ExitForSystemShutdown();
        var handlesInitialVisibility = startupCommand.Kind is
            StartupCommandKind.Hide or StartupCommandKind.Toggle;
        await _controller.StartAsync(
            createDefaultPaper: !startupCommand.CreatesPaper,
            initialVisibilityCommand: handlesInitialVisibility
                ? startupCommand.Kind
                : StartupCommandKind.None);
        if (!_controller.IsRunning)
        {
            return;
        }
        if (!handlesInitialVisibility)
        {
            _controller.ExecuteStartupCommand(startupCommand);
        }
        _controller.StartStateBackupPolicy();
        CompleteSingleInstanceStartup();
    }

    private void HandleSingleInstanceCommand(IReadOnlyList<string> args)
    {
        lock (_singleInstanceCommandGate)
        {
            if (!_singleInstanceCommandsReady)
            {
                _pendingSingleInstanceCommands.Enqueue(new List<string>(args));
                return;
            }
        }

        DispatchSingleInstanceCommand(args);
    }

    private void CompleteSingleInstanceStartup()
    {
        while (true)
        {
            IReadOnlyList<string> args;
            lock (_singleInstanceCommandGate)
            {
                if (_pendingSingleInstanceCommands.Count == 0)
                {
                    _singleInstanceCommandsReady = true;
                    return;
                }

                args = _pendingSingleInstanceCommands.Dequeue();
            }

            ExecuteSingleInstanceCommand(args);
        }
    }

    private void DispatchSingleInstanceCommand(IReadOnlyList<string> args)
    {
        try
        {
            Dispatcher.Invoke(() => ExecuteSingleInstanceCommand(args));
        }
        catch (InvalidOperationException)
        {
            // The application is already shutting down.
        }
    }

    private void ExecuteSingleInstanceCommand(IReadOnlyList<string> args)
    {
        var command = StartupCommand.Parse(args, StartupCommandKind.Show);
        _controller?.ExecuteStartupCommand(command);
    }

    private static void ApplyStartupCultureOverride(string? defaultLanguage)
    {
        // Explicit --language/--lang remains highest priority. Without it, use the
        // persisted Settings choice; "system" preserves the real process culture.
        UiLanguages.ConfigureStartupLanguage(defaultLanguage);
        if (UiLanguages.ShouldApplyThreadCulture)
        {
            ApplyCulture(UiLanguages.EffectiveCulture);
        }
    }

    private static void ApplyCulture(CultureInfo culture)
    {
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs ev)
    {
        ev.Handled = true;
        HandleGlobalException(ev.Exception);
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs ev)
    {
        if (ev.ExceptionObject is Exception ex)
        {
            HandleGlobalException(ex);
        }
    }

    private static (string MutexName, string PipeName) ResolveSingleInstanceNames()
    {
        if (!AppDataDirectory.IsIsolated)
        {
            return ("PaperTodo-SingleInstance-Mutex", "PaperTodo-SingleInstance-Activate");
        }

        var normalized = Path.TrimEndingDirectorySeparator(AppDataDirectory.Current).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12];
        return ($"PaperTodo-SingleInstance-Mutex-{hash}", $"PaperTodo-SingleInstance-Activate-{hash}");
    }

    private void HandleGlobalException(Exception ex)
    {
        // C++/CLI mixed assemblies (e.g. PresentationCore / DirectWriteForwarder) can raise a
        // benign DllNotFoundException inside <CrtImplementationDetails>.ModuleUninitializer
        // during final process teardown after PaperTodo has already saved state and disposed all
        // runtime resources. Suppress exit-time teardown noise instead of popping an error dialog.
        if ((_isShuttingDownCleanly || _controller is { IsRunning: false }) &&
            IsBenignProcessExitModuleUnloadException(ex))
        {
            Environment.Exit(0);
            return;
        }

        if (Interlocked.Exchange(ref _handlingGlobalException, 1) != 0)
        {
            return;
        }

        // Classification must never prevent the crash log from being written.
        var isDesktopRuntimeLoadFailure = false;
        try
        {
            isDesktopRuntimeLoadFailure = IsSharedDotNetRuntimeLoadFailure(ex);
        }
        catch
        {
            // Fall back to the generic crash path.
        }

        // Do not serialize in-memory state here: auto-save + data.backup.json already cover
        // normal durability, and crash-time memory may already be inconsistent.
        WriteCrashLog(ex);

        try
        {
            var messageKey = isDesktopRuntimeLoadFailure
                ? "AppDesktopRuntimeLoadFailureMessage"
                : "AppUnhandledExceptionMessage";
            var titleKey = isDesktopRuntimeLoadFailure
                ? "AppDesktopRuntimeLoadFailureTitle"
                : "AppUnhandledExceptionTitle";

            MessageBox.Show(
                Strings.Format(messageKey, ex.Message),
                Strings.Get(titleKey),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch
        {
            // Ignore if GUI popup fails during crash
        }

        Environment.Exit(-1);
    }

    private static bool IsSharedDotNetRuntimeLoadFailure(Exception? ex)
    {
        try
        {
            var pending = new Stack<Exception?>();
            pending.Push(ex);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                while (current != null)
                {
                    if (current is ReflectionTypeLoadException reflectionLoad)
                    {
                        foreach (var loader in reflectionLoad.LoaderExceptions)
                        {
                            pending.Push(loader);
                        }
                    }

                    if (current is FileNotFoundException fileNotFound &&
                        IsSharedDesktopRuntimeAssembly(fileNotFound.FileName))
                    {
                        return true;
                    }

                    current = current.InnerException;
                }
            }

            return false;
        }
        catch
        {
            // Crash classification is best-effort; never rethrow into the handler.
            return false;
        }
    }

    private static bool IsSharedDesktopRuntimeAssembly(string? assemblyDisplayName)
    {
        if (string.IsNullOrWhiteSpace(assemblyDisplayName))
        {
            return false;
        }

        // AssemblyName accepts display names, but path-like FileNotFoundException.FileName
        // values throw FileLoadException (not only ArgumentException).
        string? simpleName;
        try
        {
            simpleName = new AssemblyName(assemblyDisplayName).Name;
        }
        catch (Exception)
        {
            return false;
        }

        return simpleName != null && SharedDesktopRuntimeAssemblies.Contains(simpleName);
    }

    private static void WriteCrashLog(Exception ex)
    {
        try
        {
            var logPath = Path.Combine(AppContext.BaseDirectory, "PaperTodo.crash.log");
            TrimCrashLog(logPath);
            File.AppendAllText(
                logPath,
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}]{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Ignore logging failures during crash handling.
        }
    }

    private static void TrimCrashLog(string logPath)
    {
        if (!File.Exists(logPath))
        {
            return;
        }

        var info = new FileInfo(logPath);
        if (info.Length <= MaxCrashLogBytes)
        {
            return;
        }

        const int keepBytes = 80 * 1024;
        using var stream = File.Open(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytesToRead = (int)Math.Min(keepBytes, stream.Length);
        stream.Seek(-bytesToRead, SeekOrigin.End);

        var buffer = new byte[bytesToRead];
        _ = stream.Read(buffer, 0, bytesToRead);

        var marker = $"[Crash log trimmed to last {keepBytes / 1024} KB at {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}]{Environment.NewLine}";
        File.WriteAllText(logPath, marker);
        File.AppendAllText(logPath, System.Text.Encoding.UTF8.GetString(buffer));
    }

    private static bool IsBenignProcessExitModuleUnloadException(Exception? ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            var trace = current.StackTrace ?? "";
            var text = current.ToString();
            if (current is DllNotFoundException &&
                (trace.Contains("ModuleUninitializer", StringComparison.Ordinal) ||
                 text.Contains("ModuleUninitializer", StringComparison.Ordinal) ||
                 text.Contains("<CrtImplementationDetails>", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    internal void PrepareForTerminalShutdown()
    {
        if (Interlocked.Exchange(ref _terminalShutdownPrepared, 1) != 0)
        {
            return;
        }

        _isShuttingDownCleanly = true;

        // Data save, LMDB close, tray removal, window teardown, and child script shutdown have all
        // completed by this point. Release the single-instance lock immediately so a third-party
        // window hook (e.g. AquaSnap) wedging WPF's Application.DoShutdown() cannot block future launches.
        _singleInstance?.Dispose();
        _singleInstance = null;

        var watchdog = new Thread(() =>
        {
            Thread.Sleep(3500);
            Environment.Exit(0);
        })
        {
            Name = "PaperTodo-ShutdownWatchdog",
            IsBackground = true
        };
        watchdog.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isShuttingDownCleanly = true;
        _singleInstance?.Dispose();
        _singleInstance = null;
        _controller?.Dispose();
        base.OnExit(e);
    }
}
