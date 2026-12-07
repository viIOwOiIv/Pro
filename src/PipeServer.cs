using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace PsuUpload {

// 请求协议
//
// 设计前提：这条管道上跑的东西全部不可信。
// 游戏进程加载了玩家的所有模组，包括可能恶意的那个。所以：
//   · 请求里只能有「意图」，不能有「授权」
//   · 请求里不能带路径 —— 只能带模组 ID，路径由上传器自己拼
//   · 任何请求都不能跳过确认窗口
//   · 未知字段一律拒绝（不猜、不忽略）
//
// 既然每次都要玩家在 exe 侧点确认，管道本身就不需要做身份认证：
// 最坏情况是「弹出一个窗口，玩家点取消」。
// 这样设计的好处是整个方案没有「静默执行」的可能。

static class Proto {
    public const string PipeName = "ProbablyStolenUpload_v1";
    public const int MaxRequestBytes = 64 * 1024;     // 请求上限
    public const int MaxFieldLen = 512;               // 单个字符串字段上限

    // 请求类型
    public const string ReqUpload = "upload";
    public const string ReqPing   = "ping";
    public const string ReqList   = "list";

    public sealed class Request {
        public string Op;            // upload / ping / list
        public string ModId;         // 只认 manifest <ID>
        public ulong  TargetItemId;  // 0 = 新建
        public int    Visibility;    // 0公开 1仅好友 2隐藏 3未列出
        public string Note;          // 更新说明（可选）
        public string Desc;          // 工坊描述（可选）
        public string Caller;        // 请求方自报名字，仅用于显示
        public string Error;
    }

    public sealed class Response {
        public bool   Ok;
        public string Code;          // ok / denied / error / busy / notfound
        public string Message;       // 给玩家看的话
        public ulong  ItemId;        // 上传成功后的物品 ID
        public string Detail;
    }

    // ── 极简 JSON（不引第三方依赖）──────────────────────────────
    // 只支持扁平对象、字符串/数字/布尔，够用了。
    public static Request ParseRequest(string json) {
        var r = new Request { Visibility = 2 }; // 默认隐藏，最保守
        if (json == null) { r.Error = "空请求"; return r; }
        if (json.Length > MaxRequestBytes) { r.Error = "请求过大"; return r; }
        var map = FlatJson.ParseObject(json, out string err);
        if (map == null) { r.Error = "JSON 解析失败：" + err; return r; }

        // 未知字段一律拒绝 —— 不猜、不忽略
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "op", "modId", "targetItemId", "visibility", "note", "desc", "caller"
        };
        foreach (var k in map.Keys) {
            if (!allowed.Contains(k)) { r.Error = "请求里有未知字段：" + k; return r; }
        }

        r.Op = map.TryGetValue("op", out var op) ? op : null;
        r.ModId = map.TryGetValue("modId", out var mid) ? mid : null;
        r.Note = map.TryGetValue("note", out var nt) ? nt : null;
        r.Desc = map.TryGetValue("desc", out var dc) ? dc : null;
        r.Caller = map.TryGetValue("caller", out var cl) ? cl : null;

        if (map.TryGetValue("targetItemId", out var tid)) {
            if (!ulong.TryParse(tid, out r.TargetItemId)) { r.Error = "targetItemId 不是数字"; return r; }
        }
        if (map.TryGetValue("visibility", out var vis)) {
            if (!int.TryParse(vis, out r.Visibility)) { r.Error = "visibility 不是数字"; return r; }
            if (r.Visibility < 0 || r.Visibility > 3) { r.Error = "visibility 超出 0~3"; return r; }
        }

        if (string.IsNullOrEmpty(r.Op)) { r.Error = "缺 op"; return r; }
        if (r.Op != ReqUpload && r.Op != ReqPing && r.Op != ReqList) { r.Error = "未知 op：" + r.Op; return r; }
        if (r.Op == ReqUpload && string.IsNullOrEmpty(r.ModId)) { r.Error = "upload 必须给 modId"; return r; }

        foreach (var f in new[] { r.ModId, r.Note, r.Desc, r.Caller }) {
            if (f != null && f.Length > MaxFieldLen) { r.Error = "字段过长（上限 " + MaxFieldLen + "）"; return r; }
        }
        return r;
    }

    public static string BuildResponse(Response r) {
        var sb = new StringBuilder();
        sb.Append("{\"ok\":").Append(r.Ok ? "true" : "false");
        sb.Append(",\"code\":").Append(FlatJson.Str(r.Code ?? ""));
        sb.Append(",\"message\":").Append(FlatJson.Str(r.Message ?? ""));
        if (r.ItemId != 0) sb.Append(",\"itemId\":").Append(r.ItemId);
        if (!string.IsNullOrEmpty(r.Detail)) sb.Append(",\"detail\":").Append(FlatJson.Str(r.Detail));
        sb.Append('}');
        return sb.ToString();
    }
}

