using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace StoreAppGuard
{
    // ============================================================
    //  Main window: borderless, acrylic/Mica backdrop (Win11), custom title bar.
    //  The view itself lives in MainWindow.xaml (embedded resource): a title bar on top,
    //  a navigation pane on the left and four pages on the right (only one visible at a time).
    // ============================================================
    internal sealed class MainWindow : Window
    {
        private readonly MainVm vm;
        private readonly App app;
        private readonly Grid root;
        private HwndSource src;
        private IntPtr hwnd;
        private bool followLog = true;
        private bool glassOn;
        private ListBox logList;
        private readonly FrameworkElement[] pages = new FrameworkElement[4];

        /// <summary>true = 真正关闭进程; 否则关窗 = 收进托盘</summary>
        internal bool RealClose;

        internal MainWindow(MainVm vm, App app)
        {
            this.vm = vm;
            this.app = app;
            Title = Program.MainTitle;
            Icon = Art.Logo;                // 任务栏 / Alt+Tab 里的图标
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            AllowsTransparency = false;      // 分层窗口会让系统背景材质失效
            Background = Brushes.Transparent;
            ShowInTaskbar = true;
            MinWidth = 940; MinHeight = 620;
            Width = 1160; Height = 760;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            FontSize = 13;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            SnapsToDevicePixels = true;

            SourceInitialized += OnSourceInitialized;

            object o = XamlReader.Parse(Theme.LoadXaml("MainWindow.xaml"));
            root = (Grid)o;
            Content = root;
            DataContext = vm;
            LoadBounds();

            // 标题栏不用 WindowChrome 的 CaptionHeight: 那样标题栏里的按钮会点不动
            // (WPF 没有办法让按钮在标题栏里可点击), 所以拖动由程序自己处理.
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(-1),       // 整窗一片玻璃: 系统背景材质才会透出来
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            });

            BuildGlow();
            Wire();
            ApplyMaterial();
            ApplyCorners();
            vm.MaterialChanged += ApplyMaterial;
        }

        internal bool GlassOn { get { return glassOn; } }

        // ---------------- window handle / messages ----------------

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            src = (HwndSource)HwndSource.FromHwnd(hwnd);
            src.AddHook(WndProc);
            if (src.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
            ApplyCorners();

            // 上次的位置已经不在任何屏幕上了 (比如拔掉了外接显示器): 回到屏幕中间
            if (Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONULL) == IntPtr.Zero)
            {
                System.Windows.Rect work = SystemParameters.WorkArea;
                if (Width > work.Width) Width = work.Width;
                if (Height > work.Height) Height = work.Height;
                Left = work.Left + (work.Width - Width) / 2;
                Top = work.Top + (work.Height - Height) / 2;
            }
        }

        // ---------------- remember where the window was ----------------

        private string BoundsPath { get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "guard-window.txt"); } }

        // 存成 "x,y,w,h" 一行; 值不合理就当没有
        private void LoadBounds()
        {
            try
            {
                if (!File.Exists(BoundsPath)) return;
                string[] p = File.ReadAllText(BoundsPath).Trim().Split(',');
                double x, y, w, h;
                if (p.Length != 4) return;
                if (!double.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) return;
                if (!double.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y)) return;
                if (!double.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out w)) return;
                if (!double.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out h)) return;
                if (w < MinWidth || h < MinHeight || w > 6000 || h > 6000 || Math.Abs(x) > 30000 || Math.Abs(y) > 30000) return;
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = x; Top = y; Width = w; Height = h;
            }
            catch { }
        }

        private void SaveBounds()
        {
            try
            {
                // RestoreBounds: 最小化 / 最大化的时候也是它还原后的大小
                System.Windows.Rect r = RestoreBounds;
                File.WriteAllText(BoundsPath, ((int)r.Left).ToString(CultureInfo.InvariantCulture) + ","
                    + ((int)r.Top).ToString(CultureInfo.InvariantCulture) + ","
                    + ((int)r.Width).ToString(CultureInfo.InvariantCulture) + ","
                    + ((int)r.Height).ToString(CultureInfo.InvariantCulture));
            }
            catch { }
        }

        private double DpiScale
        {
            get { return src != null && src.CompositionTarget != null ? src.CompositionTarget.TransformToDevice.M11 : 1.0; }
        }

        private IntPtr WndProc(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_GETMINMAXINFO)
            {
                // 无边框窗口最大化时会溢出屏幕边缘 (宽度 = 调整边框). 按显示器工作区给出正确的位置和大小.
                Native.MINMAXINFO mmi = (Native.MINMAXINFO)Marshal.PtrToStructure(lParam, typeof(Native.MINMAXINFO));
                Native.MONITORINFO mi = new Native.MONITORINFO();
                mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
                if (Native.GetMonitorInfo(Native.MonitorFromWindow(h, Native.MONITOR_DEFAULTTONEAREST), ref mi))
                {
                    Native.RECT work = mi.rcWork, area = mi.rcMonitor;
                    mmi.ptMaxPosition.X = Math.Abs(work.Left - area.Left);
                    mmi.ptMaxPosition.Y = Math.Abs(work.Top - area.Top);
                    mmi.ptMaxSize.X = Math.Abs(work.Right - work.Left);
                    mmi.ptMaxSize.Y = Math.Abs(work.Bottom - work.Top);
                }
                double s = DpiScale;
                mmi.ptMinTrackSize.X = (int)Math.Ceiling(MinWidth * s);
                mmi.ptMinTrackSize.Y = (int)Math.Ceiling(MinHeight * s);
                Marshal.StructureToPtr(mmi, lParam, false);
                handled = true;
                return IntPtr.Zero;
            }
            if (msg == Native.WM_SETTINGCHANGE)
            {
                // 系统切换浅色/深色主题或透明效果时, Windows 会广播这个消息
                string s = null;
                try { s = Marshal.PtrToStringUni(lParam); } catch { }
                if (s != null && s.IndexOf("ImmersiveColorSet", StringComparison.OrdinalIgnoreCase) >= 0) app.ScheduleThemeChange();
                return IntPtr.Zero;
            }
            if (msg == Native.WM_SHOWME)
            {
                app.ShowMainWindow();
                handled = true;
                return IntPtr.Zero;
            }
            return IntPtr.Zero;
        }

        // ---------------- backdrop material ----------------

        private void ApplyMaterial()
        {
            glassOn = TryBackdrop(vm.Engine.Settings.Material);
            root.Background = Theme.GetBrush(glassOn ? "Veil" : "Fallback");
        }

        /// <summary>
        /// 请求系统背景材质 (亚克力 / 云母). 不支持时系统会拒绝, 回读值也会对不上 —— 只有确认生效才返回 true;
        /// 否则窗口用不透明背景, 绝不会出现透明或全黑的窗口.
        /// </summary>
        private bool TryBackdrop(int material)
        {
            try
            {
                if (Theme.ForceDark) return false;
                if (material <= 0 || hwnd == IntPtr.Zero) return false;
                if (!Theme.TransparencyEnabled()) return false;
                int v = material == 2 ? Native.DWMSBT_MAINWINDOW : Native.DWMSBT_TRANSIENTWINDOW;
                if (Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_SYSTEMBACKDROP_TYPE, ref v, 4) != 0) return false;
                int got;
                if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_SYSTEMBACKDROP_TYPE, out got, 4) != 0 || got != v) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 兜底: 材质声明生效、但系统其实没有画出来时 (省电模式 / 远程桌面等), 标题栏中间那块空玻璃会是纯黑或纯白.
        /// 那就换成不透明背景, 保证文字始终可读.
        /// </summary>
        private void SanityCheck()
        {
            if (!glassOn || !IsVisible) return;
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate
            {
                try
                {
                    Point p = PointToScreen(new Point(ActualWidth / 2, 24));
                    uint c = Native.GetScreenPixel((int)p.X, (int)p.Y);
                    if (c == 0xFFFFFFFF) return;
                    int r = (int)(c & 0xFF), g = (int)((c >> 8) & 0xFF), b = (int)((c >> 16) & 0xFF);
                    bool broken = Theme.Current.Dark ? (r > 236 && g > 236 && b > 236) : (r < 20 && g < 20 && b < 20);
                    if (!broken) return;
                    glassOn = false;
                    root.Background = Theme.GetBrush("Fallback");
                    vm.Engine.WriteLog(LogLevel.Warn, "系统背景材质没有生效, 已改用不透明背景 (可在设置 → 外观里调整)");
                }
                catch { }
            }));
        }

        /// <summary>Win11 的圆角窗口: 最大化时应该变成直角, 否则四角会露出背景.</summary>
        private void ApplyCorners()
        {
            if (hwnd == IntPtr.Zero) return;
            int v = WindowState == WindowState.Maximized ? Native.DWMWCP_DONOTROUND : Native.DWMWCP_ROUND;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref v, 4);
        }

        // ---------------- glow ----------------

        private static Ellipse MakeGlow(Color c, double size)
        {
            RadialGradientBrush fill = new RadialGradientBrush();
            fill.GradientStops.Add(new GradientStop(c, 0));
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1));
            return new Ellipse { Width = size, Height = size, Fill = fill, Opacity = 0.9 };
        }

        private readonly Ellipse[] glows = new Ellipse[2];

        private void BuildGlow()
        {
            Canvas layer = (Canvas)root.FindName("GlowLayer");
            glows[0] = MakeGlow(Theme.GetColor("GlowA"), 720);
            glows[1] = MakeGlow(Theme.GetColor("GlowB"), 620);
            layer.Children.Add(glows[0]);
            layer.Children.Add(glows[1]);
            SizeChanged += delegate { PlaceGlow(); };
            // 非常缓慢的漂移, 让光有流动的感觉 (只是移动两个渐变圆, 开销可以忽略)
            SineEase ease = new SineEase();
            TranslateTransform t1 = new TranslateTransform(), t2 = new TranslateTransform();
            glows[0].RenderTransform = t1;
            glows[1].RenderTransform = t2;
            t1.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-46, 46, new Duration(TimeSpan.FromSeconds(17))) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
            t1.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(24, -24, new Duration(TimeSpan.FromSeconds(23))) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
            t2.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(38, -38, new Duration(TimeSpan.FromSeconds(21))) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
        }

        private void PlaceGlow()
        {
            Canvas.SetLeft(glows[0], ActualWidth - 430); Canvas.SetTop(glows[0], -340);
            Canvas.SetLeft(glows[1], 300); Canvas.SetTop(glows[1], ActualHeight - 480);
        }

        /// <summary>主题切换后更新光晕颜色和背景.</summary>
        internal void OnThemeChanged()
        {
            Color a = Theme.GetColor("GlowA"), b = Theme.GetColor("GlowB");
            ((RadialGradientBrush)glows[0].Fill).GradientStops[0].Color = a;
            ((RadialGradientBrush)glows[0].Fill).GradientStops[1].Color = Color.FromArgb(0, a.R, a.G, a.B);
            ((RadialGradientBrush)glows[1].Fill).GradientStops[0].Color = b;
            ((RadialGradientBrush)glows[1].Fill).GradientStops[1].Color = Color.FromArgb(0, b.R, b.G, b.B);
            ApplyMaterial();
            SanityCheck();
        }

        // ---------------- wiring ----------------

        private void Wire()
        {
            ((Button)root.FindName("BtnMin")).Click += delegate { WindowState = WindowState.Minimized; };
            ((Button)root.FindName("BtnMax")).Click += delegate { ToggleMax(); };
            ((Button)root.FindName("BtnClose")).Click += delegate { HideToTray(); };

            // 标题栏: 按住拖动窗口, 双击最大化 / 还原
            ((Grid)root.FindName("Caption")).MouseLeftButtonDown += OnCaptionDown;

            // 四个页面叠在一起, 视图模型的 Page 决定显示哪一个
            pages[0] = (FrameworkElement)root.FindName("PgHome");
            pages[1] = (FrameworkElement)root.FindName("PgApps");
            pages[2] = (FrameworkElement)root.FindName("PgActivity");
            pages[3] = (FrameworkElement)root.FindName("PgSettings");
            vm.PropertyChanged += delegate(object s, PropertyChangedEventArgs e)
            {
                if (e.PropertyName == "Page") ShowPage(vm.Page);
            };
            ShowPage(vm.Page);

            // 应用行里的「更多」按钮: 打开这一行的右键菜单
            root.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnOpenMenuClick), true);

            // 对话框打开时: Esc = 取消, 回车 = 确定 (用 PreviewKeyDown, 焦点在搜索框里也照样生效)
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (vm.DialogVis != Visibility.Visible) return;
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    if (vm.DialogCancelVis == Visibility.Visible) vm.DialogCancelCommand.Execute(null);
                    else vm.DialogOkCommand.Execute(null);
                }
                else if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    vm.DialogOkCommand.Execute(null);
                }
            };

            logList = (ListBox)root.FindName("LogList");
            logList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnLogScroll));

            StateChanged += delegate
            {
                vm.Maximized = WindowState == WindowState.Maximized;
                ApplyCorners();
                SaveBounds();
            };
            ContentRendered += delegate { SanityCheck(); };
            Closing += delegate(object s, CancelEventArgs e)
            {
                SaveBounds();
                if (!RealClose) { e.Cancel = true; HideToTray(); }
            };
        }

        private void ShowPage(int n)
        {
            for (int i = 0; i < pages.Length; i++)
                pages[i].Visibility = i == n ? Visibility.Visible : Visibility.Collapsed;

            // 轻轻淡入
            FrameworkElement p = pages[n];
            p.BeginAnimation(OpacityProperty, null);
            p.Opacity = 0;
            p.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(150))));
        }

        private void OnCaptionDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) { ToggleMax(); return; }
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); }
                catch (InvalidOperationException) { }
            }
        }

        private void ToggleMax()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void HideToTray()
        {
            if (WindowState == WindowState.Normal) SaveBounds();
            app.HideToTray(this);
        }

        private void OnLogScroll(object sender, ScrollChangedEventArgs e)
        {
            // 新内容让列表变长时: 停在底部就一直跟随; 用户往上翻了就不再打扰
            if (e.ExtentHeightChange != 0)
            {
                if (followLog) ScrollLogToEnd();
            }
            else if (e.ViewportHeightChange == 0)
            {
                followLog = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 10;
            }
        }

        private ScrollViewer logViewer;

        private void ScrollLogToEnd()
        {
            if (logViewer == null) logViewer = FindChild<ScrollViewer>(logList);
            if (logViewer != null) logViewer.ScrollToBottom();
            else if (vm.Logs.Count > 0) logList.ScrollIntoView(vm.Logs[vm.Logs.Count - 1]);
        }

        private static T FindChild<T>(DependencyObject d) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                DependencyObject c = VisualTreeHelper.GetChild(d, i);
                T t = c as T;
                if (t != null) return t;
                t = FindChild<T>(c);
                if (t != null) return t;
            }
            return null;
        }

        private void OnOpenMenuClick(object sender, RoutedEventArgs e)
        {
            DependencyObject d = e.OriginalSource as DependencyObject;
            Button btn = null;
            while (d != null)
            {
                Button b = d as Button;
                if (b != null && "openMenu".Equals(b.Tag)) { btn = b; break; }
                d = ParentOf(d);
            }
            if (btn == null) return;
            ListBoxItem item = null;
            d = btn;
            while (d != null)
            {
                ListBoxItem li = d as ListBoxItem;
                if (li != null) { item = li; break; }
                d = ParentOf(d);
            }
            if (item == null) return;

            // 菜单挂在应用行的根元素上 (模板里带标记的 Border)
            Border row = FindRow(item);
            if (row == null || row.ContextMenu == null) return;
            e.Handled = true;
            try
            {
                row.ContextMenu.PlacementTarget = btn;
                row.ContextMenu.CustomPopupPlacementCallback = PlaceMenu;
                row.ContextMenu.Placement = PlacementMode.Custom;
                row.ContextMenu.IsOpen = true;
            }
            catch (Exception ex) { vm.Engine.WriteLog(LogLevel.Error, "打开菜单失败: " + ex.Message); }
        }

        // 菜单在按钮下方打开, 右边缘与按钮对齐 («⋯» 在行的最右边, 左对齐会伸到窗口外面)
        private static CustomPopupPlacement[] PlaceMenu(Size popupSize, Size targetSize, Point offset)
        {
            return new[] { new CustomPopupPlacement(new Point(targetSize.Width - popupSize.Width, targetSize.Height + 2), PopupPrimaryAxis.Vertical) };
        }

        private static Border FindRow(DependencyObject d)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                DependencyObject c = VisualTreeHelper.GetChild(d, i);
                Border b = c as Border;
                if (b != null && "appRow".Equals(b.Tag)) return b;
                b = FindRow(c);
                if (b != null) return b;
            }
            return null;
        }

        private static DependencyObject ParentOf(DependencyObject d)
        {
            try
            {
                DependencyObject p = VisualTreeHelper.GetParent(d);
                if (p == null) p = LogicalTreeHelper.GetParent(d);
                return p;
            }
            catch { return LogicalTreeHelper.GetParent(d); }
        }
    }
}
