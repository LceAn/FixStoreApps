using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace StoreAppGuard
{
    internal sealed class EnvItem
    {
        internal string Key, Title, Why, Status;
        internal bool Ok, NeedsAdmin;
    }

    internal sealed partial class Engine
    {
        // ============================================================
        //  系统环境检查
        //  三个曾经把商店应用弄坏的系统设置. 这里只检查, 改不改由用户决定.
        // ============================================================

        private static object ReadValue(RegistryKey root, string path, string name)
        {
            try { using (RegistryKey k = root.OpenSubKey(path)) return k == null ? null : k.GetValue(name); }
            catch { return null; }
        }

        private static bool IsInt(object v, int want)
        {
            return v is int && (int)v == want;
        }

        internal List<EnvItem> CheckEnv()
        {
            List<EnvItem> l = new List<EnvItem>();
            try
            {
                object ad = ReadValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\WindowsStore", "AutoDownload");
                bool adOk = IsInt(ad, 2);
                l.Add(new EnvItem
                {
                    Key = "storeupdate", Title = "商店自动更新已禁用",
                    Why = "商店后台更新曾反复把应用弄坏。禁用后应用不会再被悄悄更新 (代价: 需要时得自己去商店手动更新)。",
                    Ok = adOk, NeedsAdmin = true, Status = adOk ? "策略已生效" : "策略未生效"
                });

                object ss = ReadValue(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01");
                bool ssOk = !IsInt(ss, 1);
                l.Add(new EnvItem
                {
                    Key = "storagesense", Title = "存储感知 (自动清理) 已关闭",
                    Why = "自动清理曾经疑似清坏应用数据。关闭后不会再动应用的数据目录。",
                    Ok = ssOk, NeedsAdmin = false, Status = ssOk ? "已关闭" : "已开启"
                });

                object fs = ReadValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled");
                bool fsOk = !IsInt(fs, 1);
                l.Add(new EnvItem
                {
                    Key = "faststartup", Title = "快速启动已关闭",
                    Why = "快速启动开着时, 关机不会留下干净状态, 重启后应用更容易出问题。关闭后下次关机生效。",
                    Ok = fsOk, NeedsAdmin = true, Status = fsOk ? "已关闭" : "已开启"
                });
            }
            catch (Exception ex) { WriteLog(LogLevel.Warn, "环境检查失败: " + ex.Message); }
            return l;
        }

        /// <summary>修改一项系统设置. 返回 null 表示成功, 否则是失败原因.</summary>
        internal string FixEnv(string key)
        {
            try
            {
                if (key == "storagesense")
                {
                    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy"))
                        k.SetValue("01", 0, RegistryValueKind.DWord);
                    return null;
                }
                if (key == "storeupdate")
                    return Elevate("reg.exe", "add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\WindowsStore\" /v AutoDownload /t REG_DWORD /d 2 /f");
                if (key == "faststartup")
                    return Elevate("reg.exe", "add \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Power\" /v HiberbootEnabled /t REG_DWORD /d 0 /f");
                return "未知的检查项";
            }
            catch (Exception ex) { return ex.Message; }
        }

        // 需要管理员权限的修改: 弹出 UAC 让用户确认, 等它结束
        private static string Elevate(string exe, string args)
        {
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = true, Verb = "runas", CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (p == null) return "没有拿到管理员权限";
                    if (!p.WaitForExit(180000)) return "等待管理员确认超时";
                    return p.ExitCode == 0 ? null : "命令没有成功 (代码 " + p.ExitCode + ")";
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return ex.NativeErrorCode == 1223 ? "你取消了管理员确认" : ex.Message;
            }
        }

        // ============================================================
        //  全部重新注册 (原来的「重置商店索引」命令)
        // ============================================================

        /// <summary>
        /// 把当前用户的全部商店应用从磁盘清单重新注册一遍. 不改动应用数据.
        /// 正在运行的应用会被跳过 (它们的文件被占用, 重新注册一定失败).
        /// 返回 [尝试的, 成功, 失败, 跳过]; 没能执行时返回 null.
        /// </summary>
        /// <param name="progress">进度文字回调</param>
        /// <param name="max">最多处理多少个 (0 = 全部)</param>
        internal int[] RegisterAll(Action<string> progress, int max)
        {
            repairGate.Wait();
            try
            {
                WriteLog(LogLevel.Info, "开始重新注册全部商店应用 (不改动应用数据)");
                string script =
                    "$procs = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path } | ForEach-Object { $_.Path }); "
                    + "$all = @(Get-AppxPackage | Where-Object { -not $_.IsFramework -and -not $_.IsResourcePackage -and $_.InstallLocation -and (Test-Path (Join-Path $_.InstallLocation 'AppxManifest.xml')) }); "
                    + (max > 0 ? "$all = @($all | Select-Object -First " + max + "); " : "")
                    // 正在运行的应用跳过. 用普通 foreach 而不是 Where-Object 的脚本块: 脚本块里改不到外层变量
                    + "$keep = @(); $skip = 0; $run = @(); "
                    + "foreach ($p in $all) { $loc = $p.InstallLocation + '\\'; $busy = $false; "
                    + "foreach ($x in $procs) { if ($x.StartsWith($loc, [StringComparison]::OrdinalIgnoreCase)) { $busy = $true; break } }; "
                    + "if ($busy) { $skip++; $run += $p.Name } else { $keep += $p } }; $all = $keep; "
                    + "$i = 0; $ok = 0; $fail = 0; $bad = @(); "
                    + "foreach ($p in $all) { $i++; "
                    + "try { Add-AppxPackage -DisableDevelopmentMode -Register (Join-Path $p.InstallLocation 'AppxManifest.xml') -ErrorAction Stop; $ok++ } "
                    + "catch { $fail++; $bad += $p.Name } "
                    + "if (($i % 4) -eq 0 -or $i -eq $all.Count) { 'P ' + $i + ' ' + $all.Count + ' ' + $ok + ' ' + $fail } }; "
                    + "'R ' + $i + ' ' + $ok + ' ' + $fail + ' ' + $skip; "
                    + "if ($bad.Count -gt 0) { 'F ' + (($bad | Select-Object -Unique) -join ', ') }; "
                    + "if ($run.Count -gt 0) { 'K ' + (($run | Select-Object -Unique) -join ', ') }";
                List<string> lines = PsStream(script, 1800, delegate(string line)
                {
                    if (!line.StartsWith("P ", StringComparison.Ordinal)) return;
                    string[] f = line.Split(' ');
                    if (f.Length == 6)      // P 当前 总数 成功 失败
                        Report(progress, "正在重新注册 " + f[1] + " / " + f[2] + (f[5] != "0" ? "  (失败 " + f[5] + ")" : ""));
                });
                if (lines == null) return null;

                int[] result = new int[4];
                string bad = null, skipped = null;
                foreach (string line in lines)
                {
                    if (line.StartsWith("R ", StringComparison.Ordinal))
                    {
                        string[] f = line.Split(' ');      // R 尝试 成功 失败 跳过
                        if (f.Length == 5) for (int i = 0; i < 4; i++) int.TryParse(f[i + 1], out result[i]);
                    }
                    else if (line.StartsWith("F ", StringComparison.Ordinal)) bad = line.Substring(2);
                    else if (line.StartsWith("K ", StringComparison.Ordinal)) skipped = line.Substring(2);
                }
                if (result[0] == 0 && result[3] == 0) WriteLog(LogLevel.Warn, "没有找到可重新注册的商店应用");
                else if (result[0] == 0)
                    WriteLog(LogLevel.Ok, "全部重新注册: " + result[3] + " 个应用都在运行, 已跳过, 没有做任何改动");
                else
                {
                    WriteLog(LogLevel.Ok, "全部重新注册完成: 尝试 " + result[0] + " 个, 成功 " + result[1] + " 个, 失败 " + result[2] + " 个"
                        + (result[3] > 0 ? ", 跳过 " + result[3] + " 个正在运行的" : ""));
                    if (!string.IsNullOrEmpty(bad))
                        WriteLog(LogLevel.Warn, "注册失败的 (多半是系统组件, 不用管): " + bad);
                    if (!string.IsNullOrEmpty(skipped))
                        WriteLog(LogLevel.Info, "因正在运行而跳过的: " + skipped);
                }
                Guarded(Hydrate);
                return result;
            }
            catch (Exception ex)
            {
                WriteLog(LogLevel.Error, "全部重新注册失败: " + ex.Message);
                return null;
            }
            finally { repairGate.Release(); }
        }
    }
}
