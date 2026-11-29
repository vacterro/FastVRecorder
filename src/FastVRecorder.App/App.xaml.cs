using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using FastVRecorder.App.Services;
using FastVRecorder.App.ViewModels;
using FastVRecorder.Core.Diagnostics;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.History;
using FastVRecorder.Core.Localization;
using FastVRecorder.Core.Recovery;
using FastVRecorder.Core.Settings;
using FastVRecorder.Core.Themes;
using FastVRecorder.Infrastructure.Audio;
using FastVRecorder.Infrastructure.Hotkeys;
using FastVRecorder.Infrastructure.Notifications;
using FastVRecorder.Infrastructure.Recovery;
using FastVRecorder.Infrastructure.Recording;
using FastVRecorder.Infrastructure.Startup;

namespace FastVRecorder.App;

public partial class App : Application
{
    public static bool IsExiting { get; set; }
    public static App Instance => (App)Current;

    private Mutex? _mutex;
    private PortableInstanceLease? _instanceLease;
    private string? _readOnlyError;
    private PortableRoot? _paths;
    private FileLog? _log;
    private SettingsStore? _store;
    private AppSettings? _settings;
    private HistoryStore? _history;
    private RecordingJournal? _journal;
    private AudioDeviceService? _devices;
    private RecordingEngine? _engine;
    private CuePlayer? _cues;
    private GlobalHotkeyService? _hotkeys;
    private StartupService? _startup;
    private RecoveryService? _recovery;
    private TrayService? _tray;
    private MainViewModel? _viewModel;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _mutex = new Mutex(initiallyOwned: true, @"Local\FastVRecorder.SingleInstance", out var created);
        if (!created)
        {
            ShowAlreadyRunning();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            _log?.Error("Unhandled process exception", args.ExceptionObject as Exception);

        try
        {
            _paths = PortableRoot.FromExecutable();
            var configWritable = _paths.CanWriteConfig(out var writeError);
            if (configWritable)
            {
                _instanceLease = PortableInstanceLease.TryAcquire(
                    _paths.ConfigDir,
                    out var leaseState,
                    out var leaseError);
                if (leaseState == PortableInstanceLeaseState.AlreadyRunning)
                {
                    ShowAlreadyRunning();
                    Shutdown();
                    return;
                }

                if (leaseState == PortableInstanceLeaseState.Unavailable)
                {
                    // Shared mutable state cannot be protected. Composing anyway would let a
                    // second Windows session write History, settings, counters and the journal
                    // over this installation. Refuse instead of silently weakening exclusion.
                    ShowStartupRefused(leaseError);
                    Shutdown();
                    return;
                }
            }
            else
            {
                // The documented product contract keeps a read-only portable folder usable, but
                // only as a genuinely non-mutating mode: no lease can exist without a writable
                // config folder, so settings, History, counters and the journal stay in memory.
                _readOnlyError = writeError;
            }

            Compose(e.Args, persistenceEnabled: configWritable);
        }
        catch (Exception ex)
        {
            _log?.Error("FastVRecorder failed to start", ex);
            MessageBox.Show("FastVRecorder could not start: " + ex.Message, "FastVRecorder", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private void ShowStartupRefused(string? leaseError)
    {
        var russian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        var detail = string.IsNullOrWhiteSpace(leaseError) ? "" : Environment.NewLine + leaseError;
        MessageBox.Show(
            (russian
                ? "FastVRecorder не может запуститься: не удалось получить монопольный доступ к переносимой папке. Закройте другие копии и повторите попытку."
                : "FastVRecorder cannot start: exclusive ownership of the portable folder could not be established. Close other copies or move it to a writable local folder.")
            + detail,
            "FastVRecorder",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private void ShowAlreadyRunning()
    {
        var russian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        MessageBox.Show(
            russian ? "FastVRecorder уже запущен." : "FastVRecorder is already running.",
            "FastVRecorder",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    /// <summary>
    /// Explicit one-shot operator routes for a pending History rename that cannot resolve itself:
    /// a legacy record written without content identity is kept by the automatic pass because its
    /// destination cannot be proven. <c>--resolve-rename=accept</c> attaches the entry to that
    /// destination; <c>--resolve-rename=abandon</c> drops the record and leaves the index and all
    /// audio untouched.
    /// </summary>
    private void ResolvePendingRename(string[] args)
    {
        var argument = args.FirstOrDefault(a => a.StartsWith("--resolve-rename=", StringComparison.OrdinalIgnoreCase));
        if (argument is null) return;

        var journalPath = _paths!.HistoryPath + ".rename.json";
        var choice = argument["--resolve-rename=".Length..].Trim().ToLowerInvariant();
        string? note;
        var resolved = choice switch
        {
            "accept" => HistoryRenameJournal.TryRecoverLegacyUnverified(journalPath, _history!, out note),
            "abandon" => HistoryRenameJournal.TryAbandon(journalPath, out note),
            _ => RejectResolveChoice(out note),
        };

        _log!.Warn("Pending History rename resolution (" + choice + "): " + note);
        var russian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        var text = russian
            ? (resolved
                ? "Запись о незавершённом переименовании обработана (" + choice + "). " + note
                : "Запись о незавершённом переименовании не изменена. " + note)
            : (resolved
                ? "The pending History rename was resolved (" + choice + "). " + note
                : "The pending History rename was not changed. " + note);
        MessageBox.Show(
            text,
            "FastVRecorder",
            MessageBoxButton.OK,
            resolved ? MessageBoxImage.Information : MessageBoxImage.Warning);

        static bool RejectResolveChoice(out string? detail)
        {
            detail = "Use --resolve-rename=accept or --resolve-rename=abandon.";
            return false;
        }
    }

    private void Compose(string[] args, bool persistenceEnabled)
    {
        var startupWatch = System.Diagnostics.Stopwatch.StartNew();
        _log = new FileLog(_paths!.LogPath);
        if (!persistenceEnabled)
        {
            _log.Warn("The portable folder is read-only; running in limited mode. Settings, History, counters and the recovery journal stay in memory: " + _readOnlyError);
        }
        _store = new SettingsStore(_paths.SettingsPath, readOnly: !persistenceEnabled);
        _settings = _store.Load();
        _log.Info($"FastVRecorder starting from {_paths.Root} (settings: {_store.LoadStatus})");
        _log.Enabled = _settings.Advanced.DiagnosticsLog;
        LogTraceListener.Attach(_log);
        var settingsMs = startupWatch.ElapsedMilliseconds;

        var loc = Loc.Instance;
        var languageOverrides = LanguagePacks.LoadOverrides(_paths.LanguagesDir);
        if (languageOverrides > 0) _log.Info($"Loaded {languageOverrides} portable language override(s).");
        foreach (var problem in LanguagePacks.LoadProblems) _log.Warn("Language: " + problem);
        loc.SetLanguage(_settings.Appearance.Language, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

        var catalog = ThemeCatalog.Load(Array.Empty<(string, string)>(), _paths.ThemesDir);
        foreach (var problem in catalog.Problems) _log.Warn("Theme: " + problem);
        var theme = new ThemeService(catalog);
        theme.Apply(_settings.Appearance.Theme);
        var themeMs = startupWatch.ElapsedMilliseconds;

        _history = new HistoryStore(_paths.HistoryPath, readOnly: !persistenceEnabled);
        _history.Load();
        if (persistenceEnabled)
        {
            // A rename interrupted between the file move and the index write is rolled forward
            // here, so the recording keeps its notes, pin state and dates.
            try
            {
                var renameNote = HistoryRenameJournal.Recover(_paths.HistoryPath + ".rename.json", _history);
                if (renameNote is not null) _log.Warn(renameNote);
                ResolvePendingRename(args);
            }
            catch (Exception ex)
            {
                _log.Error("Reconciling a pending History rename failed", ex);
            }
        }

        var counters = new JsonCounterStore(_paths.CountersPath, readOnly: !persistenceEnabled);
        counters.EnsureLoaded();
        if (counters.LoadState is CounterLoadState.DamagedPrimary or CounterLoadState.UnreadablePrimary
            or CounterLoadState.DamagedBoth)
        {
            _log.Warn("Counters: " + counters.LoadState + " - " + counters.LoadDetail);
        }
        var namer = new FileNamer(counters);
        _journal = new RecordingJournal(_paths.JournalPath, readOnly: !persistenceEnabled);
        _devices = new AudioDeviceService(_log);
        _engine = new RecordingEngine(_paths, new WasapiCaptureFactory(_devices, _log), namer, _history, _journal, _log, () => _settings);
        _cues = new CuePlayer(_paths.MediaDir, _log, _devices);
        _hotkeys = new GlobalHotkeyService(_log);
        _startup = new StartupService(Environment.ProcessPath ?? Path.Combine(_paths.Root, "FastVRecorder.exe"), _paths.Root);
        _recovery = new RecoveryService(_paths, _journal, _history, _log, () => _settings, _engine.IsPartActive);
        _tray = new TrayService(_paths.MediaDir, loc);

        _viewModel = new MainViewModel(
            _paths,
            _settings,
            _store,
            _history,
            _engine,
            _devices,
            namer,
            _cues,
            _hotkeys,
            _startup,
            theme,
            _tray,
            _log,
            loc);

        _tray.ShowHideRequested += () => _window?.ToggleVisibility();
        _tray.ToggleRecordRequested += () => _viewModel?.ToggleRecording();
        _tray.OpenFolderRequested += () => _viewModel?.OpenFolder();
        _tray.OpenLastRequested += () => _viewModel?.OpenLast();
        _tray.SettingsRequested += () =>
        {
            _window?.ShowFromTray();
            _viewModel?.ShowPage(UiPage.Settings);
        };
        _tray.ExitRequested += ExitApplication;

        _window = new MainWindow(_viewModel, _settings, _paths, _log);
        MainWindow = _window;
        _viewModel.IsWindowVisible = () => _window.IsVisible;
        _viewModel.RecoveryRetry = () => _recovery.RecoverAll(retryUnrecoverable: true);
        _viewModel.ShowHideRequested += () => _window.ToggleVisibility();
        _window.Show();
        var windowMs = startupWatch.ElapsedMilliseconds;
        _viewModel.Initialize();
        var initMs = startupWatch.ElapsedMilliseconds;
        long processMs = -1;
        try { processMs = (long)(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds; }
        catch { /* process timing is best effort */ }
        _log.Info($"Startup timing: settings={settingsMs} ms, language/theme={themeMs} ms, window-shown={windowMs} ms, initialized={initMs} ms, since-process-start={processMs} ms, managed={GC.GetTotalMemory(false) / (1024.0 * 1024.0):0.0} MB");
        if (_store.LoadStatus is SettingsLoadStatus.Unreadable or SettingsLoadStatus.ResetAfterCorruption
            or SettingsLoadStatus.RecoveredFromBackup or SettingsLoadStatus.PartiallyRecovered)
        {
            _viewModel.ShowWarning(_store.LoadDetail ?? "Settings could not be loaded cleanly.");
        }

        var pageArgument = args.FirstOrDefault(a => a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase));
        if (pageArgument is not null && Enum.TryParse<UiPage>(pageArgument[7..], ignoreCase: true, out var requestedPage))
        {
            _viewModel.ShowPage(requestedPage);
        }
        else if (_settings.Window.Page != UiPage.Recorder)
        {
            _viewModel.ShowPage(_settings.Window.Page);
        }

        if (_settings.Application.StartMinimized)
        {
            if (_settings.Application.MinimizeToTray)
            {
                _window.HideToTray();
            }
            else
            {
                _window.WindowState = WindowState.Minimized;
            }
        }

        // Re-apply hotkeys after the window (and its message window) exists.
        _viewModel.Hotkeys.ReloadFromSettings(out var hotkeyError);
        if (hotkeyError is not null) _viewModel.ReportHotkeyError(hotkeyError);

        // Crash recovery runs off the UI thread after the window is visible.
        _engine.BeginRecoveryScan();
        _ = Task.Run(() => _recovery.RecoverAll())
            .ContinueWith(task =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _engine.EndRecoveryScan();
                    if (task.IsCompletedSuccessfully) _viewModel?.ReportRecovery(task.Result);
                }), DispatcherPriority.Background);
                if (!task.IsCompletedSuccessfully)
                {
                    _log?.Error("Recovery scan failed", task.Exception);
                }
            }, TaskScheduler.Default);
    }

    public void ExitApplication()
    {
        IsExiting = true;
        try
        {
            _viewModel?.SaveSettingsNow();
        }
        catch
        {
            // shutting down
        }

        try
        {
            _window?.AllowClose();
            _window?.Close();
        }
        catch
        {
            // shutting down
        }

        Shutdown();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.Error("Unhandled UI exception", e.Exception);
        try
        {
            _viewModel?.ShowError(Loc.Instance["Msg.UnexpectedError"] + e.Exception.Message);
        }
        catch
        {
            // never rethrow from the handler
        }

        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _viewModel?.SaveSettingsNow();
        }
        catch
        {
            // shutdown
        }

        _viewModel?.Dispose();
        _engine?.Dispose();
        _hotkeys?.Dispose();
        _cues?.Dispose();
        _tray?.Dispose();
        _devices?.Dispose();
        _log?.Dispose();
        _instanceLease?.Dispose();
        try { _mutex?.ReleaseMutex(); } catch { /* not owner */ }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
