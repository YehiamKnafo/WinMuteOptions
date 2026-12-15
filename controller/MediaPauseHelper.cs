using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LockScreenMuteController;

internal static unsafe class MediaPauseHelper
{
    private const int RO_INIT_MULTITHREADED = 1;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;
    private const int PlaybackStatusPlaying = 4;
    private const int LockAppWaitTimeoutMs = 4000;
    private const int LockAppSettleDelayMs = 800;

    private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid IID_IGlobalSystemMediaTransportControlsSessionManagerStatics = new("2050c4ee-11a0-57de-aed7-c97c70338245");

    /// <summary>
    /// Pauses all currently playing Windows SMTC media sessions in the active user session.
    /// When <paramref name="waitForLockApp"/> is true, waits until LockApp.exe is in the foreground
    /// and settled so Windows displays the lock-screen media control transition naturally.
    /// </summary>
    public static void PauseAllActiveMedia(bool waitForLockApp = true)
    {
        Exception? threadException = null;
        var thread = new Thread(() =>
        {
            try
            {
                PauseAllActiveMediaOnMtaThread(waitForLockApp);
            }
            catch (Exception ex)
            {
                threadException = ex;
            }
        })
        {
            IsBackground = true
        };

        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(10));

        if (threadException is not null)
        {
            Debug.WriteLine($"[Controller] PauseAllActiveMedia failed: {threadException}");
        }
    }

    private static void PauseAllActiveMediaOnMtaThread(bool waitForLockApp)
    {
        int hrInit = RoInitialize(RO_INIT_MULTITHREADED);
        bool shouldUninit = hrInit is 0 or 1;
        if (hrInit < 0 && hrInit != RPC_E_CHANGED_MODE)
        {
            Debug.WriteLine($"[Controller] RoInitialize failed: 0x{hrInit:X8}");
            return;
        }

        IntPtr hClassName = IntPtr.Zero;
        IntPtr pStatics = IntPtr.Zero;
        IntPtr pManagerOp = IntPtr.Zero;
        IntPtr pManager = IntPtr.Zero;
        IntPtr pSessions = IntPtr.Zero;

        try
        {
            const string className = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
            int hr = WindowsCreateString(className, (uint)className.Length, out hClassName);
            if (hr < 0)
            {
                Debug.WriteLine($"[Controller] WindowsCreateString failed: 0x{hr:X8}");
                return;
            }

            Guid iidStatics = IID_IGlobalSystemMediaTransportControlsSessionManagerStatics;
            hr = RoGetActivationFactory(hClassName, ref iidStatics, out pStatics);
            if (hr < 0 || pStatics == IntPtr.Zero)
            {
                Debug.WriteLine($"[Controller] RoGetActivationFactory failed: 0x{hr:X8}");
                return;
            }

            // IGlobalSystemMediaTransportControlsSessionManagerStatics::RequestAsync (slot 6)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(pStatics)[6])(pStatics, &pManagerOp);
            if (hr < 0 || pManagerOp == IntPtr.Zero)
            {
                Debug.WriteLine($"[Controller] RequestAsync failed: 0x{hr:X8}");
                return;
            }

            if (!WaitForAsyncOperation(pManagerOp, timeoutMs: 3000))
            {
                Debug.WriteLine("[Controller] RequestAsync did not complete.");
                return;
            }

            // IAsyncOperation<GlobalSystemMediaTransportControlsSessionManager>::GetResults (slot 8)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(pManagerOp)[8])(pManagerOp, &pManager);
            if (hr < 0 || pManager == IntPtr.Zero)
            {
                Debug.WriteLine($"[Controller] RequestAsync GetResults failed: 0x{hr:X8}");
                return;
            }

            // IGlobalSystemMediaTransportControlsSessionManager::GetSessions (slot 7)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(pManager)[7])(pManager, &pSessions);
            if (hr < 0 || pSessions == IntPtr.Zero)
            {
                Debug.WriteLine($"[Controller] GetSessions failed: 0x{hr:X8}");
                return;
            }

            if (waitForLockApp)
            {
                if (!HasAnyPlayingSession(pSessions))
                {
                    return;
                }

                SafeRelease(ref pSessions);
                WaitForLockAppAndSettle();

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(pManager)[7])(pManager, &pSessions);
                if (hr < 0 || pSessions == IntPtr.Zero)
                {
                    Debug.WriteLine($"[Controller] GetSessions after LockApp wait failed: 0x{hr:X8}");
                    return;
                }
            }

            // IVectorView<GlobalSystemMediaTransportControlsSession>::get_Size (slot 7)
            uint count = 0;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)GetVtable(pSessions)[7])(pSessions, &count);
            if (hr < 0)
            {
                Debug.WriteLine($"[Controller] IVectorView::get_Size failed: 0x{hr:X8}");
                return;
            }

            for (uint i = 0; i < count; i++)
            {
                TryPauseSessionAt(pSessions, i);
            }
        }
        finally
        {
            SafeRelease(ref pSessions);
            SafeRelease(ref pManager);
            SafeRelease(ref pManagerOp);
            SafeRelease(ref pStatics);

            if (hClassName != IntPtr.Zero)
            {
                WindowsDeleteString(hClassName);
            }

            if (shouldUninit)
            {
                RoUninitialize();
            }
        }
    }

    private static bool HasAnyPlayingSession(IntPtr pSessions)
    {
        uint count = 0;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)GetVtable(pSessions)[7])(pSessions, &count);
        if (hr < 0 || count == 0)
            return false;

        for (uint i = 0; i < count; i++)
        {
            IntPtr pSession = IntPtr.Zero;
            IntPtr pPlaybackInfo = IntPtr.Zero;
            try
            {
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)GetVtable(pSessions)[6])(pSessions, i, &pSession);
                if (hr < 0 || pSession == IntPtr.Zero)
                    continue;

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(pSession)[9])(pSession, &pPlaybackInfo);
                if (hr < 0 || pPlaybackInfo == IntPtr.Zero)
                    continue;

                int playbackStatus = 0;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)GetVtable(pPlaybackInfo)[7])(pPlaybackInfo, &playbackStatus);
                if (hr >= 0 && playbackStatus == PlaybackStatusPlaying)
                    return true;
            }
            finally
            {
                SafeRelease(ref pPlaybackInfo);
                SafeRelease(ref pSession);
            }
        }

        return false;
    }

    private static void WaitForLockAppAndSettle()
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < LockAppWaitTimeoutMs)
        {
            if (IsLockAppForeground())
            {
                Thread.Sleep(LockAppSettleDelayMs);
                return;
            }

            Thread.Sleep(50);
        }
    }

    private static bool IsLockAppForeground()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return false;

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
            return false;

        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            return string.Equals(proc.ProcessName, "LockApp", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryPauseSessionAt(IntPtr pSessions, uint index)
    {
        IntPtr pSession = IntPtr.Zero;
        IntPtr pPlaybackInfo = IntPtr.Zero;
        IntPtr pControls = IntPtr.Zero;
        IntPtr pPauseOp = IntPtr.Zero;

        try
        {
            // IVectorView<GlobalSystemMediaTransportControlsSession>::GetAt (slot 6)
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)GetVtable(pSessions)[6])(pSessions, index, &pSession);
            if (hr < 0 || pSession == IntPtr.Zero)
                return;

            // IGlobalSystemMediaTransportControlsSession::GetPlaybackInfo (slot 9)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(pSession)[9])(pSession, &pPlaybackInfo);
            if (hr < 0 || pPlaybackInfo == IntPtr.Zero)
                return;

            // IGlobalSystemMediaTransportControlsSessionPlaybackInfo::get_PlaybackStatus (slot 7)
            int playbackStatus = 0;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)GetVtable(pPlaybackInfo)[7])(pPlaybackInfo, &playbackStatus);
            if (hr < 0 || playbackStatus != PlaybackStatusPlaying)
                return;

            int commandSlot = 11; // TryPauseAsync
            // IGlobalSystemMediaTransportControlsSessionPlaybackInfo::get_Controls (slot 6)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(pPlaybackInfo)[6])(pPlaybackInfo, &pControls);
            if (hr >= 0 && pControls != IntPtr.Zero)
            {
                byte isPauseEnabled = 0;
                byte isStopEnabled = 0;
                byte isToggleEnabled = 0;

                _ = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)GetVtable(pControls)[7])(pControls, &isPauseEnabled);
                if (isPauseEnabled == 0)
                {
                    _ = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)GetVtable(pControls)[16])(pControls, &isToggleEnabled);
                    if (isToggleEnabled != 0)
                    {
                        commandSlot = 20; // TryTogglePlayPauseAsync
                    }
                    else
                    {
                        _ = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)GetVtable(pControls)[8])(pControls, &isStopEnabled);
                        if (isStopEnabled != 0)
                        {
                            commandSlot = 12; // TryStopAsync
                        }
                    }
                }
            }

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(pSession)[commandSlot])(pSession, &pPauseOp);
            if (hr < 0 || pPauseOp == IntPtr.Zero)
                return;

            if (WaitForAsyncOperation(pPauseOp, timeoutMs: 2000))
            {
                byte paused = 0;
                _ = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)GetVtable(pPauseOp)[8])(pPauseOp, &paused);
            }
        }
        finally
        {
            SafeRelease(ref pPauseOp);
            SafeRelease(ref pControls);
            SafeRelease(ref pPlaybackInfo);
            SafeRelease(ref pSession);
        }
    }

    private static bool WaitForAsyncOperation(IntPtr pAsyncOp, int timeoutMs)
    {
        IntPtr pAsyncInfo = IntPtr.Zero;
        try
        {
            Guid iidAsyncInfo = IID_IAsyncInfo;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)GetVtable(pAsyncOp)[0])(
                pAsyncOp, &iidAsyncInfo, &pAsyncInfo);
            if (hr < 0 || pAsyncInfo == IntPtr.Zero)
                return false;

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                int status = 0;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)GetVtable(pAsyncInfo)[7])(pAsyncInfo, &status);
                if (hr < 0)
                    return false;

                if (status == AsyncStatusCompleted)
                    return true;

                if (status != AsyncStatusStarted)
                    return false;

                Thread.Sleep(15);
            }

            return false;
        }
        finally
        {
            SafeRelease(ref pAsyncInfo);
        }
    }

    private static IntPtr* GetVtable(IntPtr comPtr) => *(IntPtr**)comPtr;

    private static void SafeRelease(ref IntPtr comPtr)
    {
        if (comPtr != IntPtr.Zero)
        {
            _ = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)GetVtable(comPtr)[2])(comPtr);
            comPtr = IntPtr.Zero;
        }
    }

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", PreserveSig = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
