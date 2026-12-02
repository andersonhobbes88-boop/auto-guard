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
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PiAgent
{
    public static class Program
    {
        const string MutexName = "Local\\PiAgentTray.Gui";
        const string ShowEventName = "Local\\PiAgentTray.Show";

        [STAThread]
        public static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool trayMode = Has(args, "--tray") || Has(args, "-t");
            bool uninstall = Has(args, "--uninstall");
            bool install = Has(args, "--install");
            bool autostartServices = trayMode || Has(args, "--autostart");

            if (uninstall) { DoUninstall(Has(args, "--yes")); return; }
            if (install) { Console.Out.Write(Installer.Install(true, !Has(args, "--no-start"))); return; }

            string cfgPath = ArgValue(args, "--config");
            if (cfgPath == null) cfgPath = Installer.ResolveConfigPath();

            if (Has(args, "--uicheck")) { RunUiCheck(cfgPath); return; }

            // 单实例：第二次启动只是把已有窗口叫出来
            bool createdNew;
            Mutex mutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                try
                {
                    EventWaitHandle ev = EventWaitHandle.OpenExisting(ShowEventName);
                    ev.Set();
                }
                catch { }
                return;
            }

            Config cfg = Config.Load(cfgPath);
            if (cfg.LastError.Length > 0)
            {
                if (trayMode) return;   // 自启模式下静默退出，避免弹窗打扰
                MessageBox.Show("读取配置失败: " + cfg.LastError + "\r\n\r\n路径: " + cfgPath, "自启守护",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            Job.Create();
            Supervisor sup = new Supervisor(cfg);
            sup.Log("==== 程序启动 (pid=" + Process.GetCurrentProcess().Id + ", trayMode=" + trayMode + ") ====");

            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Report(sup, e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Report(sup, e.ExceptionObject as Exception);
            };

            MainForm form = new MainForm(sup, trayMode);

            // 等待「叫醒」事件
            Thread t = new Thread(delegate()
            {
                try
                {
                    EventWaitHandle ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                    while (true)
                    {
                        ev.WaitOne();
                        try { form.BeginInvoke((MethodInvoker)delegate { form.ShowWindowExternal(); }); } catch { }
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();

            if (trayMode) form.StartInTray();
            Application.Run(form);

            try { mutex.ReleaseMutex(); } catch { }
        }

        static void RunUiCheck(string cfgPath)
        {
            Config cfg = Config.Load(cfgPath);
            Supervisor sup = new Supervisor(cfg);
            MainForm form = new MainForm(sup, false);
            form.AutoStartOnLoad = false;
            form.Show();
            Application.DoEvents();
            System.Threading.Thread.Sleep(300);
            Application.DoEvents();
            string dump = form.DumpLayout();
            string outPath = Path.Combine(Path.GetDirectoryName(Installer.SelfExe), "_uicheck.txt");
            File.WriteAllText(outPath, dump, new UTF8Encoding(false));
            form.Hide();
            sup.Shutdown();
        }

        static void Report(Supervisor sup, Exception ex)
        {
            if (ex == null) return;
            sup.Log("未处理异常: " + ex);
            try
            {
                MessageBox.Show("程序内部错误（已写入日志）:\r\n\r\n" + ex.Message +
                    "\r\n\r\n日志: " + sup.TrayLogPath, "自启守护", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }

        static void DoUninstall(bool silent)
        {
            // 先结束其它正在运行的实例，否则文件/任务占用
            foreach (Process p in Process.GetProcessesByName("PiAgentTray"))
            {
                if (p.Id == Process.GetCurrentProcess().Id) continue;
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }

            string log = Installer.Uninstall(true);
            if (silent) return;
            MessageBox.Show(log, "自启守护 卸载", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        static bool Has(string[] args, string flag)
        {
            foreach (string a in args) if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static string ArgValue(string[] args, string flag)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }
    }
}
