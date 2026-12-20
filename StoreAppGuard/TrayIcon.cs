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
    //  Tray icon artwork, drawn at run time.
    //  The shape is the bag / shield of the logo (assets\LogoArt.cs); only the colour changes with the state.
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
            // 托盘尺寸的 2 倍: 高 DPI 下系统要更大的图时不用临时放大
            cache[i] = FromBitmap(Render(state, Math.Max(32, TraySize * 2)));
            return cache[i];
        }

        private static Icon FromBitmap(Bitmap bmp)
        {
            try { return Icon.FromHandle(bmp.GetHicon()); }
            finally { bmp.Dispose(); }
        }

        /// <summary>画出指定状态的托盘图标 (供 Get 调用, 也方便单独渲染出来检查).</summary>
        internal static Bitmap Render(TrayState state, int size)
        {
            // 4 倍超采样再缩小: 16 px 下边缘和里面的符号才是干净的
            const int ss = 4;
            using (Bitmap big = new Bitmap(size * ss, size * ss, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(big))
                {
                    g.Clear(Color.Transparent);
                    Draw(g, state, size * ss);
                }
                Bitmap small = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics g2 = Graphics.FromImage(small))
                using (System.Drawing.Imaging.ImageAttributes ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    g2.CompositingQuality = CompositingQuality.HighQuality;
                    g2.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g2.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    ia.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);
                    g2.DrawImage(big, new Rectangle(0, 0, size, size), 0, 0, big.Width, big.Height, GraphicsUnit.Pixel, ia);
                }
                return small;
            }
        }

        //  轮廓: 与 logo 的袋身是同一条曲线 (256 设计空间里的坐标, 见 assets\LogoArt.cs 的 Body). 第一个数是段类型: 1 直线, 3 贝塞尔
        private static readonly float[] ShapeStart = { 74f, 78f };
        private static readonly float[][] Shape =
        {
            new float[] { 1, 182, 78, 0, 0, 0, 0 },
            new float[] { 3, 192, 78, 198, 84, 198, 94 },
            new float[] { 3, 198, 110, 200, 122, 203, 134 },
            new float[] { 3, 196, 178, 166, 201, 128, 214 },
            new float[] { 3, 90, 201, 60, 178, 53, 134 },
            new float[] { 3, 56, 122, 58, 110, 58, 94 },
            new float[] { 3, 58, 84, 64, 78, 74, 78 },
        };

        /// <summary>袋身宽 150 (x 53..203), 中心 (128, 146). 占满图标宽度的 94%.</summary>
        private static GraphicsPath Shield(float s)
        {
            float k = s * 0.94f / 150f;
            float ox = s / 2f - 128f * k, oy = s / 2f - 146f * k;
            GraphicsPath p = new GraphicsPath(FillMode.Winding);
            PointF prev = new PointF(ox + ShapeStart[0] * k, oy + ShapeStart[1] * k);
            p.StartFigure();
            foreach (float[] r in Shape)
            {
                // 直线行的终点在第 1、2 列, 贝塞尔行的终点在第 5、6 列
                PointF end = r[0] == 3 ? new PointF(ox + r[5] * k, oy + r[6] * k) : new PointF(ox + r[1] * k, oy + r[2] * k);
                if (r[0] == 3) p.AddBezier(prev, new PointF(ox + r[1] * k, oy + r[2] * k), new PointF(ox + r[3] * k, oy + r[4] * k), end);
                else p.AddLine(prev, end);
                prev = end;
            }
            p.CloseFigure();
            return p;
        }

        private static void Draw(Graphics g, TrayState state, float s)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            Color fill;
            switch (state)
            {
                case TrayState.Busy: fill = Color.FromArgb(0xFF, 0xD9, 0x7A, 0x00); break;
                case TrayState.Paused: fill = Color.FromArgb(0xFF, 0x8A, 0x8F, 0x98); break;
                case TrayState.Attention: fill = Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C); break;
                default: fill = Color.FromArgb(0xFF, 0x1E, 0x9E, 0x4A); break;
            }

            using (GraphicsPath shield = Shield(s))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, shield);
                // 白色描边, 让图标在任何任务栏底色上都清晰
                using (Pen outline = new Pen(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF), s * 0.035f)) g.DrawPath(outline, shield);
            }

            // 袋身底是尖的, 符号的视觉中心比外框中心略高
            float cx = s / 2f, cy = s / 2f - s * 0.03f;
            using (Pen w = new Pen(Color.White, s * 0.10f))
            {
                w.StartCap = LineCap.Round; w.EndCap = LineCap.Round; w.LineJoin = LineJoin.Round;
                switch (state)
                {
                    case TrayState.Busy:
                        // 圆环 (进行中)
                        g.DrawArc(w, cx - s * 0.20f, cy - s * 0.20f, s * 0.40f, s * 0.40f, -70, 275);
                        break;
                    case TrayState.Paused:
                        g.DrawLine(w, cx - s * 0.075f, cy - s * 0.15f, cx - s * 0.075f, cy + s * 0.15f);
                        g.DrawLine(w, cx + s * 0.075f, cy - s * 0.15f, cx + s * 0.075f, cy + s * 0.15f);
                        break;
                    case TrayState.Attention:
                        g.DrawLine(w, cx, cy - s * 0.17f, cx, cy + s * 0.04f);
                        using (SolidBrush dot = new SolidBrush(Color.White)) g.FillEllipse(dot, cx - s * 0.05f, cy + s * 0.11f, s * 0.10f, s * 0.10f);
                        break;
                    default:
                        // 对勾: 与 logo 里的位置和比例一致
                        g.DrawLine(w, cx - s * 0.2256f, cy - s * 0.0013f, cx - s * 0.0564f, cy + s * 0.1741f);
                        g.DrawLine(w, cx - s * 0.0564f, cy + s * 0.1741f, cx + s * 0.2318f, cy - s * 0.158f);
                        break;
                }
            }
        }
    }
}
