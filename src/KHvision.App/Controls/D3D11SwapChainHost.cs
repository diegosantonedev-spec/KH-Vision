using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace KHvision.App.Controls;

/// <summary>
/// Controllo NativeControlHost che ospita una child window Win32 pulita dedicata esclusivamente
/// alla IDXGISwapChain1 zero-copy di Direct3D 11 nella OutputWindow.
/// Intercetta direttamente VK_ESCAPE e WM_SETCURSOR nella WndProc nativa per garantire
/// cursore invisibile e uscita immediata di sicurezza anche quando il focus è sulla superficie GPU.
/// </summary>
public sealed class D3D11SwapChainHost : NativeControlHost
{
    private const string WindowClassName = "KHvision_D3D11_OutputHost";

    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint WsClipChildren = 0x02000000;

    private const uint WmSize = 0x0005;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmSetCursor = 0x0020;
    private const uint WmKeyDown = 0x0100;
    private const uint WmSysKeyDown = 0x0104;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmRButtonDown = 0x0204;

    private const nint VkEscape = 0x1B;
    private const int VkShift = 0x10;
    private const int GwlPUserData = -21;
    private const int BlackBrush = 4;

    private static readonly WndProcDelegate StaticWndProc = WindowProc;
    private static readonly object ClassLock = new();
    private static bool _classRegistered;

    private nint _hwnd;
    private GCHandle _selfHandle;

    public event Action<nint, int, int>? SurfaceCreated;
    public event Action<int, int>? SurfaceResized;
    public event Action? SurfaceDestroying;
    public event Action? EscapePressed;

    public nint NativeHandle => _hwnd;

    public void FocusSurface()
    {
        if (_hwnd != nint.Zero)
        {
            NativeWin32.SetFocus(_hwnd);
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        EnsureWindowClassRegistered();

        int initialW = Math.Max(1, (int)Math.Round(Bounds.Width));
        int initialH = Math.Max(1, (int)Math.Round(Bounds.Height));

        if (NativeWin32.GetClientRect(parent.Handle, out var parentRect))
        {
            int pw = parentRect.Right - parentRect.Left;
            int ph = parentRect.Bottom - parentRect.Top;
            if (pw > 0 && ph > 0)
            {
                initialW = pw;
                initialH = ph;
            }
        }

        _hwnd = NativeWin32.CreateWindowExW(
            0,
            WindowClassName,
            string.Empty,
            WsChild | WsVisible | WsClipSiblings | WsClipChildren,
            0,
            0,
            initialW,
            initialH,
            parent.Handle,
            nint.Zero,
            NativeWin32.GetModuleHandleW(null),
            nint.Zero);

        if (_hwnd == nint.Zero)
        {
            throw new InvalidOperationException("Impossibile creare la child window Win32 per la SwapChain Direct3D 11.");
        }

        _selfHandle = GCHandle.Alloc(this);
        NativeWin32.SetWindowLongPtrW(_hwnd, GwlPUserData, GCHandle.ToIntPtr(_selfHandle));

        SurfaceCreated?.Invoke(_hwnd, initialW, initialH);
        return new PlatformHandle(_hwnd, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        // Rilascia prima la SwapChain sul thread D3D11 prima di distruggere l'HWND nativo
        SurfaceDestroying?.Invoke();

        if (_hwnd != nint.Zero)
        {
            NativeWin32.SetWindowLongPtrW(_hwnd, GwlPUserData, nint.Zero);
            NativeWin32.DestroyWindow(_hwnd);
            _hwnd = nint.Zero;
        }

        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }
    }

    private static void EnsureWindowClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered)
            {
                return;
            }

            var wc = new WndClassExW
            {
                cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
                cbClsExtra = 0,
                cbWndExtra = 0,
                hInstance = NativeWin32.GetModuleHandleW(null),
                hIcon = nint.Zero,
                hCursor = nint.Zero,
                hbrBackground = NativeWin32.GetStockObject(BlackBrush),
                lpszMenuName = null,
                lpszClassName = WindowClassName,
                hIconSm = nint.Zero
            };

            ushort atom = NativeWin32.RegisterClassExW(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                // 1410 = ERROR_CLASS_ALREADY_EXISTS
                if (err != 1410)
                {
                    throw new InvalidOperationException($"RegisterClassExW fallita (Win32 error {err}).");
                }
            }

            _classRegistered = true;
        }
    }

    private static nint WindowProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmEraseBkgnd:
                return 1;

            case WmSetCursor:
                // Mantiene il cursore sempre nascosto sopra la superficie di uscita live
                NativeWin32.SetCursor(nint.Zero);
                return 1;

            case WmLButtonDown:
            case WmRButtonDown:
                NativeWin32.SetFocus(hWnd);
                return 0;

            case WmKeyDown:
            case WmSysKeyDown:
                if (wParam == VkEscape && (NativeWin32.GetKeyState(VkShift) & 0x8000) != 0)
                {
                    var host = ResolveHost(hWnd);
                    if (host is not null)
                    {
                        Dispatcher.UIThread.Post(() => host.EscapePressed?.Invoke());
                    }

                    return 0;
                }
                break;

            case WmSize:
            {
                int width = (int)(lParam.ToInt64() & 0xFFFF);
                int height = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (width > 0 && height > 0)
                {
                    var host = ResolveHost(hWnd);
                    host?.SurfaceResized?.Invoke(width, height);
                }
                return 0;
            }
        }

        return NativeWin32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static D3D11SwapChainHost? ResolveHost(nint hWnd)
    {
        nint ptr = NativeWin32.GetWindowLongPtrW(hWnd, GwlPUserData);
        if (ptr == nint.Zero)
        {
            return null;
        }

        try
        {
            var handle = GCHandle.FromIntPtr(ptr);
            return handle.IsAllocated ? handle.Target as D3D11SwapChainHost : null;
        }
        catch
        {
            return null;
        }
    }

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static class NativeWin32
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern nint GetModuleHandleW(string? lpModuleName);

        [DllImport("gdi32.dll")]
        public static extern nint GetStockObject(int fnObject);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            nint hWndParent,
            nint hMenu,
            nint hInstance,
            nint lpParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyWindow(nint hWnd);

        [DllImport("user32.dll")]
        public static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        public static extern nint SetFocus(nint hWnd);

        [DllImport("user32.dll")]
        public static extern nint SetCursor(nint hCursor);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetClientRect(nint hWnd, out Win32Rect lpRect);

        [DllImport("user32.dll")]
        public static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);
    }
}