// 扁平 JSON 的最小实现。只处理一层对象，值只有 string / number / true / false / null。
static class FlatJson {
    public static Dictionary<string, string> ParseObject(string s, out string err) {
        err = null;
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        SkipWs(s, ref i);
        if (i >= s.Length || s[i] != '{') { err = "不是以 { 开头"; return null; }
        i++;
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == '}') return d;
        while (true) {
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != '"') { err = "位置 " + i + " 期望字符串键"; return null; }
            string key = ReadString(s, ref i, out err);
            if (err != null) return null;
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != ':') { err = "位置 " + i + " 期望 :"; return null; }
            i++;
            SkipWs(s, ref i);
            string val;
            if (i < s.Length && s[i] == '"') {
                val = ReadString(s, ref i, out err);
                if (err != null) return null;
            } else {
                int start = i;
                while (i < s.Length && s[i] != ',' && s[i] != '}') i++;
                val = s.Substring(start, i - start).Trim();
                if (val == "null") val = null;
            }
            if (d.ContainsKey(key)) { err = "重复的键：" + key; return null; }
            d[key] = val;
            SkipWs(s, ref i);
            if (i >= s.Length) { err = "意外的结尾"; return null; }
            if (s[i] == ',') { i++; continue; }
            if (s[i] == '}') { i++; break; }
            err = "位置 " + i + " 期望 , 或 }"; return null;
        }
        SkipWs(s, ref i);
        if (i != s.Length) { err = "对象后面还有内容"; return null; }
        return d;
    }

    static void SkipWs(string s, ref int i) {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
    }

    static string ReadString(string s, ref int i, out string err) {
        err = null;
        i++; // 跳过开头的 "
        var sb = new StringBuilder();
        while (i < s.Length) {
            char c = s[i];
            if (c == '"') { i++; return sb.ToString(); }
            if (c == '\\') {
                i++;
                if (i >= s.Length) { err = "转义序列不完整"; return null; }
                char e = s[i];
                switch (e) {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 >= s.Length) { err = "\\u 后面不足 4 位"; return null; }
                        if (!ushort.TryParse(s.Substring(i + 1, 4),
                                System.Globalization.NumberStyles.HexNumber, null, out ushort cp)) {
                            err = "\\u 后面不是十六进制"; return null;
                        }
                        sb.Append((char)cp); i += 4; break;
                    default: err = "未知转义 \\" + e; return null;
                }
                i++;
                continue;
            }
            sb.Append(c);
            i++;
        }
        err = "字符串没有结束引号";
        return null;
    }

    public static string Str(string s) {
        if (s == null) return "null";
        var sb = new StringBuilder("\"");
        foreach (var c in s) {
            switch (c) {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}

// 命名管道服务端
//
// 安全设置：
//   · ACL 里只有当前用户 SID 一条 Allow 规则，别的身份一条都没有 —— 连接阶段就会被拒
//     （远程/网络登录的身份 SID 不同，同样过不了这道）
//   · 注意：没有设 PIPE_REJECT_REMOTE_CLIENTS。NamedPipeServerStreamAcl.Create 带自定义
//     security 时拿不到那个 handle 选项，.NET 只在自己生成 ACL（PipeOptions.CurrentUserOnly）
//     时才加它。也就是说这道防线只有 ACL 一条，不是两条 —— 别在文档里写成两条。
//   · 单连接、单任务 —— 不做并发，避免「同时传两个东西」这种乱局
static class PipeServer {

    public static void Run(Func<Proto.Request, Proto.Response> handler, Action<string> log) {
        Run(handler, log, null);
    }

    // onStatus 可选：托盘模式下用来更新「游戏连接：等待中 / 刚来过一次」。
    // 传 null 时完全不影响旧行为。
    public static void Run(Func<Proto.Request, Proto.Response> handler, Action<string> log, Action<string> onStatus) {
        var sid = WindowsIdentity.GetCurrent().User;
        var sec = new PipeSecurity();
        // 只给当前用户 SID 一条允许规则，别的身份一条都不给 —— 没有 ACL 就等于没权限。
        // 注意：这里刻意不加「拒绝 Everyone」的规则。
        // Deny 的优先级高于 Allow，加了会把当前用户自己也挡在外面（实测踩过）。
        sec.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));

        log("管道名：\\\\.\\pipe\\" + Proto.PipeName);
        log("只允许当前用户：" + sid.Value);

        bool first = true;
        while (true) {
            NamedPipeServerStream pipe = null;
            try {
                pipe = NamedPipeServerStreamAcl.Create(
                    Proto.PipeName,
                    PipeDirection.InOut,
                    1,                          // 单实例：不并发，一次只处理一个请求
                    PipeTransmissionMode.Byte,
                    PipeOptions.None,
                    4096, 4096,
                    sec,
                    HandleInheritability.None,
                    PipeAccessRights.ChangePermissions | PipeAccessRights.TakeOwnership);

                if (first) { log("等待连接…"); first = false; }
                try { if (onStatus != null) onStatus("waiting"); } catch { }
                pipe.WaitForConnection();
                log("已连接");
                try { if (onStatus != null) onStatus("connected"); } catch { }

                string line = ReadLine(pipe, Proto.MaxRequestBytes);
                if (line == null) { log("  连接断开（没收到内容）"); continue; }
                log("  收到 " + line.Length + " 字节");

                Proto.Response resp;
                Proto.Request req = null;
                try {
                    req = Proto.ParseRequest(line);
                    if (req.Error != null) {
                        resp = new Proto.Response { Ok = false, Code = "error", Message = "请求不合法：" + req.Error };
                        log("  拒绝：" + req.Error);
                    } else {
                        resp = handler(req);
                    }
                } catch (Exception e) {
                    resp = new Proto.Response { Ok = false, Code = "error", Message = "上传器内部错误：" + e.Message };
                    log("  异常：" + e);
                }

                string outJson = Proto.BuildResponse(resp);
                log("  回 " + outJson);
                WriteLine(pipe, outJson);
                try { pipe.WaitForPipeDrain(); } catch { }
            } catch (Exception e) {
                log("  管道异常：" + e.Message);
            } finally {
                try { if (pipe != null) { pipe.Disconnect(); pipe.Dispose(); } } catch { }
            }
        }
    }

    static string ReadLine(Stream s, int max) {
        var buf = new List<byte>();
        int b;
        while ((b = s.ReadByte()) >= 0) {
            if (b == '\n') break;
            if (b == '\r') continue;
            buf.Add((byte)b);
            if (buf.Count > max) return null;
        }
        if (buf.Count == 0) return null;
        return Encoding.UTF8.GetString(buf.ToArray());
    }

    static void WriteLine(Stream s, string text) {
        var bytes = Encoding.UTF8.GetBytes(text + "\n");
        s.Write(bytes, 0, bytes.Length);
        s.Flush();
    }
}
}
