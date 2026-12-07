using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PsuUpload {

// 发布快照（Staging）
//
// 为什么要有它：如果「确认」看的是 Mods\MyMod 这个目录，而「上传」那一刻再去读这个目录，
// 中间那段时间恶意模组可以把 dll 换掉 —— 玩家确认的和实际传出去的就不是一个东西。
//
// 所以流程是：复制到暂存 → 在暂存上算哈希 → 玩家确认这个哈希 → 只从暂存上传。
// 确认之后绝不再回头读 Mods\ 里的任何文件。
sealed class Snapshot {

    public string StageDir;                       // 暂存目录（本次任务专用）
    public string ModId, ModName, ModVersion;     // 来自 manifest（复制时读的那一份）
    public string SourceDir;                      // 原始目录，只用于显示给玩家看
    public List<SnapshotFile> Files = new List<SnapshotFile>();
    public string ContentHash;                    // 所有文件哈希按名字排序后再哈希，整体指纹
    public long   TotalBytes;
    public string Error;

    public string PreviewPath {
        get {
            var p = Files.FirstOrDefault(f => string.Equals(f.Rel, "preview.png", StringComparison.OrdinalIgnoreCase));
            return p == null ? null : Path.Combine(StageDir, p.Rel);
        }
    }

    public sealed class SnapshotFile {
        public string Rel;      // 相对路径，用 \ 分隔
        public long   Size;
        public string Sha256;
    }

    // 把模组目录复制成一份快照。失败返回 null，Error 有原因。
    public static Snapshot Create(ModEntry mod, string stagingRoot) {
        var s = new Snapshot { SourceDir = mod.Folder, ModId = mod.Id, ModName = mod.Name, ModVersion = mod.Version };
        try {
            // 再验一次路径（调用方验过，这里防手滑）
            if (!ModLibrary.IsUnderAllowedRoot(mod.Folder)) { s.Error = "源目录不在允许的根里"; return s; }
            if (ModLibrary.IsReparse(mod.Folder)) { s.Error = "源目录是链接"; return s; }

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string safeId = new string(mod.Id.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-' ? c : '_').ToArray());
            s.StageDir = Path.Combine(stagingRoot, stamp + "_" + safeId);
            Directory.CreateDirectory(s.StageDir);

            // 逐个文件复制（只接受普通文件，跳过任何链接）
            var srcFiles = Directory.GetFiles(mod.Folder, "*", SearchOption.AllDirectories);
            foreach (var src in srcFiles) {
                string rel = src.Substring(mod.Folder.Length).TrimStart('\\', '/');
                if (rel.Length == 0) continue;

                // 相对路径里不允许出现 .. 或绝对路径
                if (rel.Contains("..") || Path.IsPathRooted(rel)) { s.Error = "文件相对路径非法：" + rel; return s; }

                // 源文件是链接就跳过（防止借链接读白名单外的文件）
                if (ModLibrary.IsReparse(src)) continue;

                string dst = Path.Combine(s.StageDir, rel);
                string dstDir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);

                long len;
                string hash;
                using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var sha = SHA256.Create()) {
                    // 边复制边算哈希：同一份字节流，不存在「算的和拷的不是一份」的窗口
                    using (var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None)) {
                        var buf = new byte[81920];
                        int n;
                        len = 0;
                        while ((n = input.Read(buf, 0, buf.Length)) > 0) {
                            sha.TransformBlock(buf, 0, n, null, 0);
                            output.Write(buf, 0, n);
                            len += n;
                        }
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                    }
                    hash = Hex(sha.Hash);
                }

                s.Files.Add(new SnapshotFile { Rel = rel, Size = len, Sha256 = hash });
                s.TotalBytes += len;
            }

            if (s.Files.Count == 0) { s.Error = "模组目录里没有文件"; return s; }

            // manifest 必须来自快照（不是原目录），这样确认的和传的是同一份
            string stageManifest = Path.Combine(s.StageDir, "manifest.xml");
            if (!File.Exists(stageManifest)) { s.Error = "快照里没有 manifest.xml"; return s; }

            // 整体指纹：按相对路径排序后拼 "rel|size|sha256\n"
            var sb = new StringBuilder();
            foreach (var f in s.Files.OrderBy(f => f.Rel, StringComparer.OrdinalIgnoreCase))
                sb.Append(f.Rel).Append('|').Append(f.Size).Append('|').Append(f.Sha256).Append('\n');
            using (var sha = SHA256.Create())
                s.ContentHash = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));

            return s;
        } catch (Exception e) {
            s.Error = "复制快照失败：" + e.Message;
            s.Dispose();
            return s;
        }
    }

    // 上传前再算一次快照目录的哈希，跟确认时的一致才放行。
    // 这是「确认后不再回读源目录」的机械保证：传之前验的是暂存副本本身。
    public bool VerifyUnchanged(out string detail) {
        detail = null;
        try {
            var sb = new StringBuilder();
            long total = 0;
            var now = new List<SnapshotFile>();
            foreach (var f in Directory.GetFiles(StageDir, "*", SearchOption.AllDirectories)) {
                string rel = f.Substring(StageDir.Length).TrimStart('\\', '/');
                string h;
                long len;
                using (var fs = File.OpenRead(f))
                using (var sha = SHA256.Create()) { h = Hex(sha.ComputeHash(fs)); len = fs.Length; }
                now.Add(new SnapshotFile { Rel = rel, Size = len, Sha256 = h });
                total += len;
            }
            if (now.Count != Files.Count) { detail = "文件数变了：" + Files.Count + " → " + now.Count; return false; }
            foreach (var f in now.OrderBy(f => f.Rel, StringComparer.OrdinalIgnoreCase))
                sb.Append(f.Rel).Append('|').Append(f.Size).Append('|').Append(f.Sha256).Append('\n');
            string h2;
            using (var sha = SHA256.Create()) h2 = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
            if (!string.Equals(h2, ContentHash, StringComparison.OrdinalIgnoreCase)) {
                detail = "内容哈希变了：" + ContentHash.Substring(0, 16) + " → " + h2.Substring(0, 16);
                return false;
            }
            if (total != TotalBytes) { detail = "总字节变了：" + TotalBytes + " → " + total; return false; }
            return true;
        } catch (Exception e) { detail = "校验异常：" + e.Message; return false; }
    }

    public void Dispose() {
        try { if (StageDir != null && Directory.Exists(StageDir)) Directory.Delete(StageDir, true); } catch { }
        StageDir = null;
    }

    static string Hex(byte[] b) {
        var sb = new StringBuilder(b.Length * 2);
        foreach (var x in b) sb.Append(x.ToString("x2"));
        return sb.ToString();
    }
}
}
