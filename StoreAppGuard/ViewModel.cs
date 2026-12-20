using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace StoreAppGuard
{
    internal sealed class RelayCommand : ICommand
    {
        private readonly Action<object> execute;
        private readonly Predicate<object> canExecute;

        internal RelayCommand(Action<object> execute, Predicate<object> canExecute)
        {
            this.execute = execute;
            this.canExecute = canExecute;
        }

        public bool CanExecute(object parameter) { return canExecute == null || canExecute(parameter); }
        public void Execute(object parameter) { execute(parameter); }
        public event EventHandler CanExecuteChanged
        {
            add { CommandManager.RequerySuggested += value; }
            remove { CommandManager.RequerySuggested -= value; }
        }
    }

    internal sealed class LogVm
    {
        // 属性而不是字段: 界面靠绑定读它们
        public string Time { get; internal set; }
        public string Text { get; internal set; }
        public string Glyph { get; internal set; }
        public int Level { get; internal set; }
        public Brush Brush { get; internal set; }
        public Brush TextBrush { get; internal set; }

        internal void Retint()
        {
            Brush = Theme.GetBrush(Level == 1 ? "Success" : Level == 2 ? "Warn" : Level == 3 ? "Err" : "T3");
            TextBrush = Theme.GetBrush(Level == 2 ? "Warn" : Level == 3 ? "Err" : "T1");
        }
    }

    // ============================================================
    //  「设置 → 系统环境」里的一行
    // ============================================================
    internal sealed class EnvVm : INotifyPropertyChanged, ICommand
    {
        internal EnvItem Item;
        private readonly MainVm owner;

        public event PropertyChangedEventHandler PropertyChanged;
        public event EventHandler CanExecuteChanged
        {
            add { CommandManager.RequerySuggested += value; }
            remove { CommandManager.RequerySuggested -= value; }
        }

        internal EnvVm(MainVm owner, string key)
        {
            this.owner = owner;
            Item = new EnvItem { Key = key, Title = "", Why = "", Status = "" };
        }

        private void Raise(string n)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(n));
        }

        internal void Set(EnvItem i)
        {
            Item = i;
            foreach (string n in new[] { "Title", "Why", "Status", "Ok", "FixVis", "Brush", "Glyph", "FixTip" }) Raise(n);
        }

        public string Title { get { return Item.Title; } }
        public string Why { get { return Item.Why; } }
        public string Status { get { return Item.Status; } }
        public bool Ok { get { return Item.Ok; } }
        public Visibility FixVis { get { return Item.Ok ? Visibility.Collapsed : Visibility.Visible; } }
        public Brush Brush { get { return Theme.GetBrush(Item.Ok ? "Success" : "Caution"); } }
        public string Glyph { get { return Item.Ok ? "\uE73E" : "\uE7BA"; } }
        public string FixTip { get { return Item.NeedsAdmin ? "修改系统设置需要管理员权限, 会弹出确认框" : "现在修改"; } }

        public bool CanExecute(object parameter) { return !owner.Working; }
        public void Execute(object parameter) { owner.FixEnv(this); }
    }

    internal enum AppStatus { Busy, Ask, Manual, Failed, Unverified, Idle, Verified, Running, Ignored }

    // ============================================================
    //  One application (a row in the application page, a tile on the home page)
    // ============================================================
    internal sealed class AppVm : INotifyPropertyChanged, IComparable<AppVm>
    {
        internal readonly string Family;
        private readonly MainVm owner;
        internal PkgView View;
        internal AppStatus Status;
        internal bool NeedsAttention;

        private string name, componentTag, detail, statusText, actionText;
        private Brush statusBrush, statusBg;
        private System.Windows.Media.ImageSource icon;
        private bool isBusy, isIgnored;
        private Visibility actionVis = Visibility.Collapsed, menuVis = Visibility.Visible;

        public event PropertyChangedEventHandler PropertyChanged;

        private void Raise(string n)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(n));
        }

        private bool Set<T>(ref T field, T value, string n)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            Raise(n);
            return true;
        }

        internal AppVm(MainVm owner, string family)
        {
            this.owner = owner;
            Family = family;
            OpenCommand = new RelayCommand(delegate(object o) { owner.OpenApp(this); }, delegate(object o) { return !IsBusy; });
            RepairCommand = new RelayCommand(delegate(object o) { owner.Retry(this); }, delegate(object o) { return !IsBusy && !owner.Working; });
            ReinstallCommand = new RelayCommand(delegate(object o) { owner.Reinstall(this); }, delegate(object o) { return !IsBusy && !owner.Working; });
            StoreCommand = new RelayCommand(delegate(object o) { owner.OpenStore(this); }, null);
            CopyCommand = new RelayCommand(delegate(object o) { owner.CopyName(this); }, null);
            IgnoreCommand = new RelayCommand(delegate(object o) { owner.Ignore(this); }, delegate(object o) { return !IsIgnored; });
            RemoveCommand = new RelayCommand(delegate(object o) { owner.Remove(this); }, delegate(object o) { return !IsBusy; });
            ActionCommand = new RelayCommand(delegate(object o) { owner.DoAction(this); }, delegate(object o) { return !IsBusy && !owner.Working; });
        }

        public string Name { get { return name; } }
        public string ComponentTag { get { return componentTag; } }
        public string Detail { get { return detail; } }
        public string StatusText { get { return statusText; } }
        public string ActionText { get { return actionText; } }
        public Brush StatusBrush { get { return statusBrush; } }
        public Brush StatusBg { get { return statusBg; } }
        public System.Windows.Media.ImageSource Icon { get { return icon; } }
        public bool IsBusy { get { return isBusy; } }
        public bool IsIgnored { get { return isIgnored; } }
        public Visibility ActionVis { get { return actionVis; } }
        public Visibility MenuVis { get { return menuVis; } }

        // 必须是公共属性: 行里的按钮和右键菜单靠绑定拿到它们
        public ICommand OpenCommand { get; private set; }
        public ICommand RepairCommand { get; private set; }
        public ICommand ReinstallCommand { get; private set; }
        public ICommand StoreCommand { get; private set; }
        public ICommand CopyCommand { get; private set; }
        public ICommand IgnoreCommand { get; private set; }
        public ICommand RemoveCommand { get; private set; }
        public ICommand ActionCommand { get; private set; }

        internal static string RungLabel(int rung)
        {
            switch (rung)
            {
                case 1: return "重新注册";
                case 2: return "重建数据";
                case 3: return "重置应用";
                case 4: return "重装";
                default: return "修复";
            }
        }

        internal void SetIcon(System.Windows.Media.ImageSource src)
        {
            Set(ref icon, src, "Icon");
        }

        /// <summary>用引擎的快照刷新这一行. 只能在界面线程调用.</summary>
        internal void Apply(PkgView v, bool paused)
        {
            View = v;
            DateTime now = DateTime.Now;
            bool secondary = !string.IsNullOrEmpty(v.TargetAumid) && v.TargetAumid != v.Aumid;

            AppStatus s; string st, at = null; string brush, bg, d;
            if (v.IsIgnored)
            {
                s = AppStatus.Ignored; st = "已忽略"; brush = "Neutral"; bg = "NeutralBg"; at = "取消忽略";
                d = "不再监控和修复 · 取消忽略后重新加入监控";
            }
            else
            {
                if (v.IsBusy) { s = AppStatus.Busy; st = string.IsNullOrEmpty(v.BusyText) ? "处理中…" : v.BusyText; brush = "Info"; bg = "InfoBg"; }
                else if (paused) { s = AppStatus.Idle; st = "已暂停"; brush = "Neutral"; bg = "NeutralBg"; }
                else if (v.AskRung > 0) { s = AppStatus.Ask; st = "等你确认"; brush = "Caution"; bg = "CautionBg"; at = "继续修复"; }
                else if (v.ManualUntil > now) { s = AppStatus.Manual; st = "需要你处理"; brush = "Critical"; bg = "CriticalBg"; at = "重装"; }
                else if (v.IsRunning) { s = AppStatus.Running; st = "运行中"; brush = "Success"; bg = "SuccessBg"; }
                else if (v.LastResult == "failed") { s = AppStatus.Failed; st = "修复未成功"; brush = "Critical"; bg = "CriticalBg"; at = "重试"; }
                else if (v.LastResult == "verified" && v.LastRepair > DateTime.MinValue) { s = AppStatus.Verified; st = "已修复 " + v.LastRepair.ToString("HH:mm"); brush = "Success"; bg = "SuccessBg"; }
                else if (v.LastResult == "unverified") { s = AppStatus.Unverified; st = "待验证"; brush = "Caution"; bg = "CautionBg"; at = "重试"; }
                else { s = AppStatus.Idle; st = "监控中"; brush = "Neutral"; bg = "NeutralBg"; }

                // 先说现在是什么情况, 再说上次做了什么
                List<string> parts = new List<string>();
                if (secondary) parts.Add("出问题的是这个组件");
                if (s == AppStatus.Ask) parts.Add("重新注册没有修好。继续需要重建它的本机数据 (旧数据会先备份, 可能要重新登录)");
                else if (s == AppStatus.Manual) parts.Add("三种方式都试过了, 需要卸载重装或手动处理");
                else if (s == AppStatus.Failed) parts.Add("上次的修复没有执行成功");
                else if (s == AppStatus.Unverified) parts.Add("修复后没能确认它能否打开");
                else if (v.IsBusy) parts.Add("正在处理, 请稍候");
                if (v.LastRung > 0 && v.LastRepair > DateTime.MinValue)
                    parts.Add("上次: " + RungLabel(v.LastRung) + " · " + v.LastRepair.ToString("MM-dd HH:mm"));
                d = parts.Count > 0 ? string.Join("   ·   ", parts.ToArray())
                    : (paused ? "暂停期间只记录, 不处理" : v.IsRunning ? "正在运行" : "目前正常");
            }

            Set(ref name, v.DisplayName ?? Engine.PrettyName(v.Family), "Name");
            Set(ref componentTag, secondary && !v.IsIgnored ? v.TargetName : "", "ComponentTag");
            Set(ref statusText, st, "StatusText");
            Set(ref actionText, at, "ActionText");
            Set(ref statusBrush, Theme.GetBrush(brush), "StatusBrush");
            Set(ref statusBg, Theme.GetBrush(bg), "StatusBg");
            Set(ref isBusy, v.IsBusy, "IsBusy");
            Set(ref isIgnored, v.IsIgnored, "IsIgnored");
            Set(ref actionVis, at == null ? Visibility.Collapsed : Visibility.Visible, "ActionVis");
            Set(ref menuVis, v.IsIgnored ? Visibility.Collapsed : Visibility.Visible, "MenuVis");
            Set(ref detail, d, "Detail");

            Status = s;
            // 「待验证」也算: 修过了但没能确认它能打开, 多半还是坏的, 应该让用户看见
            NeedsAttention = !v.IsIgnored && (s == AppStatus.Busy || s == AppStatus.Ask || s == AppStatus.Manual
                || s == AppStatus.Failed || s == AppStatus.Unverified);

            if (icon == null && v.ExePath != null && owner.QueueIcon(Family))
            {
                string path = v.ExePath, fam = Family;
                Task.Factory.StartNew(delegate
                {
                    System.Windows.Media.ImageSource src = IconLoader.Load(path);
                    owner.IconLoaded(fam, src);
                });
            }
        }

        public int CompareTo(AppVm other)
        {
            return string.Compare(Name, other.Name, StringComparison.CurrentCulture);
        }
    }

    // ============================================================
    //  Application icons: take the largest icon the executable has and let WPF scale it
    // ============================================================
    internal static class IconLoader
    {
        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHDefExtractIcon(string file, int index, uint flags, out IntPtr large, out IntPtr small, uint size);

        internal static System.Windows.Media.ImageSource Load(string exe)
        {
            try
            {
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return null;
                IntPtr l, s;
                // 高 16 位是大图标尺寸, 低 16 位是小图标尺寸
                int hr = SHDefExtractIcon(exe, 0, 0, out l, out s, (256u << 16) | 32u);
                if ((hr == 0 || hr == 1) && l != IntPtr.Zero)
                {
                    try
                    {
                        System.Windows.Media.Imaging.BitmapSource bs = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(l, System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                        bs.Freeze();
                        return bs;
                    }
                    finally
                    {
                        Native.DestroyIcon(l);
                        if (s != IntPtr.Zero) Native.DestroyIcon(s);
                    }
                }
                using (System.Drawing.Icon ic = System.Drawing.Icon.ExtractAssociatedIcon(exe))
                {
                    if (ic == null) return null;
                    System.Windows.Media.Imaging.BitmapSource bs = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(ic.Handle, System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                    return bs;
                }
            }
            catch { return null; }
        }
    }

    // ============================================================
    //  Main view model
    // ============================================================
    internal sealed class MainVm : INotifyPropertyChanged
    {
        internal readonly Engine Engine;
        private readonly Dispatcher disp;
        private readonly DispatcherTimer timer;
        private readonly Dictionary<string, AppVm> byFam = new Dictionary<string, AppVm>();
        private readonly HashSet<string> iconQueued = new HashSet<string>();
        private readonly List<LogVm> allLogs = new List<LogVm>();
        private static readonly string[] Filters = { "all", "attention", "ok", "ignored" };
        private string filter = "all", logFilter = "all", search = "";
        private Action dialogOk;
        private bool working, autoStart;
        private int attention, page, total;
        private string heroState;
        private Brush heroBrush, heroIconBg, heroBg, heroBorder;
        private string heroGlyph;

        /// <summary>需要用户关注的应用数 (修复中 / 等确认 / 需处理 / 失败).</summary>
        internal int AttentionCount { get { return attention; } }

        // 这些必须是属性: WPF 的绑定不认公共字段
        public ObservableCollection<AppVm> Apps { get; private set; }          // 应用页 (筛选后)
        public ObservableCollection<AppVm> Tiles { get; private set; }         // 主页的小卡片 (全部)
        public ObservableCollection<AppVm> Attention { get; private set; }    // 需要用户处理的应用
        public ObservableCollection<LogVm> Logs { get; private set; }          // 动态页 (筛选后)
        public ObservableCollection<LogVm> Recent { get; private set; }        // 主页最近的几条
        public ObservableCollection<EnvVm> Env { get; private set; }           // 系统环境检查

        public event PropertyChangedEventHandler PropertyChanged;
        /// <summary>窗口材质设置变了, 窗口需要重新应用.</summary>
        internal event Action MaterialChanged;

        // 必须是公共属性 (界面上用 Command="{Binding ...}" 绑定)
        public RelayCommand SweepCommand { get; private set; }
        public RelayCommand PauseCommand { get; private set; }
        public RelayCommand GoAppsCommand { get; private set; }
        public RelayCommand GoActivityCommand { get; private set; }
        public RelayCommand RegisterAllCommand { get; private set; }
        public RelayCommand EnvRecheckCommand { get; private set; }
        public RelayCommand CopyLogCommand { get; private set; }
        public RelayCommand OpenLogFolderCommand { get; private set; }
        public RelayCommand ClearLogCommand { get; private set; }
        public RelayCommand CleanupLogsCommand { get; private set; }
        public RelayCommand ForgetCommand { get; private set; }
        public RelayCommand CheckUpdateCommand { get; private set; }
        public RelayCommand HomePageCommand { get; private set; }
        public RelayCommand ResetSettingsCommand { get; private set; }
        public RelayCommand DialogOkCommand { get; private set; }
        public RelayCommand DialogCancelCommand { get; private set; }

        public MainVm(Engine engine)
        {
            Engine = engine;
            disp = Dispatcher.CurrentDispatcher;
            DialogVis = Visibility.Collapsed;      // 枚举默认值是 Visible, 不显式关掉会一启动就弹出空对话框
            Apps = new ObservableCollection<AppVm>();
            Tiles = new ObservableCollection<AppVm>();
            Attention = new ObservableCollection<AppVm>();
            Logs = new ObservableCollection<LogVm>();
            Recent = new ObservableCollection<LogVm>();
            Env = new ObservableCollection<EnvVm>();
            Env.Add(new EnvVm(this, "storeupdate"));
            Env.Add(new EnvVm(this, "storagesense"));
            Env.Add(new EnvVm(this, "faststartup"));

            SweepCommand = new RelayCommand(delegate(object o) { engine.RunSweepNow(); }, delegate(object o) { return !working; });
            PauseCommand = new RelayCommand(delegate(object o) { engine.TogglePause(); }, null);
            GoAppsCommand = new RelayCommand(delegate(object o) { SetFilter("all"); Page = 1; }, null);
            GoActivityCommand = new RelayCommand(delegate(object o) { Page = 2; }, null);
            RegisterAllCommand = new RelayCommand(delegate(object o) { AskRegisterAll(); }, delegate(object o) { return !working && !engine.IsBusy; });
            EnvRecheckCommand = new RelayCommand(delegate(object o) { RefreshEnv(); engine.WriteLog(LogLevel.Info, "已重新检查系统环境"); }, null);
            CopyLogCommand = new RelayCommand(delegate(object o) { CopyLog(); }, null);
            OpenLogFolderCommand = new RelayCommand(delegate(object o) { OpenFolder(engine.LogDir); }, null);
            ClearLogCommand = new RelayCommand(delegate(object o)
            {
                allLogs.Clear(); Logs.Clear(); Recent.Clear();
                Raise("NoLogVis"); Raise("RecentVis");
            }, null);
            CleanupLogsCommand = new RelayCommand(delegate(object o) { engine.CleanupOldLogsNow(); }, null);
            ForgetCommand = new RelayCommand(delegate(object o)
            {
                ShowDialog("清空监控记录？", "所有应用的修复历史和状态都会被清除。应用本身不受影响, 之后出现故障时会重新加入监控。",
                    "清空", "取消", "Caution", delegate { engine.ForgetState(); });
            }, null);
            CheckUpdateCommand = new RelayCommand(delegate(object o) { CheckUpdate(); }, delegate(object o) { return !working; });
            HomePageCommand = new RelayCommand(delegate(object o) { OpenUrl(Theme.HomePage); }, null);
            ResetSettingsCommand = new RelayCommand(delegate(object o)
            {
                engine.UpdateSettings(delegate(Settings s)
                {
                    s.PollMinutes = 5; s.VerifyLaunch = true; s.AskBeforeDataReset = true; s.AutoReinstall = false;
                    s.Material = 1; s.LogRetentionDays = 30;
                });
                PullSettings();
                Action h = MaterialChanged; if (h != null) h();
                engine.WriteLog(LogLevel.Info, "已恢复默认设置");
            }, null);
            DialogOkCommand = new RelayCommand(delegate(object o)
            {
                Action a = dialogOk; dialogOk = null; DialogVis = Visibility.Collapsed;
                if (a != null) a();
            }, null);
            DialogCancelCommand = new RelayCommand(delegate(object o) { dialogOk = null; DialogVis = Visibility.Collapsed; }, null);

            engine.Logged += delegate(LogItem item) { disp.BeginInvoke(new Action(delegate { AddLog(item); })); };
            engine.StateChanged += delegate { disp.BeginInvoke(new Action(Refresh)); };
            engine.BusyChanged += delegate { disp.BeginInvoke(new Action(Refresh)); };
            engine.PausedChanged += delegate { disp.BeginInvoke(new Action(Refresh)); };
            engine.SettingsChanged += delegate { disp.BeginInvoke(new Action(PullSettings)); };

            List<LogItem> history = engine.GetLogSnapshot();
            foreach (LogItem it in history) AddLog(it);
            autoStart = Boot.AutoStartEnabled;
            PullSettings();
            RefreshEnv();
            Refresh();

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timer.Tick += delegate(object s, EventArgs e) { Refresh(); };
            timer.Start();
        }

        private void Raise(string n)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(n));
        }

        // ---------------- navigation ----------------

        /// <summary>当前显示哪一页: 0 主页 / 1 应用 / 2 动态 / 3 设置.</summary>
        public int Page
        {
            get { return page; }
            set
            {
                if (page == value) return;
                page = value;
                Raise("Page");
                if (page == 3) RefreshEnv();
            }
        }

        private void SetFilter(string f)
        {
            if (filter == f) return;
            filter = f;
            Refresh();
            Raise("FilterIndex");
        }

        public int FilterIndex
        {
            get { return Array.IndexOf(Filters, filter); }
            set { if (value >= 0 && value < Filters.Length) SetFilter(Filters[value]); }
        }

        public string SearchText
        {
            get { return search; }
            set { string v = value ?? ""; if (v == search) return; search = v; Refresh(); }
        }

        public int LogFilterIndex
        {
            get { return logFilter == "fix" ? 1 : logFilter == "warn" ? 2 : 0; }
            set { logFilter = value == 1 ? "fix" : value == 2 ? "warn" : "all"; RebuildLogs(); }
        }

        // ---------------- icons ----------------

        internal bool QueueIcon(string fam) { return iconQueued.Add(fam); }

        internal void IconLoaded(string fam, ImageSource src)
        {
            disp.BeginInvoke(new Action(delegate
            {
                AppVm vm;
                if (src != null && byFam.TryGetValue(fam, out vm)) vm.SetIcon(src);
            }));
        }

        // ---------------- refresh ----------------

        private static string Ago(DateTime t)
        {
            if (t == DateTime.MinValue) return "—";
            TimeSpan d = DateTime.Now - t;
            if (d.TotalMinutes < 1) return "刚刚";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + " 分钟前";
            if (d.TotalHours < 24) return (int)d.TotalHours + " 小时前";
            return t.ToString("MM-dd HH:mm");
        }

        private bool Matches(AppVm vm)
        {
            if (search.Length == 0) return true;
            return (vm.Name != null && vm.Name.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0)
                || (vm.Family != null && vm.Family.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static void Sync(ObservableCollection<AppVm> c, List<AppVm> l)
        {
            bool same = c.Count == l.Count;
            for (int i = 0; same && i < l.Count; i++) if (!ReferenceEquals(c[i], l[i])) same = false;
            if (same) return;
            c.Clear();
            foreach (AppVm a in l) c.Add(a);
        }

        /// <summary>用引擎状态刷新整个界面. 只能在界面线程调用.</summary>
        internal void Refresh()
        {
            try
            {
                bool paused = Engine.IsPaused;
                List<PkgView> snap = Engine.GetSnapshot();
                List<AppVm> list = new List<AppVm>(), tiles = new List<AppVm>(), att = new List<AppVm>();
                int attCount = 0, n = 0;
                foreach (PkgView v in snap)
                {
                    AppVm vm;
                    if (!byFam.TryGetValue(v.Family, out vm)) { vm = new AppVm(this, v.Family); byFam[v.Family] = vm; }
                    vm.Apply(v, paused);

                    if (vm.IsIgnored)
                    {
                        if (filter == "ignored" && Matches(vm)) list.Add(vm);
                        continue;
                    }
                    n++;
                    tiles.Add(vm);
                    if (vm.NeedsAttention) { attCount++; att.Add(vm); }
                    bool show = filter == "attention" ? vm.NeedsAttention : filter == "ok" ? !vm.NeedsAttention : filter != "ignored";
                    if (show && Matches(vm)) list.Add(vm);
                }
                foreach (string gone in byFam.Keys.Where(f => !snap.Any(x => x.Family == f)).ToList()) byFam.Remove(gone);
                attention = attCount;
                total = n;

                list.Sort(); tiles.Sort();
                Sync(Apps, list);
                Sync(Tiles, tiles);
                Sync(Attention, att);

                UpdateHero();
                Raise("Headline"); Raise("Subline"); Raise("HeaderStatus"); Raise("ChipBg"); Raise("ChipFg");
                Raise("TotalText"); Raise("TotalSub"); Raise("RepairsText"); Raise("RepairsSub");
                Raise("AttentionText"); Raise("AttentionSub"); Raise("AttentionBrush"); Raise("AttentionVis"); Raise("AttentionBadgeVis");
                Raise("SweepText"); Raise("SweepSub"); Raise("AppCountText"); Raise("NavStatusText");
                Raise("TilesEmptyVis"); Raise("EmptyVis"); Raise("EmptyTitle"); Raise("EmptyText");
                Raise("PauseText"); Raise("PauseGlyph"); Raise("PauseTip");
                EventRefreshed();
            }
            catch (Exception ex) { Engine.WriteLog(LogLevel.Error, "刷新界面失败: " + ex.Message); }
        }

        /// <summary>系统切换浅色 / 深色后: 画刷都换了, 重新取一遍.</summary>
        internal void ThemeChanged()
        {
            heroState = null;
            foreach (LogVm l in allLogs) l.Retint();
            RebuildLogs();
            RefreshEnv();
            Refresh();
        }

        internal event Action Refreshed;
        private void EventRefreshed() { Action h = Refreshed; if (h != null) h(); }

        // ---------------- headline / hero card ----------------

        private const int RecentCount = 4;

        /// <summary>状态卡的颜色跟着守护状态走: 正常绿色 / 处理中蓝色 / 需要处理红色 / 暂停琥珀色.</summary>
        private void UpdateHero()
        {
            string k = Engine.IsPaused ? "paused" : working ? "working" : attention > 0 ? "attention" : "ok";
            if (k == heroState) return;
            heroState = k;
            string color = k == "paused" ? "Caution" : k == "working" ? "Info" : k == "attention" ? "Critical" : "Success";
            Color c = Theme.GetColor(color);
            bool dark = Theme.Current != null && Theme.Current.Dark;

            // 一层被状态色淡淡染过的玻璃: 左上颜色最明显, 往右下渐隐
            LinearGradientBrush bg = new LinearGradientBrush();
            bg.StartPoint = new Point(0, 0); bg.EndPoint = new Point(1, 1);
            bg.GradientStops.Add(new GradientStop(dark
                ? Color.FromArgb(0x4D, c.R, c.G, c.B)
                : Color.FromArgb(0xD9, (byte)((255 + c.R) / 2), (byte)((255 + c.G) / 2), (byte)((255 + c.B) / 2)), 0));
            bg.GradientStops.Add(new GradientStop(Color.FromArgb(dark ? (byte)0x26 : (byte)0x8C, 255, 255, 255), 1));
            bg.Freeze();
            heroBg = bg;

            SolidColorBrush border = new SolidColorBrush(Color.FromArgb(0x59, c.R, c.G, c.B));
            border.Freeze();
            heroBorder = border;
            heroBrush = Theme.GetBrush(color);
            heroIconBg = Theme.GetBrush(color + "Bg");
            heroGlyph = k == "paused" ? "\uE769" : k == "working" ? "\uE72E" : k == "attention" ? "\uE7BA" : "\uE73E";
            Raise("HeroBg"); Raise("HeroBorder"); Raise("HeroBrush"); Raise("HeroIconBg"); Raise("HeroGlyph");
        }

        public Brush HeroBg { get { return heroBg; } }
        public Brush HeroBorder { get { return heroBorder; } }
        public Brush HeroBrush { get { return heroBrush; } }
        public Brush HeroIconBg { get { return heroIconBg; } }
        public string HeroGlyph { get { return heroGlyph; } }

        public string Headline
        {
            get
            {
                if (Engine.IsPaused) return "守护已暂停";
                if (working) return "正在处理…";
                if (attention > 0) return "有 " + attention + " 个应用需要你关注";
                return "一切正常";
            }
        }

        public string Subline
        {
            get
            {
                if (Engine.IsPaused) return "恢复时间 " + Engine.PausedUntil.ToString("HH:mm") + " · 暂停期间只记录发现的问题, 不做任何修复";
                if (working) return WorkingText;
                int found = Engine.LastSweepFound;
                string last = found == 0 ? "上次检查没有发现问题" : found > 0 ? "上次检查发现 " + found + " 个问题" : "启动失败会被实时发现并自动修复";
                return last + " · 每 " + Engine.Settings.PollMinutes + " 分钟巡检一次";
            }
        }

        public string WorkingText { get; private set; }

        public bool Working
        {
            get { return working; }
            private set
            {
                working = value;
                heroState = null;
                UpdateHero();
                Raise("Working"); Raise("WorkingVis"); Raise("NotWorking"); Raise("Headline"); Raise("Subline"); Raise("HeaderStatus"); Raise("ChipBg"); Raise("ChipFg");
            }
        }

        private void SetWorking(bool on, string text)
        {
            WorkingText = text;
            Working = on;
        }

        public Visibility WorkingVis { get { return working ? Visibility.Visible : Visibility.Collapsed; } }
        public bool NotWorking { get { return !working; } }

        public string HeaderStatus
        {
            get
            {
                if (Engine.IsPaused) return "已暂停";
                if (working || Engine.IsBusy) return "正在修复";
                if (attention > 0) return "需要你处理 " + attention;
                return "守护中";
            }
        }

        public Brush ChipBg
        {
            get { return Theme.GetBrush(Engine.IsPaused ? "CautionBg" : attention > 0 ? "CriticalBg" : working || Engine.IsBusy ? "InfoBg" : "SuccessBg"); }
        }

        public Brush ChipFg
        {
            get { return Theme.GetBrush(Engine.IsPaused ? "Caution" : attention > 0 ? "Critical" : working || Engine.IsBusy ? "Info" : "Success"); }
        }

        public string TotalText { get { return total.ToString(); } }
        public string TotalSub { get { return "受保护的应用"; } }
        public string RepairsText { get { return Engine.TodayRepairs.ToString(); } }
        public string RepairsSub { get { return "今日修复 · 验证通过 " + Engine.TodayVerified; } }
        public string AttentionText { get { return attention.ToString(); } }
        public string AttentionSub { get { return attention > 0 ? "需要你处理" : "无需处理"; } }
        public Brush AttentionBrush { get { return Theme.GetBrush(attention > 0 ? "Critical" : "T1"); } }
        public Visibility AttentionVis { get { return attention > 0 ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility AttentionBadgeVis { get { return attention > 0 ? Visibility.Visible : Visibility.Collapsed; } }

        public string SweepText
        {
            get { return Engine.IsPaused ? "已暂停" : Ago(Engine.LastSweepAt); }
        }

        public string SweepSub
        {
            get
            {
                int f = Engine.LastSweepFound;
                if (Engine.LastSweepAt == DateTime.MinValue) return "尚未巡检";
                return "上次检查" + (f > 0 ? " · 发现 " + f + " 个" : "");
            }
        }

        public string NavStatusText
        {
            get { return Engine.IsPaused ? "已暂停至 " + Engine.PausedUntil.ToString("HH:mm") : "每 " + Engine.Settings.PollMinutes + " 分钟巡检 · 上次检查 " + Ago(Engine.LastSweepAt); }
        }

        public string AppCountText { get { return Apps.Count.ToString(); } }

        public Visibility TilesEmptyVis { get { return Tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed; } }

        public Visibility EmptyVis { get { return Apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed; } }

        public string EmptyTitle
        {
            get
            {
                if (search.Length > 0) return "没有匹配的应用";
                switch (filter)
                {
                    case "attention": return "没有需要关注的应用";
                    case "ok": return "没有正常的应用";
                    case "ignored": return "没有忽略任何应用";
                    default: return "还没有监控任何应用";
                }
            }
        }

        public string EmptyText
        {
            get
            {
                if (search.Length > 0) return "换个关键字试试。";
                switch (filter)
                {
                    case "attention": return "有应用等你确认、需要重装, 或正在修复时, 会显示在这里。";
                    case "ok": return "";
                    case "ignored": return "在应用上右键选「忽略这个应用」, 它就不会再被监控和修复。";
                    default: return Engine.IsPaused ? "守护已暂停, 恢复后会继续工作。" : "应用第一次出现启动失败时会自动加入, 修好之后留在列表里继续监控。";
                }
            }
        }

        public Visibility RecentVis { get { return Recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility NoLogVis { get { return Logs.Count == 0 ? Visibility.Visible : Visibility.Collapsed; } }

        public string PauseText { get { return Engine.IsPaused ? "恢复守护" : "暂停 30 分钟"; } }
        public string PauseGlyph { get { return Engine.IsPaused ? "\uE768" : "\uE769"; } }
        public string PauseTip { get { return Engine.IsPaused ? "恢复实时监听和自动修复" : "暂停期间只记录发现的问题, 不做任何修复"; } }

        // ---------------- window state ----------------

        private bool maximized;
        public bool Maximized
        {
            get { return maximized; }
            set { maximized = value; Raise("Maximized"); Raise("MaxGlyph"); }
        }
        public string MaxGlyph { get { return maximized ? "\uE923" : "\uE922"; } }

        // ---------------- log ----------------

        private bool PassesLogFilter(LogVm l)
        {
            return logFilter == "fix" ? l.Level == 1 : logFilter == "warn" ? l.Level >= 2 : true;
        }

        private void RebuildRecent()
        {
            Recent.Clear();
            for (int i = Math.Max(0, allLogs.Count - RecentCount); i < allLogs.Count; i++) Recent.Add(allLogs[i]);
        }

        private void RebuildLogs()
        {
            Logs.Clear();
            foreach (LogVm l in allLogs) if (PassesLogFilter(l)) Logs.Add(l);
            Raise("NoLogVis");
        }

        private void AddLog(LogItem item)
        {
            try
            {
                LogVm l = new LogVm();
                l.Time = item.Time.ToString("HH:mm:ss");
                l.Text = item.Text;
                l.Level = item.Level;
                l.Glyph = item.Level == 1 ? "\uE73E" : item.Level == 2 ? "\uE7BA" : item.Level == 3 ? "\uE783" : "";
                l.Retint();
                allLogs.Add(l);
                if (allLogs.Count > 800) allLogs.RemoveRange(0, 150);
                if (PassesLogFilter(l))
                {
                    Logs.Add(l);
                    if (Logs.Count > 800) for (int i = 0; i < 150 && Logs.Count > 0; i++) Logs.RemoveAt(0);
                }
                RebuildRecent();
                Raise("NoLogVis"); Raise("RecentVis");
            }
            catch { }
        }

        private void CopyLog()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (LogItem it in Engine.GetLogSnapshot()) sb.Append('[').Append(it.Time.ToString("HH:mm:ss")).Append("] ").AppendLine(it.Text);
                Clipboard.SetText(sb.ToString());
                Engine.WriteLog(LogLevel.Ok, "动态已复制到剪贴板");
            }
            catch (Exception ex) { Engine.WriteLog(LogLevel.Warn, "复制失败: " + ex.Message); }
        }

        // ---------------- app actions ----------------

        internal void DoAction(AppVm vm)
        {
            if (vm.Status == AppStatus.Ignored) Engine.SetIgnored(vm.Family, false);
            else if (vm.Status == AppStatus.Ask) Continue(vm);
            else if (vm.Status == AppStatus.Manual) Reinstall(vm);
            else Retry(vm);
        }

        internal void OpenApp(AppVm vm) { Engine.OpenApp(vm.Family); }

        internal void Retry(AppVm vm) { Engine.ManualRetry(vm.Family); }

        private void Continue(AppVm vm) { Engine.ContinueRepair(vm.Family); }

        internal void Reinstall(AppVm vm)
        {
            if (working || vm.IsBusy) return;
            string fam = vm.Family, name = vm.Name;
            SetWorking(true, "正在为「" + name + "」查询安装来源 (约 1 分钟)…");
            Task.Factory.StartNew(delegate { return Engine.ResolveSource(fam); }).ContinueWith(delegate(Task<StoreRef> t)
            {
                disp.BeginInvoke(new Action(delegate
                {
                    SetWorking(false, "");
                    StoreRef r = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                    if (r == null)
                    {
                        ShowDialog("无法自动重装「" + name + "」", "没有找到可以放心使用的安装来源 (系统应用通常不允许卸载重装)。\n\n可以打开微软商店搜索它的名字手动处理。",
                            "打开商店搜索", "取消", "Caution", delegate { OpenStore(fam, name, null); });
                        return;
                    }
                    string from = r.Source == "msstore" ? "微软商店" : "winget";
                    ShowDialog("卸载并重装「" + name + "」？",
                        "将从 " + from + " 重新安装 (" + r.Name + ")。\n\n· 本机数据会先备份, 应用可能需要重新登录\n· 下载需要几分钟, 期间请不要关闭守护",
                        "卸载并重装", "取消", "Caution", delegate { RunReinstall(fam, name, r); });
                }));
            });
        }

        private void RunReinstall(string fam, string name, StoreRef r)
        {
            SetWorking(true, "正在重装「" + name + "」…");
            Task.Factory.StartNew(delegate { return Engine.Reinstall(fam, r, delegate(string s) { disp.BeginInvoke(new Action(delegate { WorkingText = name + "：" + s; Raise("Subline"); })); }); })
                .ContinueWith(delegate(Task<ReinstallResult> t)
            {
                disp.BeginInvoke(new Action(delegate
                {
                    SetWorking(false, "");
                    ReinstallResult res = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                    if (res == null) return;
                    if (res.RemovedButNotReinstalled)
                        ShowDialog("「" + name + "」重装没有完成", "旧版本已卸载, 但重新安装没有成功。" + (string.IsNullOrEmpty(res.BackupDir) ? "" : "\n\n旧数据备份在:\n" + res.BackupDir) + "\n\n请打开微软商店手动安装。",
                            "打开商店搜索", "关闭", "Err", delegate { OpenStore(fam, name, r.Source == "msstore" ? r.Id : null); });
                    else if (!res.Ok)
                        ShowDialog("「" + name + "」重装没有完成", res.Message + "。", "知道了", null, "Caution", null);
                    else
                        ShowDialog("「" + name + "」已重新安装", "应用已经装回来了。" + (string.IsNullOrEmpty(res.BackupDir) ? "" : "之前的本机数据备份在:\n" + res.BackupDir),
                            "知道了", null, "Success", null);
                }));
            });
        }

        /// <summary>全部重新注册 (原来的「重置商店索引」).</summary>
        private void AskRegisterAll()
        {
            ShowDialog("重新注册全部商店应用？",
                "把当前用户的全部商店应用从磁盘清单重新注册一遍 (就是以前的「重置商店索引」), 不会改动应用数据。\n\n" +
                "· 大约需要 3-8 分钟\n· 正在运行的应用会被跳过 (它们被占用着, 注册一定失败)\n· 平时用不着它: 单个应用打不开时守护会自动修复",
                "开始", "取消", "Caution", delegate
            {
                SetWorking(true, "正在重新注册全部商店应用…");
                Task.Factory.StartNew(delegate
                {
                    return Engine.RegisterAll(delegate(string s) { disp.BeginInvoke(new Action(delegate { WorkingText = s; Raise("Subline"); })); }, 0);
                }).ContinueWith(delegate(Task<int[]> t)
                {
                    disp.BeginInvoke(new Action(delegate
                    {
                        SetWorking(false, "");
                        int[] r = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                        if (r == null)
                        {
                            ShowDialog("没有完成", "重新注册没有执行成功, 详情见「动态」。", "知道了", null, "Err", null);
                            return;
                        }
                        // r = [尝试的, 成功, 失败, 跳过(正在运行)]
                        if (r[0] == 0)
                        {
                            ShowDialog("没有做任何改动", r[3] > 0
                                ? r[3] + " 个应用都在运行, 已跳过。等关掉它们之后再试。"
                                : "没有找到可以重新注册的商店应用。", "知道了", null, "Caution", null);
                            return;
                        }
                        ShowDialog("重新注册完成", "共 " + r[0] + " 个应用: 成功 " + r[1] + " 个"
                            + (r[2] > 0 ? ", 失败 " + r[2] + " 个" : "") + (r[3] > 0 ? ", 跳过 " + r[3] + " 个正在运行的" : "")
                            + "。\n\n如果某个应用还是打不开, 在「应用」页点它的「重新修复」即可。", "知道了", null, "Success", null);
                    }));
                });
            });
        }

        // ---------------- environment check ----------------

        private void RefreshEnv()
        {
            try
            {
                List<EnvItem> items = Engine.CheckEnv();
                foreach (EnvVm vm in Env)
                {
                    EnvItem f = items.FirstOrDefault(x => x.Key == vm.Item.Key);
                    if (f != null) vm.Set(f);
                }
                bool all = true;
                foreach (EnvVm vm in Env) if (!vm.Ok) all = false;
                if (all != envAllOk) { envAllOk = all; Raise("EnvAllOk"); Raise("EnvSummary"); }
            }
            catch (Exception ex) { Engine.WriteLog(LogLevel.Warn, "环境检查失败: " + ex.Message); }
        }

        private bool envAllOk = true;
        public Visibility EnvAllOk { get { return envAllOk ? Visibility.Visible : Visibility.Collapsed; } }
        public string EnvSummary { get { return envAllOk ? "三项都没问题。" : "有项目建议修改。每一项都可以单独修复, 不会自动改动。"; } }

        internal void FixEnv(EnvVm vm)
        {
            if (working) return;
            EnvItem it = vm.Item;
            ShowDialog("修改系统设置？", it.Title + "\n\n" + it.Why + (it.NeedsAdmin ? "\n\n这一项需要管理员权限, 接下来会弹出确认框。" : ""),
                "修改", "取消", "Caution", delegate
            {
                string key = it.Key;
                SetWorking(true, "正在修改系统设置…");
                Task.Factory.StartNew(delegate { return Engine.FixEnv(key); }).ContinueWith(delegate(Task<string> t)
                {
                    disp.BeginInvoke(new Action(delegate
                    {
                        SetWorking(false, "");
                        string err = t.Status == TaskStatus.RanToCompletion ? t.Result : "执行失败";
                        RefreshEnv();
                        if (err != null) Engine.WriteLog(LogLevel.Warn, "修改系统设置没有成功: " + err);
                        else Engine.WriteLog(LogLevel.Ok, "已修改: " + it.Title);
                    }));
                });
            });
        }

        private void OpenStore(string fam, string name, string productId)
        {
            try
            {
                string uri = productId != null
                    ? "ms-windows-store://pdp/?ProductId=" + productId
                    : "ms-windows-store://search/?query=" + Uri.EscapeDataString(name);
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            }
            catch (Exception ex) { Engine.WriteLog(LogLevel.Warn, "打开微软商店失败: " + ex.Message); }
        }

        internal void OpenStore(AppVm vm) { OpenStore(vm.Family, vm.Name, null); }

        internal void CopyName(AppVm vm)
        {
            try { Clipboard.SetText(vm.Family); Engine.WriteLog(LogLevel.Ok, "已复制 " + vm.Name + " 的应用标识"); }
            catch { }
        }

        internal void Ignore(AppVm vm) { Engine.SetIgnored(vm.Family, true); }

        internal void Remove(AppVm vm) { Engine.Remove(vm.Family); }

        // ---------------- dialog ----------------

        public Visibility DialogVis { get; private set; }
        public string DialogTitle { get; private set; }
        public string DialogMessage { get; private set; }
        public string DialogOkText { get; private set; }
        public string DialogCancelText { get; private set; }
        public Visibility DialogCancelVis { get; private set; }
        public string DialogGlyph { get; private set; }
        public Brush DialogBrush { get; private set; }

        private void ShowDialog(string title, string message, string ok, string cancel, string brush, Action onOk)
        {
            DialogTitle = title; DialogMessage = message; DialogOkText = ok;
            DialogCancelText = cancel ?? ""; DialogCancelVis = cancel == null ? Visibility.Collapsed : Visibility.Visible;
            DialogGlyph = brush == "Err" ? "\uE783" : brush == "Caution" ? "\uE7BA" : brush == "Success" ? "\uE73E" : "\uE946";
            DialogBrush = Theme.GetBrush(brush);
            dialogOk = onOk; DialogVis = Visibility.Visible;
            Raise("DialogTitle"); Raise("DialogMessage"); Raise("DialogOkText"); Raise("DialogCancelText");
            Raise("DialogCancelVis"); Raise("DialogGlyph"); Raise("DialogBrush"); Raise("DialogVis");
        }

        // ---------------- settings ----------------

        public string VersionText { get { return "StoreAppGuard v" + Engine.Version; } }
        public string UpdateText { get; private set; }

        /// <summary>logo (标题栏 / 「关于」卡片), 经绑定交给 XAML: 松散 XAML 没法直接引用内嵌资源</summary>
        public ImageSource LogoMark { get { return Art.Mark; } }
        public ImageSource LogoTile { get { return Art.Logo; } }

        public int PollMinutes
        {
            get { return Engine.Settings.PollMinutes; }
            set
            {
                int v = Math.Max(1, Math.Min(60, value));
                if (v == Engine.Settings.PollMinutes) return;
                Engine.UpdateSettings(delegate(Settings s) { s.PollMinutes = v; });
                Raise("PollText"); Raise("NavStatusText"); Raise("Subline");
            }
        }

        public string PollText { get { return "每 " + Engine.Settings.PollMinutes + " 分钟"; } }

        public bool VerifyLaunch { get { return Engine.Settings.VerifyLaunch; } set { Engine.UpdateSettings(delegate(Settings s) { s.VerifyLaunch = value; }); } }
        public bool AskBeforeDataReset { get { return Engine.Settings.AskBeforeDataReset; } set { Engine.UpdateSettings(delegate(Settings s) { s.AskBeforeDataReset = value; }); } }
        public bool AutoReinstall { get { return Engine.Settings.AutoReinstall; } set { Engine.UpdateSettings(delegate(Settings s) { s.AutoReinstall = value; }); } }

        /// <summary>窗口材质: 0 亚克力 / 1 云母 / 2 关闭.</summary>
        public int MaterialIndex
        {
            get { return Engine.Settings.Material == 2 ? 1 : Engine.Settings.Material == 1 ? 0 : 2; }
            set
            {
                int m = value == 0 ? 1 : value == 1 ? 2 : 0;
                if (Engine.Settings.Material == m) return;
                Engine.UpdateSettings(delegate(Settings s) { s.Material = m; });
                Action h = MaterialChanged; if (h != null) h();
            }
        }

        /// <summary>日志保留: 0 = 30 天 / 1 = 90 天 / 2 = 永久.</summary>
        public int RetentionIndex
        {
            get { return Engine.Settings.LogRetentionDays == 30 ? 0 : Engine.Settings.LogRetentionDays == 90 ? 1 : 2; }
            set
            {
                int days = value == 1 ? 90 : value == 2 ? 0 : 30;
                if (Engine.Settings.LogRetentionDays == days) return;
                Engine.UpdateSettings(delegate(Settings s) { s.LogRetentionDays = days; });
            }
        }

        public bool SilentStart
        {
            get { return Engine.Settings.SilentStart; }
            set
            {
                bool changed = Engine.Settings.SilentStart != value;
                Engine.UpdateSettings(delegate(Settings s) { s.SilentStart = value; });
                if (changed && autoStart) Boot.SetAutoStart(true, value);
            }
        }

        public bool Watchdog
        {
            get { return Engine.Settings.Watchdog; }
            set
            {
                Engine.UpdateSettings(delegate(Settings s) { s.Watchdog = value; });
                Task.Factory.StartNew(delegate
                {
                    string err = Boot.SetWatchdog(value);
                    if (err != null)
                    {
                        Engine.WriteLog(LogLevel.Warn, (value ? "启用" : "停用") + "看门狗失败: " + err);
                        Engine.UpdateSettings(delegate(Settings s) { s.Watchdog = !value; });
                    }
                    else Engine.WriteLog(LogLevel.Ok, value ? "看门狗已启用: 守护意外退出后会在 10 分钟内自动拉起" : "看门狗已停用");
                    disp.BeginInvoke(new Action(delegate { Raise("Watchdog"); }));
                });
            }
        }

        public bool AutoStart
        {
            get { return autoStart; }
            set
            {
                autoStart = value;
                Boot.SetAutoStart(value, Engine.Settings.SilentStart);
                autoStart = Boot.AutoStartEnabled;
                Raise("AutoStart");
                Engine.WriteLog(LogLevel.Ok, autoStart ? "已开启开机自动启动" : "已关闭开机自动启动");
            }
        }

        private void PullSettings()
        {
            Raise("PollMinutes"); Raise("PollText"); Raise("VerifyLaunch"); Raise("AskBeforeDataReset"); Raise("AutoReinstall");
            Raise("MaterialIndex"); Raise("RetentionIndex");
            Raise("SilentStart"); Raise("Watchdog"); Raise("AutoStart"); Raise("Subline"); Raise("NavStatusText");
        }

        private void CheckUpdate()
        {
            UpdateText = "正在检查更新…"; Raise("UpdateText");
            Task.Factory.StartNew(delegate { return CheckUpdateText(); }).ContinueWith(delegate(Task<string> t)
            {
                disp.BeginInvoke(new Action(delegate { UpdateText = t.Status == TaskStatus.RanToCompletion ? t.Result : "检查更新失败"; Raise("UpdateText"); }));
            });
        }

        private static string CheckUpdateText()
        {
            try
            {
                HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(Theme.ReleasesApi);
                rq.Timeout = 8000; rq.ReadWriteTimeout = 8000;
                rq.UserAgent = "StoreAppGuard/" + Engine.Version;
                using (WebResponse rs = rq.GetResponse())
                using (StreamReader r = new StreamReader(rs.GetResponseStream(), System.Text.Encoding.UTF8))
                {
                    Match m = Regex.Match(r.ReadToEnd(), "\"tag_name\"\\s*:\\s*\"v?([0-9.]+)\"");
                    if (!m.Success) return "无法解析版本信息";
                    Version latest = new Version(m.Groups[1].Value), mine = new Version(Engine.Version);
                    return latest > mine ? "有新版本 v" + latest + " — 到项目主页的 Releases 下载" : "已是最新版本";
                }
            }
            catch (Exception ex) { return "检查更新失败 (" + ex.Message + ")"; }
        }

        private static void OpenFolder(string dir)
        {
            try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); Process.Start("explorer.exe", dir); }
            catch { }
        }

        private static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }
    }
}
