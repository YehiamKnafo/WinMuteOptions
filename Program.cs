using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Security.Principal;
namespace LockScreenMuteController;

internal static class Program
{
    private const string ServiceName = "LockScreenMuteService";
    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        // In Main():
    if (args.Length > 0 && IsElevated())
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
        return; // Exit the elevated worker process after doing the SCM action
    }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new ControllerForm());
    }

    private sealed class ControllerForm : Form
    {
        private readonly Label _statusLabel = new() { AutoSize = true, Location = new Point(16, 16) };
        private readonly Button _startButton = new() { Text = "Start", Location = new Point(16, 46), Width = 95 };
        private readonly Button _stopButton = new() { Text = "Stop", Location = new Point(120, 46), Width = 95 };
        private readonly CheckBox _launchOnBootCheck = new() { Text = "Launch on boot", AutoSize = true, Location = new Point(16, 86) };
        private readonly CheckBox _muteOnLockCheck = new() { Text = "Mute on lock", AutoSize = true, Location = new Point(16, 114) };

        private bool _updatingUi;

        public ControllerForm()
        {
            Text = "LockScreenMute Controller";
            ClientSize = new Size(240, 155);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            Controls.AddRange([_statusLabel, _startButton, _stopButton, _launchOnBootCheck, _muteOnLockCheck]);

            _startButton.Click += async (_, _) => await RunServiceActionAsync(start: true);
            _stopButton.Click += async (_, _) => await RunServiceActionAsync(start: false);
            _launchOnBootCheck.CheckedChanged += OnLaunchOnBootChanged;
            _muteOnLockCheck.CheckedChanged += OnMuteOnLockChanged;

            Load += (_, _) => RefreshServiceState();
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
        _launchOnBootCheck.Enabled = true;
        _launchOnBootCheck.Checked = sc.StartType == ServiceStartMode.Automatic;
    }
    catch (InvalidOperationException)
    {
        _statusLabel.Text = "Service status: Not installed";
        _statusLabel.Update();
        _startButton.Enabled = false;
        _stopButton.Enabled = false;
        _launchOnBootCheck.Enabled = false;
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

private async Task RunServiceActionAsync(bool start)
{
    _startButton.Enabled = false;
    _stopButton.Enabled = false;

    ServiceControllerStatus desiredStatus = start
        ? ServiceControllerStatus.Running
        : ServiceControllerStatus.Stopped;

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
        finally
        {
            RefreshServiceState();
        }

        return;
    }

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
    finally
    {
        RefreshServiceState();
    }
}

        private void OnLaunchOnBootChanged(object? sender, EventArgs e)
        {
            if (_updatingUi) return;

            bool enableAuto = _launchOnBootCheck.Checked;
            try
            {
                ServiceConfigNative.SetAutomaticStart(ServiceName, enableAuto);
                RefreshServiceState();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not update startup mode:\n{ex.Message}",
                    "Launch on Boot", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RefreshServiceState();
            }
        }

        private void OnMuteOnLockChanged(object? sender, EventArgs e)
        {
            if (_updatingUi) return;

            bool muteOnLock = _muteOnLockCheck.Checked;
            // Placeholder hook: wire this toggle to your named pipe client / config when ready.
            Debug.WriteLine($"[Controller] MuteOnLock toggled to: {muteOnLock}");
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