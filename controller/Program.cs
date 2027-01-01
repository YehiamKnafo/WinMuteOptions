using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Security.Principal;
using Microsoft.Win32;
namespace LockScreenMuteController;

internal static class Program
{
    private const string ServiceName = "WinMuteOptionsService";
    private const string AppName = "WinMuteOptions";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string SettingsKeyPath = @"Software\WinMuteOptions";
    private const string ServiceSettingsKeyPath = @"SOFTWARE\WinMuteOptionsService";
    private const string InstanceMutexName = @"Local\LockScreenMuteController_SingleInstance";
    private const string ShowEventName = @"Local\LockScreenMuteController_ShowWindow";
    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0)
        {
            if (args[0] == "--create-desktop-shortcut")
            {
                CreateDesktopShortcut();
                return;
            }
            if (args[0] == "--remove-desktop-shortcut")
            {
                RemoveDesktopShortcut();
                return;
            }
            if (args[0] == "--pause-media")
            {
                MediaPauseHelper.PauseAllActiveMedia();
                return;
            }
        }

        // In Main():
        if (args.Length > 0 && IsElevated())
        {
            try
            {
                if (args[0] is "--start" or "--stop")
                {
                    using var sc = new ServiceController(ServiceName);
                    if (args[0] == "--start" && sc.Status == ServiceControllerStatus.Stopped)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                    }
                    else if (args[0] == "--stop" && sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                    }
                }
                else if (args[0] == "--autostart-on")
                {
                    ServiceConfigNative.SetAutomaticStart(ServiceName, automatic: true);
                }
                else if (args[0] == "--autostart-off")
                {
                    ServiceConfigNative.SetAutomaticStart(ServiceName, automatic: false);
                }
            }
            catch
            {
                Environment.ExitCode = 1;
            }
            return; // Exit the elevated worker process after doing the SCM action
        }

    using var singleInstanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool createdNew);
    if (!createdNew)
    {
        try
        {
            using var existingShowEvent = EventWaitHandle.OpenExisting(ShowEventName);
            existingShowEvent.Set();
        }
        catch
        {
            // Existing instance may be starting up or shutting down
        }
        return;
    }

    using var showEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, ShowEventName);
    bool forceMinimizedArg = args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new ControllerForm(forceMinimizedArg, showEvent));
    }

    private static string GetDesktopShortcutPath()
    {
        string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        return Path.Combine(desktopDir, $"{AppName}.lnk");
    }

    private static void CreateDesktopShortcut()
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;

            object? shell = Activator.CreateInstance(shellType);
            if (shell is null) return;

            try
            {
                string shortcutPath = GetDesktopShortcutPath();
                object? shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { shortcutPath });

                if (shortcut is null) return;

                try
                {
                    Type shortcutType = shortcut.GetType();
                    string exePath = Application.ExecutablePath;
                    string? workDir = Path.GetDirectoryName(exePath);

                    shortcutType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { exePath });
                    if (!string.IsNullOrEmpty(workDir))
                    {
                        shortcutType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
                    }
                    shortcutType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { $"{exePath},0" });
                    shortcutType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { "Manage WinMuteOptions service and tray settings" });
                    shortcutType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
                }
                finally
                {
                    if (Marshal.IsComObject(shortcut))
                        Marshal.ReleaseComObject(shortcut);
                }
            }
            finally
            {
                if (Marshal.IsComObject(shell))
                    Marshal.ReleaseComObject(shell);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Controller] CreateDesktopShortcut failed: {ex}");
        }
    }

    private static void RemoveDesktopShortcut()
    {
        try
        {
            string shortcutPath = GetDesktopShortcutPath();
            if (File.Exists(shortcutPath))
            {
                File.Delete(shortcutPath);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Controller] RemoveDesktopShortcut failed: {ex}");
        }
    }

    private sealed class ControllerForm : Form
    {
        private readonly Label _statusLabel = new() { AutoSize = true, Location = new Point(16, 16) };
        private readonly Button _startButton = new() { Text = "Start", Location = new Point(16, 46), Width = 95 };
        private readonly Button _stopButton = new() { Text = "Stop", Location = new Point(120, 46), Width = 95 };
        private readonly CheckBox _serviceAutoStartCheck = new() { Text = "Launch service on boot", AutoSize = true, Location = new Point(16, 82) };
        private readonly CheckBox _muteOnLockCheck = new() { Text = "Mute on lock", AutoSize = true, Location = new Point(16, 110) };
        private readonly CheckBox _pauseMediaOnLockCheck = new() { Text = "Pause active media on lock", AutoSize = true, Location = new Point(16, 136) };
        private readonly CheckBox _lockScreenLeftClickMuteCheck = new() { Text = "Left-click lock screen icon to toggle mute", AutoSize = true, Location = new Point(16, 162) };
        private readonly CheckBox _controllerStartupCheck = new() { Text = "Start controller on boot", AutoSize = true, Location = new Point(16, 188) };
        private readonly CheckBox _startMinimizedCheck = new() { Text = "Start minimized to tray", AutoSize = true, Location = new Point(16, 214) };
        private readonly CheckBox _closeToTrayCheck = new() { Text = "Close to tray (uncheck = exit)", AutoSize = true, Location = new Point(16, 240) };
        private readonly CheckBox _trayLeftClickMuteCheck = new() { Text = "Left-click tray icon to toggle mute", AutoSize = true, Location = new Point(16, 266) };

        private readonly NotifyIcon _trayIcon;
        private readonly ContextMenuStrip _trayMenu;
        private readonly bool _forceMinimizedArg;
        private readonly Icon? _unmutedIcon;
        private readonly Icon? _mutedIcon;
        private readonly CancellationTokenSource _ipcCts = new();
        private readonly RegisteredWaitHandle _showWaitHandle;
        private bool _exitRequested;
        private bool _updatingUi;
        private bool _startHidden;

        private async Task RefreshAllStateAsync()
        {
            RefreshLocalPreferences();
            RefreshServiceState();
            await RefreshLockBehaviorStatesAsync();
        }

    private void RefreshLocalPreferences()
    {
        _updatingUi = true;
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            object? runVal = runKey?.GetValue(AppName);
            _controllerStartupCheck.Checked = runVal is string s && !string.IsNullOrWhiteSpace(s);

            using RegistryKey? settingsKey = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
            bool startMinimized = Convert.ToInt32(settingsKey?.GetValue("StartMinimized", 0)) == 1;
            bool closeToTray = Convert.ToInt32(settingsKey?.GetValue("CloseToTray", 1)) == 1;
            bool trayLeftClickMute = Convert.ToInt32(settingsKey?.GetValue("TrayClickTogglesMute", 0)) == 1;

            _startMinimizedCheck.Checked = startMinimized;
            _closeToTrayCheck.Checked = closeToTray;
            _trayLeftClickMuteCheck.Checked = trayLeftClickMute;
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private static bool ReadPersistedServiceFlag(string valueName, bool defaultValue = false)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(ServiceSettingsKeyPath, writable: false);
            object? rawValue = key?.GetValue(valueName);
            return rawValue is null ? defaultValue : Convert.ToInt32(rawValue) == 1;
        }
        catch
        {
            return defaultValue;
        }
    }

    private async Task RefreshLockBehaviorStatesAsync()
    {
        bool serviceRunning = _stopButton.Enabled && !_startButton.Enabled;
        bool? ipcMuteOnLock = null;
        bool? ipcPauseMediaOnLock = null;
        bool? ipcLockScreenClickMute = null;

        if (serviceRunning)
        {
            Task<bool?> muteTask = ControllerIpcClient.GetMuteOnLockAsync();
            Task<bool?> pauseTask = ControllerIpcClient.GetPauseMediaOnLockAsync();
            Task<bool?> lockClickTask = ControllerIpcClient.GetLockScreenClickTogglesMuteAsync();
            await Task.WhenAll(muteTask, pauseTask, lockClickTask);
            ipcMuteOnLock = await muteTask;
            ipcPauseMediaOnLock = await pauseTask;
            ipcLockScreenClickMute = await lockClickTask;
        }

        bool muteOnLock = ipcMuteOnLock ?? ReadPersistedServiceFlag("MuteOnLock");
        bool pauseMediaOnLock = ipcPauseMediaOnLock ?? ReadPersistedServiceFlag("PauseMediaOnLock");
        bool lockScreenClickMute = ipcLockScreenClickMute ?? ReadPersistedServiceFlag("LockScreenClickTogglesMute", defaultValue: true);

        _updatingUi = true;
        try
        {
            _muteOnLockCheck.Enabled = serviceRunning;
            _muteOnLockCheck.Checked = muteOnLock;
            _pauseMediaOnLockCheck.Enabled = serviceRunning;
            _pauseMediaOnLockCheck.Checked = pauseMediaOnLock;
            _lockScreenLeftClickMuteCheck.Enabled = serviceRunning;
            _lockScreenLeftClickMuteCheck.Checked = lockScreenClickMute;
        }
        finally
        {
            _updatingUi = false;
        }
    }
        public ControllerForm(bool forceMinimizedArg, EventWaitHandle showEvent)
        {
            _forceMinimizedArg = forceMinimizedArg;
            _showWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                showEvent,
                (_, timedOut) =>
                {
                    if (!timedOut && !IsDisposed && IsHandleCreated)
                    {
                        try
                        {
                            BeginInvoke(ShowFromTray);
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                        catch (InvalidOperationException)
                        {
                        }
                    }
                },
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);

            Text = "LockScreenMute Controller";
            ClientSize = new Size(310, 302);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Items.Add("Open", null, (_, _) => ShowFromTray());
            _trayMenu.Items.Add("Exit", null, (_, _) => ExitApplication());

            _unmutedIcon = LoadIcon("unmuted.ico")
                ?? Icon.ExtractAssociatedIcon(Application.ExecutablePath)
                ?? SystemIcons.Application;
            _mutedIcon = LoadIcon("muted.ico") ?? _unmutedIcon;
            Icon = _unmutedIcon;
            _trayIcon = new NotifyIcon
            {
                Text = "LockScreenMute Controller",
                Icon = _unmutedIcon,
                ContextMenuStrip = _trayMenu,
                Visible = true
            };
            _trayIcon.MouseClick += OnTrayIconMouseClick;
            _trayIcon.MouseDoubleClick += OnTrayIconMouseDoubleClick;

            Controls.AddRange([
                _statusLabel,
                _startButton, 
                _stopButton, 
                _serviceAutoStartCheck, 
                _muteOnLockCheck,
                _pauseMediaOnLockCheck,
                _lockScreenLeftClickMuteCheck,
                _controllerStartupCheck,
                _startMinimizedCheck,
                _closeToTrayCheck,
                _trayLeftClickMuteCheck
                ]);

            _startButton.Click += async (_, _) => await RunServiceActionAsync(start: true);
            _stopButton.Click += async (_, _) => await RunServiceActionAsync(start: false);
            _serviceAutoStartCheck.CheckedChanged += OnServiceAutoStartChanged;
            _muteOnLockCheck.CheckedChanged += OnMuteOnLockChanged;
            _pauseMediaOnLockCheck.CheckedChanged += OnPauseMediaOnLockChanged;
            _lockScreenLeftClickMuteCheck.CheckedChanged += OnLockScreenLeftClickMuteChanged;
            _controllerStartupCheck.CheckedChanged += OnControllerStartupChanged;
            _startMinimizedCheck.CheckedChanged += OnPreferenceChanged;
            _closeToTrayCheck.CheckedChanged += OnPreferenceChanged;
            _trayLeftClickMuteCheck.CheckedChanged += OnPreferenceChanged;


            Load += async (_, _)  => 
            {
                await RefreshAllStateAsync();
                _ = Task.Run(
                    () => ControllerIpcClient.ListenForMuteUpdatesAsync(
                        OnMuteStateReceived,
                        OnIpcConnectionStateChanged,
                        _ipcCts.Token),
                    _ipcCts.Token);
                if (_forceMinimizedArg || _startMinimizedCheck.Checked)
                {
                    _startHidden = true;
                    WindowState = FormWindowState.Minimized;
                    ShowInTaskbar = false;
                    Hide();
                }
            };
            FormClosing += (_,e) =>
            {
              if (!_exitRequested && e.CloseReason == CloseReason.UserClosing && _closeToTrayCheck.Checked)
              {
                e.Cancel = true;
                ShowInTaskbar = false;
                Hide();
                return;
              }
              _showWaitHandle.Unregister(null);
              _ipcCts.Cancel();
              _ipcCts.Dispose();
              _trayIcon.Visible = false;
              _trayIcon.Dispose();
              _trayMenu.Dispose();
              if (!ReferenceEquals(_mutedIcon, _unmutedIcon))
                  _mutedIcon?.Dispose();
              _unmutedIcon?.Dispose();
            };
        }

        private static Icon? LoadIcon(string fileName)
        {
            string path = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(path))
            {
                return new Icon(path);
            }
            return null;
        }

        private void OnMuteStateReceived(bool isMuted)
        {
            if (IsDisposed || !IsHandleCreated)
                return;

            try
            {
                BeginInvoke(() => UpdateTrayMuteState(isMuted));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void OnIpcConnectionStateChanged()
        {
            if (IsDisposed || !IsHandleCreated)
                return;

            try
            {
                BeginInvoke(async () =>
                {
                    if (IsDisposed)
                        return;

                    RefreshServiceState();
                    await RefreshLockBehaviorStatesAsync();
                });
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void UpdateTrayMuteState(bool isMuted)
        {
            if (IsDisposed)
                return;

            _trayIcon.Icon = isMuted ? _mutedIcon : _unmutedIcon;
            _trayIcon.Text = isMuted
                ? "LockScreenMute Controller (Muted)"
                : "LockScreenMute Controller (Unmuted)";
        }

        protected override void SetVisibleCore(bool value)
        {
            if (_startHidden && value)
            {
                _startHidden = false;
                if (!IsHandleCreated)
                    CreateHandle();
                base.SetVisibleCore(false);
                return;
            }

            base.SetVisibleCore(value);
        }
        private async void ShowFromTray()
        {
            _startHidden = false;
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            await RefreshAllStateAsync();
        }
        private void ExitApplication()
        {
            _exitRequested = true;
            _trayIcon.Visible = false;
            Close();
        }
        private async void OnTrayIconMouseClick(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !_trayLeftClickMuteCheck.Checked)
                return;

            await ControllerIpcClient.SendToggleMuteAsync();
        }
        private void OnTrayIconMouseDoubleClick(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || _trayLeftClickMuteCheck.Checked)
                return;

            ShowFromTray();
        }
        private void LoadPreferencesAndStartup() => RefreshLocalPreferences();
        private void OnPreferenceChanged(object? sender, EventArgs e)
        {
            if (_updatingUi) return;

            try
            {
                using RegistryKey settingsKey = Registry.CurrentUser.CreateSubKey(SettingsKeyPath, writable: true);
                settingsKey.SetValue("StartMinimized", _startMinimizedCheck.Checked ? 1 : 0, RegistryValueKind.DWord);
                settingsKey.SetValue("CloseToTray", _closeToTrayCheck.Checked ? 1 : 0, RegistryValueKind.DWord);
                settingsKey.SetValue("TrayClickTogglesMute", _trayLeftClickMuteCheck.Checked ? 1 : 0, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not save controller preferences:\n{ex.Message}",
                    "Preferences", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        private void OnControllerStartupChanged(object? sender, EventArgs e)
        {
            if (_updatingUi) return;

            try
            {
                using RegistryKey runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
                if (_controllerStartupCheck.Checked)
                {
                    string exePath = Application.ExecutablePath;
                    runKey.SetValue(AppName, $"\"{exePath}\"");
                }
                else
                {
                    runKey.DeleteValue(AppName, throwOnMissingValue: false);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not update login startup entry:\n{ex.Message}",
                    "Startup Entry", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                LoadPreferencesAndStartup();
            }
        }

        



    private void RefreshServiceState()
    {
        if (InvokeRequired)
        {
            BeginInvoke(RefreshServiceState);
            return;
        }

        _updatingUi = true;
        try
        {
            using var sc = new ServiceController(ServiceName);
            sc.Refresh();

            ServiceControllerStatus status = sc.Status;
            _statusLabel.Text = $"Service status: {status}";
            _statusLabel.Update();

            _startButton.Enabled = status == ServiceControllerStatus.Stopped;
            _stopButton.Enabled = status is ServiceControllerStatus.Running
                or ServiceControllerStatus.StartPending
                or ServiceControllerStatus.StopPending;
            _serviceAutoStartCheck.Enabled = true;
            _serviceAutoStartCheck.Checked = sc.StartType == ServiceStartMode.Automatic;
        }
        catch (InvalidOperationException)
        {
            _statusLabel.Text = "Service status: Not installed";
            _statusLabel.Update();
            _startButton.Enabled = false;
            _stopButton.Enabled = false;
            _serviceAutoStartCheck.Enabled = false;
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Status error: {ex.Message}";
            _statusLabel.Update();
            _startButton.Enabled = true;
            _stopButton.Enabled = true;
            Debug.WriteLine($"[Controller] Refresh failed: {ex}");
        }
        finally
        {
            _updatingUi = false;
        }
    }
            private static void WaitForSettle(ServiceControllerStatus targetStatus, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            using var sc = new ServiceController(ServiceName);

            while (sw.Elapsed < timeout)
            {
                sc.Refresh();
                if (sc.Status == targetStatus)
                    return;

                if (targetStatus == ServiceControllerStatus.Running && sc.Status == ServiceControllerStatus.Stopped)
                    return;

                if (targetStatus == ServiceControllerStatus.Stopped && sc.Status == ServiceControllerStatus.Running)
                    return;

                Thread.Sleep(200);
            }
        }

private async Task RunServiceActionAsync(bool start)
{
    _startButton.Enabled = false;
    _stopButton.Enabled = false;

    ServiceControllerStatus desiredStatus = start
        ? ServiceControllerStatus.Running
        : ServiceControllerStatus.Stopped;

    try
    {
        if (!IsElevated())
        {
            try
            {
                string action = start ? "start" : "stop";
                var elevatePsi = new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = $"{action} {ServiceName}",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                using var elevatedProcess = Process.Start(elevatePsi);
                if (elevatedProcess is not null)
                {
                    await Task.Run(() =>
                    {
                        elevatedProcess.WaitForExit();
                        WaitForSettle(desiredStatus, TimeSpan.FromSeconds(10));
                    });
                }
            }
            catch (Win32Exception)
            {
                // User cancelled the UAC prompt
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Elevated {(start ? "start" : "stop")} failed:\n{ex.Message}",
                    "Service Control", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        else
        {
            try
            {
                await Task.Run(() =>
                {
                    using var sc = new ServiceController(ServiceName);
                    sc.Refresh();

                    if (start && sc.Status == ServiceControllerStatus.Stopped)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                    }
                    else if (!start && sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                    }
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to {(start ? "start" : "stop")} service:\n{ex.Message}",
                    "Service Control", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
    finally
    {
        RefreshServiceState();
        await RefreshLockBehaviorStatesAsync();
    }
}
private async void OnServiceAutoStartChanged(object? sender, EventArgs e)
        {
            if (_updatingUi) return;

            bool enableAuto = _serviceAutoStartCheck.Checked;
            _serviceAutoStartCheck.Enabled = false;
            try
            {
                if (!IsElevated())
                {
                    try
                    {
                        var elevatePsi = new ProcessStartInfo
                        {
                            FileName = Application.ExecutablePath,
                            Arguments = enableAuto ? "--autostart-on" : "--autostart-off",
                            UseShellExecute = true,
                            Verb = "runas"
                        };

                        using var elevatedProcess = Process.Start(elevatePsi);
                        if (elevatedProcess is not null)
                        {
                            await Task.Run(() => elevatedProcess.WaitForExit());
                            if (elevatedProcess.ExitCode != 0)
                            {
                                MessageBox.Show(this, "Could not update startup mode.",
                                    "Service Auto-Start", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            }
                        }
                    }
                    catch (Win32Exception)
                    {
                        // User cancelled the UAC prompt
                    }
                }
                else
                {
                    await Task.Run(() => ServiceConfigNative.SetAutomaticStart(ServiceName, enableAuto));
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not update startup mode:\n{ex.Message}",
                    "Service Auto-Start", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                RefreshServiceState();
            }
        }


        private async void OnMuteOnLockChanged(object? sender, EventArgs e)
        {
            if (_updatingUi) return;

            bool muteOnLock = _muteOnLockCheck.Checked;
            await ControllerIpcClient.SetMuteOnLockAsync(muteOnLock);
            Debug.WriteLine($"[Controller] MuteOnLock toggled to: {muteOnLock}");
        }

        private async void OnPauseMediaOnLockChanged(object? sender, EventArgs e)
        {
            if (_updatingUi) return;

            bool pauseMediaOnLock = _pauseMediaOnLockCheck.Checked;
            await ControllerIpcClient.SetPauseMediaOnLockAsync(pauseMediaOnLock);
            Debug.WriteLine($"[Controller] PauseMediaOnLock toggled to: {pauseMediaOnLock}");
        }

        private async void OnLockScreenLeftClickMuteChanged(object? sender, EventArgs e)
        {
            if (_updatingUi) return;

            bool lockScreenClickMute = _lockScreenLeftClickMuteCheck.Checked;
            await ControllerIpcClient.SetLockScreenClickTogglesMuteAsync(lockScreenClickMute);
            Debug.WriteLine($"[Controller] LockScreenClickTogglesMute toggled to: {lockScreenClickMute}");
        }
    }

    private static class ServiceConfigNative
    {
        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SERVICE_CHANGE_CONFIG = 0x0002;
        private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
        private const uint SERVICE_AUTO_START = 0x00000002;
        private const uint SERVICE_DEMAND_START = 0x00000003;

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ChangeServiceConfig(
            IntPtr hService,
            uint dwServiceType,
            uint dwStartType,
            uint dwErrorControl,
            string? lpBinaryPathName,
            string? lpLoadOrderGroup,
            IntPtr lpdwTagId,
            string? lpDependencies,
            string? lpServiceStartName,
            string? lpPassword,
            string? lpDisplayName);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        public static void SetAutomaticStart(string serviceName, bool automatic)
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenSCManager failed.");

            try
            {
                IntPtr svc = OpenService(scm, serviceName, SERVICE_CHANGE_CONFIG);
                if (svc == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenService failed.");

                try
                {
                    uint startType = automatic ? SERVICE_AUTO_START : SERVICE_DEMAND_START;
                    if (!ChangeServiceConfig(
                            svc,
                            SERVICE_NO_CHANGE,
                            startType,
                            SERVICE_NO_CHANGE,
                            null, null, IntPtr.Zero, null, null, null, null))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "ChangeServiceConfig failed.");
                    }
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }
    }
}