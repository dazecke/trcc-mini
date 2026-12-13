using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class TrayAppearance : IDisposable
{
    private readonly NotifyIcon tray;
    private Icon icon;
    private bool light;
    private Size size;

    internal TrayAppearance(NotifyIcon tray)
    {
        this.tray = tray;
        Refresh();
    }

    internal static Icon LoadWindowIcon()
    {
        return Load("TRCC-Mini.ico", SystemInformation.IconSize);
    }

    internal void Refresh()
    {
        bool nextLight = ReadLightTheme();
        Size nextSize = TaskbarIconSize();
        if (icon != null && nextLight == light && nextSize == size) return;
        Icon next = Load(nextLight ? "Tray-Dark.ico" : "Tray-Light.ico", nextSize);
        try { tray.Icon = next; }
        catch { next.Dispose(); throw; }
        if (icon != null) icon.Dispose();
        icon = next;
        light = nextLight;
        size = nextSize;
    }

    private static Icon Load(string name, Size size)
    {
        using (Stream data = typeof(TrayAppearance).Assembly.GetManifestResourceStream("TRCCMini.Icons." + name))
            return new Icon(data, size);
    }

    internal static bool ReadLightTheme(string valueName = "SystemUsesLightTheme", bool fallback = false)
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                object value = key == null ? null : key.GetValue(valueName);
                return value is int ? (int)value != 0 : fallback;
            }
        }
        catch (SecurityException) { return fallback; }
        catch (UnauthorizedAccessException) { return fallback; }
        catch (IOException) { return fallback; }
    }

    private static Size TaskbarIconSize()
    {
        try
        {
            IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
            uint dpi = taskbar != IntPtr.Zero ? GetDpiForWindow(taskbar) : 0;
            if (dpi != 0)
            {
                int width = GetSystemMetricsForDpi(49, dpi);  // SM_CXSMICON
                int height = GetSystemMetricsForDpi(50, dpi); // SM_CYSMICON
                if (width > 0 && height > 0) return new Size(width, height);
            }
        }
        catch (EntryPointNotFoundException) { }
        return SystemInformation.SmallIconSize;
    }

    public void Dispose()
    {
        if (icon != null) icon.Dispose();
        icon = null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int metric, uint dpi);
}
