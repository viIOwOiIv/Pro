using System;
using System.IO;
using Microsoft.Win32;

namespace PsuUpload {

// 开机自启：只写 HKCU\...\Run，不碰 HKLM，不需要管理员。
// 为什么不写任务计划：Run 键是用户能一眼看见、右键就能删的东西；
// 任务计划藏在别处，玩家卸载完会留下一个没人知道的条目。
static class Autostart {

    const string RunKey  = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "PsuUpload";

    // 玩家在托盘菜单里主动取消过 —— 记住这个决定，下次启动不要又偷偷加回去。
    static string DeclinedFile() {
        return Path.Combine(Paths.DataDir(), "autostart-declined");
    }

    public static bool IsOn() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, false)) {
                if (k == null) return false;
                var v = k.GetValue(ValueName) as string;
                return !string.IsNullOrEmpty(v);
            }
        } catch { return false; }
    }

    public static bool HasDeclined() {
        try { return File.Exists(DeclinedFile()); } catch { return false; }
    }

    // 拿当前进程的可执行文件路径。单文件发布时 Assembly.Location 是空的，
    // 必须用 Environment.ProcessPath（net6+ 才有）。
    static string ExePath() {
        try {
            var p = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(p)) return p;
        } catch { }
        string dir = AppContext.BaseDirectory;
        if (string.IsNullOrEmpty(dir)) dir = Directory.GetCurrentDirectory();
        return Path.Combine(dir, "PsuUpload.exe");
    }

    public static bool Enable(out string err) {
        err = null;
        try {
            string exe = ExePath();
            if (!File.Exists(exe)) { err = "找不到自己的 exe：" + exe; return false; }
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey, true)) {
                if (k == null) { err = "打不开 HKCU Run 键"; return false; }
                k.SetValue(ValueName, "\"" + exe + "\" --serve --no-console", RegistryValueKind.String);
            }
            // 玩家主动开了，就把「我拒绝过」这个记号清掉
            try { if (File.Exists(DeclinedFile())) File.Delete(DeclinedFile()); } catch { }
            return true;
        } catch (Exception e) { err = e.GetType().Name + ": " + e.Message; return false; }
    }

    public static bool Disable(out string err, bool remember) {
        err = null;
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true)) {
                if (k != null) k.DeleteValue(ValueName, false);
            }
            if (remember) {
                try { File.WriteAllText(DeclinedFile(), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), new System.Text.UTF8Encoding(false)); } catch { }
            }
            return true;
        } catch (Exception e) { err = e.GetType().Name + ": " + e.Message; return false; }
    }
}

}
