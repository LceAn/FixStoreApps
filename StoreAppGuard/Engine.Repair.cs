using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace StoreAppGuard
{
    internal sealed partial class Engine
    {
        private enum VerifyResult { Success, Failed, Unknown }

        private static readonly Regex RxVersionToken = new Regex(@"^\d+(\.\d+)+[\w.\-]*$");

        private static string RungName(int rung)
        {
            switch (rung)
            {
                case 1: return "重新注册";
                case 2: return "重建应用数据 + 重新注册";
                default: return "重置应用";
            }
        }

        // 出问题的到底是谁: 主程序, 还是这个包里的某个辅助组件
        private static string What(PkgState st)
        {
            if (!string.IsNullOrEmpty(st.TargetAumid) && st.TargetAumid != st.Aumid)
                return Display(st) + " 的「" + st.TargetName + "」组件";
            return Display(st);
        }

        private static void Report(Action<string> progress, string text)
        {
            if (progress != null) { try { progress(text); } catch { } }
        }

        // ============================================================
        //  修复阶梯 (同一时间只跑一个修复)
        //    第 1 级 重新注册 -> 第 2 级 重建应用数据 -> 第 3 级 重置应用
        //    每一级做完都真的把应用拉起来验证:
        //      通过 -> 级别归 1, 结束
        //      不过 -> 立刻升级到下一级 (不再等 15 分钟冷却)
        //    三级都不过 -> 需要人工处理 (可选自动重装)
        // ============================================================

        /// <param name="bypassGuards">用户主动触发: 无视冷静期/冷却 (由调用方保证)</param>
        /// <param name="dataConsent">用户已同意重建/重置应用数据</param>
        private void RepairFamily(string fam, bool bypassGuards, bool dataConsent)
        {
            repairGate.Wait();
            try
            {
                lock (gate) { busyFamily = fam; busyText = "检查中"; }
                FireBusy();
                PkgState st = GetState(fam);

                PkgInfo info = QueryInfo(fam);
                if (info == null) { RemoveState(fam, "已不在本机"); return; }
                if (info.Framework) { RemoveState(fam, "是框架包, 不适用应用修复"); return; }
                ApplyInfo(st, info);

                // 能跑起来就是健康的
                if (ObservedRunning(st, Native.AllImagePaths())) { MarkHealthy(st, "当前正在运行"); return; }

                int rung = st.NextRung;
                if (rung < 1 || rung > 3) rung = 1;
                if (dataConsent && st.AskRung > 0) rung = st.AskRung;

                // 已经升到第 2/3 级的, 动数据之前先再确认一次它是不是真的还打不开:
                // 可能已经被别的原因修好了 (商店更新 / 旧版工具), 也可能上次只是验证超时的误判. 能打开就到此为止.
                if (rung >= 2)
                {
                    SetBusyText("确认现在能否启动");
                    if (VerifyLaunch(st) == VerifyResult.Success)
                    {
                        MarkHealthy(st, "现在已经能正常启动, 没有动它的数据");
                        return;
                    }
                }

                bool aborted = false;
                for (; rung <= 3; rung++)
                {
                    bool stop, askFirst;
                    lock (gate) { stop = stopping; askFirst = Settings.AskBeforeDataReset; }
                    if (stop) { aborted = true; break; }

                    // 第 2/3 级会重置应用数据 (可能需要重新登录): 默认先征得同意
                    if (rung >= 2 && askFirst && !dataConsent)
                    {
                        bool again;
                        lock (gate) { again = st.AskRung == rung; st.AskRung = rung; st.NextRung = rung; st.LastResult = "ask"; }
                        SaveState();
                        if (!again)      // 已经在等了就不再重复提醒
                        {
                            WriteLog(LogLevel.Warn, What(st) + " 重新注册后仍无法启动; 下一步需要重建/重置它的本机数据, 等你确认");
                            FireNotice("需要你确认: " + What(st),
                                "重新注册后仍然打不开。继续修复需要重建/重置该应用的本机数据 (旧数据会先备份), 请在主界面点「继续修复」。", "warn");
                        }
                        return;
                    }
                    if (rung >= 2 && ObservedRunning(st, Native.AllImagePaths())) { MarkHealthy(st, "修复后已经能正常运行"); return; }

                    SetBusyText(rung == 1 ? "重新注册中" : rung == 2 ? "重建应用数据中" : "重置应用中");
                    WriteLog(LogLevel.Info, "修复 " + What(st) + " · 第 " + rung + " 级: " + RungName(rung));
                    bool ok = DoRung(st, rung);
                    lock (gate)
                    {
                        st.LastRepair = DateTime.Now; st.LastRung = rung; st.AskRung = 0;
                        st.NextRung = Math.Min(3, rung + 1);
                    }
                    if (!ok)
                    {
                        lock (gate) { st.LastResult = "failed"; }
                        SaveState();
                        WriteLog(LogLevel.Error, What(st) + " 第 " + rung + " 级修复未能执行, 换下一种方式");
                        continue;
                    }
                    AddStat(true, false);

                    SetBusyText("验证能否启动");
                    VerifyResult v = VerifyLaunch(st);
                    if (v == VerifyResult.Success)
                    {
                        lock (gate)
                        {
                            st.NextRung = 1; st.LastResult = "verified";
                            st.ManualUntil = DateTime.MinValue; st.NotifiedManual = false; st.ManualCycles = 0;
                        }
                        SaveState();
                        AddStat(false, true);
                        WriteLog(LogLevel.Ok, What(st) + " 第 " + rung + " 级修复成功, 已验证能正常启动");
                        FireNotice("已修复并打开: " + What(st), "第 " + rung + " 级修复 (" + RungName(rung) + ") 成功, 应用已为你打开。", "ok");
                        return;
                    }
                    if (v == VerifyResult.Unknown)
                    {
                        lock (gate) { st.LastResult = "unverified"; }
                        SaveState();
                        FireNotice("已修复: " + What(st), "已执行第 " + rung + " 级修复 (" + RungName(rung) + ")。若仍然打不开, 会自动换用更强的方式。", "info");
                        return;
                    }
                    WriteLog(LogLevel.Warn, What(st) + " 第 " + rung + " 级修复后仍然无法启动" + (rung < 3 ? ", 升级到第 " + (rung + 1) + " 级" : ""));
                }
                if (aborted) return;

                // 三种方式都无效 -> 交给用户; 连续失败的轮次越多, 冷静期越长
                int hours;
                lock (gate)
                {
                    st.ManualCycles++;
                    hours = Math.Min(24 * 7, ManualHours * st.ManualCycles);
                    st.ManualUntil = DateTime.Now.AddHours(hours);
                    st.NotifiedManual = true; st.LastResult = "manual"; st.NextRung = 3; st.AskRung = 0;
                }
                SaveState();
                WriteLog(LogLevel.Error, What(st) + " 三种自动修复方式都未能让它启动, 需要重装 (" + hours + " 小时后再自动尝试)");

                bool auto;
                lock (gate) { auto = Settings.AutoReinstall; }
                if (auto && !IsPaused)
                {
                    StoreRef sr = ResolveSource(fam);
                    if (sr != null)
                    {
                        ReinstallResult rr = ReinstallLocked(st, sr, null, true);
                        if (rr.Ok || rr.RemovedButNotReinstalled) return;
                    }
                }
                FireNotice("需要你处理: " + What(st), "自动修复三次都未能让它启动。请在主界面点「一键重装」。", "warn");
            }
            catch (Exception ex) { WriteLog(LogLevel.Error, "修复 " + Display(fam) + " 时异常: " + ex.Message); }
            finally
            {
                lock (gate) { busyFamily = null; busyText = null; }
                FireBusy(); FireStateChanged();
                repairGate.Release();
            }
        }

        private void MarkHealthy(PkgState st, string why)
        {
            bool wasTroubled;
            lock (gate)
            {
                wasTroubled = st.NextRung != 1 || st.ManualUntil != DateTime.MinValue || st.AskRung != 0
                    || st.LastResult == "manual" || st.LastResult == "failed" || st.LastResult == "ask";
                st.NextRung = 1; st.ManualUntil = DateTime.MinValue; st.NotifiedManual = false;
                st.AskRung = 0; st.ManualCycles = 0; st.LastResult = "verified";
            }
            SaveState();
            WriteLog(LogLevel.Ok, Display(st) + " " + why + ", 视为正常" + (wasTroubled ? " (状态已恢复)" : ""));
        }

        /// <returns>true = 该级操作已执行 (不代表修好了, 要靠随后的启动验证)</returns>
        private bool DoRung(PkgState st, int rung)
        {
            if (rung == 1)
            {
                return "REGISTER-OK" == PsText(PsRegister(st.Family), 180);
            }
            if (rung == 2)
            {
                string bak = BackupDataDir(st.Family);
                if (bak != null) WriteLog(LogLevel.Info, "    旧数据目录已备份: " + Path.GetFileName(bak));
                return "REGISTER-OK" == PsText(PsRegister(st.Family), 180);
            }
            string bak3 = BackupDataDir(st.Family);
            if (bak3 != null) WriteLog(LogLevel.Info, "    旧数据目录已备份: " + Path.GetFileName(bak3));
            string r = PsText(PsReset(st.Family), 300);
            if (r == "RESET-UNAVAILABLE") WriteLog(LogLevel.Warn, "    此系统不支持 Reset-AppxPackage");
            return "RESET-OK" == r;
        }

        /// <summary>
        /// 像系统那样拉起「实际出问题的那个入口」. ActivateApplication 同步返回 HRESULT:
        /// 0 表示系统确实把进程/容器创建出来了, 非 0 就是失败码 —— 这是可靠的「到底能不能启动」探针.
        /// 主程序验证成功时窗口会留在屏幕上 (用户本来就是要打开它); 辅助组件则可能启动后自行退出, 同样算成功.
        /// </summary>
        private VerifyResult VerifyLaunch(PkgState st)
        {
            bool verify;
            lock (gate) { verify = Settings.VerifyLaunch; }
            if (!verify) return VerifyResult.Unknown;
            string aumid = st.TargetAumid ?? st.Aumid;
            if (string.IsNullOrEmpty(aumid))
            {
                WriteLog(LogLevel.Info, "找不到 " + Display(st) + " 的启动入口, 跳过启动验证");
                return VerifyResult.Unknown;
            }
            Native.LaunchResult r = Native.ActivateApp(aumid, 20000);
            if (r.TimedOut) { WriteLog(LogLevel.Warn, What(st) + " 启动验证超时"); return VerifyResult.Unknown; }
            if (r.Hr != 0)
            {
                WriteLog(LogLevel.Warn, What(st) + " 启动验证未通过 (0x" + r.Hr.ToString("X8")
                    + (string.IsNullOrEmpty(r.Error) ? "" : ", " + r.Error) + ")");
                return VerifyResult.Failed;
            }
            return VerifyResult.Success;
        }

        // ---------------- app data backup ----------------

        private string BackupDataDir(string fam)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", fam);
                if (!Directory.Exists(dir)) return null;
                string bak = dir + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                for (int i = 1; Directory.Exists(bak) && i < 60; i++) bak = dir + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + i;
                Directory.Move(dir, bak);
                return bak;
            }
            catch (Exception ex)
            {
                WriteLog(LogLevel.Warn, "    备份应用数据目录失败: " + ex.Message);
                return null;
            }
        }

        private static void RestoreDataDir(string backup)
        {
            try
            {
                int cut = backup.IndexOf(".bak-", StringComparison.Ordinal);
                if (cut <= 0) return;
                string original = backup.Substring(0, cut);
                if (!Directory.Exists(original)) Directory.Move(backup, original);
            }
            catch { }
        }

        // ---------------- PowerShell snippets ----------------

        private static string PsRegister(string fam)
        {
            return "$ErrorActionPreference = 'Stop'; "
                 + "$p = Get-AppxPackage | Where-Object { $_.PackageFamilyName -eq '" + Q(fam) + "' } | Select-Object -First 1; "
                 + "if (-not $p) { 'NOTINSTALLED' } "
                 + "else { $m1 = Join-Path $p.InstallLocation 'AppXManifest.xml'; "
                 + "$m2 = Join-Path $p.InstallLocation 'AppxMetadata\\AppxBundleManifest.xml'; "
                 + "try { "
                 + "if (Test-Path $m1) { Add-AppxPackage -DisableDevelopmentMode -Register $m1; 'REGISTER-OK' } "
                 + "elseif (Test-Path $m2) { Add-AppxPackage -DisableDevelopmentMode -Register $m2; 'REGISTER-OK' } "
                 + "else { 'NOMANIFEST' } } "
                 + "catch { 'PSERROR: ' + ($_.Exception.Message -replace '\\r?\\n', ' ') } }";
        }

        private static string PsReset(string fam)
        {
            return "$p = Get-AppxPackage | Where-Object { $_.PackageFamilyName -eq '" + Q(fam) + "' } | Select-Object -First 1; "
                 + "if (-not $p) { 'NOTINSTALLED' } "
                 + "elseif (-not (Get-Command Reset-AppxPackage -ErrorAction SilentlyContinue)) { 'RESET-UNAVAILABLE' } "
                 + "else { try { Reset-AppxPackage -Package $p -ErrorAction Stop; 'RESET-OK' } "
                 + "catch { 'PSERROR: ' + ($_.Exception.Message -replace '\\r?\\n', ' ') } }";
        }

        private static string PsRemove(string fullName)
        {
            return "$ErrorActionPreference = 'Stop'; "
                 + "$p = Get-AppxPackage | Where-Object { $_.PackageFullName -eq '" + Q(fullName) + "' } | Select-Object -First 1; "
                 + "if (-not $p) { 'REMOVE-OK' } "
                 + "else { try { Remove-AppxPackage -Package $p -ErrorAction Stop; 'REMOVE-OK' } "
                 + "catch { 'PSERROR: ' + ($_.Exception.Message -replace '\\r?\\n', ' ') } }";
        }

        // ============================================================
        //  重装: 卸载 + 从 winget / 微软商店重新安装
        // ============================================================

        private string RunWinget(string args, int timeoutSec, out bool timedOut)
        {
            timedOut = false;
            try
            {
                string wg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Microsoft\WindowsApps\winget.exe");
                if (!File.Exists(wg)) { WriteLog(LogLevel.Warn, "找不到 winget"); return null; }
                ProcessStartInfo psi = new ProcessStartInfo(wg, args);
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
                        timedOut = true;
                    }
                    else p.WaitForExit();
                    lock (sync) { return so.ToString(); }
                }
            }
            catch (Exception ex) { WriteLog(LogLevel.Warn, "winget 运行失败: " + ex.Message); return null; }
        }

        private static string Norm(string s)
        {
            if (s == null) return "";
            StringBuilder sb = new StringBuilder();
            foreach (char c in s.ToLowerInvariant()) if (char.IsLetterOrDigit(c)) sb.Append(c);
            return sb.ToString();
        }

        /// <summary>
        /// 把一个包映射到可重装的 winget 条目 (来源 winget 或 msstore). 没有把握就返回 null, 绝不猜.
        /// winget list 在某些机器上要跑几十秒, 只在用户要重装时调用, 结果缓存 30 分钟.
        /// </summary>
        internal StoreRef ResolveSource(string fam)
        {
            string fullName, disp;
            lock (gate)
            {
                KeyValuePair<DateTime, StoreRef> cached;
                if (sourceCache.TryGetValue(fam, out cached) && (DateTime.Now - cached.Key).TotalMinutes < 30) return cached.Value;
                PkgState st;
                fullName = null; disp = null;
                if (states.TryGetValue(fam, out st)) { fullName = st.FullName; disp = st.DisplayName ?? PrettyName(fam); }
            }
            if (string.IsNullOrEmpty(fullName)) return null;
            string pkgName = fam.Split('_')[0];
            Match vm = Regex.Match(fullName, @"_(\d+(?:\.\d+)*)_(?:x64|arm64|x86|neutral)__");
            string ver = vm.Success ? vm.Groups[1].Value : null;

            bool timedOut;
            string output = RunWinget("list --accept-source-agreements --disable-interactivity", 180, out timedOut);
            if (string.IsNullOrEmpty(output)) return null;

            StoreRef best = null, second = null;
            int bestScore = 0, secondScore = 0;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (raw.IndexOf("---", StringComparison.Ordinal) >= 0) continue;
                List<string> toks = raw.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                if (toks.Count < 4) continue;
                string source = toks[toks.Count - 1];
                if (source != "winget" && source != "msstore") continue;

                // 从右往左跳过版本列 (可能多一列「可用」, 可能以 < 开头), 再往前就是 ID
                int i = toks.Count - 2;
                bool sawVersion = false, verMatch = false;
                while (i >= 1)
                {
                    string t = toks[i];
                    string cleaned = t.TrimStart('<', '>', '=');
                    if (RxVersionToken.IsMatch(cleaned))
                    {
                        sawVersion = true;
                        if (ver != null && cleaned == ver) verMatch = true;
                        i--;
                        continue;
                    }
                    if (t == "<" || t == ">" || t == "=" || (sawVersion && (t == "Unknown" || t.StartsWith("<", StringComparison.Ordinal) || t.StartsWith(">", StringComparison.Ordinal))))
                    {
                        i--;
                        continue;
                    }
                    break;
                }
                if (i < 1 || !sawVersion) continue;
                string id = toks[i];
                string name = string.Join(" ", toks.Take(i).ToArray());

                int score = 0;
                string last = pkgName.IndexOf('.') >= 0 ? pkgName.Substring(pkgName.LastIndexOf('.') + 1) : pkgName;
                if (string.Equals(id, pkgName, StringComparison.OrdinalIgnoreCase)) score += 5;
                if (Norm(name).Length > 0 && (Norm(name) == Norm(disp) || Norm(name) == Norm(PrettyName(fam)))) score += 4;
                if (Norm(name).Length > 0 && (Norm(name) == Norm(pkgName) || Norm(name) == Norm(last))) score += 3;
                if (verMatch) score += 2;

                StoreRef sr = new StoreRef { Id = id, Source = source, Name = name };
                if (score >= bestScore) { second = best; secondScore = bestScore; best = sr; bestScore = score; }
                else if (score > secondScore) { second = sr; secondScore = score; }
            }
            if (best == null || bestScore < 4) return null;
            if (second != null && second.Id != best.Id && secondScore >= bestScore) return null;   // 有歧义, 不猜

            lock (gate) { sourceCache[fam] = new KeyValuePair<DateTime, StoreRef>(DateTime.Now, best); }
            return best;
        }

        /// <summary>用户确认后的重装. <paramref name="source"/> 来自 ResolveSource.</summary>
        internal ReinstallResult Reinstall(string fam, StoreRef source, Action<string> progress)
        {
            PkgState st = GetState(fam);
            repairGate.Wait();
            try
            {
                lock (gate) { busyFamily = fam; busyText = "重装中"; }
                FireBusy();
                return ReinstallLocked(st, source, progress, false);
            }
            finally
            {
                lock (gate) { busyFamily = null; busyText = null; }
                FireBusy(); FireStateChanged();
                repairGate.Release();
            }
        }

        // 调用方必须已持有 repairGate 并设置了 busy
        private ReinstallResult ReinstallLocked(PkgState st, StoreRef sr, Action<string> progress, bool automatic)
        {
            ReinstallResult res = new ReinstallResult();
            res.Source = sr;
            string name = Display(st);
            string backup = null;
            try
            {
                PkgInfo info = QueryInfo(st.Family);
                if (info == null) { res.Message = "找不到该应用的安装信息"; return res; }
                ApplyInfo(st, info);

                Report(progress, "正在备份本机数据…");
                SetBusyText("备份应用数据中");
                backup = BackupDataDir(st.Family);

                Report(progress, "正在卸载旧版本…");
                SetBusyText("卸载旧版本中");
                string r = PsText(PsRemove(info.FullName), 120);
                if (r != "REMOVE-OK")
                {
                    if (backup != null) RestoreDataDir(backup);
                    res.Message = "卸载没有成功, 未做任何更改 (" + r + ")";
                    WriteLog(LogLevel.Error, name + " 卸载失败: " + r + " (已恢复原状)");
                    return res;
                }
                res.BackupDir = backup;
                string from = sr.Source == "msstore" ? "微软商店" : "winget";
                WriteLog(LogLevel.Info, name + " 旧版本已卸载, 正在从 " + from + " 重新安装 (" + sr.Id + ")");

                bool installed = false;
                for (int attempt = 1; attempt <= 2 && !installed; attempt++)
                {
                    Report(progress, "正在重新安装 " + sr.Name + " (可能需要几分钟)…");
                    SetBusyText("重新安装中");
                    bool timedOut;
                    RunWinget("install --id " + sr.Id + " --source " + sr.Source
                        + " --accept-package-agreements --accept-source-agreements --disable-interactivity", 600, out timedOut);
                    if (timedOut) WriteLog(LogLevel.Warn, "安装器无响应, 已终止" + (attempt == 1 ? ", 重试一次" : ""));
                    installed = QueryInfo(st.Family) != null;
                }
                if (!installed)
                {
                    res.RemovedButNotReinstalled = true;
                    res.Message = "旧版本已卸载, 但重新安装没有成功";
                    WriteLog(LogLevel.Error, name + " 已卸载但重新安装失败, 请手动安装" + (backup != null ? " (旧数据备份: " + backup + ")" : ""));
                    FireNotice("重装未完成: " + name, "旧版本已卸载, 但重新安装没有成功。请打开微软商店手动安装。", "error");
                    return res;
                }

                PkgInfo fresh = QueryInfo(st.Family);
                if (fresh != null) ApplyInfo(st, fresh);
                SetBusyText("验证能否启动");
                VerifyResult v = VerifyLaunch(st);
                lock (gate)
                {
                    st.NextRung = 1; st.LastRung = 4; st.LastRepair = DateTime.Now;
                    st.ManualUntil = DateTime.MinValue; st.NotifiedManual = false; st.AskRung = 0; st.ManualCycles = 0;
                    st.LastResult = v == VerifyResult.Success ? "verified" : v == VerifyResult.Failed ? "failed" : "unverified";
                }
                SaveState();
                AddStat(true, v == VerifyResult.Success);
                res.Ok = true;
                res.Message = v == VerifyResult.Success ? "重装完成, 已验证能正常启动"
                    : v == VerifyResult.Failed ? "重装完成, 但仍然无法启动" : "重装完成";
                WriteLog(v == VerifyResult.Failed ? LogLevel.Warn : LogLevel.Ok, name + " " + res.Message);
                FireNotice((v == VerifyResult.Success ? "已重装并打开: " : "已重装: ") + name,
                    res.Message + (backup != null ? "。旧数据已备份, 需要时可手动找回" : ""), v == VerifyResult.Failed ? "warn" : "ok");
                return res;
            }
            catch (Exception ex)
            {
                res.Message = "重装时出错: " + ex.Message;
                WriteLog(LogLevel.Error, name + " " + res.Message + (backup != null ? " (旧数据备份: " + backup + ")" : ""));
                return res;
            }
        }
    }
}
