using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace StoreAppGuard
{
    internal enum LogLevel { Info = 0, Ok = 1, Warn = 2, Error = 3 }

    internal sealed class LogItem
    {
        internal DateTime Time;
        internal int Level;
        internal string Text;
    }

    // ============================================================
    //  User settings (key=value file next to the exe)
    // ============================================================
    internal sealed class Settings
    {
        internal int PollMinutes = 5;            // 巡检间隔 1-60
        internal bool VerifyLaunch = true;       // 修复后真的把应用拉起来验证 (并顺手帮你打开)
        internal bool AskBeforeDataReset = true; // 第 2/3 级会重建/重置应用数据, 先征得同意
        internal bool AutoReinstall = false;     // 三轮无效后自动卸载重装
        internal bool SilentStart = true;        // 开机自启时静默进入托盘
        internal int Material = 1;               // 窗口材质: 0 关闭 1 亚克力 2 云母
        internal int LogRetentionDays = 30;      // 0 = 永不清理
        internal bool Watchdog = true;           // 计划任务看门狗
        internal List<string> Ignored = new List<string>();
        internal string FilePath;

        internal static Settings Load(string path)
        {
            Settings s = new Settings();
            s.FilePath = path;
            try
            {
                if (!File.Exists(path)) return s;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string l = raw.TrimStart('\uFEFF').Trim();
                    int eq = l.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = l.Substring(0, eq).Trim(), v = l.Substring(eq + 1).Trim();
                    int n;
                    switch (k)
                    {
                        case "pollMinutes": if (int.TryParse(v, out n)) s.PollMinutes = Math.Max(1, Math.Min(60, n)); break;
                        case "verifyLaunch": s.VerifyLaunch = !(v == "0"); break;
                        case "askBeforeDataReset": s.AskBeforeDataReset = !(v == "0"); break;
                        case "autoReinstall": s.AutoReinstall = (v == "1"); break;
                        case "silentStart": s.SilentStart = !(v == "0"); break;
                        case "material": if (int.TryParse(v, out n)) s.Material = Math.Max(0, Math.Min(2, n)); break;
                        case "logRetentionDays": if (int.TryParse(v, out n)) s.LogRetentionDays = Math.Max(0, Math.Min(3650, n)); break;
                        case "watchdog": s.Watchdog = !(v == "0"); break;
                        case "ignored":
                            s.Ignored = v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                            break;
                    }
                }
            }
            catch { }
            return s;
        }

        internal void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("pollMinutes=" + PollMinutes);
                sb.AppendLine("verifyLaunch=" + (VerifyLaunch ? 1 : 0));
                sb.AppendLine("askBeforeDataReset=" + (AskBeforeDataReset ? 1 : 0));
                sb.AppendLine("autoReinstall=" + (AutoReinstall ? 1 : 0));
                sb.AppendLine("silentStart=" + (SilentStart ? 1 : 0));
                sb.AppendLine("material=" + Material);
                sb.AppendLine("logRetentionDays=" + LogRetentionDays);
                sb.AppendLine("watchdog=" + (Watchdog ? 1 : 0));
                sb.AppendLine("ignored=" + string.Join(",", Ignored.ToArray()));
                File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    // ============================================================
    //  Per-application state
    // ============================================================
    internal sealed class PkgState
    {
        internal string Family;
        internal int NextRung = 1;              // 下一次要尝试的级别 1..3 (验证通过就归 1)
        internal int LastRung;                  // 上一次实际执行的级别 (4 = 重装)
        internal DateTime LastRepair = DateTime.MinValue;
        internal string LastResult = "";        // verified | unverified | failed | manual | ask
        internal DateTime ManualUntil = DateTime.MinValue;
        internal bool NotifiedManual;
        internal int ManualCycles;              // 连续多少轮三种方式都无效 (决定冷静期长短)
        internal int AskRung;                   // >0: 等待用户同意执行该级别 (会重置应用数据)
        internal string InstallLocation, FullName, Aumid, DisplayName, ExePath;
        // 实际启动失败的那个入口. 一个包可能有多个入口 (主程序 + 辅助组件), 坏的未必是主程序:
        // 例如 1Password 主程序能开, 而「浏览器集成」入口每分钟失败一次.
        internal string TargetAumid, TargetExe, TargetName;
    }

    internal sealed class PkgView
    {
        internal string Family, InstallLocation, FullName, Aumid, DisplayName, ExePath, LastResult, BusyText;
        internal string TargetAumid, TargetName;
        internal int NextRung, LastRung, AskRung;
        internal DateTime LastRepair, ManualUntil;
        internal bool IsRunning, IsBusy, IsIgnored;
    }

    internal sealed class PkgInfo
    {
        internal string Location, FullName;
        internal bool Framework;
    }

    internal sealed class StoreRef
    {
        internal string Id, Source, Name;
    }

    internal sealed class ReinstallResult
    {
        internal bool Ok;
        internal string Message;
        internal StoreRef Source;
        internal bool RemovedButNotReinstalled;   // 已卸载但重装失败: 必须明确告知用户
        internal string BackupDir;
    }

    // ============================================================
    //  The guard engine (no UI dependency)
    // ============================================================
    internal sealed partial class Engine
    {
        internal const string Version = "2.0.1";

        private const string LogAppModel = "Microsoft-Windows-AppModel-Runtime/Admin";
        private const string LogTWinUI = "Microsoft-Windows-TWinUI/Operational";

        private static readonly Regex RxMsgFull = new Regex(@"([A-Za-z0-9.\-]+_\d+(?:\.\d+)*_(?:x64|arm64|x86|neutral)__[A-Za-z0-9]+)");
        private static readonly Regex RxMsgFam = new Regex(@"([A-Za-z0-9.]+_[A-Za-z0-9]{13})");
        private static readonly Regex RxFull2Fam = new Regex(@"^([A-Za-z0-9.\-]+)_\d+(?:\.\d+)*_(?:x64|arm64|x86|neutral)__([A-Za-z0-9]+)$");

        private const int DebounceMs = 15000;     // 聚合同一次失败产生的 2-3 条事件
        private const int CooldownSec = 120;      // 同一应用两次修复的最小间隔
        private const int ManualHours = 24;       // 三轮无效后的冷静期 (逐轮加倍, 最长 7 天)
        private const int LogRingMax = 3000;

        private readonly object gate = new object();
        private readonly object logGate = new object();
        private readonly Dictionary<string, PkgState> states = new Dictionary<string, PkgState>();
        private readonly Dictionary<string, DateTime> pending = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, string> failTargets = new Dictionary<string, string>();   // 包族 -> 最近失败的入口 AUMID
        private readonly Dictionary<string, KeyValuePair<DateTime, StoreRef>> sourceCache = new Dictionary<string, KeyValuePair<DateTime, StoreRef>>();
        private readonly List<EventLog> evLogs = new List<EventLog>();
        private readonly Queue<LogItem> logRing = new Queue<LogItem>();
        // 修复串行化: 防抖/巡检/手动/重装可能同时命中, 两个 PowerShell 并发操作同一应用会竞态
        private static readonly SemaphoreSlim repairGate = new SemaphoreSlim(1, 1);
        private static readonly Encoding Utf8Bom = new UTF8Encoding(true);
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private System.Threading.Timer pollTimer, debounceTimer, startTimer, probeTimer, pauseTimer;
        private HashSet<string> runningSet = new HashSet<string>();
        private string busyFamily, busyText;
        private DateTime pausedUntil = DateTime.MinValue;
        private DateTime lastCleanSweepLog = DateTime.MinValue, lastIdleSweepLog = DateTime.MinValue, lastPausedLog = DateTime.MinValue;
        private DateTime lastSweepAt = DateTime.MinValue;
        private int lastSweepFound = -1;
        private string statsDate = "";
        private int statRepairs, statVerified;
        private bool stopping, consoleMode;

        internal Settings Settings;
        internal readonly string BaseDir, LogDir, StatePath, SettingsPath, StatsPath;

        internal event Action<LogItem> Logged;
        internal event Action StateChanged;
        internal event Action BusyChanged;
        internal event Action<string, string, string> Notice;     // title, message, kind: ok|info|warn|error
        internal event Action PausedChanged;
        internal event Action SettingsChanged;

        internal Engine()
        {
            BaseDir = AppDomain.CurrentDomain.BaseDirectory;
            LogDir = Path.Combine(BaseDir, "logs");
            StatePath = Path.Combine(BaseDir, "guard-state.txt");
            SettingsPath = Path.Combine(BaseDir, "guard-settings.txt");
            StatsPath = Path.Combine(BaseDir, "guard-stats.txt");
            try { if (!Directory.Exists(LogDir)) Directory.CreateDirectory(LogDir); } catch { }
            Settings = Settings.Load(SettingsPath);
            LoadLogRing();
        }

        internal bool ConsoleMode { set { consoleMode = value; } }

        // ---------------- read-only state for the UI ----------------

        internal bool IsBusy { get { lock (gate) { return busyFamily != null; } } }
        internal string BusyFamily { get { lock (gate) { return busyFamily; } } }
        internal string BusyText { get { lock (gate) { return busyText; } } }
        internal bool IsPaused { get { lock (gate) { return pausedUntil > DateTime.Now; } } }
        internal DateTime PausedUntil { get { lock (gate) { return pausedUntil; } } }
        internal DateTime LastSweepAt { get { lock (gate) { return lastSweepAt; } } }
        internal int LastSweepFound { get { lock (gate) { return lastSweepFound; } } }
        internal int TodayRepairs { get { lock (gate) { RollStatsNoLock(); return statRepairs; } } }
        internal int TodayVerified { get { lock (gate) { RollStatsNoLock(); return statVerified; } } }

        internal List<LogItem> GetLogSnapshot()
        {
            lock (logGate) { return logRing.ToList(); }
        }

        internal List<PkgView> GetSnapshot()
        {
            lock (gate)
            {
                return states.Values.Select(delegate(PkgState s)
                {
                    PkgView v = new PkgView();
                    v.Family = s.Family;
                    v.InstallLocation = s.InstallLocation;
                    v.FullName = s.FullName;
                    v.Aumid = s.Aumid;
                    v.DisplayName = s.DisplayName ?? PrettyName(s.Family);
                    v.ExePath = s.ExePath;
                    v.LastResult = s.LastResult;
                    v.NextRung = s.NextRung;
                    v.LastRung = s.LastRung;
                    v.AskRung = s.AskRung;
                    v.LastRepair = s.LastRepair;
                    v.ManualUntil = s.ManualUntil;
                    v.IsBusy = busyFamily == s.Family;
                    v.BusyText = v.IsBusy ? busyText : null;
                    v.TargetAumid = s.TargetAumid;
                    v.TargetName = s.TargetName;
                    v.IsIgnored = Settings.Ignored.Contains(s.Family);
                    v.IsRunning = runningSet.Contains(s.Family);
                    return v;
                }).ToList();
            }
        }

        // ---------------- lifecycle ----------------

        private void Guarded(Action a)
        {
            try { a(); }
            catch (Exception ex) { WriteLog(LogLevel.Error, "内部异常: " + ex.Message); }
        }

        /// <summary>CLI 模式只加载状态, 不启动定时器和事件订阅.</summary>
        internal void InitForCli()
        {
            LoadState(); LoadStats();
        }

        internal void Start()
        {
            lock (gate) { stopping = false; }
            LoadState(); LoadStats();
            Subscribe(LogAppModel); Subscribe(LogTWinUI);
            debounceTimer = new System.Threading.Timer(delegate { Guarded(ProcessPending); }, null, Timeout.Infinite, Timeout.Infinite);
            // 启动 20 秒后补扫近 6 小时 (覆盖守护启动前发生的失败, 又不会把很久以前的问题突然翻出来)
            startTimer = new System.Threading.Timer(delegate { Guarded(delegate { RunSweep(60 * 6); }); }, null, 20000, Timeout.Infinite);
            ArmPollTimer(90000);
            probeTimer = new System.Threading.Timer(delegate { Guarded(Probe); }, null, 6000, 10000);
            Task.Factory.StartNew(delegate { Guarded(delegate { Hydrate(); Probe(); }); });
            Guarded(CleanupOldLogs);
            WriteLog(LogLevel.Ok, "守护已启动 v" + Version + " · 事件监听就绪 · 每 " + Settings.PollMinutes + " 分钟巡检");
        }

        internal void Stop()
        {
            lock (gate) { stopping = true; }
            DisposeTimer(ref pollTimer); DisposeTimer(ref debounceTimer); DisposeTimer(ref startTimer);
            DisposeTimer(ref probeTimer); DisposeTimer(ref pauseTimer);
            lock (gate)
            {
                foreach (EventLog l in evLogs) { try { l.EnableRaisingEvents = false; l.Dispose(); } catch { } }
                evLogs.Clear();
            }
            WriteLog(LogLevel.Info, "守护已停止");
        }

        private static void DisposeTimer(ref System.Threading.Timer t)
        {
            try { if (t != null) t.Dispose(); } catch { }
            t = null;
        }

        private void ArmPollTimer(int dueMs)
        {
            lock (gate)
            {
                System.Threading.Timer old = pollTimer;
                pollTimer = new System.Threading.Timer(
                    delegate { Guarded(delegate { RunSweep(Math.Max(6, Settings.PollMinutes + 2)); }); },
                    null, dueMs, Math.Max(1, Settings.PollMinutes) * 60000);
                try { if (old != null) old.Dispose(); } catch { }
            }
        }

        private void Subscribe(string logName)
        {
            try
            {
                if (!EventLog.Exists(logName)) return;
                EventLog l = new EventLog(logName);
                l.EntryWritten += delegate(object s, EntryWrittenEventArgs e) { Guarded(delegate { OnEvent(logName, e.Entry); }); };
                l.EnableRaisingEvents = true;
                lock (gate) evLogs.Add(l);
            }
            catch (Exception ex) { WriteLog(LogLevel.Warn, "无法订阅事件日志 " + logName + ": " + ex.Message); }
        }

        // ---------------- settings / pause / user actions ----------------

        internal void UpdateSettings(Action<Settings> change)
        {
            int oldPoll = Settings.PollMinutes;
            lock (gate) { change(Settings); }
            Settings.Save();
            if (oldPoll != Settings.PollMinutes)
            {
                ArmPollTimer(15000);
                WriteLog(LogLevel.Info, "巡检间隔已改为 " + Settings.PollMinutes + " 分钟");
            }
            FireEvent(SettingsChanged);
            FireStateChanged();
        }

        internal void Pause(TimeSpan span)
        {
            lock (gate) { pausedUntil = DateTime.Now.Add(span); }
            DisposeTimer(ref pauseTimer);
            pauseTimer = new System.Threading.Timer(delegate { Guarded(Resume); }, null, (int)span.TotalMilliseconds, Timeout.Infinite);
            WriteLog(LogLevel.Warn, "守护已暂停 " + (int)span.TotalMinutes + " 分钟 (暂停期间只记录, 不修复)");
            FireEvent(PausedChanged);
            FireStateChanged();
        }

        internal void Resume()
        {
            lock (gate)
            {
                if (pausedUntil == DateTime.MinValue) return;
                pausedUntil = DateTime.MinValue;
            }
            DisposeTimer(ref pauseTimer);
            WriteLog(LogLevel.Ok, "守护已恢复");
            FireEvent(PausedChanged);
            FireStateChanged();
            Task.Factory.StartNew(delegate { Guarded(delegate { RunSweep(60 * 6); }); });
        }

        internal void TogglePause()
        {
            lock (gate) { if (pausedUntil > DateTime.Now) { Resume(); return; } }
            Pause(TimeSpan.FromMinutes(30));
        }

        /// <summary>手动「立即检查」: 扫描最近 3 天的失败记录.</summary>
        internal void RunSweepNow()
        {
            Task.Factory.StartNew(delegate { Guarded(delegate { Hydrate(); RunSweep(60 * 24 * 3, true); }); });
        }

        /// <summary>右键「重新修复」: 无视冷静期和冷却, 从第 1 级重新开始 (重置数据仍遵循「先询问」设置).</summary>
        internal void ManualRetry(string fam)
        {
            PkgState st = GetState(fam);
            lock (gate)
            {
                st.ManualUntil = DateTime.MinValue; st.NotifiedManual = false; st.AskRung = 0;
                st.NextRung = 1; st.LastRepair = DateTime.MinValue;
            }
            SaveState();
            WriteLog(LogLevel.Info, "手动触发修复: " + Display(st));
            Task.Factory.StartNew(delegate { Guarded(delegate { RepairFamily(fam, true, false); }); });
        }

        /// <summary>用户同意重置应用数据后继续.</summary>
        internal void ContinueRepair(string fam)
        {
            WriteLog(LogLevel.Info, "你已同意继续修复 " + Display(fam) + " (包含重建/重置应用数据)");
            Task.Factory.StartNew(delegate { Guarded(delegate { RepairFamily(fam, true, true); }); });
        }

        /// <summary>打开应用 (用户主动点击).</summary>
        internal void OpenApp(string fam)
        {
            PkgView v = GetSnapshot().FirstOrDefault(x => x.Family == fam);
            if (v == null || v.Aumid == null) { WriteLog(LogLevel.Warn, "找不到 " + Display(fam) + " 的启动入口"); return; }
            string aumid = v.Aumid, name = Display(fam);
            Task.Factory.StartNew(delegate
            {
                Native.LaunchResult r = Native.ActivateApp(aumid, 20000);
                WriteLog(r.Ok ? LogLevel.Ok : LogLevel.Warn, "打开 " + name + (r.Ok ? " 成功" : " 失败 (0x" + r.Hr.ToString("X8") + ")"));
            });
        }

        internal void Remove(string fam)
        {
            lock (gate) { states.Remove(fam); pending.Remove(fam); }
            SaveState();
            WriteLog(LogLevel.Info, "已将 " + Display(fam) + " 移出监控列表 (再次出现故障时会重新加入)");
        }

        internal void SetIgnored(string fam, bool ignored)
        {
            UpdateSettings(delegate(Settings s)
            {
                s.Ignored.Remove(fam);
                if (ignored) s.Ignored.Add(fam);
            });
            lock (gate) { pending.Remove(fam); }
            WriteLog(LogLevel.Info, ignored ? ("已忽略 " + Display(fam) + " (不再监控和修复)") : ("已取消忽略 " + Display(fam)));
        }

        internal void ForgetState()
        {
            lock (gate) { states.Clear(); pending.Clear(); failTargets.Clear(); }
            SaveState();
            WriteLog(LogLevel.Info, "已清空全部监控记录");
        }

        // ---------------- event entry ----------------

        private void OnEvent(string logName, EventLogEntry en)
        {
            try
            {
                if (logName == LogAppModel)
                {
                    if (en.EntryType != EventLogEntryType.Error) return;
                    if (en.InstanceId != 208 && en.InstanceId != 216) return;
                }
                else if (en.InstanceId != 5973) return;      // TWinUI 5973 = 点击启动失败

                string fam = ExtractFamily(en.Message ?? "");
                if (fam == null) return;
                string app = ExtractAumid(en, fam);

                bool first = false, paused, busy, logPaused = false;
                lock (gate)
                {
                    if (stopping) return;
                    if (Settings.Ignored.Contains(fam)) return;
                    if (app != null) failTargets[fam] = app;
                    busy = busyFamily == fam;
                    paused = pausedUntil > DateTime.Now;
                    if (!paused && !busy)
                    {
                        first = !pending.ContainsKey(fam);
                        pending[fam] = DateTime.Now;
                    }
                    if (paused && DateTime.Now - lastPausedLog > TimeSpan.FromMinutes(5))
                    {
                        lastPausedLog = DateTime.Now;
                        logPaused = true;
                    }
                }
                if (paused)
                {
                    if (logPaused) WriteLog(LogLevel.Info, "守护已暂停: " + Display(fam) + " 启动失败 (暂停期间不处理)");
                    return;
                }
                if (busy) return;   // 修复过程中的启动验证本身会产生失败事件, 不重复排队
                if (first) WriteLog(LogLevel.Info, "发现 " + Display(fam) + " 启动失败, " + (DebounceMs / 1000) + " 秒后处理");
                System.Threading.Timer t = debounceTimer;
                if (t != null) t.Change(DebounceMs, Timeout.Infinite);
            }
            catch { }
        }

        private static string ExtractFamily(string msg)
        {
            Match m = RxMsgFull.Match(msg);
            if (m.Success) return FullToFam(m.Groups[1].Value);
            m = RxMsgFam.Match(msg);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string FullToFam(string full)
        {
            Match m = RxFull2Fam.Match(full);
            return m.Success ? m.Groups[1].Value + "_" + m.Groups[2].Value : full;
        }

        // 失败事件自带「到底是哪个入口没启动起来」. 只看包会误判: 主程序好好的, 坏的是辅助组件.
        private static string ExtractAumid(EventLogEntry en, string fam)
        {
            try
            {
                foreach (string v in en.ReplacementStrings)
                {
                    if (!string.IsNullOrEmpty(v) && v.Length < 300 && v.StartsWith(fam + "!", StringComparison.Ordinal)) return v;
                }
            }
            catch { }
            return null;
        }

        private void ApplyTargetNoLock(string fam, string aumid)
        {
            if (string.IsNullOrEmpty(aumid)) return;
            PkgState st;
            if (!states.TryGetValue(fam, out st)) { st = new PkgState(); st.Family = fam; states[fam] = st; }
            if (st.TargetAumid != aumid)
            {
                st.TargetAumid = aumid; st.TargetExe = null; st.TargetName = null;
                if (st.InstallLocation != null) PickEntry(st, null);
            }
        }

        private void ProcessPending()
        {
            List<string> work;
            lock (gate)
            {
                work = pending.Keys.ToList(); pending.Clear();
                foreach (string fam in work) ApplyTargetNoLock(fam, failTargets.ContainsKey(fam) ? failTargets[fam] : null);
            }
            for (int i = 0; i < work.Count; i++) HandleFamily(work[i], false);
        }

        // ---------------- the decision that matters ----------------

        /// <returns>0 = 无需处理; 1 = 做了处理; 2 = 有故障记录但正在等待 (冷静期/确认/冷却/暂停)</returns>
        private int HandleFamily(string fam, bool userInitiated)
        {
            try
            {
                DateTime now = DateTime.Now;
                bool needSave = false, expired = false, notifyManual = false;
                lock (gate)
                {
                    if (stopping || Settings.Ignored.Contains(fam)) return 0;
                    PkgState st;
                    if (!states.TryGetValue(fam, out st)) { st = new PkgState(); st.Family = fam; states[fam] = st; }

                    // 冷静期到期 -> 重新从第 1 级开始
                    if (st.ManualUntil != DateTime.MinValue && st.ManualUntil <= now)
                    {
                        st.ManualUntil = DateTime.MinValue; st.NotifiedManual = false;
                        st.NextRung = 1; st.AskRung = 0; st.LastResult = "";
                        expired = true; needSave = true;
                    }
                    if (busyFamily == fam) return 2;
                    if (st.ManualUntil > now)
                    {
                        if (st.NotifiedManual) return 2;
                        st.NotifiedManual = true; needSave = true; notifyManual = true;
                    }
                    // 等你确认的应用: 自动巡检不碰它; 你手动点「立即检查」时会重新看一眼 (现在能不能打开了)
                    else if (st.AskRung > 0 && !userInitiated) return 2;
                    else if (!userInitiated && pausedUntil > now) return 2;
                    else if (!userInitiated && now - st.LastRepair < TimeSpan.FromSeconds(CooldownSec)) return 2;
                }
                if (needSave) SaveState();
                if (notifyManual)
                {
                    FireNotice("需要你处理: " + Display(fam), "三种自动修复方式都未能让它启动。请在主界面点「一键重装」, 或打开微软商店重装。", "warn");
                    return 1;
                }
                if (expired) WriteLog(LogLevel.Info, Display(fam) + " 冷静期已结束, 重新开始自动修复");
                RepairFamily(fam, userInitiated, false);
                return 1;
            }
            catch (Exception ex) { WriteLog(LogLevel.Error, "处理 " + Display(fam) + " 时异常: " + ex.Message); return 1; }
        }

        private void RunSweep(int minutes)
        {
            RunSweep(minutes, false);
        }

        /// <param name="userInitiated">用户点了「立即检查」: 冷静期 / 冷却 / 等待确认都不拦, 现在就看一眼</param>
        private int sweeping, manualAgain;

        private void RunSweep(int minutes, bool userInitiated)
        {
            if (Interlocked.CompareExchange(ref sweeping, 1, 0) != 0)
            {
                // 已经有一轮在跑: 自动的那轮丢掉就丢掉, 用户点的这次不能丢 —— 记下来, 等那轮结束后补一次
                if (userInitiated) Interlocked.Exchange(ref manualAgain, 1);
                return;
            }
            try
            {
                DateTime now = DateTime.Now;
                if (IsPaused)
                {
                    lock (gate) { lastSweepAt = now; lastSweepFound = -2; }
                    return;
                }
                if (userInitiated) WriteLog(LogLevel.Info, "手动检查: 扫描最近 3 天的启动失败记录…");
                Dictionary<string, string> fams = SweepFamilies(minutes);
                lock (gate)
                {
                    lastSweepAt = DateTime.Now; lastSweepFound = fams == null ? -1 : fams.Count;
                    if (fams != null) foreach (KeyValuePair<string, string> kv in fams) ApplyTargetNoLock(kv.Key, kv.Value);
                }
                if (fams == null || fams.Count == 0)
                {
                    lock (gate) { if (now - lastCleanSweepLog < TimeSpan.FromHours(1)) return; lastCleanSweepLog = now; }
                    WriteLog(LogLevel.Ok, "巡检: 最近 " + (minutes >= 60 ? (minutes / 60) + " 小时" : minutes + " 分钟") + "内没有应用启动失败");
                    return;
                }
                if (userInitiated) WriteLog(LogLevel.Info, "手动检查: 发现 " + fams.Count + " 个应用有启动失败记录");
                Guarded(Hydrate);
                int acted = 0, waiting = 0;
                foreach (string fam in fams.Keys)
                {
                    int r = HandleFamily(fam, userInitiated);
                    if (r == 1) acted++; else if (r == 2) waiting++;
                }
                if (acted > 0)
                {
                    WriteLog(LogLevel.Info, "巡检结束: 处理了 " + acted + " 个应用" + (waiting > 0 ? ", 另有 " + waiting + " 个在等待" : ""));
                }
                else
                {
                    lock (gate) { if (now - lastIdleSweepLog < TimeSpan.FromHours(1)) return; lastIdleSweepLog = now; }
                    WriteLog(LogLevel.Warn, "巡检: " + waiting + " 个应用仍有启动失败记录 (等待你处理或冷却中)");
                }
            }
            finally
            {
                Interlocked.Exchange(ref sweeping, 0);
                FireStateChanged();
                if (Interlocked.Exchange(ref manualAgain, 0) == 1) RunSweep(60 * 24 * 3, true);
            }
        }

        /// <summary>命令行 --once: 扫描最近 N 天并处理一轮.</summary>
        internal void RunOnce(int days)
        {
            Dictionary<string, string> fams = SweepFamilies(days * 24 * 60);
            lock (gate) { if (fams != null) foreach (KeyValuePair<string, string> kv in fams) ApplyTargetNoLock(kv.Key, kv.Value); }
            if (fams == null || fams.Count == 0) { WriteLog(LogLevel.Ok, "最近 " + days + " 天没有应用启动失败记录"); return; }
            WriteLog(LogLevel.Info, "扫描最近 " + days + " 天: " + fams.Count + " 个应用有启动失败记录");
            Guarded(Hydrate); Probe();      // 新发现的应用先补全名称 / 入口, 并观察是否其实已经在运行
            foreach (string fam in fams.Keys) HandleFamily(fam, false);
        }

        // 扫描最近 N 分钟的激活失败事件 -> { 包族: 最近一次失败的入口 AUMID (未知则为 "") }
        private Dictionary<string, string> SweepFamilies(int minutes)
        {
            string script =
                "$since = (Get-Date).AddMinutes(-" + minutes + "); $cnt = @{}; $app = @{}; $tm = @{}; "
                + "$ev1 = Get-WinEvent -FilterHashtable @{LogName='" + LogAppModel + "'; Level=2; StartTime=$since} -ErrorAction SilentlyContinue; "
                + "$ev2 = Get-WinEvent -FilterHashtable @{LogName='" + LogTWinUI + "'; Id=5973; StartTime=$since} -ErrorAction SilentlyContinue; "
                + "foreach ($e in @($ev1) + @($ev2)) { "
                + "  $k = $null; "
                + "  if ($e.Message -match '([A-Za-z0-9.\\-]+_\\d+(?:\\.\\d+)*_(?:x64|arm64|x86|neutral)__[A-Za-z0-9]+)') { $k = $Matches[1] } "
                + "  elseif ($e.Message -match '([A-Za-z0-9.]+_[A-Za-z0-9]{13})') { $k = $Matches[1] } "
                + "  if (-not $k) { continue } "
                + "  $fam = $k; "
                + "  if ($k -match '^(.+)_\\d+(?:\\.\\d+)*_(?:x64|arm64|x86|neutral)__([A-Za-z0-9]+)$') { $fam = $Matches[1] + '_' + $Matches[2] } "
                + "  if (-not $cnt.ContainsKey($fam)) { $cnt[$fam] = 0; $tm[$fam] = [DateTime]::MinValue } "
                + "  $cnt[$fam]++; "
                + "  $hit = $null; "
                + "  foreach ($p in $e.Properties) { $v = [string]$p.Value; if ($v -like ($fam + '!*')) { $hit = $v; break } } "
                + "  if ($hit -and $e.TimeCreated -gt $tm[$fam]) { $tm[$fam] = $e.TimeCreated; $app[$fam] = $hit } } "
                + "if ($cnt.Count -eq 0) { 'CLEAN' } else { foreach ($f in $cnt.Keys) { $a = ''; if ($app.ContainsKey($f)) { $a = $app[$f] }; $f + \"`t\" + $a } }";
            List<string> lines = PsLines(script, 120);
            Dictionary<string, string> r = new Dictionary<string, string>();
            if (lines == null) return r;
            foreach (string line in lines)
            {
                string l = line.Trim();
                if (l.Length == 0 || l == "CLEAN") continue;
                string[] parts = l.Split('\t');
                string fam = FullToFam(parts[0].Trim());
                if (string.IsNullOrEmpty(fam) || !RxMsgFam.IsMatch(fam)) continue;
                string app = parts.Length > 1 ? parts[parts.Length - 1].Trim() : "";
                if (!app.StartsWith(fam + "!", StringComparison.Ordinal)) app = "";
                r[fam] = app;
            }
            return r;
        }

        // ---------------- event firing (never under a lock) ----------------

        private static void FireEvent(Action h) { if (h != null) { try { h(); } catch { } } }
        private void FireStateChanged() { FireEvent(StateChanged); }
        private void FireBusy() { FireEvent(BusyChanged); }
        private void FireNotice(string title, string msg, string kind)
        {
            Action<string, string, string> h = Notice;
            if (h == null) return;
            try { h(title, msg, kind); } catch { }
        }

        private void SetBusyText(string text)
        {
            lock (gate) { busyText = text; }
            FireBusy();
        }

        // ---------------- logging ----------------

        private string LogFile()
        {
            return Path.Combine(LogDir, "guard-" + DateTime.Now.ToString("yyyyMMdd") + ".log");
        }

        private static string Prefix(int level)
        {
            switch (level)
            {
                case 1: return "[ok] ";
                case 2: return "[!] ";
                case 3: return "[x] ";
                default: return "";
            }
        }

        internal void WriteLog(LogLevel level, string msg)
        {
            WriteLog((int)level, msg);
        }

        internal void WriteLog(int level, string msg)
        {
            LogItem item = new LogItem();
            item.Time = DateTime.Now;
            item.Level = level;
            item.Text = msg;
            string line = "[" + item.Time.ToString("HH:mm:ss") + "] " + Prefix(level) + msg;
            try
            {
                lock (logGate)
                {
                    logRing.Enqueue(item);
                    while (logRing.Count > LogRingMax) logRing.Dequeue();
                    string f = LogFile();
                    if (File.Exists(f)) File.AppendAllText(f, line + Environment.NewLine, Utf8NoBom);
                    else File.WriteAllText(f, line + Environment.NewLine, Utf8Bom);
                }
            }
            catch { }
            if (consoleMode) { try { Console.WriteLine(line); } catch { } }
            Action<LogItem> h = Logged;
            if (h != null) { try { h(item); } catch { } }
        }

        private void LoadLogRing()
        {
            try
            {
                string f = LogFile();
                if (!File.Exists(f)) return;
                string[] lines = File.ReadAllLines(f, Encoding.UTF8);
                int start = Math.Max(0, lines.Length - 400);
                lock (logGate)
                {
                    for (int i = start; i < lines.Length; i++)
                    {
                        string l = lines[i].TrimStart('\uFEFF');
                        if (l.Length < 11 || l[0] != '[' || l[10] != ' ') continue;
                        DateTime t;
                        if (!DateTime.TryParseExact(l.Substring(1, 8), "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                        LogItem it = new LogItem();
                        it.Time = DateTime.Today.Add(t.TimeOfDay);
                        string body = l.Substring(11);      // 文件里的行带 [ok] / [!] / [x] 前缀, 界面上用图标表示, 读回来时去掉
                        it.Level = body.StartsWith("[ok] ", StringComparison.Ordinal) ? 1
                            : body.StartsWith("[!] ", StringComparison.Ordinal) ? 2
                            : body.StartsWith("[x] ", StringComparison.Ordinal) ? 3 : 0;
                        it.Text = it.Level > 0 ? body.Substring(5) : body;
                        logRing.Enqueue(it);
                        if (logRing.Count > LogRingMax) logRing.Dequeue();
                    }
                }
            }
            catch { }
        }

        // ---------------- persisted state ----------------

        private void LoadState()
        {
            lock (gate)
            {
                states.Clear();
                try
                {
                    if (!File.Exists(StatePath)) return;
                    foreach (string raw in File.ReadAllLines(StatePath))
                    {
                        string[] p = raw.TrimStart('\uFEFF').Split('\t');
                        if (p.Length < 4 || p[0].Length == 0) continue;
                        PkgState st = new PkgState();
                        st.Family = p[0];
                        long t;
                        int n;
                        long.TryParse(p[2], out t);
                        if (t > 0) st.LastRepair = new DateTime(t);
                        if (p.Length >= 8)
                        {
                            // v2 格式
                            if (int.TryParse(p[1], out n)) st.NextRung = Math.Max(1, Math.Min(3, n));
                            long.TryParse(p[3], out t);
                            if (t > 0 && t < DateTime.MaxValue.Ticks) st.ManualUntil = new DateTime(t);
                            st.NotifiedManual = (p[4] == "1");
                            st.InstallLocation = p[5];
                            st.FullName = p[6];
                            if (int.TryParse(p[7], out n)) st.LastRung = n;
                            if (p.Length > 8) st.LastResult = p[8];
                            if (p.Length > 9) st.Aumid = p[9];
                            if (p.Length > 10) st.DisplayName = p[10];
                            if (p.Length > 11) st.ExePath = p[11];
                            if (p.Length > 12 && int.TryParse(p[12], out n)) st.AskRung = n;
                            if (p.Length > 13 && int.TryParse(p[13], out n)) st.ManualCycles = n;
                            if (p.Length > 14) st.TargetAumid = Nz(p[14]);
                            if (p.Length > 15) st.TargetName = Nz(p[15]);
                            st.InstallLocation = Nz(st.InstallLocation);
                            st.FullName = Nz(st.FullName);
                            st.Aumid = Nz(st.Aumid);
                            st.DisplayName = Nz(st.DisplayName);
                            st.ExePath = Nz(st.ExePath);
                        }
                        // v1.x 的旧状态: 级别只升不降, 不代表验证结果 -> 一律从第 1 级重新开始, 清除冷静期
                        states[st.Family] = st;
                    }
                }
                catch { }
            }
        }

        private static string Nz(string s) { return string.IsNullOrEmpty(s) ? null : s; }

        private void SaveState()
        {
            lock (gate) { SaveStateNoLock(); }
            FireStateChanged();
        }

        private void SaveStateNoLock()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (PkgState s in states.Values)
                    sb.Append(s.Family).Append('\t').Append(s.NextRung).Append('\t').Append(s.LastRepair.Ticks).Append('\t')
                      .Append(s.ManualUntil.Ticks).Append('\t').Append(s.NotifiedManual ? 1 : 0).Append('\t')
                      .Append(s.InstallLocation ?? "").Append('\t').Append(s.FullName ?? "").Append('\t').Append(s.LastRung).Append('\t')
                      .Append(s.LastResult ?? "").Append('\t').Append(s.Aumid ?? "").Append('\t').Append(s.DisplayName ?? "").Append('\t')
                      .Append(s.ExePath ?? "").Append('\t').Append(s.AskRung).Append('\t').Append(s.ManualCycles).Append('\t')
                      .Append(s.TargetAumid ?? "").Append('\t').Append(s.TargetName ?? "").AppendLine();
                File.WriteAllText(StatePath, sb.ToString(), Utf8NoBom);
            }
            catch { }
        }

        private void RemoveState(string fam, string why)
        {
            lock (gate) { states.Remove(fam); pending.Remove(fam); }
            SaveState();
            WriteLog(LogLevel.Info, Display(fam) + " " + why + ", 已移出监控列表");
        }

        // ---------------- daily statistics ----------------

        private void RollStatsNoLock()
        {
            string today = DateTime.Now.ToString("yyyyMMdd");
            if (statsDate != today) { statsDate = today; statRepairs = 0; statVerified = 0; }
        }

        private void LoadStats()
        {
            lock (gate)
            {
                statRepairs = 0; statVerified = 0; statsDate = "";
                try
                {
                    if (File.Exists(StatsPath))
                    {
                        string[] p = File.ReadAllText(StatsPath).Trim().Split('\t');
                        if (p.Length >= 3 && p[0] == DateTime.Now.ToString("yyyyMMdd"))
                        {
                            statsDate = p[0];
                            int.TryParse(p[1], out statRepairs);
                            int.TryParse(p[2], out statVerified);
                        }
                    }
                }
                catch { }
                RollStatsNoLock();
            }
        }

        private void SaveStatsNoLock()
        {
            try { File.WriteAllText(StatsPath, statsDate + "\t" + statRepairs + "\t" + statVerified, Utf8NoBom); } catch { }
        }

        private void AddStat(bool repair, bool verified)
        {
            lock (gate)
            {
                RollStatsNoLock();
                if (repair) statRepairs++;
                if (verified) statVerified++;
                SaveStatsNoLock();
            }
        }

        // ---------------- housekeeping ----------------

        private void CleanupOldLogs()
        {
            try
            {
                int days = Settings.LogRetentionDays;
                if (days <= 0) return;
                DateTime cutoff = DateTime.Now.AddDays(-days);
                foreach (string f in Directory.GetFiles(LogDir, "guard-*.log"))
                    if (File.GetLastWriteTime(f) < cutoff) File.Delete(f);
            }
            catch { }
        }

        internal void CleanupOldLogsNow()
        {
            CleanupOldLogs();
            WriteLog(LogLevel.Info, "已清理 " + Settings.LogRetentionDays + " 天前的旧日志");
        }
    }
}
