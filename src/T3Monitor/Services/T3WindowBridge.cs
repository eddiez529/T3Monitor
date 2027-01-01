using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace T3Monitor.Services;

public static class T3WindowBridge
{
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    public static string BuildThreadWebUrl(string origin, string environmentId, string threadId)
    {
        var baseUrl = string.IsNullOrWhiteSpace(origin) ? "http://127.0.0.1:3773" : origin.TrimEnd('/');
        var encodedThread = Uri.EscapeDataString(threadId);
        if (string.IsNullOrWhiteSpace(environmentId))
            return $"{baseUrl}/{encodedThread}";
        return $"{baseUrl}/{Uri.EscapeDataString(environmentId)}/{encodedThread}";
    }

    public static void OpenInT3Web(string origin, string environmentId, string threadId)
    {
        var url = BuildThreadWebUrl(origin, environmentId, threadId);
        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

    public static bool FocusT3DesktopAndCopyTitle(string threadTitle)
    {
        try
        {
            System.Windows.Clipboard.SetText(threadTitle);
        }
        catch { }

        var hwnd = FindT3DesktopWindow();
        if (hwnd == IntPtr.Zero) return false;

        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);
        else
            ShowWindow(hwnd, SW_SHOW);

        SetForegroundWindow(hwnd);
        return true;
    }

    public static void CopyTextSafe(string text)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch { }
    }

    private static IntPtr FindT3DesktopWindow()
    {
        var t3Pids = new HashSet<uint>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.ProcessName.Contains("T3 Code", StringComparison.OrdinalIgnoreCase)
                    || proc.ProcessName.Equals("t3code", StringComparison.OrdinalIgnoreCase))
                {
                    t3Pids.Add((uint)proc.Id);
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        IntPtr found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            GetWindowThreadProcessId(hWnd, out var pid);
            if (t3Pids.Contains(pid))
            {
                var sb = new StringBuilder(256);
                GetWindowText(hWnd, sb, sb.Capacity);
                var title = sb.ToString();
                if (!string.IsNullOrWhiteSpace(title))
                {
                    found = hWnd;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
