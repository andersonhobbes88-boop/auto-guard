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
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace PiAgent
{
    public class ServiceRuntime
    {
        public ServiceDef Def;
        public Process Proc;
        public int Pid;
        public SvcStatus Status = SvcStatus.Stopped;
        public DateTime StartedAt = DateTime.MinValue;
        public DateTime RestartAt = DateTime.MinValue;
        public int RestartCount;
        public bool StopRequested;
        public string Health = "";          // up | down | ""
        public int DownCount;
        public int? LastExitCode;
        public string LastLine = "";
        public string ResolvedCommand = "";
        public string LogPath = "";

        public bool Alive
        {
            get
            {
                if (Proc == null) return false;
                try { return !Proc.HasExited; } catch { return false; }
            }
        }

        public TimeSpan Uptime
        {
            get { return StartedAt == DateTime.MinValue ? TimeSpan.Zero : DateTime.Now - StartedAt; }
        }
    }

    /// <summary>服务总控：启停、日志、健康检查、退避重启。</summary>
    public class Supervisor
    {
        public Config Cfg;
        public List<ServiceRuntime> Items = new List<ServiceRuntime>();
        public event EventHandler Changed;
        public event Action<string, string, ToolTipKind> Notify;

        public enum ToolTipKind { Info, Warning, Error }

        Thread _healthThread;
        volatile bool _stop;
        readonly object _lock = new object();

        public Supervisor(Config cfg)
        {
            Cfg = cfg;
            foreach (ServiceDef d in cfg.Services) Items.Add(new ServiceRuntime { Def = d });
        }

        public string LogDir
        {
            get
            {
                string d = Cmd.Expand(Cfg.LogDir);
                if (!Directory.Exists(d)) Directory.CreateDirectory(d);
                return d;
            }
        }

        public string LogPathFor(ServiceRuntime rt)
        {
            return Path.Combine(LogDir, rt.Def.Id + "-" + DateTime.Now.ToString("yyyyMMdd") + ".log");
        }

        public string TrayLogPath
        {
            get { return Path.Combine(LogDir, "tray-" + DateTime.Now.ToString("yyyyMMdd") + ".log"); }
        }

        public void Log(string msg)
        {
            try
            {
                File.AppendAllText(TrayLogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n", new UTF8Encoding(false));
            }
            catch { }
        }

        // ───────────────────────────────────── 启动 / 停止
        public void Start(ServiceRuntime rt)
        {
            if (rt.Alive) return;
            if (rt.Def.AccessDeniedByPort())
            {
                rt.Status = SvcStatus.External;
                Log(rt.Def.Name + " 端口已被占用，判定为外部实例，跳过启动");
                Raise();
                return;
            }

            string file, args, display;
            Cmd.Resolve(rt.Def, out file, out args, out display);
            rt.ResolvedCommand = display;
            rt.LogPath = LogPathFor(rt);

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = file;
            psi.Arguments = args;
            string wd = Cmd.Expand(rt.Def.WorkDir);
            psi.WorkingDirectory = Directory.Exists(wd) ? wd : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            foreach (KeyValuePair<string, string> kv in rt.Def.Env) psi.EnvironmentVariables[kv.Key] = kv.Value;

            try
            {
                rt.Proc = Process.Start(psi);
            }
            catch (Exception ex)
            {
                rt.Status = SvcStatus.Failed;
                Log("启动失败 " + rt.Def.Name + ": " + ex.Message);
                AppendLog(rt, "!!! 启动失败: " + ex.Message);
                NotifySafe("启动失败", rt.Def.Name + ": " + ex.Message, ToolTipKind.Error);
                Raise();
                return;
            }

            rt.Pid = rt.Proc.Id;
            rt.Status = SvcStatus.Starting;
            rt.StopRequested = false;
            rt.StartedAt = DateTime.Now;
            rt.Health = "";
            rt.DownCount = 0;
            rt.LastExitCode = null;
            rt.RestartAt = DateTime.MinValue;

            Job.Add(rt.Pid);

            AppendLog(rt, "\r\n===== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " start =====");
            AppendLog(rt, "$ " + display);
            Log("启动 " + rt.Def.Name + " (pid=" + rt.Pid + ")");

            try
            {
                rt.Proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { OnOutput(rt, e.Data, false); };
                rt.Proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { OnOutput(rt, e.Data, true); };
                rt.Proc.BeginOutputReadLine();
                rt.Proc.BeginErrorReadLine();
            }
            catch { }

            Raise();
        }

        void OnOutput(ServiceRuntime rt, string line, bool isErr)
        {
            if (line == null) return;
            rt.LastLine = line;
            AppendLog(rt, isErr ? "[err] " + line : line);
        }

        readonly object _logLock = new object();
        void AppendLog(ServiceRuntime rt, string text)
        {
            try
            {
                lock (_logLock)
                {
                    File.AppendAllText(rt.LogPath, text + "\r\n", new UTF8Encoding(false));
                }
            }
            catch { }
        }

        public void Stop(ServiceRuntime rt)
        {
            rt.StopRequested = true;
            rt.RestartAt = DateTime.MinValue;
            int pid = rt.Pid;
            if (pid != 0 && IsAlive(pid)) KillTree(pid);
            try { if (rt.Proc != null && !rt.Proc.HasExited) rt.Proc.Kill(); } catch { }
            try { if (rt.Proc != null) rt.Proc.Dispose(); } catch { }
            rt.Proc = null;
            rt.Pid = 0;
            rt.Status = SvcStatus.Stopped;
            rt.Health = "";
            rt.StartedAt = DateTime.MinValue;
            rt.DownCount = 0;
            Log("停止 " + rt.Def.Name);
            Raise();
        }

        static bool IsAlive(int pid)
        {
            try { return !Process.GetProcessById(pid).HasExited; } catch { return false; }
        }

        /// <summary>整树杀：父进程退出后子进程（next / conpty 等）必须一起走，否则端口不释放。</summary>
        public static void KillTree(int pid)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("taskkill.exe", "/PID " + pid + " /T /F");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                Process p = Process.Start(psi);
                p.WaitForExit(8000);
            }
            catch { }
        }

        public void StartAll()
        {
            foreach (ServiceRuntime rt in Items)
            {
                if (!rt.Alive) { Start(rt); Thread.Sleep(Cfg.StaggerMs); }
            }
        }

        public void StopAll()
        {
            foreach (ServiceRuntime rt in Items) Stop(rt);
        }

        public void StartAutostart()
        {
            foreach (ServiceRuntime rt in Items)
            {
                if (!rt.Def.Autostart) continue;
                if (rt.Def.AccessDeniedByPort()) { rt.Status = SvcStatus.External; Log(rt.Def.Name + " 为外部实例，跳过自启"); continue; }
                Start(rt);
                Thread.Sleep(Cfg.StaggerMs);
            }
            Raise();
        }

        // ───────────────────────────────────── 健康检查线程
        public void StartMonitor()
        {
            _stop = false;
            _healthThread = new Thread(delegate()
            {
                while (!_stop)
                {
                    try { Tick(); }
                    catch (Exception ex) { Log("监控异常: " + ex.Message); }
                    for (int i = 0; i < Cfg.HealthIntervalSec * 10 && !_stop; i++) Thread.Sleep(100);
                }
            });
            _healthThread.IsBackground = true;
            _healthThread.Start();
        }

        public void StopMonitor()
        {
            _stop = true;
            if (_healthThread != null) _healthThread.Join(2000);
        }

        void Tick()
        {
            bool changed = false;

            foreach (ServiceRuntime rt in Items)
            {
                if (rt.Status == SvcStatus.External) continue;

                // 1) 进程退出
                if (rt.Proc != null && !rt.Alive)
                {
                    int code = 0;
                    try { code = rt.Proc.ExitCode; } catch { }
                    rt.LastExitCode = code;
                    rt.Proc = null;
                    rt.Pid = 0;
                    rt.Health = "";
                    changed = true;

                    if (rt.StopRequested)
                    {
                        rt.Status = SvcStatus.Stopped;
                    }
                    else
                    {
                        if (Cfg.Restart.Enabled && rt.RestartCount < Cfg.Restart.Max)
                        {
                            int idx = Math.Min(rt.RestartCount, Cfg.Restart.Delays.Count - 1);
                            int delay = Cfg.Restart.Delays[Math.Max(0, idx)];
                            rt.RestartAt = DateTime.Now.AddSeconds(delay);
                            rt.Status = SvcStatus.Restarting;
                            Log(rt.Def.Name + " 退出(code=" + code + ")，" + delay + "s 后重启 #" + (rt.RestartCount + 1));
                            NotifySafe("服务异常退出", rt.Def.Name + " 已退出（代码 " + code + "），" + delay + " 秒后自动重启。", ToolTipKind.Warning);
                        }
                        else
                        {
                            rt.Status = SvcStatus.Failed;
                            Log(rt.Def.Name + " 退出(code=" + code + ")，重启次数已达上限");
                            NotifySafe("服务异常退出", rt.Def.Name + " 已退出（代码 " + code + "），自动重启已达上限。", ToolTipKind.Error);
                        }
                    }
                }

                // 2) 计划重启
                if (rt.RestartAt != DateTime.MinValue && DateTime.Now >= rt.RestartAt)
                {
                    rt.RestartAt = DateTime.MinValue;
                    rt.RestartCount++;
                    Start(rt);
                    changed = true;
                }

                // 3) 健康
                if (rt.Status == SvcStatus.Starting || rt.Status == SvcStatus.Running || rt.Status == SvcStatus.Unhealthy)
                {
                    if (!string.IsNullOrEmpty(rt.Def.HealthUrl))
                    {
                        if (Probe(rt.Def.HealthUrl))
                        {
                            rt.Health = "up";
                            rt.DownCount = 0;
                            if (rt.Status != SvcStatus.Running) { rt.Status = SvcStatus.Running; changed = true; }
                            if (rt.Uptime.TotalSeconds > 90) rt.RestartCount = 0;
                        }
                        else
                        {
                            rt.Health = "down";
                            rt.DownCount++;
                            if (rt.DownCount >= 4 && rt.Status != SvcStatus.Unhealthy)
                            {
                                rt.Status = SvcStatus.Unhealthy;
                                changed = true;
                                Log(rt.Def.Name + " HTTP 探活连续失败");
                            }
                        }
                    }
                    else if (rt.StartedAt != DateTime.MinValue && (DateTime.Now - rt.StartedAt).TotalSeconds >= rt.Def.GraceSec)
                    {
                        if (rt.Status != SvcStatus.Running) { rt.Status = SvcStatus.Running; changed = true; }
                        if (rt.Uptime.TotalSeconds > 120) rt.RestartCount = 0;
                    }
                }
            }

            if (changed) Raise();
        }

        public static bool Probe(string url)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 2500;
                req.ReadWriteTimeout = 2500;
                req.AllowAutoRedirect = true;
                req.Proxy = null;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    return code >= 200 && code < 500;
                }
            }
            catch (WebException wex)
            {
                HttpWebResponse r = wex.Response as HttpWebResponse;
                if (r != null) { int c = (int)r.StatusCode; r.Close(); return c >= 200 && c < 500; }
                return false;
            }
            catch { return false; }
        }

        public static bool PortOpen(string url, int timeoutMs)
        {
            try
            {
                Uri u = new Uri(url);
                System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient();
                try
                {
                    IAsyncResult ar = c.BeginConnect(u.Host, u.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    c.EndConnect(ar);
                    return true;
                }
                finally { c.Close(); }
            }
            catch { return false; }
        }

        void NotifySafe(string title, string text, ToolTipKind kind)
        {
            Action<string, string, ToolTipKind> h = Notify;
            if (h != null) { try { h(title, text, kind); } catch { } }
        }

        void Raise()
        {
            EventHandler h = Changed;
            if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
        }

        public void Shutdown()
        {
            StopMonitor();
            foreach (ServiceRuntime rt in Items)
            {
                if (rt.Alive) Stop(rt);
            }
            Job.Close();
        }
    }

    public static class ServiceDefExt
    {
        /// <summary>端口已有别人在听 → 视为外部实例，避免双开。</summary>
        public static bool AccessDeniedByPort(this ServiceDef d)
        {
            if (string.IsNullOrEmpty(d.HealthUrl)) return false;
            return Supervisor.PortOpen(d.HealthUrl, 500);
        }
    }
}
