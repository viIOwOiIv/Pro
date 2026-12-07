using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace PsuUpload {

sealed class ModEntry {
    public string Folder;            // 绝对路径，已 GetFullPath 规范化
    public string Id;                // manifest <ID>
    public string Name;
    public string Version;
    public string Author;
    public bool   FromWorkshop;      // 来自工坊 content 目录
    public string WorkshopFolderName;// 工坊目录名（= PublishedFileId），本地模组为空
    public string Label { get { return Name + "  (" + Id + ")"; } }
}

// 模组库：只认 Steam 库里的两个根目录。
// 设计前提：外部（游戏进程）只能给 <ID> 字符串，永远不能给路径。
// 路径由这里自己拼、自己验，验不过就不认。
static class ModLibrary {

    const string GameFolderName = "Probably Stolen";
    const uint   AppId          = 4348910;

    // ── 找 Steam 库 ─────────────────────────────────────────────
    public static List<string> SteamLibraries() {
        var libs = new List<string>();
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) {
                string sp = k == null ? null : k.GetValue("SteamPath") as string;
                if (!string.IsNullOrEmpty(sp)) {
                    sp = Path.GetFullPath(sp.Replace('/', '\\'));
                    libs.Add(sp);
                    string vdf = Path.Combine(sp, "steamapps", "libraryfolders.vdf");
                    if (File.Exists(vdf)) {
                        foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s*\"([^\"]+)\"")) {
                            string p = m.Groups[1].Value.Replace("\\\\", "\\");
                            if (!libs.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) libs.Add(p);
                        }
                    }
                }
            }
        } catch { }
        return libs.Where(Directory.Exists).ToList();
    }

    // ── 允许的根目录（只有这两个）────────────────────────────────
    public static List<string> Roots() {
        var roots = new List<string>();
        foreach (var lib in SteamLibraries()) {
            string local = Path.Combine(lib, "steamapps", "common", GameFolderName, "Mods");
            if (Directory.Exists(local)) roots.Add(Path.GetFullPath(local));
            string ws = Path.Combine(lib, "steamapps", "workshop", "content", AppId.ToString());
            if (Directory.Exists(ws)) roots.Add(Path.GetFullPath(ws));
        }
        return roots;
    }

    // ── 扫出所有模组 ───────────────────────────────────────────
    public static List<ModEntry> Scan() {
        var list = new List<ModEntry>();
        foreach (var root in Roots()) {
            bool fromWorkshop = root.Replace('/', '\\').TrimEnd('\\')
                                    .EndsWith("\\workshop\\content\\" + AppId, StringComparison.OrdinalIgnoreCase);
            string[] dirs;
            try { dirs = Directory.GetDirectories(root); } catch { continue; }
            foreach (var d in dirs) {
                string reason;
                if (!IsSafeChild(root, d, out reason)) continue;
                string mf = Path.Combine(d, "manifest.xml");
                if (!File.Exists(mf)) continue;
                if (IsReparse(mf)) continue;
                var e = ReadManifest(d);
                if (e == null) continue;
                e.FromWorkshop = fromWorkshop;
                if (fromWorkshop) e.WorkshopFolderName = Path.GetFileName(d.TrimEnd('\\'));
                list.Add(e);
            }
        }
        // 同 ID 优先本地（本地是玩家自己写的，工坊是订阅来的）
        return list.OrderBy(e => e.FromWorkshop).ThenBy(e => e.Name).ToList();
    }

    static ModEntry ReadManifest(string folder) {
        try {
            var doc = XDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.xml"), System.Text.Encoding.UTF8));
            var r = doc.Root;
            if (r == null || r.Name.LocalName != "Manifest") return null;
            string id = (string)r.Element("ID");
            string nm = (string)r.Element("Name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(nm)) return null;
            return new ModEntry {
                Folder  = Path.GetFullPath(folder),
                Id      = id.Trim(),
                Name    = nm.Trim(),
                Version = ((string)r.Element("ModVersion") ?? "").Trim(),
                Author  = ((string)r.Element("Author") ?? "").Trim(),
            };
        } catch { return null; }
    }

    // ── 按 ID 找模组（这是外部唯一能做的事）──────────────────────
    public static ModEntry FindById(string modId) {
        if (string.IsNullOrWhiteSpace(modId)) return null;
        modId = modId.Trim();
        return Scan().FirstOrDefault(e => string.Equals(e.Id, modId, StringComparison.OrdinalIgnoreCase));
    }

    // ── 安全校验：必须是根目录下的一级子目录，且逐级不是链接 ────────
    public static bool IsSafeChild(string root, string folder, out string reason) {
        reason = null;
        string r, f;
        try { r = Path.GetFullPath(root).TrimEnd('\\'); } catch { reason = "根目录路径非法"; return false; }
        try { f = Path.GetFullPath(folder).TrimEnd('\\'); } catch { reason = "目录路径非法"; return false; }

        // 前缀必须在目录分隔符边界上，防 C:\Game\Mods_Evil 冒充 C:\Game\Mods
        if (!f.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) { reason = "不在允许的根目录下：" + f; return false; }

        string rel = f.Substring(r.Length + 1);
        if (rel.Length == 0) { reason = "根目录本身不是模组"; return false; }
        if (rel.IndexOf('\\') >= 0) { reason = "只接受根目录下的一级子目录，不接受嵌套：" + rel; return false; }
        if (rel.Contains("..")) { reason = "路径含 .."; return false; }

        // 逐级查 reparse point（目录联接 / 符号链接）
        string cur = r;
        foreach (var seg in rel.Split('\\')) {
            cur = Path.Combine(cur, seg);
            try {
                var attr = File.GetAttributes(cur);
                if ((attr & FileAttributes.ReparsePoint) != 0) { reason = "是目录联接或符号链接：" + cur; return false; }
            } catch (Exception e) { reason = "读不到 " + cur + "：" + e.Message; return false; }
        }
        return true;
    }

    public static bool IsReparse(string path) {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; } // 读不到就当危险
    }

    // ── 判断某个路径是否落在允许的根里（给 Staging 二次确认用）──────
    public static bool IsUnderAllowedRoot(string path) {
        foreach (var root in Roots()) {
            string r = root.TrimEnd('\\');
            if (path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
}
