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
using System.Drawing;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PiAgent
{
    public class UiIcons
    {
        public static Icon Green = Make(Color.FromArgb(46, 160, 67));
        public static Icon Yellow = Make(Color.FromArgb(230, 160, 20));
        public static Icon Red = Make(Color.FromArgb(205, 50, 50));
        public static Icon Blue = Make(Color.FromArgb(40, 95, 175));

        static Icon Make(Color c)
        {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillEllipse(shadow, 4, 4, 26, 26);
                using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 3, 3, 26, 26);
                using (Pen pen = new Pen(Color.White, 2.5f)) g.DrawEllipse(pen, 3, 3, 26, 26);
                using (SolidBrush inner = new SolidBrush(Color.FromArgb(90, 255, 255, 255))) g.FillEllipse(inner, 9, 8, 9, 7);
            }
            IntPtr h = bmp.GetHicon();
            Icon tmp = Icon.FromHandle(h);
            Icon clone = (Icon)tmp.Clone();
            bmp.Dispose();
            return clone;
        }
    }

    public class MainForm : Form
    {
        readonly Supervisor _sup;
        readonly List<ServiceRuntime> _items;
        NotifyIcon _tray;
        Timer _timer;
        ListView _lv;
        StatusStrip _status;
        ToolStripStatusLabel _statusText;
        bool _realExit;
        bool _balloonShown;
        readonly bool _startHidden;

        public bool AutoStartOnLoad = true;

        public MainForm(Supervisor sup, bool startHidden)
        {
            _sup = sup;
            _items = sup.Items;
            _startHidden = startHidden;

            Text = "自启守护 AutoGuard — 后台服务管理";
            Width = 980; Height = 520;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(760, 400);
            Font = new Font("Microsoft YaHei UI", 9f);
            Icon = UiIcons.Green;

            BuildUi();
            BuildTray();
            _sup.Changed += delegate { SafeRefresh(); };
            _sup.Notify += delegate(string title, string text, Supervisor.ToolTipKind kind) { SafeBalloon(title, text, kind); };

            _timer = new Timer();
            _timer.Interval = 1000;
            _timer.Tick += delegate { RefreshUi(); };
            _timer.Start();

            Load += delegate
            {
                RefreshUi(true);
                if (!AutoStartOnLoad) return;
                _sup.StartMonitor();
                System.Threading.ThreadPool.QueueUserWorkItem(delegate { _sup.StartAutostart(); });
            };
        }

        public void StartInTray()
        {
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
            Hide();
        }

        // ───────────────────────────────────── 界面搭建
        void BuildUi()
        {
            MenuStrip menu = new MenuStrip();
            menu.Font = Font;

            ToolStripMenuItem mSvc = new ToolStripMenuItem("服务(&S)");
            mSvc.DropDownItems.Add(Item("启动选中", delegate { WithSelected(delegate(ServiceRuntime rt) { _sup.Start(rt); }); }));
            mSvc.DropDownItems.Add(Item("停止选中", delegate { WithSelected(delegate(ServiceRuntime rt) { _sup.Stop(rt); }); }));
            mSvc.DropDownItems.Add(Item("重启选中", delegate { WithSelected(delegate(ServiceRuntime rt) { _sup.Stop(rt); System.Threading.Thread.Sleep(400); rt.RestartCount = 0; _sup.Start(rt); }); }));
            mSvc.DropDownItems.Add(new ToolStripSeparator());
            mSvc.DropDownItems.Add(Item("添加服务…", delegate { AddService(); }));
            mSvc.DropDownItems.Add(Item("快速导入（粘贴 JSON）…", delegate { ImportServiceJson(); }));
            mSvc.DropDownItems.Add(Item("打开 services.d 文件夹", delegate { OpenServiceDir(); }));
            mSvc.DropDownItems.Add(Item("编辑服务…", delegate { EditService(); }));
            mSvc.DropDownItems.Add(Item("删除服务", delegate { DeleteService(); }));
            mSvc.DropDownItems.Add(new ToolStripSeparator());
            mSvc.DropDownItems.Add(Item("上移", delegate { MoveService(-1); }));
            mSvc.DropDownItems.Add(Item("下移", delegate { MoveService(1); }));
            mSvc.DropDownItems.Add(new ToolStripSeparator());
            mSvc.DropDownItems.Add(Item("全部启动", delegate { _sup.StartAll(); }));
            mSvc.DropDownItems.Add(Item("全部停止", delegate { _sup.StopAll(); }));
            mSvc.DropDownItems.Add(new ToolStripSeparator());
            mSvc.DropDownItems.Add(Item("退出", delegate { RealExit(); }));

            ToolStripMenuItem mTool = new ToolStripMenuItem("工具(&T)");
            ToolStripMenuItem miAuto = new ToolStripMenuItem("开机自启");
            miAuto.Click += delegate
            {
                bool on = Installer.TaskExists;
                if (on) { UnregisterTaskOnly(); MessageBox.Show("已关闭开机自启。", "开机自启", MessageBoxButtons.OK, MessageBoxIcon.Information); }
                else { RegisterTaskOnly(); MessageBox.Show("已启用开机自启（登录后延迟 30 秒）。", "开机自启", MessageBoxButtons.OK, MessageBoxIcon.Information); }
            };
            mTool.DropDownItems.Add(miAuto);
            mTool.DropDownItems.Add(Item("打开日志目录", delegate { OpenFolder(_sup.LogDir); }));
            mTool.DropDownItems.Add(Item("打开配置文件", delegate { OpenFile(_sup.Cfg.FilePath); }));
            mTool.DropDownItems.Add(Item("重新加载配置", delegate { ReloadConfig(); }));
            mTool.DropDownItems.Add(new ToolStripSeparator());
            mTool.DropDownItems.Add(Item("安装到系统…", delegate { DoInstall(); }));
            mTool.DropDownItems.Add(Item("从系统卸载…", delegate { DoUninstall(); }));

            ToolStripMenuItem mHelp = new ToolStripMenuItem("帮助(&H)");
            mHelp.DropDownItems.Add(Item("使用说明", delegate { ShowHelp(); }));
            mHelp.DropDownItems.Add(Item("关于", delegate
            {
                MessageBox.Show("自启守护 AutoGuard " + Installer.Version + "\r\n\r\n把任意命令行 / 脚本 / npm 服务变成\r\n开机自启 + 托盘统一管理的后台服务。\r\n\r\n配置文件: " + _sup.Cfg.FilePath,
                    "关于", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }));

            menu.Items.Add(mSvc);
            menu.Items.Add(mTool);
            menu.Items.Add(mHelp);
            MainMenuStrip = menu;
            menu.Dock = DockStyle.Top;

            Panel btnBar = new Panel();
            btnBar.Dock = DockStyle.Top;
            btnBar.Height = 44;
            btnBar.Padding = new Padding(8, 7, 8, 7);
            btnBar.BackColor = Color.FromArgb(248, 249, 250);

            int x = 8;
            x = AddButton(btnBar, "启动", x, delegate { WithSelected(delegate(ServiceRuntime rt) { _sup.Start(rt); }); });
            x = AddButton(btnBar, "停止", x, delegate { WithSelected(delegate(ServiceRuntime rt) { _sup.Stop(rt); }); });
            x = AddButton(btnBar, "重启", x, delegate { WithSelected(delegate(ServiceRuntime rt) { _sup.Stop(rt); System.Threading.Thread.Sleep(400); rt.RestartCount = 0; _sup.Start(rt); }); });
            x += 16;
            x = AddButton(btnBar, "添加", x, delegate { AddService(); });
            x = AddButton(btnBar, "编辑", x, delegate { EditService(); });
            x = AddButton(btnBar, "删除", x, delegate { DeleteService(); });
            x += 16;
            x = AddButton(btnBar, "打开", x, delegate { OpenSelected(); });
            x = AddButton(btnBar, "日志", x, delegate
            {
                ServiceRuntime rt = Selected();
                if (rt != null) { if (File.Exists(rt.LogPath)) OpenFile(rt.LogPath); else OpenFolder(_sup.LogDir); }
                else OpenFolder(_sup.LogDir);
            });

            // 顶部容器：菜单 + 按钮栏放一起，只让容器参与 Dock 布局，避免多层 Top 停靠的顺序歧义
            Panel topPanel = new Panel();
            topPanel.Dock = DockStyle.Top;
            topPanel.Height = menu.Height + btnBar.Height;
            topPanel.Controls.Add(btnBar);
            topPanel.Controls.Add(menu);
            btnBar.Top = menu.Height;

            _lv = new ListView();
            _lv.Dock = DockStyle.Fill;
            _lv.View = View.Details;
            _lv.FullRowSelect = true;
            _lv.MultiSelect = false;
            _lv.GridLines = false;
            _lv.HideSelection = false;
            _lv.Columns.Add("服务", 190);
            _lv.Columns.Add("状态", 110);
            _lv.Columns.Add("类型", 70);
            _lv.Columns.Add("运行时长", 90);
            _lv.Columns.Add("PID", 70);
            _lv.Columns.Add("地址", 200);
            _lv.DoubleClick += delegate { EditService(); };

            _status = new StatusStrip();
            _status.Dock = DockStyle.Bottom;
            _statusText = new ToolStripStatusLabel("就绪");
            _status.Items.Add(_statusText);

            // 顺序很重要：Fill 控件先加，后加的 Top/Bottom 才能切走边缘，Fill 拿剩下的中间区域
            Controls.Add(_lv);
            Controls.Add(topPanel);
            Controls.Add(_status);
        }

        /// <summary>给自动化校验用：把控件实际布局输出成文本。</summary>
        public string DumpLayout()
        {
            PerformLayout();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("form=" + ClientSize.ToString());
            foreach (Control c in Controls)
                sb.AppendLine(c.GetType().Name + " " + c.Dock + " " + c.Bounds.ToString() + " visible=" + c.Visible);
            sb.AppendLine("listview items=" + _lv.Items.Count + " columns=" + _lv.Columns.Count);
            sb.AppendLine("services=" + _items.Count + " err=" + _sup.Cfg.LastError + " cfg=" + _sup.Cfg.FilePath);
            foreach (ServiceRuntime r in _items) sb.AppendLine("  - " + r.Def.Id + " kind=" + r.Def.Kind + " autostart=" + r.Def.Autostart);
            return sb.ToString();
        }

        static ToolStripMenuItem Item(string text, EventHandler h)
        {
            ToolStripMenuItem mi = new ToolStripMenuItem(text);
            mi.Click += h;
            return mi;
        }

        static int AddButton(Control parent, string text, int x, EventHandler h)
        {
            Button b = new Button();
            b.Text = text;
            b.Width = 66;
            b.Height = 29;
            b.Left = x;
            b.Top = 7;
            b.FlatStyle = FlatStyle.System;
            b.Click += h;
            parent.Controls.Add(b);
            return x + b.Width + 6;
        }

        // ───────────────────────────────────── 托盘
        void BuildTray()
        {
            _tray = new NotifyIcon();
            _tray.Icon = UiIcons.Yellow;
            _tray.Text = "自启守护 AutoGuard";
            _tray.Visible = true;
            _tray.DoubleClick += delegate { ShowWindow(); };
            _tray.ContextMenuStrip = BuildTrayMenu();
        }

        ContextMenuStrip BuildTrayMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Font = Font;
            m.ShowImageMargin = false;
            m.Opening += delegate
            {
                m.Items.Clear();
                foreach (ServiceRuntime rt in _items)
                {
                    StatusInfo si = Describe(rt);
                    ToolStripMenuItem top = new ToolStripMenuItem("● " + rt.Def.Name + " — " + si.Text);
                    top.ForeColor = si.Color;
                    top.Click += delegate { ShowWindow(); };
                    ToolStripMenuItem s1 = new ToolStripMenuItem("启动");
                    s1.Enabled = !rt.Alive;
                    s1.Click += delegate { _sup.Start(rt); };
                    ToolStripMenuItem s2 = new ToolStripMenuItem("停止");
                    s2.Enabled = rt.Alive;
                    s2.Click += delegate { _sup.Stop(rt); };
                    ToolStripMenuItem s3 = new ToolStripMenuItem("重启");
                    s3.Click += delegate { _sup.Stop(rt); System.Threading.Thread.Sleep(300); rt.RestartCount = 0; _sup.Start(rt); };
                    top.DropDownItems.Add(s1);
                    top.DropDownItems.Add(s2);
                    top.DropDownItems.Add(s3);
                    if (rt.Def.OpenUrl.Length > 0)
                    {
                        ToolStripMenuItem s4 = new ToolStripMenuItem("打开页面");
                        s4.Click += delegate { OpenUrl(rt.Def.OpenUrl); };
                        top.DropDownItems.Add(new ToolStripSeparator());
                        top.DropDownItems.Add(s4);
                    }
                    m.Items.Add(top);
                }
                m.Items.Add(new ToolStripSeparator());
                ToolStripMenuItem show = new ToolStripMenuItem("显示主窗口");
                show.Click += delegate { ShowWindow(); };
                m.Items.Add(show);
                ToolStripMenuItem all = new ToolStripMenuItem("全部启动");
                all.Click += delegate { _sup.StartAll(); };
                m.Items.Add(all);
                ToolStripMenuItem allStop = new ToolStripMenuItem("全部停止");
                allStop.Click += delegate { _sup.StopAll(); };
                m.Items.Add(allStop);
                m.Items.Add(new ToolStripSeparator());
                ToolStripMenuItem auto = new ToolStripMenuItem("开机自启");
                auto.Checked = Installer.TaskExists;
                auto.Click += delegate
                {
                    if (Installer.TaskExists) UnregisterTaskOnly(); else RegisterTaskOnly();
                };
                m.Items.Add(auto);
                m.Items.Add(new ToolStripSeparator());
                ToolStripMenuItem exit = new ToolStripMenuItem("退出（停止全部服务）");
                exit.Click += delegate
                {
                    if (MessageBox.Show("确定退出？这会停止全部后台服务。\r\n（只想关掉窗口请点右上角 ×，程序会留在托盘）",
                            "自启守护", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        RealExit();
                };
                m.Items.Add(exit);
            };
            return m;
        }

        public void ShowWindowExternal() { ShowWindow(); }

        void ShowWindow()
        {
            ShowInTaskbar = true;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        void SafeBalloon(string title, string text, Supervisor.ToolTipKind kind)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) { BeginInvoke((MethodInvoker)delegate { SafeBalloon(title, text, kind); }); return; }
                _tray.ShowBalloonTip(4000, title, text,
                    kind == Supervisor.ToolTipKind.Error ? ToolTipIcon.Error :
                    kind == Supervisor.ToolTipKind.Warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }
            catch { }
        }

        void SafeRefresh()
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) { BeginInvoke((MethodInvoker)delegate { RefreshUi(); }); return; }
                RefreshUi();
            }
            catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_realExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                StartInTray();
                if (!_balloonShown)
                {
                    _balloonShown = true;
                    _tray.ShowBalloonTip(3000, "自启守护仍在托盘运行",
                        "服务会继续在后台工作。右键托盘图标可管理，双击可打开本窗口。", ToolTipIcon.Info);
                }
                return;
            }
            base.OnFormClosing(e);
        }

        void RealExit()
        {
            _realExit = true;
            if (_timer != null) _timer.Stop();
            _sup.Shutdown();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            Application.Exit();
        }

        // ───────────────────────────────────── 刷新
        class StatusInfo { public string Text = ""; public Color Color = Color.Gray; }

        static StatusInfo Describe(ServiceRuntime rt)
        {
            StatusInfo si = new StatusInfo();
            switch (rt.Status)
            {
                case SvcStatus.Running:
                    if (rt.Def.HealthUrl.Length > 0 && rt.Health == "down") { si.Text = "无响应"; si.Color = Color.FromArgb(190, 110, 0); }
                    else { si.Text = "运行中"; si.Color = Color.FromArgb(0, 130, 60); }
                    break;
                case SvcStatus.Starting: si.Text = "启动中…"; si.Color = Color.FromArgb(190, 110, 0); break;
                case SvcStatus.Unhealthy: si.Text = "无响应"; si.Color = Color.FromArgb(190, 110, 0); break;
                case SvcStatus.Restarting:
                    int left = (int)Math.Max(0, (rt.RestartAt - DateTime.Now).TotalSeconds);
                    si.Text = "等待重启 " + left + "s"; si.Color = Color.FromArgb(190, 110, 0);
                    break;
                case SvcStatus.External: si.Text = "外部实例运行中"; si.Color = Color.FromArgb(30, 80, 170); break;
                case SvcStatus.Failed: si.Text = "异常退出"; si.Color = Color.FromArgb(190, 30, 30); break;
                default: si.Text = "已停止"; si.Color = Color.Gray; break;
            }
            return si;
        }

        static string UptimeText(ServiceRuntime rt)
        {
            if (rt.StartedAt == DateTime.MinValue || !rt.Alive) return "";
            TimeSpan d = rt.Uptime;
            if (d.TotalHours >= 1) return ((int)d.TotalHours) + "h" + d.Minutes.ToString("00") + "m";
            if (d.TotalMinutes >= 1) return ((int)d.TotalMinutes) + "m" + d.Seconds.ToString("00") + "s";
            return ((int)d.TotalSeconds) + "s";
        }

        void RefreshUi() { RefreshUi(false); }

        void RefreshUi(bool rebuild)
        {
            if (_lv == null) return;
            if (rebuild || _lv.Items.Count != _items.Count)
            {
                _lv.BeginUpdate();
                _lv.Items.Clear();
                foreach (ServiceRuntime rt in _items)
                {
                    ListViewItem it = new ListViewItem(rt.Def.Name);
                    it.Tag = rt;
                    it.SubItems.Add("");
                    it.SubItems.Add(rt.Def.Kind);
                    it.SubItems.Add("");
                    it.SubItems.Add("");
                    it.SubItems.Add(rt.Def.HealthUrl.Length > 0 ? rt.Def.HealthUrl : rt.Def.OpenUrl);
                    _lv.Items.Add(it);
                }
                _lv.EndUpdate();
            }

            bool allOk = true; int running = 0;
            Color worst = Color.FromArgb(46, 160, 67);

            for (int i = 0; i < _items.Count && i < _lv.Items.Count; i++)
            {
                ServiceRuntime rt = _items[i];
                ListViewItem it = _lv.Items[i];
                StatusInfo si = Describe(rt);
                it.SubItems[1].Text = si.Text;
                it.SubItems[1].ForeColor = si.Color;
                it.SubItems[3].Text = UptimeText(rt);
                it.SubItems[4].Text = rt.Pid > 0 ? rt.Pid.ToString() : "";
                if (rt.Alive) running++;

                if (rt.Status != SvcStatus.Running && rt.Status != SvcStatus.External) allOk = false;
                worst = Worse(worst, si.Color);
            }

            if (_tray != null)
            {
                Icon ico = allOk ? UiIcons.Green : (running > 0 ? UiIcons.Yellow : UiIcons.Red);
                if (_tray.Icon != ico) _tray.Icon = ico;
                StringBuilder sb = new StringBuilder("自启守护");
                foreach (ServiceRuntime rt in _items)
                {
                    sb.Append("  ").Append(ShortName(rt.Def.Name)).Append(":").Append(Describe(rt).Text);
                }
                string t = sb.ToString();
                _tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            }

            if (_statusText != null)
                _statusText.Text = "共 " + _items.Count + " 个服务，运行中 " + running + "   |   配置: " + _sup.Cfg.FilePath;
        }

        static string ShortName(string n)
        {
            return n.Replace("Desktop Commander", "DC").Replace("Pi Web", "PiWeb");
        }

        static Color Worse(Color a, Color b)
        {
            int ra = Rank(a), rb = Rank(b);
            return ra >= rb ? a : b;
        }

        static int Rank(Color c)
        {
            if (c.R == 190 && c.G < 60) return 3;      // red
            if (c.G > 120 && c.R < 60) return 0;       // green
            if (c.R == 190) return 2;                  // orange
            return 1;                                  // gray/blue
        }

        // ───────────────────────────────────── 操作
        ServiceRuntime Selected()
        {
            if (_lv.SelectedItems.Count == 0) return null;
            return _lv.SelectedItems[0].Tag as ServiceRuntime;
        }

        void WithSelected(Action<ServiceRuntime> act)
        {
            ServiceRuntime rt = Selected();
            if (rt == null) { MessageBox.Show("请先在列表里选中一个服务。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            act(rt);
            RefreshUi();
        }

        void OpenSelected()
        {
            ServiceRuntime rt = Selected();
            if (rt == null) return;
            if (rt.Def.OpenUrl.Length > 0) OpenUrl(rt.Def.OpenUrl);
            else if (rt.Def.HealthUrl.Length > 0) OpenUrl(rt.Def.HealthUrl);
            else MessageBox.Show("这个服务没有配置打开地址。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void AddService()
        {
            ServiceDef d = new ServiceDef();
            d.Id = "service" + (_items.Count + 1);
            d.Name = "新服务";
            d.Kind = "script";
            using (ServiceForm f = new ServiceForm(d, true))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                _sup.Cfg.Services.Add(f.Result);
                _sup.Items.Add(new ServiceRuntime { Def = f.Result });
                SaveAndReload();
            }
        }

        // ── v1.1：快速导入（粘贴 JSON，不用填表单） ─────────────────
        void ImportServiceJson()
        {
            using (Form f = new Form())
            {
                f.Text = "快速导入服务 — 粘贴 JSON";
                f.Width = 780;
                f.Height = 580;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MinimizeBox = false;
                f.ShowInTaskbar = false;

                Label tip = new Label();
                tip.Text = "把一个（或一组）服务定义的 JSON 粘贴到下面，然后选一种保存方式。\r\n字段说明与现成模板见「服务模板.md」。";
                tip.Dock = DockStyle.Top;
                tip.Height = 44;
                tip.Padding = new Padding(10, 10, 10, 0);

                TextBox box = new TextBox();
                box.Multiline = true;
                box.ScrollBars = ScrollBars.Both;
                box.WordWrap = false;
                box.Dock = DockStyle.Fill;
                box.Font = new Font("Consolas", 9.5f);
                box.AcceptsTab = true;

                Panel bar = new Panel();
                bar.Dock = DockStyle.Bottom;
                bar.Height = 48;

                Button bCfg = new Button();
                bCfg.Text = "写入 config.json";
                bCfg.Width = 140;
                bCfg.Left = 10;
                bCfg.Top = 10;

                Button bDir = new Button();
                bDir.Text = "存为 services.d 文件";
                bDir.Width = 160;
                bDir.Left = 158;
                bDir.Top = 10;

                Button bCancel = new Button();
                bCancel.Text = "取消";
                bCancel.Width = 80;
                bCancel.Left = 326;
                bCancel.Top = 10;
                bCancel.DialogResult = DialogResult.Cancel;

                bar.Controls.Add(bCfg);
                bar.Controls.Add(bDir);
                bar.Controls.Add(bCancel);

                bCfg.Click += delegate
                {
                    List<ServiceDef> list = ParseServiceJson(box.Text);
                    if (list == null) return;
                    foreach (ServiceDef s in list)
                    {
                        s.SourceFile = "";
                        _sup.Cfg.Services.Add(s);
                        _sup.Items.Add(new ServiceRuntime { Def = s });
                    }
                    SaveAndReload();
                    f.DialogResult = DialogResult.OK;
                    f.Close();
                };

                bDir.Click += delegate
                {
                    List<ServiceDef> list = ParseServiceJson(box.Text);
                    if (list == null) return;
                    string dir = "";
                    try { dir = Path.GetDirectoryName(Path.GetFullPath(_sup.Cfg.FilePath)); } catch { }
                    if (string.IsNullOrEmpty(dir)) { MessageBox.Show("找不到配置目录。"); return; }
                    string sdir = Path.Combine(dir, "services.d");
                    try { Directory.CreateDirectory(sdir); } catch { }
                    string baseName = (list[0].Id != null && list[0].Id.Length > 0) ? list[0].Id : "service";
                    foreach (char bad in Path.GetInvalidFileNameChars()) baseName = baseName.Replace(bad, '_');
                    string file = Path.Combine(sdir, baseName + ".json");
                    try
                    {
                        File.WriteAllText(file, box.Text, new UTF8Encoding(false));
                        MessageBox.Show("已保存到：\r\n" + file + "\r\n\r\n点「重新加载配置」或重启托盘后生效。", "导入成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        f.DialogResult = DialogResult.OK;
                        f.Close();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("保存失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                };

                f.Controls.Add(box);
                f.Controls.Add(bar);
                f.Controls.Add(tip);
                f.ShowDialog(this);
            }
        }

        /// <summary>把粘贴的 JSON 解析成服务（支持单个对象或对象数组）。</summary>
        List<ServiceDef> ParseServiceJson(string text)
        {
            if (text == null || text.Trim().Length == 0)
            {
                MessageBox.Show("请先粘贴 JSON。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }
            try
            {
                JavaScriptSerializer js = new JavaScriptSerializer();
                js.MaxJsonLength = 8 * 1024 * 1024;
                object o = js.DeserializeObject(text.Trim());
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
                if (defs.Count == 0)
                {
                    MessageBox.Show("JSON 里没有可识别的服务定义（应为对象或对象数组）。", "格式不对", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }
                List<ServiceDef> list = new List<ServiceDef>();
                foreach (Dictionary<string, object> d in defs)
                    list.Add(Config.ParseService(d, _sup.Cfg.Services.Count + list.Count));
                return list;
            }
            catch (Exception ex)
            {
                MessageBox.Show("JSON 解析失败：\r\n" + ex.Message, "格式错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }
        }

        void OpenServiceDir()
        {
            string dir = "";
            try { dir = Path.GetDirectoryName(Path.GetFullPath(_sup.Cfg.FilePath)); } catch { }
            if (string.IsNullOrEmpty(dir)) return;
            string sdir = Path.Combine(dir, "services.d");
            try { if (!Directory.Exists(sdir)) Directory.CreateDirectory(sdir); } catch { }
            OpenFolder(sdir);
        }

        void EditService()
        {
            ServiceRuntime rt = Selected();
            if (rt == null) { MessageBox.Show("请先选中要编辑的服务。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (rt.Def.SourceFile.Length > 0)
            {
                MessageBox.Show("这个服务来自 services.d 目录，请直接编辑文件：\r\n" + rt.Def.SourceFile, "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (ServiceForm f = new ServiceForm(rt.Def.Clone(), false))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                if (rt.Alive) _sup.Stop(rt);
                int idx = _sup.Cfg.Services.IndexOf(rt.Def);
                if (idx >= 0) _sup.Cfg.Services[idx] = f.Result;
                rt.Def = f.Result;
                rt.RestartCount = 0;
                rt.Status = SvcStatus.Stopped;
                SaveAndReload();
            }
        }

        void DeleteService()
        {
            ServiceRuntime rt = Selected();
            if (rt == null) return;
            if (rt.Def.SourceFile.Length > 0)
            {
                if (MessageBox.Show("「" + rt.Def.Name + "」来自 services.d 目录。\r\n要删除对应的文件吗？\r\n\r\n" + rt.Def.SourceFile,
                        "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                try { File.Delete(rt.Def.SourceFile); }
                catch (Exception ex) { MessageBox.Show("删除文件失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
                if (rt.Alive) _sup.Stop(rt);
                _sup.Cfg.Services.Remove(rt.Def);
                _sup.Items.Remove(rt);
                ReloadConfig();
                return;
            }
            if (MessageBox.Show("删除服务「" + rt.Def.Name + "」？\r\n（只会从配置里移除，不会卸载对应的程序）", "确认",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (rt.Alive) _sup.Stop(rt);
            _sup.Cfg.Services.Remove(rt.Def);
            _sup.Items.Remove(rt);
            SaveAndReload();
        }

        void MoveService(int delta)
        {
            ServiceRuntime rt = Selected();
            if (rt == null) return;
            int i = _sup.Items.IndexOf(rt);
            int j = i + delta;
            if (j < 0 || j >= _sup.Items.Count) return;
            _sup.Items.RemoveAt(i); _sup.Items.Insert(j, rt);
            ServiceDef d = _sup.Cfg.Services[i];
            _sup.Cfg.Services.RemoveAt(i); _sup.Cfg.Services.Insert(j, d);
            SaveAndReload();
            if (j < _lv.Items.Count) { _lv.Items[j].Selected = true; _lv.Items[j].Focused = true; }
        }

        void SaveAndReload()
        {
            try { _sup.Cfg.Save(); }
            catch (Exception ex) { MessageBox.Show("保存配置失败: " + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            RefreshUi(true);
        }

        void ReloadConfig()
        {
            try
            {
                Config c = Config.Load(_sup.Cfg.FilePath);
                if (c.LastError.Length > 0) { MessageBox.Show("读取配置失败: " + c.LastError, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
                MessageBox.Show("配置已重新加载。\r\n注意：新加/改动的服务需要手动启动，或重启程序让自启生效。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                _sup.Cfg = c;
                _sup.Items.Clear();
                foreach (ServiceDef d in c.Services) _sup.Items.Add(new ServiceRuntime { Def = d });
                RefreshUi(true);
            }
            catch (Exception ex) { MessageBox.Show("重新加载失败: " + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        void RegisterTaskOnly()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                Installer.CreateTask(sb);
                string s = sb.ToString().Trim();
                if (s.Length > 0) MessageBox.Show(s, "开机自启", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { MessageBox.Show("启用失败: " + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        void UnregisterTaskOnly()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/delete /tn \"" + Installer.TaskName + "\" /f");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                Process.Start(psi).WaitForExit(8000);
            }
            catch (Exception ex) { MessageBox.Show("关闭失败: " + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        void DoInstall()
        {
            if (MessageBox.Show("把程序安装到系统？\r\n\r\n· 复制到 " + Installer.InstallDir + "\r\n· 注册开机自启\r\n· 创建开始菜单/桌面快捷方式\r\n· 登记到「设置 → 应用」",
                    "安装", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            string log = Installer.Install(true, false);
            MessageBox.Show(log, "安装结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
            if (File.Exists(Installer.InstalledExe))
            {
                if (MessageBox.Show("已安装。现在切换到安装版运行？\r\n（当前进程会退出，托盘由安装版接管）", "切换",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    _realExit = true;
                    _sup.Shutdown();
                    if (_tray != null) _tray.Visible = false;
                    ProcessStartInfo psi = new ProcessStartInfo(Installer.InstalledExe, "--tray");
                    psi.UseShellExecute = false;
                    psi.WorkingDirectory = Installer.InstallDir;
                    Process.Start(psi);
                    Application.Exit();
                }
            }
        }

        void DoUninstall()
        {
            if (!File.Exists(Installer.InstalledExe))
            {
                MessageBox.Show("当前不是安装版运行，无需卸载。\r\n（安装目录里没有找到 PiAgentTray.exe）", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (MessageBox.Show("从系统卸载？\r\n\r\n会停止所有服务、删除开机自启、快捷方式和应用列表登记。\r\n配置文件可选择保留。",
                    "卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            bool keepCfg = MessageBox.Show("要保留 config.json（下次重装可直接复用）吗？\r\n选「否」将一并删除。", "配置",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

            _realExit = true;
            _sup.Shutdown();
            if (_tray != null) _tray.Visible = false;
            string log = Installer.Uninstall(!keepCfg);
            MessageBox.Show(log, "卸载结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Application.Exit();
        }

        void ShowHelp()
        {
            string msg =
                "1. 每个服务一行：绿=运行中，黄=启动中/无响应，红=异常退出。\r\n\r\n" +
                "2. 添加服务：点「添加」，按类型选：\r\n" +
                "   · npm 包 —— 填包名即可（如 @agegr/pi-web），优先用全局安装，没装则回退 npx\r\n" +
                "   · node 脚本 —— 填 .js 入口路径\r\n" +
                "   · 脚本文件 —— .bat / .cmd / .ps1 / .py，自动无窗口启动\r\n" +
                "   · 自定义命令 —— 任意命令行\r\n\r\n" +
                "3. 关窗口 = 最小化到托盘，服务继续跑；彻底退出请用「服务 → 退出」。\r\n\r\n" +
                "4. 安装到系统后：开机登录延迟 30 秒自动在托盘运行。\r\n\r\n" +
                "5. 日志在 %LOCALAPPDATA%\\PiAgent\\logs，每个服务每天一个文件。";
            MessageBox.Show(msg, "使用说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        static void OpenFolder(string dir)
        {
            try { if (Directory.Exists(dir)) Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
        }

        static void OpenFile(string file)
        {
            try { if (File.Exists(file)) Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); } catch { }
        }
    }
}
