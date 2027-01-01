using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
namespace LockScreenMuteService;

public enum SessionLockState
{
    Unknown,
    Locked,
    Unlocked
}

public sealed class SessionLockTracker
{
    private readonly object _lock = new();
    private readonly Dictionary<uint, SessionLockState> _states = new();

    public void OnSessionChange(SessionChangeDescription changeDescription)
    {
        if (changeDescription.SessionId < 0)
            return;

        uint sid = (uint)changeDescription.SessionId;
        lock (_lock)
        {
            switch (changeDescription.Reason)
            {
                case SessionChangeReason.SessionLock:
                    _states[sid] = SessionLockState.Locked;
                    break;
                case SessionChangeReason.SessionUnlock:
                case SessionChangeReason.SessionLogon:
                    _states[sid] = SessionLockState.Unlocked;
                    break;
                case SessionChangeReason.SessionLogoff:
                case SessionChangeReason.ConsoleDisconnect:
                    _states[sid] = SessionLockState.Unknown;
                    break;
            }
        }
    }

    public SessionLockState GetState(uint sessionId)
    {
        lock (_lock)
        {
            return _states.TryGetValue(sessionId, out SessionLockState state)
                ? state
                : SessionLockState.Unknown;
        }
    }

    public void TryMarkInitiallyUnlocked(uint sessionId)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(sessionId, out SessionLockState existing) || existing == SessionLockState.Unknown)
            {
                _states[sessionId] = SessionLockState.Unlocked;
            }
        }
    }
}

public sealed partial class Worker(ILogger<Worker> logger, SessionLockTracker sessionTracker) : BackgroundService
{

