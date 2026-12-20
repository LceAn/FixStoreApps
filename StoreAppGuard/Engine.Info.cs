using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace StoreAppGuard
{
    internal sealed partial class Engine
    {
        // ---------------- small helpers ----------------

        private PkgState GetState(string fam)
        {
            lock (gate)
            {
                PkgState st;
                if (!states.TryGetValue(fam, out st)) { st = new PkgState(); st.Family = fam; states[fam] = st; }
                return st;
            }
        }

        /// <summary>没有友好名称时的回退: MSTeams_8wek... -> MSTeams, Microsoft.WindowsTerminal_... -> WindowsTerminal</summary>
        internal static string PrettyName(string family)
        {
            string n = (family ?? "").Split('_')[0];
            if (n.StartsWith("MicrosoftWindows.", StringComparison.Ordinal)) n = n.Substring("MicrosoftWindows.".Length);
            else if (n.StartsWith("Microsoft.", StringComparison.Ordinal)) n = n.Substring("Microsoft.".Length);
            return n.Length == 0 ? (family ?? "") : n;
        }

        private static string Display(PkgState st)
        {
            return st.DisplayName ?? PrettyName(st.Family);
        }

        internal string Display(string fam)
        {
            lock (gate)
            {
                PkgState st;
                if (states.TryGetValue(fam, out st) && st.DisplayName != null) return st.DisplayName;
            }
            return PrettyName(fam);
        }

        private static string Q(string s)
        {
            return (s ?? "").Replace("'", "''");
        }

        // ---------------- PowerShell runner ----------------

        // 脚本经 -EncodedCommand 传入 (UTF-16 Base64), 输出固定为 UTF-8, 不受系统代码页影响
        private List<string> PsLines(string script, int timeoutSec)
        {
            try
            {
                string full = "$ProgressPreference = 'SilentlyContinue'; try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }; " + script;
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(full)));
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    StringBuilder so = new StringBuilder();
                    object sync = new object();
                    p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (sync) so.AppendLine(e.Data); };
                    p.ErrorDataReceived += delegate { };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutSec * 1000))
                    {
                        try { p.Kill(); } catch { }
                        WriteLog(LogLevel.Warn, "PowerShell 超时 (" + timeoutSec + " 秒), 已终止");
                        return null;
                    }
                    p.WaitForExit();   // 等异步输出读完
                    lock (sync)
                    {
                        return so.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                    }
                }
            }
            catch (Exception ex) { WriteLog(LogLevel.Error, "PowerShell 执行失败: " + ex.Message); return null; }
        }

        private string PsText(string script, int timeoutSec)
        {
            List<string> l = PsLines(script, timeoutSec);
            return l == null ? null : (l.Count > 0 ? l[l.Count - 1] : "");
        }

        /// <summary>同 PsLines, 但输出一行就回调一行 (用来显示进度). 超时返回 null.</summary>
        private List<string> PsStream(string script, int timeoutSec, Action<string> onLine)
        {
            try
            {
                string full = "$ProgressPreference = 'SilentlyContinue'; try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }; " + script;
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(full)));
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    StringBuilder so = new StringBuilder();
                    object sync = new object();
                    p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        lock (sync) so.AppendLine(e.Data);
                        try { onLine(e.Data); } catch { }
                    };
                    p.ErrorDataReceived += delegate { };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutSec * 1000))
                    {
                        try { p.Kill(); } catch { }
                        WriteLog(LogLevel.Warn, "PowerShell 超时 (" + timeoutSec + " 秒), 已终止");
                        return null;
                    }
                    p.WaitForExit();   // 等异步输出读完
                    lock (sync)
                    {
                        return so.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                    }
                }
            }
            catch (Exception ex) { WriteLog(LogLevel.Error, "PowerShell 执行失败: " + ex.Message); return null; }
        }

        // ---------------- package info ----------------

        /// <summary>实时查询一个包 (同族多版本时取最高版本).</summary>
        private PkgInfo QueryInfo(string fam)
        {
            List<string> l = PsLines(
                "$p = Get-AppxPackage | Where-Object { $_.PackageFamilyName -eq '" + Q(fam) + "' } | Sort-Object { [version]$_.Version } -Descending | Select-Object -First 1; "
                + "if ($p) { 'FOUND'; ('LOC=' + $p.InstallLocation); ('FULL=' + $p.PackageFullName); ('FW=' + $p.IsFramework) } else { 'NONE' }", 90);
            if (l == null) return null;
            PkgInfo i = new PkgInfo();
            bool found = false;
            foreach (string line in l)
            {
                string s = line.Trim();
                if (s == "FOUND") found = true;
                else if (s.StartsWith("LOC=", StringComparison.Ordinal)) i.Location = s.Substring(4).Trim();
                else if (s.StartsWith("FULL=", StringComparison.Ordinal)) i.FullName = s.Substring(5).Trim();
                else if (s.StartsWith("FW=", StringComparison.Ordinal)) i.Framework = s.IndexOf("True", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            if (!found || string.IsNullOrEmpty(i.Location) || string.IsNullOrEmpty(i.FullName)) return null;
            return i;
        }

        // 包清单里的应用条目: { Id, Executable, 是否主应用, 显示名 }
        // 一个包可能有多个入口. 后台/辅助条目的 AppListEntry 是 "none", 例如 Teams 的第一个条目是远程模块容器,
        // 1Password 的 6 个条目里只有第一个是主程序.
        private static List<string[]> ReadManifestEntries(string loc)
        {
            List<string[]> r = new List<string[]>();
            try
            {
                string m = Path.Combine(loc, "AppxManifest.xml");
                if (!File.Exists(m)) return r;
                XDocument x = XDocument.Load(m);
                foreach (XElement el in x.Descendants())
                {
                    if (el.Name.LocalName != "Application") continue;
                    string exe = (string)el.Attribute("Executable");
                    string id = (string)el.Attribute("Id");
                    if (string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(id)) continue;
                    XElement ve = null;
                    foreach (XElement c in el.Elements()) if (c.Name.LocalName == "VisualElements") { ve = c; break; }
                    string ale = ve == null ? "none" : ((string)ve.Attribute("AppListEntry") ?? "default");
                    bool main = ve != null && ale != "none" && ale != "false" && ale != "0";
                    string dn = ve == null ? null : (string)ve.Attribute("DisplayName");
                    r.Add(new string[] { id, exe, main ? "1" : "0", dn ?? "" });
                }
            }
            catch { }
            return r;
        }

        private static bool IsLiteralName(string s)
        {
            return !string.IsNullOrEmpty(s) && !s.StartsWith("ms-resource", StringComparison.OrdinalIgnoreCase)
                && !s.StartsWith("@{", StringComparison.Ordinal);
        }

        /// <summary>
        /// 确定两个入口: 主程序 (Aumid / ExePath, 用于图标和名称) 和实际出问题的那个 (TargetAumid / TargetExe / TargetName,
        /// 用于观测和启动验证; 未知时就是主程序).
        /// </summary>
        private static void PickEntry(PkgState st, List<string[]> startApps)
        {
            List<string[]> entries = ReadManifestEntries(st.InstallLocation);
            string savedTarget = st.TargetAumid;
            st.Aumid = null; st.ExePath = null; st.TargetAumid = null; st.TargetExe = null; st.TargetName = null;

            // 主程序: 开始菜单里登记的那个最准; 否则取第一个主应用
            string chosen = null;
            if (startApps != null)
            {
                foreach (string[] a in startApps)
                {
                    if (!a[0].StartsWith(st.Family + "!", StringComparison.Ordinal)) continue;
                    string id = a[0].Substring(st.Family.Length + 1);
                    foreach (string[] e in entries) if (e[0] == id) { chosen = id; break; }
                    if (chosen != null) break;
                }
            }
            if (chosen == null) foreach (string[] e in entries) if (e[2] == "1") { chosen = e[0]; break; }
            if (chosen == null && entries.Count > 0) chosen = entries[0][0];
            if (chosen != null)
            {
                st.Aumid = st.Family + "!" + chosen;
                foreach (string[] e in entries) if (e[0] == chosen) { st.ExePath = Path.Combine(st.InstallLocation, e[1]); break; }
            }

            // 出问题的入口 (应用更新后入口可能已不存在, 那就退回主程序)
            if (!string.IsNullOrEmpty(savedTarget) && savedTarget.StartsWith(st.Family + "!", StringComparison.Ordinal))
            {
                string tid = savedTarget.Substring(st.Family.Length + 1);
                foreach (string[] e in entries)
                {
                    if (e[0] != tid) continue;
                    st.TargetAumid = savedTarget;
                    st.TargetExe = Path.Combine(st.InstallLocation, e[1]);
                    st.TargetName = IsLiteralName(e[3]) ? e[3] : tid;
                    break;
                }
            }
        }

        private void ApplyInfo(PkgState st, PkgInfo info)
        {
            lock (gate)
            {
                st.InstallLocation = info.Location;
                st.FullName = info.FullName;
                PickEntry(st, null);
            }
        }

        // 观测: 「出问题的那个入口」对应的程序是否在运行. 精确到可执行文件 ——
        // 同一个包里主程序在跑, 并不代表辅助组件没坏 (反之亦然).
        private static bool ObservedRunning(PkgState st, List<string> paths)
        {
            if (string.IsNullOrEmpty(st.InstallLocation) || paths == null) return false;
            string target = st.TargetExe ?? st.ExePath;
            if (string.IsNullOrEmpty(target)) return Native.AnyUnder(st.InstallLocation, paths);
            string t = target.TrimEnd('\\');
            for (int i = 0; i < paths.Count; i++)
                if (string.Equals(paths[i], t, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string RegistryDisplayName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            try
            {
                using (RegistryKey k = Registry.ClassesRoot.OpenSubKey(
                    @"Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages\" + fullName))
                {
                    if (k == null) return null;
                    object v = k.GetValue("DisplayName");
                    string s = v == null ? null : v.ToString();
                    return IsLiteralName(s) ? s : null;
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// 一次性补全所有在册应用的安装位置 / 包全名 / 启动入口 / 友好名称; 已卸载的自动移出列表.
        /// </summary>
        internal void Hydrate()
        {
            List<PkgState> list;
            lock (gate) { list = states.Values.ToList(); }
            if (list.Count == 0) return;
            string[] fams = list.Select(x => x.Family).Distinct().ToArray();
            string script = "$fams = @('" + string.Join("','", fams) + "'); "
                + "Get-AppxPackage | Where-Object { $fams -contains $_.PackageFamilyName } | Sort-Object { [version]$_.Version } -Descending | ForEach-Object { 'PKG|' + $_.PackageFamilyName + '|' + $_.InstallLocation + '|' + $_.PackageFullName + '|' + $_.IsFramework }; "
                + "try { Get-StartApps -ErrorAction Stop | Where-Object { $fams -contains ($_.AppID -split '!')[0] } | ForEach-Object { 'APP|' + $_.AppID + '|' + $_.Name } } catch { }";
            List<string> lines = PsLines(script, 120);
            if (lines == null) return;

            Dictionary<string, string[]> pkgs = new Dictionary<string, string[]>();
            List<string[]> apps = new List<string[]>();
            foreach (string line in lines)
            {
                string[] f = line.Split('|');
                if (f.Length >= 5 && f[0] == "PKG")
                {
                    if (!pkgs.ContainsKey(f[1])) pkgs[f[1]] = new string[] { f[2], f[3], f[4] };
                }
                else if (f.Length >= 3 && f[0] == "APP")
                {
                    apps.Add(new string[] { f[1], string.Join("|", f.Skip(2).ToArray()) });
                }
            }

            List<string> gone = new List<string>();
            lock (gate)
            {
                foreach (PkgState st in list)
                {
                    if (busyFamily == st.Family) continue;
                    string[] p;
                    if (!pkgs.TryGetValue(st.Family, out p))
                    {
                        if (st.InstallLocation != null) gone.Add(st.DisplayName ?? PrettyName(st.Family));
                        states.Remove(st.Family); pending.Remove(st.Family); failTargets.Remove(st.Family);
                        continue;
                    }
                    if (string.Equals(p[2], "True", StringComparison.OrdinalIgnoreCase))
                    {
                        states.Remove(st.Family); pending.Remove(st.Family); failTargets.Remove(st.Family);
                        continue;
                    }
                    st.InstallLocation = p[0];
                    st.FullName = p[1];
                    PickEntry(st, apps);
                    string startName = null;
                    foreach (string[] a in apps)
                    {
                        if (!a[0].StartsWith(st.Family + "!", StringComparison.Ordinal)) continue;
                        if (startName == null) startName = a[1];
                        if (a[0] == st.Aumid) { startName = a[1]; break; }
                    }
                    st.DisplayName = startName ?? RegistryDisplayName(st.FullName) ?? PrettyName(st.Family);
                }
            }
            if (gone.Count > 0)
            {
                SaveState();
                foreach (string n in gone) WriteLog(LogLevel.Info, n + " 已不在本机, 移出监控列表");
            }
            FireStateChanged();
        }

        /// <summary>
        /// 观察哪些应用正在运行. 能跑起来就是健康的: 把「需要处理 / 等你确认 / 修复未成功」的状态归位,
        /// 修复级别也回到第 1 级 —— 这是旧版最大的缺陷 (级别只升不降) 的解药.
        /// </summary>
        private void Probe()
        {
            List<PkgState> list;
            string busy;
            lock (gate)
            {
                busy = busyFamily;
                list = states.Values.Where(s => !string.IsNullOrEmpty(s.InstallLocation) && s.Family != busy).ToList();
            }
            HashSet<string> set = new HashSet<string>();
            if (list.Count > 0)
            {
                List<string> paths = Native.AllImagePaths();
                foreach (PkgState s in list) if (ObservedRunning(s, paths)) set.Add(s.Family);
            }
            bool changed;
            List<string> recovered = new List<string>();
            lock (gate)
            {
                if (busy != null && runningSet.Contains(busy)) set.Add(busy);
                changed = !SetEquals(runningSet, set);
                runningSet = set;
                foreach (string fam in set)
                {
                    PkgState s;
                    if (!states.TryGetValue(fam, out s)) continue;
                    if (s.NextRung != 1 || s.ManualUntil != DateTime.MinValue || s.AskRung != 0
                        || s.LastResult == "manual" || s.LastResult == "failed" || s.LastResult == "ask" || s.LastResult == "unverified")
                    {
                        s.NextRung = 1; s.ManualUntil = DateTime.MinValue; s.NotifiedManual = false;
                        s.AskRung = 0; s.ManualCycles = 0; s.LastResult = "verified";
                        recovered.Add(fam);
                    }
                }
            }
            if (recovered.Count > 0)
            {
                SaveState();
                foreach (string fam in recovered) WriteLog(LogLevel.Ok, Display(fam) + " 正在运行, 状态已恢复为正常");
            }
            if (changed) FireStateChanged();
        }

        /// <summary>诊断: 把入口解析和进程观测的每一步打印出来.</summary>
        internal string Diagnose(string fam)
        {
            PkgState st = GetState(fam);
            List<string> paths = Native.AllImagePaths();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("loc=" + st.InstallLocation);
            sb.AppendLine("main exe=" + st.ExePath);
            sb.AppendLine("target aumid=" + st.TargetAumid);
            sb.AppendLine("target exe=" + st.TargetExe);
            string probe = "Agilebits";
            if (st.InstallLocation != null) probe = System.IO.Path.GetFileName(st.InstallLocation);
            foreach (string x in paths) if (x.IndexOf(probe, StringComparison.OrdinalIgnoreCase) >= 0) sb.AppendLine("  proc: " + x);
            sb.AppendLine("observed=" + ObservedRunning(st, paths) + "  anyUnder=" + Native.AnyUnder(st.InstallLocation, paths));
            return sb.ToString();
        }

        /// <summary>命令行测试用: 立即做一次进程探测.</summary>
        internal void ProbeOnce() { Probe(); }

        private static bool SetEquals(HashSet<string> a, HashSet<string> b)
        {
            if (a.Count != b.Count) return false;
            foreach (string x in a) if (!b.Contains(x)) return false;
            return true;
        }
    }
}
