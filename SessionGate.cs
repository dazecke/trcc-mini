using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

internal static class SessionGate
{
    private const string UsbMutex = @"Global\TRCC-Mini-Vision-Max-USB-v1";
    internal static readonly int Id = Process.GetCurrentProcess().SessionId;

    internal static bool IsConsole { get { return WTSGetActiveConsoleSessionId() == (uint)Id; } }

    internal static bool IsUnlockedConsole()
    {
        if (!IsConsole)
            return false;
        IntPtr data;
        int size;
        const int wtsSessionInfoEx = 25;
        if (!WTSQuerySessionInformation(IntPtr.Zero, Id, wtsSessionInfoEx, out data, out size))
            return false;
        try
        {
            // WTSINFOEXW Level 1, x64: the union begins at offset 8.
            return size >= 20 && Marshal.ReadInt32(data) == 1 &&
                Marshal.ReadInt32(data, 8) == Id && Marshal.ReadInt32(data, 12) == 0 &&
                Marshal.ReadInt32(data, 16) == 1;
        }
        finally { WTSFreeMemory(data); }
    }

    internal static void RequireConsole(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (!IsConsole)
            throw new OperationCanceledException("Die lokale Sitzung ist nicht mehr aktiv.");
    }

    internal static void WithUsbLock(CancellationToken stop, Action action, Action waiting = null)
    {
        using (Mutex mutex = OpenUsbMutex())
        {
            int winner;
            try
            {
                var handles = new WaitHandle[] { stop.WaitHandle, mutex };
                winner = waiting == null ? WaitHandle.WaitAny(handles) : WaitHandle.WaitAny(handles, 0);
                if (winner == WaitHandle.WaitTimeout)
                {
                    waiting();
                    winner = WaitHandle.WaitAny(handles);
                }
            }
            catch (AbandonedMutexException error)
            {
                if (error.MutexIndex != 1)
                    throw;
                winner = 1;
            }
            if (winner == 0)
                return;
            try
            {
                RequireConsole(stop);
                if (!IsUnlockedConsole())
                    return;
                action();
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private static Mutex OpenUsbMutex()
    {
        var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        const MutexRights use = MutexRights.Synchronize | MutexRights.Modify;
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(users, use, AccessControlType.Allow));
        // Preserve full rights for the creating account, with limited use rights for other accounts.
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new MutexAccessRule(identity.User, MutexRights.FullControl, AccessControlType.Allow));
        Mutex existing;
        if (Mutex.TryOpenExisting(UsbMutex, use, out existing))
            return existing;
        bool created;
        try { return new Mutex(false, UsbMutex, out created, security); }
        catch (UnauthorizedAccessException)
        {
            // Another user may have created it after TryOpenExisting.
            if (Mutex.TryOpenExisting(UsbMutex, use, out existing))
                return existing;
            return new Mutex(false, UsbMutex, out created, security);
        }
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    internal static extern bool WTSRegisterSessionNotification(IntPtr window, int flags);
    [DllImport("wtsapi32.dll")]
    internal static extern bool WTSUnRegisterSessionNotification(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr RegisterSuspendResumeNotification(IntPtr window, uint flags);
    [DllImport("user32.dll")]
    internal static extern bool UnregisterSuspendResumeNotification(IntPtr registration);
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int id, int infoClass, out IntPtr data, out int size);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr data);
}