    //on test - 
    // @"C:\Program Files\LockScreenMute\LockScreenMute.exe";
    //on prod - 
    // @"C:\Program Files\WinMuteOptions\Overlay\Overlay.exe";
     private readonly string _overlayExePath = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "Overlay", "Overlay.exe"));
    private Process? _winlogonOverlay;
    private Process? _defaultOverlay;
    private Process? _pauseMediaProcess;
    private CancellationTokenSource? _pauseMediaCts;
    private readonly object _pauseMediaLock = new();
    private uint? _activeOverlaySessionId;
    private readonly MuteIpcServer _ipcServer = new();
    private readonly object _audioLock = new();
    private MMDeviceEnumerator? _enumerator;
    private const string ServiceSettingsKeyPath = @"SOFTWARE\WinMuteOptionsService";
    private const string MuteOnLockValueName = "MuteOnLock";
    private const string PauseMediaOnLockValueName = "PauseMediaOnLock";
    private const string LockScreenClickTogglesMuteValueName = "LockScreenClickTogglesMute";
    private volatile bool _muteOnLockEnabled;
    private volatile bool _pauseMediaOnLockEnabled;
    private volatile bool _lockScreenClickTogglesMuteEnabled = true;

    private bool LoadBooleanSetting(string valueName, bool defaultValue = false)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(ServiceSettingsKeyPath, writable: false);
            object? rawValue = key?.GetValue(valueName);
            return rawValue is null ? defaultValue : Convert.ToInt32(rawValue) == 1;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "unable to load {Setting} setting from registry", valueName);
            return defaultValue;
        }
    }

    private void SaveBooleanSetting(string valueName, bool enabled)
    {
        try
        {
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(ServiceSettingsKeyPath, writable: true);
            key.SetValue(valueName, enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "unable to persist {Setting} setting to registry", valueName);
        }
    }

    private static string? ResolveControllerExePath()
    {
        string[] candidates =
        [
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Controller", "WinMuteOptions.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "controller", "LockScreenMuteController", "WinMuteOptions.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "controller", "bin", "Release", "net11.0-windows", "WinMuteOptions.exe"))
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private void StopPauseMediaHelper()
    {
        CancellationTokenSource? cts;
        Process? proc;
        lock (_pauseMediaLock)
        {
            cts = _pauseMediaCts;
            _pauseMediaCts = null;
            proc = _pauseMediaProcess;
            _pauseMediaProcess = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(200);
                }
            }
            catch
            {
                // Ignore if already exited
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private void PauseActiveMediaInSession(uint sessionId)
    {
        string? controllerExePath = ResolveControllerExePath();
        if (controllerExePath is null)
        {
            logger.LogWarning("Controller executable not found for pausing media on lock");
            return;
        }

        StopPauseMediaHelper();

        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        lock (_pauseMediaLock)
        {
            _pauseMediaCts = cts;
        }

        _ = Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return;

            IntPtr userToken = IntPtr.Zero;
            IntPtr envBlock = IntPtr.Zero;

            try
            {
                if (!NativeMethods.WTSQueryUserToken(sessionId, out userToken) || userToken == IntPtr.Zero)
                {
                    logger.LogWarning("WTSQueryUserToken failed when pausing media: {Err}", Marshal.GetLastWin32Error());
                    return;
                }

                if (token.IsCancellationRequested)
                    return;

                NativeMethods.CreateEnvironmentBlock(out envBlock, userToken, false);

                var si = new NativeMethods.STARTUPINFO
                {
                    cb = Marshal.SizeOf<NativeMethods.STARTUPINFO>(),
                    lpDesktop = @"winsta0\Default"
                };

                string workingDir = Path.GetDirectoryName(controllerExePath) ?? AppContext.BaseDirectory;
                uint flags = NativeMethods.CREATE_UNICODE_ENVIRONMENT | NativeMethods.CREATE_NO_WINDOW;
                string commandLine = $"\"{controllerExePath}\" --pause-media";

                if (!NativeMethods.CreateProcessAsUser(
                        userToken,
                        controllerExePath,
                        commandLine,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        false,
                        flags,
                        envBlock,
                        workingDir,
                        ref si,
                        out var pi))
                {
                    logger.LogWarning("CreateProcessAsUser(--pause-media) failed: {Err}", Marshal.GetLastWin32Error());
                    return;
                }

                if (pi.hThread != IntPtr.Zero) NativeMethods.CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero)
                {
                    Process? spawned = null;
                    try
                    {
                        spawned = Process.GetProcessById((int)pi.dwProcessId);
                    }
                    catch
                    {
                        // Process may have exited quickly
                    }
                    NativeMethods.CloseHandle(pi.hProcess);

                    if (spawned is not null)
                    {
                        bool keepTracked = false;
                        lock (_pauseMediaLock)
                        {
                            if (ReferenceEquals(_pauseMediaCts, cts) && !token.IsCancellationRequested)
                            {
                                _pauseMediaProcess = spawned;
                                keepTracked = true;
                            }
                        }

                        if (!keepTracked)
                        {
                            try
                            {
                                if (!spawned.HasExited)
                                    spawned.Kill(entireProcessTree: true);
                            }
                            catch
                            {
                            }
                            spawned.Dispose();
                        }
                    }
                }
                logger.LogInformation("Triggered pause active media in session {SessionId}, PID {Pid}", sessionId, pi.dwProcessId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "unable to pause active media on lock");
            }
            finally
            {
                if (envBlock != IntPtr.Zero) NativeMethods.DestroyEnvironmentBlock(envBlock);
                if (userToken != IntPtr.Zero) NativeMethods.CloseHandle(userToken);
            }
        });
    }
    private Task ToggleDefaultEndpointMuteAsync()
    
    {
    lock (_audioLock)
    {
        if (_enumerator is null)
            return Task.CompletedTask;

        try
        {
            using MMDevice device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            device.AudioEndpointVolume.Mute = !device.AudioEndpointVolume.Mute;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "unable to toggle default audio endpoint mute state");
        }
    }

    return Task.CompletedTask;
}
    

    public void ToggleDefaultEndpointMute(MMDeviceEnumerator enumerator)
{
    lock (_audioLock)
    {
        try
        {
            enumerator ??= new MMDeviceEnumerator();
            using MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            device.AudioEndpointVolume.Mute = !device.AudioEndpointVolume.Mute;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "unable to toggle default audio endpoint mute state");
        }
    }
}
    private bool TryReadCurrentEndpointMuteState(MMDeviceEnumerator enumerator, out bool isMuted)
    {
        lock (_audioLock)
        {
            
            try
            {
                using MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                isMuted = device.AudioEndpointVolume.Mute;
                return true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "unable to query default audio endpoint mute state");
                isMuted = false;
                return false;
            }
        }
    }

    private static bool IsLogonUiRunning(uint activeSessionId)
    {
        Process[] processes = Process.GetProcessesByName("LogonUI");
        try
        {
            foreach (Process process in processes)
            {
                try
                {
                    if ((uint)process.SessionId == activeSessionId)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Process may have exited between enumeration and inspection
                }
            }

            return false;
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static bool HasLoggedInUser(uint sessionId)
    {
        if (NativeMethods.WTSQueryUserToken(sessionId, out IntPtr userToken))
        {
            if (userToken != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(userToken);
            }
            return true;
        }

        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _enumerator = new MMDeviceEnumerator();
        _muteOnLockEnabled = LoadBooleanSetting(MuteOnLockValueName);
        _pauseMediaOnLockEnabled = LoadBooleanSetting(PauseMediaOnLockValueName);
        _lockScreenClickTogglesMuteEnabled = LoadBooleanSetting(LockScreenClickTogglesMuteValueName, defaultValue: true);
        _ipcServer.OnToggleMuteRequested = ToggleDefaultEndpointMuteAsync;
        _ipcServer.OnSetMuteOnLockRequested = enabled =>
        {
            _muteOnLockEnabled = enabled;
            SaveBooleanSetting(MuteOnLockValueName, enabled);
            return Task.CompletedTask;
        };
        _ipcServer.GetMuteOnLockState = () => _muteOnLockEnabled;
        _ipcServer.OnSetPauseMediaOnLockRequested = enabled =>
        {
            _pauseMediaOnLockEnabled = enabled;
            SaveBooleanSetting(PauseMediaOnLockValueName, enabled);
            return Task.CompletedTask;
        };
        _ipcServer.GetPauseMediaOnLockState = () => _pauseMediaOnLockEnabled;
        _ipcServer.OnSetLockClickToggleRequested = enabled =>
        {
            _lockScreenClickTogglesMuteEnabled = enabled;
            SaveBooleanSetting(LockScreenClickTogglesMuteValueName, enabled);
            _ipcServer.BroadcastLockClickToggle(enabled);
            return Task.CompletedTask;
        };
        _ipcServer.GetLockClickToggleState = () => _lockScreenClickTogglesMuteEnabled;

        try
        {
            bool? lastMuted = null;
            if (TryReadCurrentEndpointMuteState(_enumerator, out bool initialMuted))
            {
                lastMuted = initialMuted;
                _ipcServer.SetInitialMuteState(initialMuted);
            }

            _ = _ipcServer.RunAsync(stoppingToken);
            bool wasScreenLocked = false;
            while (!stoppingToken.IsCancellationRequested)
            {
                bool isMuted;
                if (TryReadCurrentEndpointMuteState(_enumerator, out bool queriedMuted))
                {
                    isMuted = queriedMuted;
                    if (lastMuted != isMuted)
                    {
                        lastMuted = isMuted;
                        if (logger.IsEnabled(LogLevel.Information))
                        {
                            logger.LogInformation("Mute state changed to {isMuted} at {time}", isMuted, DateTimeOffset.Now);
                        }
                        _ipcServer.BroadcastMuteState(isMuted);
                    }
                }
                else
                {
                    isMuted = lastMuted ?? false;
                }

                uint activeSessionId = NativeMethods.WTSGetActiveConsoleSessionId();
                bool hasActiveSession = activeSessionId != 0xFFFFFFFF;
                bool logonUiRunning = hasActiveSession && IsLogonUiRunning(activeSessionId);

                bool isScreenLocked = false;
                if (hasActiveSession)
                {
                    SessionLockState lockState = sessionTracker.GetState(activeSessionId);
                    if (lockState == SessionLockState.Unknown && !logonUiRunning && HasLoggedInUser(activeSessionId))
                    {
                        sessionTracker.TryMarkInitiallyUnlocked(activeSessionId);
                        lockState = sessionTracker.GetState(activeSessionId);
                    }

                    isScreenLocked = lockState switch
                    {
                        SessionLockState.Unlocked => false,
                        SessionLockState.Locked => logonUiRunning,
                        _ => logonUiRunning // Pre-logon / cold boot before any user has signed in
                    };
                }
                if (hasActiveSession && isScreenLocked)
                {
                    if (!wasScreenLocked)
                    {
                        try
                        {
                            using MMDevice device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                            //here i need to wire the ipc so if mute on lock unticked its false and if its ticked its true keep in mind this statement is inside a while loop 
                            device.AudioEndpointVolume.Mute = _muteOnLockEnabled;                        }
                        catch (Exception ex)
                        {
                            
                            logger.LogWarning(ex, "unable to mute default audio endpoint on lock");                        
                        }

                        if (_pauseMediaOnLockEnabled && HasLoggedInUser(activeSessionId))
                        {
                            PauseActiveMediaInSession(activeSessionId);
                        }
                    }
                    if (_activeOverlaySessionId.HasValue && _activeOverlaySessionId.Value != activeSessionId)
                    {
                        StopOverlay(ref _winlogonOverlay);
                        StopOverlay(ref _defaultOverlay);
                    }

                    _activeOverlaySessionId = activeSessionId;
                    EnsureOverlayRunning(activeSessionId, @"winsta0\Default", ref _defaultOverlay, isMuted);
                    EnsureOverlayRunning(activeSessionId, @"winsta0\Winlogon", ref _winlogonOverlay, isMuted);
                }
                else
                {
                    StopPauseMediaHelper();
                    StopOverlay(ref _winlogonOverlay);
                    StopOverlay(ref _defaultOverlay);
                    _activeOverlaySessionId = null;
                }
                wasScreenLocked = isScreenLocked;
                await Task.Delay(50, stoppingToken);
            }
        }
        finally
        {
            StopPauseMediaHelper();
            StopOverlay(ref _defaultOverlay);
            StopOverlay(ref _winlogonOverlay);
            _enumerator?.Dispose();
            _enumerator = null;
            _ipcServer?.Dispose();
        }
    }
      private void StopOverlay(ref Process? overlay)
    {
        if (overlay is { HasExited: false })
        {
            try
            {
                overlay.Kill(entireProcessTree: true);
                overlay.WaitForExit(1000);
            }
            catch
            {
                // Ignore if already exited
            }
        }
        overlay?.Dispose();
        overlay = null;
    }
     private void EnsureOverlayRunning(uint sessionId, string desktop, ref Process? overlay, bool isMuted)
    {
        
        bool isDefaultDesktop = string.Equals(desktop, @"winsta0\Default", StringComparison.OrdinalIgnoreCase);
        string desktopState = isDefaultDesktop ? "desktop" : "winlogon";
        if (overlay is { HasExited: false })
        {
            return;
        }

        overlay?.Dispose();
        overlay = null;

        if (!File.Exists(_overlayExePath))
        {
            logger.LogWarning("Overlay executable not found at {Path}", _overlayExePath);
            return;
        }

        // Use the service's own SYSTEM token for both Default and Winlogon desktops so
        // the overlay spawns even before any user logs in (when WTSQueryUserToken has no token).
        if (!NativeMethods.OpenProcessToken(
                NativeMethods.GetCurrentProcess(),
                NativeMethods.TOKEN_DUPLICATE | NativeMethods.TOKEN_QUERY |
                NativeMethods.TOKEN_ASSIGN_PRIMARY | NativeMethods.TOKEN_ADJUST_SESSIONID,
                out IntPtr baseToken))
        {
            logger.LogWarning("OpenProcessToken failed: {Err}", Marshal.GetLastWin32Error());
            return;
        }

        IntPtr primaryToken = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;

        try
        {
            var sa = new NativeMethods.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<NativeMethods.SECURITY_ATTRIBUTES>() };
            if (!NativeMethods.DuplicateTokenEx(
                    baseToken,
                    NativeMethods.MAXIMUM_ALLOWED,
                    ref sa,
                    NativeMethods.SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation,
                    NativeMethods.TOKEN_TYPE.TokenPrimary,
                    out primaryToken))
            {
                logger.LogWarning("DuplicateTokenEx failed: {Err}", Marshal.GetLastWin32Error());
                return;
            }

            // Point the duplicated token at the console session.
            // winsta0 is per-session; the service lives in session 0 while the
            // console (login screen / lock screen) is in a different session.
            if (!NativeMethods.SetTokenInformation(
                    primaryToken,
                    NativeMethods.TOKEN_INFORMATION_CLASS.TokenSessionId,
                    ref sessionId,
                    sizeof(uint)))
            {
                logger.LogWarning("SetTokenInformation(TokenSessionId) failed: {Err}",
                    Marshal.GetLastWin32Error());
                return;
            }
               if (isDefaultDesktop)
                {
                    uint uiAccess = 1;
                    if (!NativeMethods.SetTokenInformation(
                            primaryToken,
                            NativeMethods.TOKEN_INFORMATION_CLASS.TokenUIAccess,
                            ref uiAccess,
                            sizeof(uint)))
                    {
                        logger.LogWarning("SetTokenInformation(TokenUIAccess) failed: {Err}",
                            Marshal.GetLastWin32Error());
                        return;
                    }
                }

            NativeMethods.CreateEnvironmentBlock(out envBlock, primaryToken, false);

            var si = new NativeMethods.STARTUPINFO
            {
                cb = Marshal.SizeOf<NativeMethods.STARTUPINFO>(),
                lpDesktop = desktop
            };

            string workingDir = Path.GetDirectoryName(_overlayExePath) ?? @"C:\Program Files\LockScreenMute";
            uint flags = NativeMethods.CREATE_UNICODE_ENVIRONMENT
                       | NativeMethods.CREATE_NO_WINDOW;
            string flag = isMuted ? "--muted" : "--unmuted";
            string clickFlag = _lockScreenClickTogglesMuteEnabled ? "--clickable" : "--non-clickable";
            string commandLine = $"\"{_overlayExePath}\" {flag} {desktopState} {clickFlag}";
            bool created = NativeMethods.CreateProcessAsUser(
                primaryToken,
                _overlayExePath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                flags,
                envBlock,
                workingDir,
                ref si,
                out var pi);

            if (!created)
            {
                logger.LogWarning("CreateProcessAsUser failed: {Err}", Marshal.GetLastWin32Error());
                return;
            }

            logger.LogInformation("Overlay spawned on {Desktop}, PID {Pid}", desktop, pi.dwProcessId);

            if (pi.hThread != IntPtr.Zero) NativeMethods.CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero)
            {
                overlay = Process.GetProcessById((int)pi.dwProcessId);
                NativeMethods.CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            if (envBlock != IntPtr.Zero) NativeMethods.DestroyEnvironmentBlock(envBlock);
            if (primaryToken != IntPtr.Zero) NativeMethods.CloseHandle(primaryToken);
            if (baseToken != IntPtr.Zero) NativeMethods.CloseHandle(baseToken);
        }
    }
       private static partial class NativeMethods
    {
        internal const uint MAXIMUM_ALLOWED = 0x02000000;
        internal const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        internal const uint CREATE_NO_WINDOW = 0x08000000;
        internal const uint TOKEN_DUPLICATE = 0x0002;
        internal const uint TOKEN_QUERY = 0x0008;
        internal const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
        internal const uint TOKEN_ADJUST_SESSIONID = 0x0100;

        internal enum TOKEN_INFORMATION_CLASS 
        {
             TokenSessionId = 12,
             TokenUIAccess = 26 
             
        }

        internal enum SECURITY_IMPERSONATION_LEVEL
        {
            SecurityAnonymous,
            SecurityIdentification,
            SecurityImpersonation,
            SecurityDelegation
        }

        internal enum TOKEN_TYPE
        {
            TokenPrimary = 1,
            TokenImpersonation
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct STARTUPINFO
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [LibraryImport("kernel32.dll")]
        internal static partial uint WTSGetActiveConsoleSessionId();
        
        [LibraryImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

        [LibraryImport("kernel32.dll")]
        internal static partial IntPtr GetCurrentProcess();

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool OpenProcessToken(
            IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetTokenInformation(
            IntPtr tokenHandle,
            TOKEN_INFORMATION_CLASS tokenInformationClass,
            ref uint tokenInformation,
            int tokenInformationLength);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool DuplicateTokenEx(
            IntPtr hExistingToken,
            uint dwDesiredAccess,
            ref SECURITY_ATTRIBUTES lpTokenAttributes,
            SECURITY_IMPERSONATION_LEVEL impersonationLevel,
            TOKEN_TYPE tokenType,
            out IntPtr phNewToken);

        [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true, CharSet =CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreateProcessAsUser(
            IntPtr hToken,
            string? lpApplicationName,
            string? lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [LibraryImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool CreateEnvironmentBlock(
            out IntPtr lpEnvironment,
            IntPtr hToken,
            [MarshalAs(UnmanagedType.Bool)] bool bInherit);

        [LibraryImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool CloseHandle(IntPtr hObject);
    }
}
