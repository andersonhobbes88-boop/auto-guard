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
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace PiAgent
{
    public enum SvcStatus { Stopped, Starting, Running, Unhealthy, Restarting, External, Failed }

    public class ServiceDef
    {
        public string Id = "";
        public string Name = "";
        public string Kind = "npx";        // npx | node | script | exe
        public string Package = "";        // kind=npx: 包名，如 @agegr/pi-web
        public string Entry = "";          // kind=node: 入口 js（可相对包目录）
        public string Script = "";         // kind=script: .ps1/.bat/.cmd/.py/.exe 路径
        public string Command = "";        // kind=exe: 原始命令行
        public string Args = "";
        public string WorkDir = "%USERPROFILE%";
        public string HealthUrl = "";
        public string OpenUrl = "";
        public bool Autostart = true;
        public int GraceSec = 20;
        public int StopTimeoutSec = 8;
        public List<string> ExtraLogDirs = new List<string>();
        public Dictionary<string, string> Env = new Dictionary<string, string>();
        /// <summary>非空表示来自 services.d/*.json（只读，不写回 config.json）。</summary>
        public string SourceFile = "";

        public ServiceDef Clone()
        {
            ServiceDef c = (ServiceDef)MemberwiseClone();
            c.ExtraLogDirs = new List<string>(ExtraLogDirs);
            c.Env = new Dictionary<string, string>(Env);
            return c;
        }
    }

    public class RestartPolicy
    {
        public bool Enabled = true;
        public int Max = 5;
        public List<int> Delays = new List<int>(new int[] { 5, 15, 60, 120, 300 });
    }

    public class Config
    {
        public int Version = 2;
        public int HealthIntervalSec = 5;
        public int StaggerMs = 800;
        public string LogDir = @"%LOCALAPPDATA%\PiAgent\logs";
        public RestartPolicy Restart = new RestartPolicy();
        public List<ServiceDef> Services = new List<ServiceDef>();

        [ScriptIgnore] public string FilePath = "";
        [ScriptIgnore] public string LastError = "";

        // ────────────────────────────────────────── 读写
        public static Config Load(string path)
        {
            Config c = new Config();
            c.FilePath = path;
            if (!File.Exists(path)) { c.LastError = "配置文件不存在"; return c; }

            string json = File.ReadAllText(path, Encoding.UTF8);
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = 8 * 1024 * 1024;
            Dictionary<string, object> root = js.Deserialize<Dictionary<string, object>>(json);
            if (root == null) { c.LastError = "配置文件为空"; return c; }

            c.Version = Json.GetInt(root, "version", 2);
            c.HealthIntervalSec = Json.GetInt(root, "healthIntervalSec", 5);
            c.StaggerMs = Json.GetInt(root, "staggerMs", 800);
            c.LogDir = Json.GetStr(root, "logDir", c.LogDir);
            Dictionary<string, object> log = Json.GetDict(root, "log");
            c.LogDir = Json.GetStr(log, "dir", c.LogDir);

            Dictionary<string, object> rs = Json.GetDict(root, "restart");
            c.Restart.Enabled = Json.GetBool(rs, "enabled", true);
            c.Restart.Max = Json.GetInt(rs, "maxAttempts", 5);
            List<int> delays = Json.GetIntList(rs, "delaysSec");
            if (delays.Count > 0) c.Restart.Delays = delays;

            List<object> svcs = Json.GetList(root, "services");
            foreach (object o in svcs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                if (d == null) continue;
                c.Services.Add(ParseService(d, c.Services.Count));
            }

            // v1.1：额外加载 services.d/*.json（复制文件即添加服务，无需改 config.json）
            LoadServiceDir(c);
            return c;
        }

        /// <summary>把一个服务 JSON 对象解析成 ServiceDef。</summary>
        public static ServiceDef ParseService(Dictionary<string, object> d, int index)
        {
            ServiceDef s = new ServiceDef();
            s.Id = Json.GetStr(d, "id", "");
            s.Name = Json.GetStr(d, "name", s.Id);
            s.Kind = Json.GetStr(d, "kind", "exe");
            s.Package = Json.GetStr(d, "package", "");
            s.Entry = Json.GetStr(d, "entry", "");
            s.Script = Json.GetStr(d, "script", "");
            s.Command = Json.GetStr(d, "command", "");
            s.Args = Json.GetStr(d, "args", "");
            s.WorkDir = Json.GetStr(d, "workDir", "%USERPROFILE%");
            s.HealthUrl = Json.GetStr(d, "healthUrl", "");
            s.OpenUrl = Json.GetStr(d, "openUrl", "");
            s.Autostart = Json.GetBool(d, "autostart", true);
            s.GraceSec = Json.GetInt(d, "startupGraceSec", 20);
            s.StopTimeoutSec = Json.GetInt(d, "stopTimeoutSec", 8);
            foreach (object x in Json.GetList(d, "extraLogDirs")) if (x != null) s.ExtraLogDirs.Add(x.ToString());
            Dictionary<string, object> env = Json.GetDict(d, "env");
            if (env != null) foreach (KeyValuePair<string, object> kv in env) s.Env[kv.Key] = kv.Value == null ? "" : kv.Value.ToString();
            if (s.Id.Length == 0) s.Id = "svc" + index;
            return s;
        }

        /// <summary>加载 services.d 目录下的 .json（每文件可含一个服务对象，或一个服务数组）。</summary>
        public static void LoadServiceDir(Config c)
        {
            string dir = "";
            try { dir = Path.GetDirectoryName(Path.GetFullPath(c.FilePath)); } catch { return; }
            if (string.IsNullOrEmpty(dir)) return;
            string sdir = Path.Combine(dir, "services.d");
            if (!Directory.Exists(sdir)) return;

            string[] files;
            try { files = Directory.GetFiles(sdir, "*.json"); } catch { return; }
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (string f in files)
            {
                try
                {
                    string json = File.ReadAllText(f, Encoding.UTF8);
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    js.MaxJsonLength = 8 * 1024 * 1024;
                    object o = js.DeserializeObject(json);
                    List<Dictionary<string, object>> defs = new List<Dictionary<string, object>>();
                    Dictionary<string, object> single = o as Dictionary<string, object>;
                    if (single != null) defs.Add(single);
                    else
                    {
                        object[] arr = o as object[];
                        if (arr != null)
                        {
                            foreach (object x in arr)
                            {
                                Dictionary<string, object> dd = x as Dictionary<string, object>;
                                if (dd != null) defs.Add(dd);
                            }
                        }
                    }
                    foreach (Dictionary<string, object> dd in defs)
                    {
                        ServiceDef s = ParseService(dd, c.Services.Count);
                        // 去重：config.json 里已有同一个 id 时，以 config.json 为准
                        bool dup = false;
                        foreach (ServiceDef e in c.Services)
                        {
                            if (string.Equals(e.Id, s.Id, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                        }
                        if (dup) continue;
                        s.SourceFile = f;
                        c.Services.Add(s);
                    }
                }
                catch (Exception ex)
                {
                    c.LastError = "services.d 读取失败：" + Path.GetFileName(f) + " — " + ex.Message;
                }
            }
        }

        public void Save()
        {
            File.WriteAllText(FilePath, ToJson(), new UTF8Encoding(false));
        }

        public string ToJson()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"version\": 2,\n");
            sb.Append("  \"healthIntervalSec\": ").Append(HealthIntervalSec).Append(",\n");
            sb.Append("  \"staggerMs\": ").Append(StaggerMs).Append(",\n");
            sb.Append("  \"log\": { \"dir\": ").Append(Json.Esc(LogDir)).Append(" },\n");
            sb.Append("  \"restart\": {\n");
            sb.Append("    \"enabled\": ").Append(Restart.Enabled ? "true" : "false").Append(",\n");
            sb.Append("    \"maxAttempts\": ").Append(Restart.Max).Append(",\n");
            sb.Append("    \"delaysSec\": [ ");
            for (int i = 0; i < Restart.Delays.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(Restart.Delays[i]);
            }
            sb.Append(" ]\n  },\n");
            sb.Append("  \"services\": [\n");
            for (int i = 0; i < Services.Count; i++)
            {
                ServiceDef s = Services[i];
                if (s.SourceFile.Length > 0) continue;   // services.d 里的服务只读，不写回 config.json
                sb.Append("    {\n");
                sb.Append("      \"id\": ").Append(Json.Esc(s.Id)).Append(",\n");
                sb.Append("      \"name\": ").Append(Json.Esc(s.Name)).Append(",\n");
                sb.Append("      \"kind\": ").Append(Json.Esc(s.Kind)).Append(",\n");
                if (s.Package.Length > 0) sb.Append("      \"package\": ").Append(Json.Esc(s.Package)).Append(",\n");
                if (s.Entry.Length > 0) sb.Append("      \"entry\": ").Append(Json.Esc(s.Entry)).Append(",\n");
                if (s.Script.Length > 0) sb.Append("      \"script\": ").Append(Json.Esc(s.Script)).Append(",\n");
                if (s.Command.Length > 0) sb.Append("      \"command\": ").Append(Json.Esc(s.Command)).Append(",\n");
                if (s.Args.Length > 0) sb.Append("      \"args\": ").Append(Json.Esc(s.Args)).Append(",\n");
                sb.Append("      \"workDir\": ").Append(Json.Esc(s.WorkDir)).Append(",\n");
                sb.Append("      \"autostart\": ").Append(s.Autostart ? "true" : "false").Append(",\n");
                sb.Append("      \"startupGraceSec\": ").Append(s.GraceSec).Append(",\n");
                sb.Append("      \"stopTimeoutSec\": ").Append(s.StopTimeoutSec).Append(",\n");
                sb.Append("      \"healthUrl\": ").Append(s.HealthUrl.Length > 0 ? Json.Esc(s.HealthUrl) : "null").Append(",\n");
                sb.Append("      \"openUrl\": ").Append(s.OpenUrl.Length > 0 ? Json.Esc(s.OpenUrl) : "null").Append(",\n");
                sb.Append("      \"extraLogDirs\": [ ");
                for (int j = 0; j < s.ExtraLogDirs.Count; j++)
                {
                    if (j > 0) sb.Append(", ");
                    sb.Append(Json.Esc(s.ExtraLogDirs[j]));
                }
                sb.Append(" ]");
                if (s.Env.Count > 0)
                {
                    sb.Append(",\n      \"env\": { ");
                    bool first = true;
                    foreach (KeyValuePair<string, string> kv in s.Env)
                    {
                        if (!first) sb.Append(", ");
                        sb.Append(Json.Esc(kv.Key)).Append(": ").Append(Json.Esc(kv.Value));
                        first = false;
                    }
                    sb.Append(" }");
                }
                sb.Append("\n    }").Append(i == Services.Count - 1 ? "\n" : ",\n");
            }
            sb.Append("  ]\n}\n");
            return sb.ToString();
        }
    }

    // ────────────────────────────────────────── JSON 小工具
    public static class Json
    {
        static string S(Dictionary<string, object> d, string k)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return null;
            return d[k].ToString();
        }
        public static string GetStr(Dictionary<string, object> d, string k, string def)
        {
            string v = S(d, k);
            return (v == null || v.Length == 0) ? def : v;
        }
        public static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            string v = S(d, k);
            int r;
            return (v != null && int.TryParse(v, out r)) ? r : def;
        }
        public static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            string v = S(d, k);
            if (v == null) return def;
            v = v.ToLowerInvariant();
            return v == "true" || v == "1" || v == "yes";
        }
        public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string k)
        {
            if (d == null || !d.ContainsKey(k)) return null;
            return d[k] as Dictionary<string, object>;
        }
        public static IEnumerable<KeyValuePair<string, object>> GetPairs(Dictionary<string, object> d)
        {
            if (d == null) return new List<KeyValuePair<string, object>>();
            return d;
        }
        public static List<object> GetList(Dictionary<string, object> d, string k)
        {
            List<object> r = new List<object>();
            if (d == null || !d.ContainsKey(k) || d[k] == null) return r;
            // JavaScriptSerializer 对数组会返回 ArrayList / object[] / List<object> 之一，统一按 IEnumerable 处理
            if (d[k] is string) return r;
            System.Collections.IEnumerable en = d[k] as System.Collections.IEnumerable;
            if (en == null) return r;
            foreach (object o in en) r.Add(o);
            return r;
        }
        public static List<int> GetIntList(Dictionary<string, object> d, string k)
        {
            List<int> r = new List<int>();
            foreach (object o in GetList(d, k))
            {
                int v;
                if (o != null && int.TryParse(o.ToString(), out v)) r.Add(v);
            }
            return r;
        }
        public static string Esc(string s)
        {
            if (s == null) return "null";
            StringBuilder sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }

    // ────────────────────────────────────────── 命令行解析
    public static class Cmd
    {
        public static readonly string NodeExe = FindNode();
        public static string NpmGlobalRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules");

        static string FindNode()
        {
            string p = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(p))
            {
                foreach (string dir in p.Split(';'))
                {
                    if (dir.Trim().Length == 0) continue;
                    try
                    {
                        string f = Path.Combine(dir.Trim(), "node.exe");
                        if (File.Exists(f)) return f;
                    }
                    catch { }
                }
            }
            string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs\\node.exe");
            return File.Exists(pf) ? pf : "node.exe";
        }

        public static string Q(string s) { return "\"" + s + "\""; }

        public static string Expand(string s)
        {
            if (s == null) return "";
            s = s.Replace("%NODE%", NodeExe);
            return Environment.ExpandEnvironmentVariables(s);
        }

        /// <summary>把服务定义解析成可直接交给 ProcessStartInfo 的 FileName + Arguments。</summary>
        public static void Resolve(ServiceDef s, out string fileName, out string arguments, out string display)
        {
            string kind = (s.Kind ?? "").ToLowerInvariant();
            string args = Expand(s.Args).Trim();

            if (kind == "npx" || kind == "node")
            {
                string entry = null;
                if (kind == "node")
                {
                    entry = Expand(s.Entry);
                    if (!Path.IsPathRooted(entry)) entry = Path.Combine(Expand(s.WorkDir), entry);
                }
                else
                {
                    entry = FindGlobalBin(s.Package);
                }

                if (entry != null && File.Exists(entry))
                {
                    fileName = NodeExe;
                    arguments = Q(entry) + (args.Length > 0 ? " " + args : "");
                    display = "node " + Q(entry) + (args.Length > 0 ? " " + args : "");
                    return;
                }

                // 回退到 npx
                string pkg = s.Package;
                if (pkg.Length == 0) pkg = "node";
                if (pkg.LastIndexOf('@') <= 0) pkg = pkg + "@latest";
                fileName = "npx.cmd";
                arguments = "--yes " + pkg + (args.Length > 0 ? " " + args : "");
                display = "npx --yes " + pkg + (args.Length > 0 ? " " + args : "");
                return;
            }

            if (kind == "script")
            {
                string script = Expand(s.Script);
                string ext = Path.GetExtension(script).ToLowerInvariant();
                switch (ext)
                {
                    case ".ps1":
                        fileName = "powershell.exe";
                        arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File " + Q(script) + (args.Length > 0 ? " " + args : "");
                        break;
                    case ".py":
                        fileName = "python.exe";
                        arguments = Q(script) + (args.Length > 0 ? " " + args : "");
                        break;
                    case ".js":
                        fileName = NodeExe;
                        arguments = Q(script) + (args.Length > 0 ? " " + args : "");
                        break;
                    case ".exe":
                        fileName = script;
                        arguments = args;
                        break;
                    default: // .bat .cmd 以及其它交给 cmd
                        fileName = Environment.GetEnvironmentVariable("ComSpec");
                        arguments = "/c " + Q(script) + (args.Length > 0 ? " " + args : "");
                        break;
                }
                display = fileName + " " + arguments;
                return;
            }

            // exe / 自定义命令：拆出第一段作为文件名
            string raw = Expand(s.Command);
            string first, rest;
            SplitFirst(raw, out first, out rest);
            if (first.Length == 0) { first = raw; rest = ""; }
            fileName = first;
            arguments = rest;
            display = raw;
        }

        static void SplitFirst(string raw, out string first, out string rest)
        {
            first = ""; rest = "";
            raw = raw.Trim();
            if (raw.Length == 0) return;
            if (raw[0] == '"')
            {
                int end = raw.IndexOf('"', 1);
                if (end < 0) { first = raw.Substring(1); return; }
                first = raw.Substring(1, end - 1);
                rest = raw.Substring(end + 1).Trim();
                return;
            }
            int sp = raw.IndexOf(' ');
            if (sp < 0) { first = raw; return; }
            first = raw.Substring(0, sp);
            rest = raw.Substring(sp + 1).Trim();
        }

        /// <summary>在全局 npm 目录里找包的可执行 js，找不到返回 null。</summary>
        public static string FindGlobalBin(string packageName)
        {
            if (string.IsNullOrEmpty(packageName)) return null;
            try
            {
                string dir = Path.Combine(NpmGlobalRoot, packageName.Replace('/', '\\'));
                string pkgJson = Path.Combine(dir, "package.json");
                if (!File.Exists(pkgJson)) return null;

                JavaScriptSerializer js = new JavaScriptSerializer();
                Dictionary<string, object> o = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(pkgJson, Encoding.UTF8));
                if (o == null || !o.ContainsKey("bin")) return null;

                object bin = o["bin"];
                string rel = null;
                string binStr = bin as string;
                if (binStr != null) rel = binStr;
                else
                {
                    Dictionary<string, object> bd = bin as Dictionary<string, object>;
                    if (bd != null)
                    {
                        foreach (KeyValuePair<string, object> kv in bd) { rel = kv.Value as string; break; }
                    }
                }
                if (rel == null) return null;
                return Path.Combine(dir, rel.Replace('/', '\\'));
            }
            catch { return null; }
        }
    }

    // ────────────────────────────────────────── Job Object（退出即连坐）
    public static class Job
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BASIC_LIMIT
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct EXTENDED_LIMIT
        {
            public BASIC_LIMIT Basic;
            public IO_COUNTERS Io;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateJobObject(IntPtr a, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(IntPtr h, int cls, IntPtr info, uint len);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr h, IntPtr proc);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        const uint KILL_ON_JOB_CLOSE = 0x2000;
        const int InfoClass = 9;

        public static IntPtr Handle = IntPtr.Zero;

        public static void Create()
        {
            IntPtr h = CreateJobObject(IntPtr.Zero, null);
            if (h == IntPtr.Zero) return;
            EXTENDED_LIMIT info = new EXTENDED_LIMIT();
            info.Basic.LimitFlags = KILL_ON_JOB_CLOSE;
            int len = Marshal.SizeOf(typeof(EXTENDED_LIMIT));
            IntPtr p = Marshal.AllocHGlobal(len);
            try
            {
                Marshal.StructureToPtr(info, p, false);
                if (!SetInformationJobObject(h, InfoClass, p, (uint)len)) { CloseHandle(h); return; }
            }
            finally { Marshal.FreeHGlobal(p); }
            Handle = h;
        }

        public static void Add(int pid)
        {
            if (Handle == IntPtr.Zero) return;
            IntPtr hp = OpenProcess(0x0100 | 0x0001, false, pid);
            if (hp == IntPtr.Zero) return;
            try { AssignProcessToJobObject(Handle, hp); }
            finally { CloseHandle(hp); }
        }

        public static void Close()
        {
            if (Handle != IntPtr.Zero) { CloseHandle(Handle); Handle = IntPtr.Zero; }
        }
    }
}
