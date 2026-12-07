using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace PsuUpload {

// 托盘图标。存在的唯一理由：常驻程序如果没有可见的「退出」入口，
// 玩家就只能去任务管理器杀——那不是「可取消」，那是「藏起来了」。
sealed class Tray : IDisposable {

    readonly NotifyIcon _icon;
    readonly Action<string> _log;
    readonly Control _marshal;      // 用来把工作线程的日志切回 UI 线程

    ToolStripMenuItem _autoItem;
    ToolStripMenuItem _steamItem;
    ToolStripMenuItem _pipeItem;

    public Tray(Action<string> log) {
        _log = log;
        _marshal = new Control();
        _marshal.CreateControl();   // 拿一个句柄，才能 BeginInvoke

        var menu = new ContextMenuStrip();

        _steamItem = new ToolStripMenuItem("Steam：检测中…") { Enabled = false };
        _pipeItem  = new ToolStripMenuItem("游戏连接：等待中…") { Enabled = false };
        menu.Items.Add(_steamItem);
        menu.Items.Add(_pipeItem);
        menu.Items.Add(new ToolStripSeparator());

        _autoItem = new ToolStripMenuItem("开机自动启动", null, OnToggleAutostart);
        menu.Items.Add(_autoItem);

        menu.Items.Add(new ToolStripMenuItem("打开上传记录", null, (s, e) => OpenHistory()));
        menu.Items.Add(new ToolStripMenuItem("打开数据目录", null, (s, e) => OpenDataDir()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, (s, e) => Quit()));

        _icon = new NotifyIcon {
            Icon = MakeIcon(),
            Text = "工坊上传器 · 常驻中",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (s, e) => OpenHistory();

        RefreshAutostartLabel();
    }

    // 没有 .ico 资源，直接画一个：蓝底 + 白色向上箭头（= 上传）
    static Icon MakeIcon() {
        using (var bmp = new Bitmap(32, 32)) {
            using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(Color.FromArgb(60, 140, 230)))
                    g.FillEllipse(b, 0, 0, 31, 31);
                using (var pen = new Pen(Color.White, 3.2f) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round }) {
                    g.DrawLine(pen, 16, 23, 16, 10);
                    g.DrawLine(pen, 16, 10, 10, 16);
                    g.DrawLine(pen, 16, 10, 22, 16);
                }
            }
            IntPtr h = bmp.GetHicon();
            try { return (Icon)Icon.FromHandle(h).Clone(); }
            finally { Native.DestroyIcon(h); }
        }
    }

    void RefreshAutostartLabel() {
        try {
            bool on = Autostart.IsOn();
            _autoItem.Checked = on;
            _autoItem.Text = on ? "开机自动启动（已开）" : "开机自动启动";
        } catch { }
    }

    void OnToggleAutostart(object sender, EventArgs e) {
        string err;
        if (Autostart.IsOn()) {
            // 玩家主动关掉 —— 记一笔，下次开机别再自己加回来
            if (Autostart.Disable(out err, remember: true)) _log("已关闭开机自启（记住了，不会自己加回来）");
            else _log("[!] 关闭自启失败：" + err);
        } else {
            if (Autostart.Enable(out err)) _log("已开启开机自启");
            else {
                _log("[!] 开启自启失败：" + err);
                MessageBox.Show("写注册表失败：\n" + err, "工坊上传器",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        RefreshAutostartLabel();
    }

    // 从别的线程更新托盘文字 / 弹气泡，一律走这个
    public void Update(string steamText, string pipeText) {
        try {
            _marshal.BeginInvoke((Action)(() => {
                if (steamText != null) _steamItem.Text = steamText;
                if (pipeText != null) _pipeItem.Text = pipeText;
            }));
        } catch { }
    }

    public void Balloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info) {
        try {
            _marshal.BeginInvoke((Action)(() => {
                _icon.BalloonTipTitle = title;
                _icon.BalloonTipText = text;
                _icon.BalloonTipIcon = icon;
                _icon.ShowBalloonTip(4000);
            }));
        } catch { }
    }

    static void OpenHistory() {
        try {
            string f = Paths.HistoryFile();
            if (!File.Exists(f)) {
                MessageBox.Show("还没有上传记录。\n\n在游戏里点模组列表底部的【上传到创意工坊】按钮试试。",
                    "工坊上传器", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Process.Start(new ProcessStartInfo("notepad.exe", "\"" + f + "\"") { UseShellExecute = true });
        } catch (Exception e) {
            MessageBox.Show("打不开记录文件：" + e.Message, "工坊上传器");
        }
    }

    static void OpenDataDir() {
        try { Process.Start(new ProcessStartInfo(Paths.DataDir()) { UseShellExecute = true }); }
        catch (Exception e) { MessageBox.Show("打不开目录：" + e.Message, "工坊上传器"); }
    }

    bool _quitting;

    void Quit() {
        if (_quitting) return;
        _quitting = true;
        _log("收到退出请求");
        try { _icon.Visible = false; } catch { }
        Application.Exit();
    }

    public void Dispose() {
        try { _icon.Visible = false; _icon.Dispose(); } catch { }
        try { _marshal.Dispose(); } catch { }
    }

    static class Native {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr h);
    }
}

}
