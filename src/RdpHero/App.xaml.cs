using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Threading;
using RdpHero.Services;
using RdpHero.ViewModels;
using RdpHero.Views;

namespace RdpHero;

public partial class App : Application
{
    private AppServices? _services;
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private LogService _log = null!;

    /// <summary>Exists while RDP Hero runs. AppMutex in installer/RdpHero.iss has the same name.</summary>
    internal const string RunningName = "RdpHero.Running";
    private Mutex? _running;

    /// <summary>For tests: styles and dispatcher, without the window, the settings and the log of this user.</summary>
    internal bool ResourcesOnly { get; init; }

    /// <summary>Only a hint for setup, so nothing about it may stop the program.</summary>
    internal static Mutex? MarkRunning(string name = RunningName)
    {
        try { return new Mutex(false, name); }
        catch (UnauthorizedAccessException) // one that runs as administrator made it: keep it alive, that is allowed
        {
            try { return MutexAcl.OpenExisting(name, System.Security.AccessControl.MutexRights.Synchronize); }
            catch (Exception ex) when (NotAvailable(ex)) { return null; }
        }
        catch (Exception ex) when (NotAvailable(ex)) { return null; }

        static bool NotAvailable(Exception ex) =>
            ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or System.IO.IOException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (ResourcesOnly) return;

        _running = MarkRunning();
        ApplyAccent();
        _log = new LogService();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        var configService = new ConfigService();
        var config = configService.Load();
        var dialogs = new WpfDialogService();
        var services = new AppServices(config, configService, _log, dialogs);

        _services = services;
        dialogs.Attach(services);
        _idleTimer.Tick += CheckIdle;
        _idleTimer.Start();
        SystemEvents.SessionSwitch += OnSessionSwitch;

        var viewModel = new MainViewModel(services);
        var window = new MainWindow(viewModel);
        dialogs.SetOwner(window);

        MainWindow = window;
        window.Show();

        _log.Info("RDP Hero started");
        if (ProcessProtection.Gaps != ProtectionGap.None)
            _log.Warn($"The protection against other programs of this user is not complete: {ProcessProtection.Gaps}.");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _idleTimer.Stop();
        _services?.Credentials.Clear();
        _services?.Passbolt.Dispose();
        _log?.Info("RDP Hero exiting");
        _running?.Dispose();
        base.OnExit(e);
    }

    internal static void ApplyAccent() =>
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
            System.Windows.Media.Color.FromRgb(103, 183, 247), Wpf.Ui.Appearance.ApplicationTheme.Dark);

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Tick;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    private void CheckIdle(object? sender, EventArgs e)
    {
        var services = _services!;
        services.LockPassboltIfDue();
        int minutes = services.Config.Ui.AutoLockMinutes;
        if (minutes == 0 || !(services.HoldsSecrets || SecretPromptOpen)) return;
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info) || unchecked((uint)Environment.TickCount - info.Tick) >= minutes * 60000L)
            LockEverything();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.RemoteDisconnect)
            Dispatcher.BeginInvoke(LockEverything, DispatcherPriority.Send);
    }

    // Wipes secrets and closes any password prompt left open, so nothing typed survives the lock
    // (LoginService also discards a prompt result that straddles a lock).
    private void LockEverything()
    {
        _services?.LockAll();
        foreach (Window window in Windows.Cast<Window>().Where(IsSecretPrompt).ToList()) window.Close();
    }

    // Prompts that hold typed secrets or lead to a credential being sent.
    private static bool IsSecretPrompt(Window window) =>
        window is Views.Dialogs.CredentialPromptDialog or Views.Dialogs.PassphraseDialog or Views.Dialogs.PassboltPickDialog
            or Views.Dialogs.ConfirmDialog;

    private bool SecretPromptOpen => Windows.Cast<Window>().Any(IsSecretPrompt);

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log.Error("Unhandled dispatcher exception", e.Exception);
        MessageBox.Show(
            $"An unexpected error occurred:\n\n{e.Exception.Message}",
            "RDP Hero",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _log.Error("Fatal unhandled exception", ex);
        }
    }
}