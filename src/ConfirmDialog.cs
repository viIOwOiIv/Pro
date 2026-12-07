using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PsuUpload {

// 上传确认窗口 —— 整个方案唯一的安全边界
//
// 为什么必须是这个 exe 自己弹窗，而不是游戏里弹：
//   游戏进程加载了玩家的所有模组，其中包括可能恶意的那个。
//   游戏里显示的确认信息，无法保证没被模组改过，也无法保证点击没被劫持。
//   所以「授权」这件事必须发生在游戏进程之外。
//
// 这个窗口显示的东西，全部来自上传器自己算出来的事实：
//   · 内容哈希 —— 玩家确认的是这一串字节，不是某个目录名
//   · 目标物品当前信息 —— 从 Steam 现查，不是请求里带来的
//   · 文件清单 —— 从暂存副本列，不是从源目录列
//
// 默认按钮是「取消」，回车不会误确认。超时自动取消。

sealed class ConfirmRequest {
    public string ModName, ModId, ModVersion;
    public string SourceDir;            // 只用于展示
    public ulong  TargetItemId;         // 0 = 新建
    public string TargetItemTitle;      // 从 Steam 现查；拿不到就 null
    public string TargetItemOwner;      // 同上
    public int    CurrentVisibility;    // -1 = 不知道（新建）
    public int    RequestedVisibility;  // 请求里的
    public string ContentHash;
    public long   TotalBytes;
    public List<Snapshot.SnapshotFile> Files;
    public string RequesterNote;        // 请求方附的一句话（不可信，只作参考）
    public string SteamPersona;         // 当前登录的 Steam 账号名
    public ulong  SteamId;              // 当前登录的 SteamID
    public int    TimeoutSeconds = 60;
}

static class ConfirmDialog {

    // 返回 true 才允许继续上传。任何异常 / 超时 / 关窗 = false。
    public static bool Ask(ConfirmRequest r) {
        try {
            Application.EnableVisualStyles();
            using (var f = Build(r)) {
                var result = f.ShowDialog();
                return result == DialogResult.OK;
            }
        } catch (Exception e) {
            // 弹不出来就不能传 —— 失败即拒绝
            try {
                MessageBox.Show("确认窗口打不开，已取消本次上传。\n\n" + e.Message,
                    "上传已取消", MessageBoxButtons.OK, MessageBoxIcon.Error);
            } catch { }
            return false;
        }
    }

    static Form Build(ConfirmRequest r) {
        bool isNew = r.TargetItemId == 0;
        bool goingPublic = r.RequestedVisibility == 0;
        bool isUpdate = !isNew;
        bool publicItem = isUpdate && r.CurrentVisibility == 0;

        var f = new Form();
        f.Text = isNew ? "新建工坊物品 —— 请确认" : "更新工坊物品 —— 请确认";
        f.FormBorderStyle = FormBorderStyle.FixedDialog;
        f.MaximizeBox = false;
        f.MinimizeBox = false;
        f.StartPosition = FormStartPosition.CenterScreen;
        f.TopMost = true;
        f.ShowInTaskbar = true;
        f.ClientSize = new Size(760, 712);
        f.BackColor = Color.FromArgb(28, 30, 36);
        f.ForeColor = Color.FromArgb(228, 230, 235);
        f.Font = new Font("Microsoft YaHei UI", 9.5f);

        int y = 14;

        // ── 标题 ──
        var title = new Label {
            Text = isNew ? "即将【新建】一个工坊物品" : "即将【更新】一个已有的工坊物品",
            Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold),
            ForeColor = goingPublic ? Color.FromArgb(255, 176, 96) : Color.FromArgb(150, 210, 255),
            AutoSize = true, Location = new Point(20, y)
        };
        f.Controls.Add(title);
        y += 38;

        if (publicItem) {
            var warn = new Label {
                Text = "⚠ 这个物品当前是【公开】的。你的更新会直接推送给所有订阅者。",
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(255, 110, 110),
                AutoSize = true, Location = new Point(20, y)
            };
            f.Controls.Add(warn);
            y += 30;
        }

        // ── 主体信息 ──
        var info = new TextBox {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(20, 22, 27),
            ForeColor = Color.FromArgb(215, 220, 228),
            Font = new Font("Consolas", 9.5f),
            Location = new Point(20, y), Size = new Size(720, 350)
        };
        info.Text = BuildInfoText(r, isNew, publicItem);
        f.Controls.Add(info);
        y += 360;

        // ── 文件清单 ──
        var lbl = new Label { Text = "要上传的文件（" + r.Files.Count + " 个，共 " + Size(r.TotalBytes) + "）：",
                              AutoSize = true, Location = new Point(20, y), ForeColor = Color.FromArgb(160, 168, 180) };
        f.Controls.Add(lbl);
        y += 22;

        var list = new ListView {
            View = View.Details, FullRowSelect = true, GridLines = false,
            Location = new Point(20, y), Size = new Size(720, 130),
            BackColor = Color.FromArgb(20, 22, 27), ForeColor = Color.FromArgb(200, 206, 216),
            BorderStyle = BorderStyle.FixedSingle, HeaderStyle = ColumnHeaderStyle.Nonclickable,
            Font = new Font("Consolas", 9f)
        };
        list.Columns.Add("文件", 340);
        list.Columns.Add("大小", 80, HorizontalAlignment.Right);
        list.Columns.Add("SHA-256（前 24 位）", 280);
        foreach (var x in r.Files.OrderBy(x => x.Rel, StringComparer.OrdinalIgnoreCase)) {
            var it = new ListViewItem(x.Rel);
            it.SubItems.Add(Size(x.Size));
            it.SubItems.Add(x.Sha256.Substring(0, 24) + "…");
            it.ToolTipText = x.Sha256;
            list.Items.Add(it);
        }
        f.Controls.Add(list);
        y += 140;

        // ── 关键：内容哈希 ──
        var hashLbl = new Label {
            Text = "内容指纹（确认的就是这一串）：",
            AutoSize = true, Location = new Point(20, y), ForeColor = Color.FromArgb(160, 168, 180)
        };
        f.Controls.Add(hashLbl);
        y += 20;

        var hashBox = new TextBox {
            Text = r.ContentHash, ReadOnly = true,
            Font = new Font("Consolas", 10.5f, FontStyle.Bold),
            BackColor = Color.FromArgb(20, 22, 27), ForeColor = Color.FromArgb(150, 230, 170),
            BorderStyle = BorderStyle.FixedSingle,
            Location = new Point(20, y), Size = new Size(720, 26)
        };
        f.Controls.Add(hashBox);
        y += 36;

        // ── 倒计时 + 按钮 ──
        var countdown = new Label {
            AutoSize = true, Location = new Point(20, y + 6),
            ForeColor = Color.FromArgb(150, 156, 168), Font = new Font("Microsoft YaHei UI", 9f)
        };
        f.Controls.Add(countdown);

        var btnCancel = new Button {
            Text = "取消（默认）", DialogResult = DialogResult.Cancel,
            Size = new Size(150, 36), Location = new Point(440, y)
        };
        var btnOk = new Button {
            Text = "确认上传", DialogResult = DialogResult.OK,
            Size = new Size(150, 36), Location = new Point(600, y),
            BackColor = goingPublic ? Color.FromArgb(150, 60, 50) : Color.FromArgb(50, 90, 140),
            ForeColor = Color.White, FlatStyle = FlatStyle.Flat
        };
        btnOk.FlatAppearance.BorderSize = 0;
        f.Controls.Add(btnCancel);
        f.Controls.Add(btnOk);

        f.CancelButton = btnCancel;
        f.AcceptButton = null;   // 回车不触发确认

        int left = r.TimeoutSeconds;
        var timer = new Timer { Interval = 1000 };
        timer.Tick += (s, e) => {
            left--;
            countdown.Text = "超过 " + Math.Max(0, left) + " 秒没确认，自动取消。";
            if (left <= 0) { timer.Stop(); f.DialogResult = DialogResult.Cancel; f.Close(); }
        };
        countdown.Text = "超过 " + left + " 秒没确认，自动取消。";
        timer.Start();
        f.FormClosed += (s, e) => timer.Stop();

        // 一开始把焦点放在取消上
        f.Shown += (s, e) => btnCancel.Focus();

        return f;
    }

    static string BuildInfoText(ConfirmRequest r, bool isNew, bool publicItem) {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("操作账号    " + (r.SteamPersona ?? "?") + "  (" + r.SteamId + ")");
        sb.AppendLine("模组        " + r.ModName);
        sb.AppendLine("模组 ID     " + r.ModId);
        sb.AppendLine("版本        " + (string.IsNullOrEmpty(r.ModVersion) ? "(未写)" : r.ModVersion));
        sb.AppendLine("源目录      " + r.SourceDir);
        sb.AppendLine();
        if (isNew) {
            sb.AppendLine("目标        新建物品（上传后由 Steam 分配 ID）");
            sb.AppendLine("可见性      " + VisText(r.RequestedVisibility));
        } else {
            sb.AppendLine("目标物品    " + r.TargetItemId);
            sb.AppendLine("物品标题    " + (r.TargetItemTitle ?? "（读不到，Steam 未连接）"));
            sb.AppendLine("物品作者    " + (r.TargetItemOwner ?? "（读不到）"));
            sb.AppendLine("当前可见性  " + VisText(r.CurrentVisibility) + "（更新不会改这一项）");
        }
        sb.AppendLine();
        sb.AppendLine("── 谁会在意这次上传 ─────────────────────────");
        if (isNew) {
            sb.AppendLine("这是个新物品，暂时没有订阅者。可见性 " + VisText(r.RequestedVisibility)
                          + " 时，只有你自己（或被分享的人）能看到。");
        } else if (publicItem) {
            sb.AppendLine("★ 这个物品是公开的，有订阅者。你确认之后，他们下次启动游戏就会收到新版本。");
            sb.AppendLine("  如果你不是这个物品的作者，或者你不确定这是谁的物品 —— 请点取消。");
        } else {
            sb.AppendLine("这个物品不是公开的，暂时不会推给别人。");
        }
        if (!string.IsNullOrEmpty(r.RequesterNote)) {
            sb.AppendLine();
            sb.AppendLine("── 请求方附言（来自游戏进程，未经核实，只作参考）──");
            sb.AppendLine(r.RequesterNote);
        }
        return sb.ToString();
    }

    static string VisText(int v) {
        switch (v) {
            case 0: return "公开";
            case 1: return "仅好友";
            case 2: return "隐藏";
            case 3: return "未列出";
            case -1: return "（未知）";
            default: return "未知(" + v + ")";
        }
    }

    static string Size(long b) {
        if (b < 1024) return b + " B";
        if (b < 1024 * 1024) return (b / 1024.0).ToString("0.0") + " KB";
        return (b / 1024.0 / 1024.0).ToString("0.00") + " MB";
    }
}
}
