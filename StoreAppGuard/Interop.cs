using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace StoreAppGuard
{
    // ============================================================
    //  Win32 interop used by the guard (no external dependencies)
    // ============================================================
    internal static class Native
    {
        // ---------------- processes ----------------
        [DllImport("kernel32.dll", EntryPoint = "K32EnumProcesses", SetLastError = true)]
        private static extern bool EnumProcesses(uint[] processIds, int arraySizeBytes, out int bytesReturned);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder exeName, ref uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint processId);
        [DllImport("kernel32.dll")]
        internal static extern ulong GetTickCount64();

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint STILL_ACTIVE = 259;

        /// <summary>Image paths of every process we are allowed to query (fast, exception-free).</summary>
        internal static List<string> AllImagePaths()
        {
            List<string> paths = new List<string>();
            uint[] pids = new uint[4096];
            int needed = 0;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (!EnumProcesses(pids, pids.Length * 4, out needed)) return paths;
                if (needed < pids.Length * 4) break;
                pids = new uint[pids.Length * 2];
            }
            int count = needed / 4;
            StringBuilder sb = new StringBuilder(1024);
            for (int i = 0; i < count; i++)
            {
                if (pids[i] == 0) continue;
                IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pids[i]);
                if (h == IntPtr.Zero) continue;
                try
                {
                    sb.Length = 0;
                    uint size = 1024;
                    if (QueryFullProcessImageName(h, 0, sb, ref size)) paths.Add(sb.ToString(0, (int)size));
                }
                finally { CloseHandle(h); }
            }
            return paths;
        }

        /// <summary>True when any process image lives under <paramref name="directory"/> (case-insensitive prefix).</summary>
        internal static bool AnyUnder(string directory, List<string> paths)
        {
            if (string.IsNullOrEmpty(directory) || paths == null) return false;
            string prefix = directory.TrimEnd('\\') + "\\";
            for (int i = 0; i < paths.Count; i++)
            {
                string p = paths[i];
                if (p.Length > prefix.Length && p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        internal static bool AnyUnder(string directory)
        {
            return AnyUnder(directory, AllImagePaths());
        }

        internal static bool IsPidAlive(uint pid)
        {
            if (pid == 0) return false;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return false;
            try { uint code; return GetExitCodeProcess(h, out code) && code == STILL_ACTIVE; }
            finally { CloseHandle(h); }
        }

        internal static void AttachParentConsole()
        {
            try { AttachConsole(0xFFFFFFFF); } catch { }
        }

        // ---------------- window / shell ----------------
        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT { internal int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { internal int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct MINMAXINFO
        {
            internal POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct MONITORINFO
        {
            internal int cbSize;
            internal RECT rcMonitor;
            internal RECT rcWork;
            internal uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct NOTIFYICONDATA
        {
            internal int cbSize;
            internal IntPtr hWnd;
            internal uint uID;
            internal uint uFlags;
            internal uint uCallbackMessage;
            internal IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string szTip;
            internal uint dwState;
            internal uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string szInfo;
            internal uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string szInfoTitle;
            internal uint dwInfoFlags;
            internal Guid guidItem;
            internal IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]
        internal static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        internal static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        internal static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint RegisterWindowMessage(string message);
        [DllImport("user32.dll")]
        internal static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")]
        internal static extern int GetDeviceCaps(IntPtr hDC, int index);
        [DllImport("gdi32.dll")]
        private static extern uint GetPixel(IntPtr hDC, int x, int y);
        [DllImport("user32.dll")]
        internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("user32.dll")]
        internal static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        internal static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO mi);

        internal const uint MONITOR_DEFAULTTONULL = 0x00000000, MONITOR_DEFAULTTONEAREST = 0x00000002;

        internal const uint NIM_ADD = 0x00000000, NIM_MODIFY = 0x00000001, NIM_DELETE = 0x00000002, NIM_SETFOCUS = 0x00000003;
        internal const uint NIF_MESSAGE = 0x00000001, NIF_ICON = 0x00000002, NIF_TIP = 0x00000004, NIF_INFO = 0x00000010, NIF_STATE = 0x00000008;
        internal const uint NIIF_NONE = 0, NIIF_INFO = 1, NIIF_WARNING = 2, NIIF_ERROR = 3, NIIF_USER = 4, NIIF_NOSOUND = 0x10;
        internal const uint NIN_BALLOONUSERCLICK = 0x0405, NIN_BALLOONTIMEOUT = 0x0402;
        internal const uint WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204;
        internal const uint WM_NULL = 0x0000;

        internal const uint SW_RESTORE = 9, SW_SHOWNA = 8, SW_HIDE = 0;
        internal const uint SWP_NOACTIVATE = 0x0010, SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_SHOWWINDOW = 0x0040, SWP_NOZORDER = 0x0004;
        internal static readonly IntPtr HWND_TOPMOST = new IntPtr(-1), HWND_NOTOPMOST = new IntPtr(-2);

        internal const int HTCLIENT = 1, HTMAXBUTTON = 9;
        internal const int WM_NCHITTEST = 0x0084, WM_GETMINMAXINFO = 0x0024, WM_SETTINGCHANGE = 0x001A, WM_NCCALCSIZE = 0x0083;
        internal const int WM_SYSCOMMAND = 0x0112, SC_MAXIMIZE = 0xF030;
        internal const int WM_SHOWME = 0x8000 + 0x501;      // second instance -> show the running window
        internal const int WM_DPICHANGED_ = 0x02E0;

        internal static bool TrayAdd(ref NOTIFYICONDATA nid) { return Shell_NotifyIcon(NIM_ADD, ref nid); }
        internal static bool TrayModify(ref NOTIFYICONDATA nid) { return Shell_NotifyIcon(NIM_MODIFY, ref nid); }
        internal static bool TrayDelete(ref NOTIFYICONDATA nid) { return Shell_NotifyIcon(NIM_DELETE, ref nid); }
        internal static void TraySetFocus(ref NOTIFYICONDATA nid) { Shell_NotifyIcon(NIM_SETFOCUS, ref nid); }

        /// <summary>COLORREF (0x00BBGGRR) of a screen pixel; 0xFFFFFFFF on failure.</summary>
        internal static uint GetScreenPixel(int x, int y)
        {
            IntPtr dc = GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return 0xFFFFFFFF;
            try { return GetPixel(dc, x, y); } finally { ReleaseDC(IntPtr.Zero, dc); }
        }

        // ---------------- DWM ----------------
        internal const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        internal const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        internal const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        internal const int DWMWCP_DONOTROUND = 1, DWMWCP_ROUND = 2;
        internal const int DWMSBT_NONE = 0, DWMSBT_MAINWINDOW = 2, DWMSBT_TRANSIENTWINDOW = 3;

        [DllImport("dwmapi.dll")]
        internal static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
        [DllImport("dwmapi.dll")]
        internal static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);

        // ---------------- error dialogs ----------------
        // SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX:
        // 守护在后台运行, 任何时候都不应该冒出系统错误框 (崩溃后的拉起由 CrashGuard 自己负责)
        internal const uint QuietErrorMode = 0x0001 | 0x0002 | 0x8000;

        [DllImport("kernel32.dll")]
        internal static extern uint SetErrorMode(uint mode);

        // ---------------- COM: IApplicationActivationManager ----------------
        [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationActivationManager
        {
            [PreserveSig] int ActivateApplication(
                [In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                [In, MarshalAs(UnmanagedType.LPWStr)] string arguments,
                [In] int options,
                out uint processId);
        }
        [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]   // CLSID_ApplicationActivationManager (verified in registry)
        private class ApplicationActivationManager { }

        internal sealed class LaunchResult
        {
            internal int Hr;          // 0 = S_OK
            internal uint Pid;
            internal bool TimedOut;
            internal string Error;
            internal bool Ok { get { return !TimedOut && Hr == 0; } }
        }

        // AO_NOERRORUI: 应用启动失败时系统会替调用方弹出一个「参数错误。」之类的错误框 (就是用户最烦的那种弹窗),
        // 而且这个框是模态的 —— 不传这个选项, 调用会一直卡在框上, 直到有人点确定.
        private const int AO_NOERRORUI = 2;

        /// <summary>
        /// Activates a Store app by AUMID the way the shell does. The HRESULT is returned synchronously,
        /// which makes it a reliable "does this app actually start?" probe. Never shows an error dialog.
        /// </summary>
        internal static LaunchResult ActivateApp(string aumid, int timeoutMs)
        {
            LaunchResult r = new LaunchResult();
            Exception err = null;
            Thread t = new Thread(delegate()
            {
                try
                {
                    IApplicationActivationManager mgr = (IApplicationActivationManager)new ApplicationActivationManager();
                    uint pid;
                    r.Hr = mgr.ActivateApplication(aumid, null, AO_NOERRORUI, out pid);
                    r.Pid = pid;
                }
                catch (Exception ex) { err = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            if (!t.Join(timeoutMs))
            {
                r.TimedOut = true;
                r.Hr = unchecked((int)0x80070102);   // WAIT_TIMEOUT
            }
            if (err != null) { r.Hr = unchecked((int)0x80004005); r.Error = err.Message; }
            return r;
        }
    }
}
