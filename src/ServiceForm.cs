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
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace PiAgent
{
    /// <summary>添加 / 编辑服务对话框。按「类型」动态显示需要填的字段。</summary>
    public class ServiceForm : Form
    {
        public ServiceDef Result;

        readonly ServiceDef _d;
        readonly bool _isNew;

        TextBox _name, _package, _entry, _script, _command, _args, _workDir, _health, _open, _grace;
        ComboBox _kind;
        CheckBox _auto;
        Label _hint;
        int _y = 14;

        static readonly string[] KindLabels = { "npm 包（npx）", "node 脚本（.js）", "脚本文件（.bat/.ps1/.py）", "自定义命令" };
        static readonly string[] KindValues = { "npx", "node", "script", "exe" };

        public ServiceForm(ServiceDef d, bool isNew)
        {
            _d = d; _isNew = isNew;
            Text = isNew ? "添加服务" : "编辑服务 — " + d.Name;
            Width = 600; Height = 560;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false; MinimizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9f);
            ShowInTaskbar = false;

            _name = AddText("名称", d.Name);
            _kind = AddCombo("类型", KindLabels);
            int idx = Array.IndexOf(KindValues, d.Kind); if (idx < 0) idx = 2;
            _kind.SelectedIndex = idx;
            _kind.SelectedIndexChanged += delegate { UpdateVisibility(); };

            _package = AddText("包名", d.Package);
            _entry = AddTextWithBrowse("入口 JS", d.Entry, "js");
            _script = AddTextWithBrowse("脚本路径", d.Script, "script");
            _command = AddText("命令", d.Command);
            _args = AddText("参数", d.Args);
            _workDir = AddTextWithBrowse("工作目录", d.WorkDir, "folder");
            _health = AddText("探活地址", d.HealthUrl);
            _open = AddText("打开地址", d.OpenUrl);
            _grace = AddText("启动宽限(秒)", d.GraceSec.ToString());

            _auto = new CheckBox();
            _auto.Text = "开机 / 启动时自动运行";
            _auto.Checked = d.Autostart;
            _auto.Left = 130; _auto.Top = _y; _auto.Width = 300;
            Controls.Add(_auto);
            _y += 34;

            _hint = new Label();
            _hint.Left = 130; _hint.Top = _y; _hint.Width = 440; _hint.Height = 44;
            _hint.ForeColor = Color.FromArgb(90, 90, 90);
            Controls.Add(_hint);
            _y += 50;

            Button ok = new Button();
            ok.Text = "确定"; ok.Width = 88; ok.Height = 30;
            ok.Left = Width - 210; ok.Top = _y;
            ok.DialogResult = DialogResult.OK;
            ok.Click += delegate { if (!Collect()) { DialogResult = DialogResult.None; } };
            Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "取消"; cancel.Width = 88; cancel.Height = 30;
            cancel.Left = Width - 110; cancel.Top = _y;
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
            UpdateVisibility();
        }

        // ───────────────────────────────────── 布局小工具
        TextBox AddText(string label, string value)
        {
            Label lb = new Label();
            lb.Text = label; lb.Left = 16; lb.Top = _y + 4; lb.Width = 106;
            Controls.Add(lb);

            TextBox tb = new TextBox();
            tb.Left = 130; tb.Top = _y; tb.Width = 440;
            tb.Text = value == null ? "" : value;
            Controls.Add(tb);
            _y += 32;
            return tb;
        }

        TextBox AddTextWithBrowse(string label, string value, string mode)
        {
            TextBox tb = AddText(label, value);
            tb.Width = 358;

            Button b = new Button();
            b.Text = "浏览…"; b.Width = 74; b.Height = 24;
            b.Left = 496; b.Top = tb.Top - 1;
            b.Click += delegate
            {
                if (mode == "folder")
                {
                    FolderBrowserDialog fd = new FolderBrowserDialog();
                    if (fd.ShowDialog(this) == DialogResult.OK) tb.Text = fd.SelectedPath;
                    return;
                }
                OpenFileDialog od = new OpenFileDialog();
                if (mode == "js") od.Filter = "脚本 (*.js;*.mjs;*.cjs)|*.js;*.mjs;*.cjs|所有文件 (*.*)|*.*";
                else od.Filter = "可执行/脚本 (*.bat;*.cmd;*.ps1;*.py;*.exe;*.js)|*.bat;*.cmd;*.ps1;*.py;*.exe;*.js|所有文件 (*.*)|*.*";
                if (od.ShowDialog(this) == DialogResult.OK) tb.Text = od.FileName;
            };
            Controls.Add(b);
            return tb;
        }

        ComboBox AddCombo(string label, string[] items)
        {
            Label lb = new Label();
            lb.Text = label; lb.Left = 16; lb.Top = _y + 4; lb.Width = 106;
            Controls.Add(lb);

            ComboBox cb = new ComboBox();
            cb.Left = 130; cb.Top = _y; cb.Width = 440;
            cb.DropDownStyle = ComboBoxStyle.DropDownList;
            cb.Items.AddRange(items);
            Controls.Add(cb);
            _y += 32;
            return cb;
        }

        void UpdateVisibility()
        {
            string kind = KindValues[_kind.SelectedIndex];
            bool npx = kind == "npx", node = kind == "node", script = kind == "script", exe = kind == "exe";

            _package.Enabled = _package.Visible = npx;
            _entry.Enabled = _entry.Visible = node;
            _script.Enabled = _script.Visible = script;
            _command.Enabled = _command.Visible = exe;
            _args.Enabled = _args.Visible = !exe;
            EnabledBrowse(_entry, node);
            EnabledBrowse(_script, script);
            EnabledBrowse(_workDir, true);

            if (npx) _hint.Text = "例：@agegr/pi-web —— 优先用「npm i -g」装好的版本，没装才回退 npx --yes pkg@latest。";
            else if (node) _hint.Text = "填 .js 入口路径；相对路径按工作目录解析。用当前 node.exe 启动。";
            else if (script) _hint.Text = "支持 .bat / .cmd / .ps1 / .py / .exe，自动选择解释器并无窗口启动，输出写日志。";
            else _hint.Text = "任意命令行，第一段作为可执行文件（含空格请用引号），其余作为参数。";
        }

        void EnabledBrowse(TextBox tb, bool on)
        {
            foreach (Control c in Controls)
            {
                Button b = c as Button;
                if (b != null && b.Top == tb.Top - 1 && b.Left == 496) b.Enabled = b.Visible = on;
            }
        }

        bool Collect()
        {
            if (_name.Text.Trim().Length == 0) { MessageBox.Show("请填写名称。", "提示"); return false; }
            ServiceDef d = _isNew ? new ServiceDef() : _d.Clone();
            d.Name = _name.Text.Trim();
            if (_isNew) d.Id = SanitizeId(d.Name);
            d.Kind = KindValues[_kind.SelectedIndex];
            d.Package = _package.Text.Trim();
            d.Entry = _entry.Text.Trim();
            d.Script = _script.Text.Trim();
            d.Command = _command.Text.Trim();
            d.Args = _args.Text.Trim();
            d.WorkDir = _workDir.Text.Trim();
            d.HealthUrl = _health.Text.Trim();
            d.OpenUrl = _open.Text.Trim();
            d.Autostart = _auto.Checked;
            int g;
            d.GraceSec = int.TryParse(_grace.Text.Trim(), out g) && g > 0 ? g : 20;

            if (d.Kind == "npx" && d.Package.Length == 0) { MessageBox.Show("请填写包名。", "提示"); return false; }
            if (d.Kind == "node" && d.Entry.Length == 0) { MessageBox.Show("请填写入口 JS 路径。", "提示"); return false; }
            if (d.Kind == "script" && d.Script.Length == 0) { MessageBox.Show("请选择脚本路径。", "提示"); return false; }
            if (d.Kind == "exe" && d.Command.Length == 0) { MessageBox.Show("请填写命令。", "提示"); return false; }

            try
            {
                string f, a, disp;
                Cmd.Resolve(d, out f, out a, out disp);
            }
            catch (Exception ex) { MessageBox.Show("命令解析失败: " + ex.Message, "错误"); return false; }

            Result = d;
            return true;
        }

        static string SanitizeId(string name)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (char c in name.ToLowerInvariant())
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '-') sb.Append('-');
            }
            string s = sb.ToString().Trim('-');
            if (s.Length == 0) s = "service";
            return s + "-" + DateTime.Now.ToString("HHmmss");
        }
    }
}
