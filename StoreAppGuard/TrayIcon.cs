using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace StoreAppGuard
{
    internal enum TrayState { Normal, Busy, Paused, Attention }

    // ============================================================
    //  Shell tray icon (Shell_NotifyIcon), no WinForms dependency.
    // ============================================================
    internal sealed class TrayIcon : IDisposable
    {
        private const int WM_TRAY = 0x8000 + 0x300;
        private HwndSource src;
        private Native.NOTIFYICONDATA nid;
        private bool added;
        private Icon icon;
        private uint wmTaskbarCreated;

        internal event Action LeftClick;
        internal event Action RightClick;
        internal event Action BalloonClick;

        internal TrayIcon(Icon first, string tip)
        {
            HwndSourceParameters p = new HwndSourceParameters("StoreAppGuardTray");
            p.WindowStyle = unchecked((int)0x80000000);      // WS_POPUP: a real top-level window (hidden), so it still gets broadcasts
            p.ExtendedWindowStyle = 0x00000080;              // WS_EX_TOOLWINDOW
            p.PositionX = -32000; p.PositionY = -32000; p.Width = 1; p.Height = 1;
            src = new HwndSource(p);
            src.AddHook(WndProc);
            wmTaskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");

            nid = new Native.NOTIFYICONDATA();
            nid.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.NOTIFYICONDATA));
            nid.hWnd = src.Handle;
            nid.uID = 1;
            nid.uFlags = Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP;
            nid.uCallbackMessage = (uint)WM_TRAY;
            SetIcon(first, tip);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (wmTaskbarCreated != 0 && msg == (int)wmTaskbarCreated)
            {
                Add();
                handled = true;
                return IntPtr.Zero;
            }
            if (msg != WM_TRAY) return IntPtr.Zero;
            handled = true;
            int m = (int)(lParam.ToInt64() & 0xFFFF);
            if (m == (int)Native.WM_LBUTTONUP)
            {
                Action h = LeftClick; if (h != null) h();
            }
            else if (m == (int)Native.WM_RBUTTONUP)
            {
                Native.SetForegroundWindow(hwnd);
                Action h = RightClick; if (h != null) h();
            }
            else if (m == (int)Native.NIN_BALLOONUSERCLICK)
            {
                Action h = BalloonClick; if (h != null) h();
            }
            return IntPtr.Zero;
        }

        private void Add()
        {
            Native.TrayAdd(ref nid);
            added = true;
        }

        private void Update()
        {
            if (!added) Add();
            else Native.TrayModify(ref nid);
        }

        internal void SetIcon(Icon value, string tip)
        {
            if (value == null) return;
            nid.hIcon = value.Handle;
            nid.szTip = tip ?? "";
            icon = value;          // 图标由 TrayArt 缓存并长期持有, 这里不释放旧句柄
            Update();
        }

        internal void SetTip(string tip)
        {
            nid.szTip = tip ?? "";
            Update();
        }

        /// <param name="kind">0 信息 1 警告 2 错误 (NIIF_*)</param>
        internal void Balloon(string title, string text, uint kind)
        {
            Native.NOTIFYICONDATA b = nid;
            b.uFlags = Native.NIF_INFO;
            b.szInfoTitle = Trunc(title, 63);
            b.szInfo = Trunc(text, 250);
            b.dwInfoFlags = kind;
            Native.TrayModify(ref b);
        }

        private static string Trunc(string s, int max)
        {
            if (s == null) return "";
            return s.Length <= max ? s : s.Substring(0, max - 1) + "…";
        }

        public void Dispose()
        {
            try { if (added) Native.TrayDelete(ref nid); } catch { }
            added = false;
            try { if (src != null) src.Dispose(); } catch { }
            src = null;
            icon = null;
        }
    }

    // ============================================================
    //  Tray icon artwork, drawn at run time
    // ============================================================
    internal static class TrayArt
    {
        private static Icon[] cache;

        /// <summary>当前进程 DPI 下的托盘尺寸 (通常 16 / 20 / 24).</summary>
        internal static int TraySize
        {
            get
            {
                try
                {
                    IntPtr dc = Native.GetDC(IntPtr.Zero);
                    if (dc == IntPtr.Zero) return 16;
                    int dpi = Native.GetDeviceCaps(dc, 88);     // LOGPIXELSX
                    Native.ReleaseDC(IntPtr.Zero, dc);
                    return Math.Max(16, (int)Math.Round(16.0 * dpi / 96.0));
                }
                catch { return 16; }
            }
        }

        internal static Icon Get(TrayState state)
        {
            if (cache == null) cache = new Icon[4];
            int i = (int)state;
            if (cache[i] != null) return cache[i];
            cache[i] = Draw(state, Math.Max(32, TraySize * 2));
            return cache[i];
        }

        private static Icon Draw(TrayState state, int size)
        {
            using (Bitmap bmp = new Bitmap(size, size))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                float s = size;
                Color fill;
                switch (state)
                {
                    case TrayState.Busy: fill = Color.FromArgb(0xFF, 0xD9, 0x7A, 0x00); break;
                    case TrayState.Paused: fill = Color.FromArgb(0xFF, 0x8A, 0x8F, 0x98); break;
                    case TrayState.Attention: fill = Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C); break;
                    default: fill = Color.FromArgb(0xFF, 0x1E, 0x9E, 0x4A); break;
                }
                float pad = s * 0.04f;
                using (SolidBrush b = new SolidBrush(fill)) g.FillEllipse(b, pad, pad, s - 2 * pad, s - 2 * pad);
                // 白色描边, 让图标在任何任务栏底色上都清晰
                using (Pen outline = new Pen(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF), s * 0.035f))
                    g.DrawEllipse(outline, pad, pad, s - 2 * pad, s - 2 * pad);

                using (Pen w = new Pen(Color.White, s * 0.115f))
                {
                    w.StartCap = LineCap.Round; w.EndCap = LineCap.Round; w.LineJoin = LineJoin.Round;
                    switch (state)
                    {
                        case TrayState.Busy:
                            // 圆环 (进行中)
                            g.DrawArc(w, s * 0.30f, s * 0.30f, s * 0.40f, s * 0.40f, -70, 275);
                            break;
                        case TrayState.Paused:
                            g.DrawLine(w, s * 0.39f, s * 0.31f, s * 0.39f, s * 0.69f);
                            g.DrawLine(w, s * 0.61f, s * 0.31f, s * 0.61f, s * 0.69f);
                            break;
                        case TrayState.Attention:
                            g.DrawLine(w, s * 0.50f, s * 0.28f, s * 0.50f, s * 0.55f);
                            g.FillEllipse(Brushes.White, s * 0.455f, s * 0.64f, s * 0.09f, s * 0.09f);
                            break;
                        default:
                            g.DrawLine(w, s * 0.29f, s * 0.52f, s * 0.445f, s * 0.665f);
                            g.DrawLine(w, s * 0.445f, s * 0.665f, s * 0.72f, s * 0.35f);
                            break;
                    }
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }
}
