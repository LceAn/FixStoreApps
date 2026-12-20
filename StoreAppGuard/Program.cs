using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace StoreAppGuard
{
    // ============================================================
    //  Entry point
    // ============================================================
    internal static class Program
    {
        internal const string MainTitle = "商店应用守护 - StoreAppGuard";
        private const string MutexName = "StoreAppGuard_SingleInstance_v2";

        internal static bool Has(string[] args, string flag)
        {
            return args != null && Array.IndexOf(args, flag) >= 0;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (Has(args, "--once")) { RunOnce(args); return 0; }

            Native.SetErrorMode(Native.QuietErrorMode);     // 这个进程不弹任何系统错误框

            bool created;
            Mutex mtx = new Mutex(true, MutexName, out created);
            if (!created) { SignalRunning(args); return 0; }     // 已经在运行
            try
            {
                App app = new App(args);
                app.Run();
                return 0;
            }
            catch (Exception ex) { CrashGuard.Log("启动失败", ex); return 1; }
            finally { GC.KeepAlive(mtx); }
        }

        /// <summary>命令行 --once [--days N]: 扫描最近 N 天并处理一轮, 然后退出.</summary>
        private static void RunOnce(string[] args)
        {
            // 被脚本带着重定向调用时输出进管道 / 文件 (固定 UTF-8, 不受系统代码页影响);
            // 双击或在终端里直接运行时才挂到父控制台
            bool redirected = Console.IsOutputRedirected;
            if (!redirected) Native.AttachParentConsole();
            try
            {
                if (redirected)
                {
                    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
                    Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
                }
                else Console.OutputEncoding = Encoding.UTF8;
            }
            catch { }
            int days = 3;
            for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--days") int.TryParse(args[i + 1], out days);
            Engine e = new Engine();
            e.ConsoleMode = true;
            e.InitForCli();
            e.RunOnce(days);
        }

        // 已经有一个实例在跑: 让它把窗口显示出来 (看门狗启动的实例什么都不做)
        private static void SignalRunning(string[] args)
        {
            if (Has(args, "--watchdog")) return;
            IntPtr h = Native.FindWindow(null, MainTitle);
            if (h != IntPtr.Zero) Native.PostMessage(h, Native.WM_SHOWME, IntPtr.Zero, IntPtr.Zero);
        }
    }

    // ============================================================
    //  Autostart + watchdog task
    // ============================================================
    internal static class Boot
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "StoreAppGuard";
        internal const string TaskName = "StoreAppGuardWatchdog";
        internal static readonly string ExePath = Assembly.GetExecutingAssembly().Location;

        private static string BaseDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        private static string StopMarker { get { return Path.Combine(BaseDir, "stopped.flag"); } }

        internal static bool AutoStartEnabled
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    {
                        string v = k == null ? null : k.GetValue(RunName) as string;
                        return v != null && v.IndexOf(ExePath, StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }
                catch { return false; }
            }
        }

        internal static void SetAutoStart(bool on, bool silent)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + ExePath + "\"" + (silent ? " --minimized" : ""));
                else k.DeleteValue(RunName, false);
            }
        }

        // ---- "用户主动退出了" 标记: 看门狗看到它就不再拉起 ----
        //   标记只在本次开机内有效 (记录写入时刻与开机时长, 两者一起换算出开机时刻)

        internal static void WriteStopMarker()
        {
            try { File.WriteAllText(StopMarker, DateTime.UtcNow.Ticks + "\t" + Native.GetTickCount64()); } catch { }
        }

        internal static void ClearStopMarker()
        {
            try { if (File.Exists(StopMarker)) File.Delete(StopMarker); } catch { }
        }

        private static DateTime BootMoment()
        {
            return DateTime.UtcNow - TimeSpan.FromMilliseconds(Native.GetTickCount64());
        }

        internal static bool StopMarkerActive()
        {
            try
            {
                if (!File.Exists(StopMarker)) return false;
                string[] p = File.ReadAllText(StopMarker).Trim().Split('\t');
                long ticks; ulong tick;
                if (p.Length < 2 || !long.TryParse(p[0], out ticks) || !ulong.TryParse(p[1], out tick)) return false;
                DateTime written = new DateTime(ticks, DateTimeKind.Utc);
                DateTime bootThen = written - TimeSpan.FromMilliseconds(tick);
                if (Math.Abs((bootThen - BootMoment()).TotalSeconds) > 3) return false;      // 不是同一次开机
                return (DateTime.UtcNow - written).TotalDays < 7;
            }
            catch { return false; }
        }

        // ---- 看门狗: 计划任务, 登录时 + 每 10 分钟尝试启动一次 ----
        //   守护已在运行时新实例会立刻退出; 不在运行 (崩溃 / 被杀) 时它就成为新的守护.
        //   必须把「运行时限」设为无限, 否则任务计划程序会在 3 天后把它杀掉.

        internal static bool WatchdogEnabled()
        {
            return RunSchtasks("/Query /TN " + TaskName) == 0;
        }

        internal static string InstallWatchdog()
        {
            try { return WatchdogEnabled() ? null : SetWatchdog(true); }
            catch (Exception ex) { return ex.Message; }
        }

        /// <returns>null = 成功, 否则是失败原因</returns>
        internal static string SetWatchdog(bool on)
        {
            try
            {
                if (!on)
                {
                    if (WatchdogEnabled()) RunSchtasks("/Delete /TN " + TaskName + " /F");
                    return null;
                }
                // 触发器和主体都要写明当前用户 (SID): 不写等于「任意用户登录」, 普通权限创建会被拒绝访问
                string sid;
                try { sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value; }
                catch { sid = ""; }
                string logon = "    <LogonTrigger><Enabled>true</Enabled><UserId>" + sid + "</UserId><Delay>PT30S</Delay></LogonTrigger>\r\n";
                string xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                    "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                    "  <RegistrationInfo><Description>StoreAppGuard watchdog: keeps the Store app guard running</Description></RegistrationInfo>\r\n" +
                    "  <Triggers>\r\n" + logon +
                    "    <TimeTrigger><StartBoundary>2020-01-01T00:00:00</StartBoundary><Enabled>true</Enabled>" +
                    "<Repetition><Interval>PT10M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition></TimeTrigger>\r\n" +
                    "  </Triggers>\r\n" +
                    "  <Principals><Principal id=\"Author\"><UserId>" + sid + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
                    "  <Settings>\r\n" +
                    "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                    "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                    "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                    "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                    "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                    "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                    "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                    "    <Enabled>true</Enabled>\r\n" +
                    "    <Hidden>false</Hidden>\r\n" +
                    "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                    "    <WakeToRun>false</WakeToRun>\r\n" +
                    "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                    "    <Priority>7</Priority>\r\n" +
                    "  </Settings>\r\n" +
                    "  <Actions Context=\"Author\"><Exec><Command>\"" + SecurityElement.Escape(ExePath) + "\"</Command><Arguments>--watchdog</Arguments></Exec></Actions>\r\n" +
                    "</Task>";
                string tmp = Path.Combine(Path.GetTempPath(), "StoreAppGuard-task.xml");
                File.WriteAllText(tmp, xml, Encoding.Unicode);
                try
                {
                    string output;
                    int rc = RunSchtasks("/Create /XML \"" + tmp + "\" /TN " + TaskName + " /F", out output);
                    if (rc != 0)
                    {
                        // 个别系统连登录触发器也不让建: 退一步只留每 10 分钟一次的触发器 (只差登录后那一下的延迟)
                        File.WriteAllText(tmp, xml.Replace(logon, ""), Encoding.Unicode);
                        rc = RunSchtasks("/Create /XML \"" + tmp + "\" /TN " + TaskName + " /F", out output);
                    }
                    return rc == 0 ? null : "计划任务创建失败 (代码 " + rc + ")" + (output.Length > 0 ? ": " + output : "");
                }
                finally { try { File.Delete(tmp); } catch { } }
            }
            catch (Exception ex) { return ex.Message; }
        }

        private static int RunSchtasks(string args)
        {
            string output;
            return RunSchtasks(args, out output);
        }

        private static int RunSchtasks(string args, out string output)
        {
            output = "";
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                }))
                {
                    Task<string> a = p.StandardOutput.ReadToEndAsync(), b = p.StandardError.ReadToEndAsync();
                    p.WaitForExit(20000);
                    Task.WaitAll(a, b);
                    // 只留最后一行 (schtasks 的报错在最后一行, 上面是定位信息)
                    string[] lines = (a.Result + "\n" + b.Result).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    output = lines.Length > 0 ? lines[lines.Length - 1].Trim() : "";
                    return p.HasExited ? p.ExitCode : -1;
                }
            }
            catch { return -1; }
        }
    }

    // ============================================================
    //  Crash protection: never die from a managed exception; restart if we do
    // ============================================================
    internal static class CrashGuard
    {
        internal static void Install(Application app)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log(e.IsTerminating ? "未处理的异常 (进程将退出)" : "未处理的异常 (已忽略)", e.ExceptionObject);
                if (e.IsTerminating) Restart();
            };
            TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e)
            {
                Log("后台任务异常 (已忽略)", e.Exception);
                e.SetObserved();
            };
            app.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e)
            {
                Log("界面线程异常 (已恢复)", e.Exception);
                e.Handled = true;
            };
        }

        internal static void Log(string what, object ex)
        {
            try
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash-" + DateTime.Now.ToString("yyyyMMdd") + ".log"),
                    "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + what + ": " + ex + Environment.NewLine, new UTF8Encoding(true));
            }
            catch { }
        }

        // 进程真的要没命时, 另起一个自己接着守护 (一小时最多 5 次, 防止崩溃循环)
        private static void Restart()
        {
            try
            {
                string marker = Path.Combine(Path.GetTempPath(), "StoreAppGuard-restart.log");
                DateTime cutoff = DateTime.Now.AddHours(-1);
                int n = 0;
                if (File.Exists(marker))
                    foreach (string l in File.ReadAllLines(marker))
                    {
                        DateTime t;
                        if (DateTime.TryParse(l, out t) && t > cutoff) n++;
                    }
                if (n >= 5) return;
                File.AppendAllText(marker, DateTime.Now.ToString("o") + Environment.NewLine);
                Process.Start(new ProcessStartInfo(Boot.ExePath, "--minimized") { UseShellExecute = false, CreateNoWindow = true });
            }
            catch { }
        }
    }

    // ============================================================
    //  WPF application: owns the engine, the view model, the tray icon and the window
    // ============================================================
    internal sealed class App : Application
    {
        private readonly string[] args;
        private Engine engine;
        private MainVm vm;
        private TrayIcon tray;
        private MainWindow main;
        private ContextMenu trayMenu;
        private DispatcherTimer themeTimer;
        private bool hiddenTipShown, exiting;

        internal App(string[] args)
        {
            this.args = args ?? new string[0];
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            CrashGuard.Install(this);
            try { StartupCore(); }
            catch (Exception ex)
            {
                CrashGuard.Log("初始化失败", ex);
                if (Program.Has(args, "--no-dialog")) { Shutdown(); return; }
                MessageBox.Show("守护进程初始化失败:\n\n" + ex.Message, "商店应用守护", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
            }
        }

        private void StartupCore()
        {
            bool watchdog = Program.Has(args, "--watchdog");
            bool startHidden = watchdog || Program.Has(args, "--minimized");
            Theme.ForceDark = Program.Has(args, "--dark");        // 只用于预览深色配色
            if (watchdog && Boot.StopMarkerActive()) { Shutdown(); return; }     // 用户主动退出过: 不拉起
            if (!watchdog) Boot.ClearStopMarker();

            Theme.Apply(Theme.SystemIsDark());
            engine = new Engine();
            vm = new MainVm(engine);

            tray = new TrayIcon(TrayArt.Get(TrayState.Normal), "商店应用守护");
            tray.LeftClick += ShowMainWindow;
            tray.RightClick += ShowTrayMenu;
            tray.BalloonClick += ShowMainWindow;
            engine.Notice += delegate(string title, string msg, string kind)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    tray.Balloon(title, msg, kind == "error" ? Native.NIIF_ERROR : kind == "warn" ? Native.NIIF_WARNING : Native.NIIF_INFO);
                }));
            };
            vm.Refreshed += UpdateTray;

            main = new MainWindow(vm, this);
            new WindowInteropHelper(main).EnsureHandle();     // 即使不显示也先有句柄, 别的实例才能把它唤出来
            if (!startHidden) main.Show();

            if (Boot.AutoStartEnabled) Boot.SetAutoStart(true, engine.Settings.SilentStart);   // 升级旧版本留下的自启项
            engine.Start();
            if (engine.Settings.Watchdog)
            {
                Task.Factory.StartNew(delegate
                {
                    string err = Boot.InstallWatchdog();
                    if (err != null) engine.WriteLog(LogLevel.Warn, "看门狗未能启用: " + err);
                });
            }
            UpdateTray();
        }

        internal void ShowMainWindow()
        {
            if (exiting || main == null) return;
            if (!main.IsVisible)
            {
                main.Show();
                main.WindowState = WindowState.Normal;
            }
            else if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
            main.Activate();
        }

        internal void HideToTray(Window window)
        {
            window.Hide();
            if (hiddenTipShown) return;
            hiddenTipShown = true;
            tray.Balloon("仍在后台守护", "窗口已收进托盘。双击托盘图标可以随时打开, 右键可以退出。", Native.NIIF_INFO);
        }

        private void UpdateTray()
        {
            if (tray == null) return;
            TrayState st = engine.IsPaused ? TrayState.Paused
                : engine.IsBusy || vm.Working ? TrayState.Busy
                : vm.AttentionCount > 0 ? TrayState.Attention : TrayState.Normal;
            tray.SetIcon(TrayArt.Get(st), "商店应用守护 · " + vm.HeaderStatus);
        }

        private MenuItem TrayItem(string header, Action onClick)
        {
            MenuItem mi = new MenuItem { Header = header };
            if (onClick != null) mi.Click += delegate(object s, RoutedEventArgs e) { onClick(); };
            return mi;
        }

        private void ShowTrayMenu()
        {
            trayMenu = new ContextMenu { Placement = PlacementMode.MousePoint };
            trayMenu.Items.Add(TrayItem("显示主界面", ShowMainWindow));
            trayMenu.Items.Add(new Separator());
            trayMenu.Items.Add(TrayItem("立即检查修复", delegate { engine.RunSweepNow(); }));
            trayMenu.Items.Add(TrayItem(engine.IsPaused ? "恢复守护" : "暂停 30 分钟", delegate { engine.TogglePause(); }));
            MenuItem auto = new MenuItem { Header = "开机自动启动", IsCheckable = true, IsChecked = Boot.AutoStartEnabled };
            auto.Click += delegate(object s, RoutedEventArgs e) { vm.AutoStart = !vm.AutoStart; };
            trayMenu.Items.Add(auto);
            trayMenu.Items.Add(new Separator());
            trayMenu.Items.Add(TrayItem("关于 / 项目主页", delegate { Process.Start(new ProcessStartInfo(Theme.HomePage) { UseShellExecute = true }); }));
            trayMenu.Items.Add(TrayItem("退出", ExitApp));
            trayMenu.IsOpen = true;
        }

        // ---------------- theme follows the system ----------------

        internal void ScheduleThemeChange()
        {
            if (themeTimer == null)
            {
                themeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                themeTimer.Tick += delegate(object s, EventArgs e)
                {
                    themeTimer.Stop();
                    try
                    {
                        Theme.Apply(Theme.SystemIsDark());
                        vm.ThemeChanged();
                        if (main != null) main.OnThemeChanged();
                        UpdateTray();
                    }
                    catch (Exception ex) { CrashGuard.Log("切换主题失败", ex); }
                };
            }
            themeTimer.Stop();
            themeTimer.Start();
        }

        // ---------------- exit ----------------

        internal void ExitApp()
        {
            if (exiting) return;
            exiting = true;
            Boot.WriteStopMarker();        // 告诉看门狗: 这次是用户自己要退出的
            try { engine.Stop(); } catch { }
            try { if (main != null) { main.RealClose = true; main.Close(); } } catch { }
            try { if (tray != null) tray.Dispose(); } catch { }
            Shutdown();
        }
    }
}
