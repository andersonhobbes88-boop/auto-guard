// 自启守护 AutoGuard — 把任意命令变成 Windows 开机自启的后台服务
// Copyright (C) 2026 AutoGuard contributors
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PiAgent
{
    public static class Installer
    {
        public const string AppName = "PiAgent";
        public const string TaskName = "PiAgentTray";
        public const string Version = "1.1.0";
        public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PiAgent";

        public static string InstallDir
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", AppName);
            }
        }

        public static string SelfExe
        {
            get { return Assembly.GetExecutingAssembly().Location; }
        }

        public static string InstalledExe { get { return Path.Combine(InstallDir, "PiAgentTray.exe"); } }

        public static string StartMenuDir
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Windows\Start Menu\Programs", AppName);
            }
        }

        public static string DesktopLink
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"); }
        }

        public static bool TaskExists
        {
            get
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/query /tn \"" + TaskName + "\"");
                    psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    Process p = Process.Start(psi);
                    p.WaitForExit(6000);
                    return p.ExitCode == 0;
                }
                catch { return false; }
            }
        }

        /// <summary>程序应该读写哪个 config.json：已安装用安装目录，否则用 exe 同目录。</summary>
        public static string ResolveConfigPath()
        {
            string besideExe = Path.Combine(Path.GetDirectoryName(SelfExe), "config.json");
            bool installedCopy = SelfExe.Equals(InstalledExe, StringComparison.OrdinalIgnoreCase);
            if (installedCopy) return besideExe;
            if (File.Exists(besideExe)) return besideExe;

            string installed = Path.Combine(InstallDir, "config.json");
            if (File.Exists(installed)) return installed;
            return besideExe;
        }

        // ───────────────────────────────────── 安装
        public static string Install(bool desktopShortcut, bool startNow)
        {
            StringBuilder log = new StringBuilder();
            try
            {
                Directory.CreateDirectory(InstallDir);
                log.AppendLine("安装目录: " + InstallDir);

                if (!SelfExe.Equals(InstalledExe, StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(SelfExe, InstalledExe, true);
                    log.AppendLine("已复制主程序");
                }

                string srcCfg = Path.Combine(Path.GetDirectoryName(SelfExe), "config.json");
                string dstCfg = Path.Combine(InstallDir, "config.json");
                if (!File.Exists(dstCfg) && File.Exists(srcCfg))
                {
                    File.Copy(srcCfg, dstCfg, true);
                    log.AppendLine("已复制配置文件");
                }
                if (!File.Exists(dstCfg))
                {
                    new Config { FilePath = dstCfg }.Save();
                    log.AppendLine("已生成默认配置文件");
                }

                string readme = Path.Combine(Path.GetDirectoryName(SelfExe), "README.md");
                if (File.Exists(readme)) File.Copy(readme, Path.Combine(InstallDir, "README.md"), true);

                // v1.1：把包里的 services.d/*.json 和模板文档一并部署（不覆盖已有文件，避免升级时冲掉用户服务）
                CopyServiceDir(Path.GetDirectoryName(SelfExe), InstallDir, log);
                string tpl = Path.Combine(Path.GetDirectoryName(SelfExe), "服务模板.md");
                if (File.Exists(tpl)) File.Copy(tpl, Path.Combine(InstallDir, "服务模板.md"), true);

                CreateTask(log);
                CreateShortcuts(desktopShortcut, log);
                WriteUninstallEntry(log);

                if (startNow)
                {
                    ProcessStartInfo psi = new ProcessStartInfo(InstalledExe, "--tray");
                    psi.UseShellExecute = false;
                    psi.WorkingDirectory = InstallDir;
                    Process.Start(psi);
                    log.AppendLine("已启动托盘程序");
                }
                log.AppendLine();
                log.AppendLine("安装完成。开机登录后会延迟 30 秒自动在托盘运行。");
                return log.ToString();
            }
            catch (Exception ex)
            {
                log.AppendLine("安装失败: " + ex.Message);
                return log.ToString();
            }
        }

        /// <summary>把包里的 services.d/*.json 复制到安装目录（已存在的同名文件不覆盖）。</summary>
        static void CopyServiceDir(string srcRoot, string dstRoot, StringBuilder log)
        {
            try
            {
                string srcDir = Path.Combine(srcRoot, "services.d");
                if (!Directory.Exists(srcDir)) return;
                string dstDir = Path.Combine(dstRoot, "services.d");
                Directory.CreateDirectory(dstDir);
                foreach (string f in Directory.GetFiles(srcDir, "*.json"))
                {
                    string dst = Path.Combine(dstDir, Path.GetFileName(f));
                    if (File.Exists(dst)) continue;
                    File.Copy(f, dst, false);
                    log.AppendLine("已添加服务模板: " + Path.GetFileName(f));
                }
            }
            catch (Exception ex) { log.AppendLine("services.d 复制失败: " + ex.Message); }
        }

        public static void CreateTask(StringBuilder log)
        {
            string xml = TaskXml();
            string tmp = Path.Combine(Path.GetTempPath(), "piagent-task.xml");
            File.WriteAllText(tmp, xml, Encoding.Unicode);

            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/create /tn \"" + TaskName + "\" /xml \"" + tmp + "\" /f");
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            Process p = Process.Start(psi);
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            try { File.Delete(tmp); } catch { }

            if (p.ExitCode == 0) log.AppendLine("已注册开机自启任务（登录后延迟 30 秒）");
            else log.AppendLine("注册任务失败: " + err.Trim());
        }

        static string TaskXml()
        {
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n");
            sb.Append("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n");
            sb.Append("  <RegistrationInfo>\r\n");
            sb.Append("    <Description>PiAgent 托盘守护：开机自动启动后台服务，托盘统一管理</Description>\r\n");
            sb.Append("  </RegistrationInfo>\r\n");
            sb.Append("  <Triggers>\r\n");
            sb.Append("    <LogonTrigger>\r\n      <Enabled>true</Enabled>\r\n");
            sb.Append("      <UserId>").Append(XmlEsc(user)).Append("</UserId>\r\n");
            sb.Append("      <Delay>PT30S</Delay>\r\n    </LogonTrigger>\r\n  </Triggers>\r\n");
            sb.Append("  <Principals>\r\n    <Principal id=\"Author\">\r\n");
            sb.Append("      <UserId>").Append(XmlEsc(user)).Append("</UserId>\r\n");
            sb.Append("      <LogonType>InteractiveToken</LogonType>\r\n");
            sb.Append("      <RunLevel>LeastPrivilege</RunLevel>\r\n    </Principal>\r\n  </Principals>\r\n");
            sb.Append("  <Settings>\r\n");
            sb.Append("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n");
            sb.Append("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n");
            sb.Append("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n");
            sb.Append("    <AllowHardTerminate>true</AllowHardTerminate>\r\n");
            sb.Append("    <StartWhenAvailable>true</StartWhenAvailable>\r\n");
            sb.Append("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n");
            sb.Append("    <IdleSettings>\r\n      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n      <RestartOnIdle>false</RestartOnIdle>\r\n    </IdleSettings>\r\n");
            sb.Append("    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n");
            sb.Append("    <Enabled>true</Enabled>\r\n");
            sb.Append("    <Hidden>false</Hidden>\r\n");
            sb.Append("    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n");
            sb.Append("    <WakeToRun>false</WakeToRun>\r\n");
            sb.Append("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n");
            sb.Append("    <Priority>7</Priority>\r\n  </Settings>\r\n");
            sb.Append("  <Actions Context=\"Author\">\r\n    <Exec>\r\n");
            sb.Append("      <Command>").Append(XmlEsc(InstalledExe)).Append("</Command>\r\n");
            sb.Append("      <Arguments>--tray</Arguments>\r\n");
            sb.Append("      <WorkingDirectory>").Append(XmlEsc(InstallDir)).Append("</WorkingDirectory>\r\n");
            sb.Append("    </Exec>\r\n  </Actions>\r\n</Task>\r\n");
            return sb.ToString();
        }

        static void CreateShortcuts(bool desktop, StringBuilder log)
        {
            try
            {
                Directory.CreateDirectory(StartMenuDir);
                MakeShortcut(Path.Combine(StartMenuDir, AppName + ".lnk"));
                log.AppendLine("已创建开始菜单快捷方式");
                if (desktop)
                {
                    MakeShortcut(DesktopLink);
                    log.AppendLine("已创建桌面快捷方式");
                }
            }
            catch (Exception ex) { log.AppendLine("创建快捷方式失败: " + ex.Message); }
        }

        static void MakeShortcut(string lnkPath)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object sh = Activator.CreateInstance(t);
            object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });
            Type sct = sc.GetType();
            sct.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { InstalledExe });
            sct.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { "" });
            sct.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { InstallDir });
            sct.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { InstalledExe + ",0" });
            sct.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "PiAgent 后台服务托盘管理" });
            sct.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
        }

        static void WriteUninstallEntry(StringBuilder log)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstallKey))
                {
                    k.SetValue("DisplayName", "PiAgent 托盘服务");
                    k.SetValue("DisplayVersion", Version);
                    k.SetValue("Publisher", "PiAgent");
                    k.SetValue("InstallLocation", InstallDir);
                    k.SetValue("DisplayIcon", InstalledExe + ",0");
                    k.SetValue("UninstallString", "\"" + InstalledExe + "\" --uninstall");
                    k.SetValue("QuietUninstallString", "\"" + InstalledExe + "\" --uninstall --yes");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", 512, RegistryValueKind.DWord);
                }
                log.AppendLine("已登记到「设置 → 应用」列表");
            }
            catch (Exception ex) { log.AppendLine("写入卸载信息失败: " + ex.Message); }
        }

        // ───────────────────────────────────── 卸载
        public static string Uninstall(bool deleteConfig)
        {
            StringBuilder log = new StringBuilder();
            try
            {
                // 1) 任务计划
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/delete /tn \"" + TaskName + "\" /f");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                Process p = Process.Start(psi);
                p.WaitForExit(10000);
                log.AppendLine(p.ExitCode == 0 ? "已删除开机自启任务" : "任务不存在，跳过");

                // 2) 快捷方式
                TryDelete(Path.Combine(StartMenuDir, AppName + ".lnk"));
                TryDelete(DesktopLink);
                try { if (Directory.Exists(StartMenuDir) && Directory.GetFileSystemEntries(StartMenuDir).Length == 0) Directory.Delete(StartMenuDir); } catch { }
                log.AppendLine("已删除快捷方式");

                // 3) 注册表
                try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); log.AppendLine("已移除应用列表登记"); } catch { }

                // 4) 配置（可选保留）
                if (deleteConfig)
                {
                    TryDelete(Path.Combine(InstallDir, "config.json"));
                    log.AppendLine("已删除配置文件");
                }
                else log.AppendLine("已保留 config.json（方便以后重装）");

                // 5) 删自身目录（进程退出后执行）
                string cmd = "/c ping -n 3 127.0.0.1 >nul & rd /s /q \"" + InstallDir + "\"";
                ProcessStartInfo del = new ProcessStartInfo("cmd.exe", cmd);
                del.UseShellExecute = false;
                del.CreateNoWindow = true;
                del.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(del);
                log.AppendLine("程序目录将在退出后清理: " + InstallDir);
                return log.ToString();
            }
            catch (Exception ex)
            {
                log.AppendLine("卸载失败: " + ex.Message);
                return log.ToString();
            }
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        public static string XmlEsc(string s)
        {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }
    }
}
