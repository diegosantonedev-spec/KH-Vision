using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using KHvision.Core.Models;

namespace KHvision.Engine.Video;

/// <summary>
/// Enumera le finestre applicative Win32 realmente catturabili tramite Windows.Graphics.Capture (WGC).
/// Esclude finestre invisibili, cloakate (DWMWA_CLOAKED), tool window (WS_EX_TOOLWINDOW), finestre 0x0,
/// titoli vuoti e tutte le finestre appartenenti al processo corrente KHvision (zero loop di feedback video).
/// </summary>
internal static class Win32WindowEnumerator
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const int MinCapturableDimension = 32;

    private static readonly HashSet<string> ExcludedClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "ApplicationFrameInputSinkWindow"
    };

    public static IReadOnlyList<WindowCaptureTarget> EnumerateCapturableWindows()
    {
        var results = new List<WindowCaptureTarget>(32);
        var processNameCache = new Dictionary<uint, string>();
        uint currentPid = (uint)Environment.ProcessId;
        nint shellWindow = GetShellWindow();

        EnumWindows((hWnd, lParam) =>
        {
            if (hWnd == nint.Zero || hWnd == shellWindow)
            {
                return true;
            }

            if (!IsWindowVisible(hWnd) || IsIconic(hWnd))
            {
                return true;
            }

            // Esclude tutte le finestre del processo KHvision (MainWindow, OutputWindow, dialoghi)
            _ = GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0 || pid == currentPid)
            {
                return true;
            }

            // Esclude tool window (palette flottanti, tooltip, overlay di sistema)
            long exStyle = GetWindowLongPtrCompat(hWnd, GwlExStyle);
            if ((exStyle & WsExToolWindow) != 0)
            {
                return true;
            }

            // Esclude finestre cloakate da DWM (app UWP sospese, desktop virtuali non attivi, host nascosti)
            if (DwmGetWindowAttributeInt(hWnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            int titleLen = GetWindowTextLength(hWnd);
            if (titleLen <= 0)
            {
                return true;
            }

            var titleBuilder = new StringBuilder(titleLen + 1);
            if (GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity) <= 0)
            {
                return true;
            }

            string title = titleBuilder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            // Esclude classi shell di sistema Windows
            var classBuilder = new StringBuilder(128);
            if (GetClassName(hWnd, classBuilder, classBuilder.Capacity) > 0 &&
                ExcludedClassNames.Contains(classBuilder.ToString()))
            {
                return true;
            }

            // Dimensioni reali (preferisce i bordi DWM senza ombre invisibili di Windows 10/11)
            if (!TryGetWindowBounds(hWnd, out int width, out int height) ||
                width < MinCapturableDimension ||
                height < MinCapturableDimension)
            {
                return true;
            }

            if (!processNameCache.TryGetValue(pid, out string? processName))
            {
                processName = ResolveProcessName(pid);
                processNameCache[pid] = processName;
            }

            results.Add(new WindowCaptureTarget(
                Handle: hWnd,
                Title: title,
                ProcessName: processName,
                Width: width,
                Height: height));

            return true;
        }, nint.Zero);

        results.Sort((a, b) =>
        {
            int procCmp = string.Compare(a.ProcessName, b.ProcessName, StringComparison.CurrentCultureIgnoreCase);
            if (procCmp != 0)
            {
                return procCmp;
            }

            return string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase);
        });

        return results;
    }

    public static bool IsWindowAlive(nint hWnd) => hWnd != nint.Zero && IsWindow(hWnd);

    private static bool TryGetWindowBounds(nint hWnd, out int width, out int height)
    {
        if (DwmGetWindowAttributeRect(hWnd, DwmwaExtendedFrameBounds, out Rect dwmRect, Marshal.SizeOf<Rect>()) == 0)
        {
            width = dwmRect.Right - dwmRect.Left;
            height = dwmRect.Bottom - dwmRect.Top;
            if (width > 0 && height > 0)
            {
                return true;
            }
        }

        if (GetWindowRect(hWnd, out Rect rect))
        {
            width = rect.Right - rect.Left;
            height = rect.Bottom - rect.Top;
            return width > 0 && height > 0;
        }

        width = 0;
        height = 0;
        return false;
    }

    private static string ResolveProcessName(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            string name = proc.ProcessName;
            return string.IsNullOrWhiteSpace(name) ? $"PID {pid}" : name;
        }
        catch
        {
            return $"PID {pid}";
        }
    }

    private static long GetWindowLongPtrCompat(nint hWnd, int nIndex) =>
        nint.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern long GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeInt(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeRect(nint hwnd, int dwAttribute, out Rect pvAttribute, int cbAttribute);
}
