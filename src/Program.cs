using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Steamworks;

namespace PsuUpload {

sealed class Manifest {
    public string ID, Name, Author, Version, Description;
    public List<string> Assemblies = new List<string>();
    public List<string> Capabilities = new List<string>();
    public List<string> GameVersions = new List<string>();
    public List<string> Prerequisites = new List<string>();
    public string Error;

    public bool Load(string folder) {
        string p = Path.Combine(folder, "manifest.xml");
        if (!File.Exists(p)) { Error = "找不到 manifest.xml"; return false; }
        try {
            var doc = XDocument.Parse(File.ReadAllText(p, Encoding.UTF8));
            var root = doc.Root;
            if (root == null) { Error = "manifest.xml 为空"; return false; }
            if (root.Name.LocalName != "Manifest") Error = "根节点不是 <Manifest>（是 " + root.Name.LocalName + "）";
            ID = (string)root.Element("ID");
            Name = (string)root.Element("Name");
            Author = (string)root.Element("Author");
            Version = (string)root.Element("ModVersion");
            Description = (string)root.Element("Description");
            var asm = root.Element("Assemblies");
            if (asm != null) foreach (var a in asm.Elements("Assembly")) Assemblies.Add(a.Value.Trim());
            var caps = root.Element("Capabilities");
            if (caps != null) foreach (var c in caps.Elements("Capability")) Capabilities.Add(c.Value.Trim());
            var gv = root.Element("GameVersions");
            if (gv != null) foreach (var v in gv.Elements("Version")) GameVersions.Add(v.Value.Trim());
            var pre = root.Element("Prerequisites");
            if (pre != null) foreach (var m in pre.Elements("Mod")) Prerequisites.Add(m.Value.Trim());
            if (string.IsNullOrWhiteSpace(ID)) { Error = "缺少 <ID>"; return false; }
            if (string.IsNullOrWhiteSpace(Name)) { Error = "缺少 <Name>"; return false; }
            if (Assemblies.Count == 0) { Error = "缺少 <Assemblies>"; return false; }
            foreach (var a in Assemblies) {
                string fp = Path.Combine(folder, a);
                if (!File.Exists(fp)) { Error = "manifest 列出的 " + a + " 不存在"; return false; }
            }
            return true;
        } catch (Exception e) { Error = "解析失败：" + e.Message; return false; }
    }

    // 目录卫生（知识库坑 #16）：工坊会传整个文件夹，没有任何过滤
    public static readonly string[] AllowedExt = { ".xml", ".dll", ".json", ".png", ".txt", ".md", ".csv", ".ogg", ".wav" };

    public static List<string> BadFiles(string folder, List<string> listedDlls) {
        var bad = new List<string>();
        var listed = new HashSet<string>(listedDlls, StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.GetFiles(folder, "*", SearchOption.AllDirectories)) {
            string rel = f.Substring(folder.Length).TrimStart('\\', '/').Replace('/', '\\');
            // Textures / Sounds 子目录整体放行
            if (rel.StartsWith("Textures", StringComparison.OrdinalIgnoreCase)) continue;
            if (rel.StartsWith("Sounds", StringComparison.OrdinalIgnoreCase)) continue;
            string name = Path.GetFileName(rel);
            string ext = Path.GetExtension(f).ToLowerInvariant();
            bool isListed = listed.Contains(name);
            if (!AllowedExt.Contains(ext)) { bad.Add(rel + "  (扩展名不在白名单)"); continue; }
            if (name.Contains(".bak") || name.Contains(".orig") || name.Contains(".old")) { bad.Add(rel + "  (备份文件)"); continue; }
            // 带 MZ 头 = 可执行；只有 manifest 列出来的 dll 才是合法的
            try {
                var head = new byte[2];
                using (var fs = File.OpenRead(f)) {
                    if (fs.Read(head, 0, 2) == 2 && head[0] == 0x4D && head[1] == 0x5A) {
                        if (!isListed) bad.Add(rel + "  (MZ 头 + 未写进 <Assemblies> → payload-file)");
                    }
                }
            } catch { }
        }
        return bad;
    }
}

static class Program {
    static readonly List<object> Keep = new List<object>();

    static int Main(string[] args) {
        ConsoleAttach.TryAttach();
        // WinExe 从 cmd 启动时，AttachConsole 成功但句柄是「半个」控制台，
        // 这时设 OutputEncoding 会抛 IOException（实测："句柄无效"）。
        // 设不上就不设——输出本身没坏，只是编码按系统默认走。
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        var opt = ParseArgs(args);
        if (opt.ContainsKey("help") || args.Length == 0) { Usage(); return 0; }

        // ── 自启管理（命令行版，托盘菜单里也有同样几个动作）──
        if (opt.ContainsKey("autostart-on"))  return DoAutostart(true);
        if (opt.ContainsKey("autostart-off")) return DoAutostart(false);
        if (opt.ContainsKey("status"))        return DoStatus();

        // ── 常驻模式：等游戏进程通过命名管道发请求 ──
        // --tray 不带 --serve 也要进：玩家（和开机自启项）只写一个 --tray。
        if (opt.ContainsKey("tray") && !opt.ContainsKey("serve")) opt["serve"] = "";
        if (opt.ContainsKey("serve")) return Serve(opt);

        // 刻意不提供删除能力：删除不可撤销，且这个 exe 会被游戏内按钮调用。
        // 一旦带上 DeleteItem，任何能碰到这个进程的东西都能删掉账号下的工坊物品。
        // 需要删的时候去创意工坊页面手动删，一次一次点，删错了也看得见。

        string folder = Get(opt, "folder", null);
        if (folder == null) { Console.Error.WriteLine("[x] 缺 --folder"); return 2; }
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder)) { Console.Error.WriteLine("[x] 目录不存在: " + folder); return 2; }

        var mf = new Manifest();
        Console.WriteLine("旧稿 manifest 读取中: " + folder);
        if (!mf.Load(folder)) { Console.Error.WriteLine("[x] manifest 不合法: " + mf.Error); return 3; }

        var bad = Manifest.BadFiles(folder, mf.Assemblies);
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);

        Console.WriteLine();
        Console.WriteLine("manifest OK");
        Console.WriteLine("  folder   = " + folder);
        Console.WriteLine("  id       = " + mf.ID);
        Console.WriteLine("  name     = " + mf.Name);
        Console.WriteLine("  author   = " + mf.Author);
        Console.WriteLine("  version  = " + mf.Version);
        Console.WriteLine("  caps     = " + (mf.Capabilities.Count == 0 ? "(无)" : string.Join(",", mf.Capabilities)));
        Console.WriteLine("  games    = " + string.Join(",", mf.GameVersions));
        Console.WriteLine("  prereq   = " + (mf.Prerequisites.Count == 0 ? "(无)" : string.Join(",", mf.Prerequisites)));
        foreach (var a in mf.Assemblies) {
            var fi = new FileInfo(Path.Combine(folder, a));
            Console.WriteLine("  dll size = " + a + " -> " + fi.Length + " bytes  (" + fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") + ")");
        }
        Console.WriteLine("  files    = " + files.Length + " (" + (files.Sum(f => new FileInfo(f).Length) / 1024) + " KB)");
        if (bad.Count > 0) {
            Console.WriteLine();
            Console.WriteLine("[!] 目录卫生检查不通过（这些会被传到工坊，且可能触发 payload-file）:");
            foreach (var b in bad) Console.WriteLine("      " + b);
            if (!opt.ContainsKey("force")) { Console.WriteLine("[x] 已中止。加 --force 可强行继续。"); return 4; }
            Console.WriteLine("[!] --force，继续。");
        } else {
            Console.WriteLine("  hygiene  = OK（扩展名白名单内、无备份、无未声明的可执行文件）");
        }

        if (opt.ContainsKey("validate")) { Console.WriteLine(); Console.WriteLine("VALIDATE OK（未联 Steam）"); return 0; }

        // ── 以下要联 Steam ──
        Console.WriteLine();
        if (!TryInitSteam(s => Console.Error.WriteLine(s))) return 5;        try {
            Console.WriteLine("Steam: " + SteamFriends.GetPersonaName() + "  (" + SteamUser.GetSteamID().m_SteamID + ")");
            if (!SteamUser.BLoggedOn()) { Console.Error.WriteLine("[x] Steam 未登录到服务器"); return 5; }

            uint appId = SteamUtils.GetAppID().m_AppId;
            Console.WriteLine("AppID: " + appId);

            ulong idArg = ParseULong(Get(opt, "id", "0"));
            string noteFile = Get(opt, "note-file", null);
            string descFile = Get(opt, "desc-file", null);
            string preview = Get(opt, "preview", null);
            string lang = Get(opt, "lang", null);
            bool noContent = opt.ContainsKey("no-content");
            bool setDesc = opt.ContainsKey("set-desc");
            int visibility = int.Parse(Get(opt, "visibility", "0"));

            string note = noteFile != null && File.Exists(noteFile) ? File.ReadAllText(noteFile, Encoding.UTF8).Trim() : null;
            string desc = descFile != null && File.Exists(descFile) ? File.ReadAllText(descFile, Encoding.UTF8).Trim() : null;
            if (preview != null) preview = Path.GetFullPath(preview);

            PublishedFileId_t fileId;
            if (idArg == 0) {
                Console.WriteLine();
                Console.WriteLine(">> CreateItem ...");
                string err;
                if (!DoCreate(appId, out fileId, out err)) { Console.Error.WriteLine("[x] CreateItem 失败: " + err); return 6; }
                Console.WriteLine("   新物品 ID = " + fileId.m_PublishedFileId);
            } else {
                fileId = new PublishedFileId_t(idArg);
                Console.WriteLine();
                Console.WriteLine(">> 更新已有物品 " + idArg);
            }

            var handle = SteamUGC.StartItemUpdate(new AppId_t(appId), fileId);
            if (handle.m_UGCUpdateHandle == 0) { Console.Error.WriteLine("[x] StartItemUpdate 返回空句柄"); return 7; }

            // 标题始终跟 manifest 走
            SteamUGC.SetItemTitle(handle, mf.Name);
            if (lang != null) SteamUGC.SetItemUpdateLanguage(handle, lang);
            if (noContent && preview == null) {
                Console.Error.WriteLine("[x] --no-content 时必须显式给 --preview（Steam 规定）");
                return 2;
            }
            if (!noContent) {
                if (!SteamUGC.SetItemContent(handle, folder)) { Console.Error.WriteLine("[x] SetItemContent 失败"); return 7; }
                Console.WriteLine("   content  = " + folder);
            }
            if (preview != null) {
                if (!File.Exists(preview)) { Console.Error.WriteLine("[x] preview 不存在: " + preview); return 2; }
                if (!SteamUGC.SetItemPreview(handle, preview)) { Console.Error.WriteLine("[x] SetItemPreview 失败"); return 7; }
                Console.WriteLine("   preview  = " + preview);
            }
            if (desc != null && (idArg == 0 || setDesc)) {
                SteamUGC.SetItemDescription(handle, desc);
                Console.WriteLine("   desc     = " + desc.Length + " 字");
            } else if (desc != null) {
                Console.WriteLine("   desc     = 跳过（已有描述不覆盖，要改请加 --set-desc）");
            }
            if (idArg == 0) {
                var vis = (ERemoteStoragePublishedFileVisibility)visibility;
                SteamUGC.SetItemVisibility(handle, vis);
                Console.WriteLine("   visibility = " + vis);
            }
            if (lang == null) Console.WriteLine("   lang     = (默认语言)");
            else Console.WriteLine("   lang     = " + lang);

            Console.WriteLine();
            Console.WriteLine(">> SubmitItemUpdate ...");
            string serr;
            if (!DoSubmit(handle, note, out serr)) { Console.Error.WriteLine("[x] 提交失败: " + serr); return 8; }

            Console.WriteLine();
            Console.WriteLine("RESULT OK: id=" + fileId.m_PublishedFileId);
            Console.WriteLine("https://steamcommunity.com/sharedfiles/filedetails/?id=" + fileId.m_PublishedFileId);
            return 0;
        } finally {
            SteamAPI.Shutdown();
        }
    }

    // ── 常驻模式 ────────────────────────────────────────────────
    // 两种跑法：
    //   --serve              控制台常驻（排障用，能看见每一行）
    //   --tray / --no-console 托盘常驻（给玩家用，开机自启走这个）
    static int Serve(Dictionary<string,string> opt) {
        bool wantTray = opt.ContainsKey("tray") || opt.ContainsKey("no-console");
        if (wantTray) return ServeTray(opt);

        Log("PsuUpload 常驻模式（控制台）");
        Log("数据目录：" + Paths.DataDir());
        Log("暂存目录：" + Paths.StagingRoot());

        PrintRoots();

        if (!TryInitSteam(Log)) return 5;
        try {
            Log("Steam: " + SteamFriends.GetPersonaName() + "  (" + SteamUser.GetSteamID().m_SteamID + ")");
            if (!SteamUser.BLoggedOn()) { Log("[x] Steam 未登录到服务器"); return 5; }
            Log("AppID: " + SteamUtils.GetAppID().m_AppId);
            Log("");

            PipeServer.Run(req => UploadTask.Handle(req, Log), Log);
            return 0;
        } finally {
            SteamAPI.Shutdown();
        }
    }

    // 托盘常驻。UI 在 STA 主线程，管道服务在后台线程，Steam 回调泵再一个线程。
    static int ServeTray(Dictionary<string,string> opt) {
        if (!SingleInstance.Claim()) return 0;      // 已经有一个在跑，静悄悄退掉

        var logFile = Path.Combine(Paths.DataDir(), "uploader.log");
        Action<string> log = s => {
            Log(s);
            try { File.AppendAllText(logFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + s + Environment.NewLine, new UTF8Encoding(false)); }
            catch { }
        };

        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);

        Tray tray = null;
        tray = new Tray(log);

        // 1) Steam
        bool steamOk = TryInitSteam(log);
        if (steamOk) {
            try {
                string persona = SteamFriends.GetPersonaName();
                ulong sid = SteamUser.GetSteamID().m_SteamID;
                bool on = SteamUser.BLoggedOn();
                tray.Update("Steam：" + persona + (on ? "" : "（未登录到服务器）"), null);
                log("Steam: " + persona + "  (" + sid + ")  loggedOn=" + on);
                log("AppID: " + SteamUtils.GetAppID().m_AppId);
            } catch (Exception e) {
                tray.Update("Steam：读取账号失败", null);
                log("[x] 读账号信息失败：" + e.Message);
            }
            SteamPump.Start();
        } else {
            tray.Update("Steam：没连上（见日志）", null);
            tray.Balloon("Steam 没连上", "上传功能现在用不了。右键图标 → 打开数据目录 → uploader.log 看原因。", System.Windows.Forms.ToolTipIcon.Warning);
        }

        // 2) 允许的模组根目录
        var roots = new List<string>();
        try { roots = ModLibrary.Roots(); } catch (Exception e) { log("[!] 找 Steam 库失败：" + e.Message); }
        if (roots.Count == 0) {
            log("[!] 一个允许的模组根目录都没找到 —— 游戏内点上传会被判 notfound");
            tray.Balloon("没找到模组目录", "先确认这个账号买过 Probably Stolen、并且至少进过一次游戏。", System.Windows.Forms.ToolTipIcon.Warning);
        } else {
            foreach (var r in roots) log("允许的根目录： " + r);
        }

        // 3) 管道服务（后台线程）+ 托盘状态
        var th = new Thread(() => {
            try {
                PipeServer.Run(
                    req => UploadTask.Handle(req, log),
                    log,
                    st => {
                        if (st == "waiting") tray.Update(null, "游戏连接：等待中…");
                        else if (st == "connected") tray.Update(null, "游戏连接：刚刚来过一次");
                    });
            } catch (Exception e) {
                log("[x] 管道服务挂了：" + e);
                tray.Balloon("管道服务异常退出", e.Message, System.Windows.Forms.ToolTipIcon.Error);
            }
        }) { IsBackground = true, Name = "pipe-server" };
        th.Start();

        tray.Balloon("工坊上传器已就绪", "游戏里点模组列表底部的【上传到创意工坊】就能用。右键这个图标可以退出。");
        log("托盘常驻已启动。游戏内按钮现在连得上。");

        // 4) 第一次跑：自动设开机自启。
        //    玩家要的体验是「只启动一次」，不是「每次开机先去双击一个图标」。
        //    所以第一次替他开上，但托盘菜单里能一键关掉，关过就记下来不再自己加回来。
        try {
            if (!Autostart.IsOn() && !Autostart.HasDeclined()) {
                string aerr;
                if (Autostart.Enable(out aerr)) log("首次运行：已自动设为开机自启（托盘菜单里可以关掉）");
                else log("[!] 设开机自启失败（不影响使用）：" + aerr);
            }
        } catch (Exception e) { log("[!] 自启检查出错（不影响使用）：" + e.Message); }

        try {
            System.Windows.Forms.Application.Run();     // 主线程跑消息循环，直到托盘菜单点了「退出」
        } finally {
            SteamPump.Stop();
            tray.Dispose();
            try { SteamAPI.Shutdown(); } catch { }
            log("已退出");
        }
        return 0;
    }

    static void PrintRoots() {
        var roots = ModLibrary.Roots();
        if (roots.Count == 0) {
            Log("[!] 一个允许的模组根目录都没找到。");
            Log("    应该是 <Steam库>\\steamapps\\common\\Probably Stolen\\Mods 或");
            Log("    <Steam库>\\steamapps\\workshop\\content\\4348910");
        } else {
            Log("允许的根目录：");
            foreach (var r in roots) Log("    " + r);
        }
    }

    // ── 自启管理 ────────────────────────────────────────────────
    // 命令行版是给排障和脚本用的；托盘菜单里那两个菜单项走同一段代码。
    static int DoAutostart(bool on) {
        string err;
        if (on) {
            if (!Autostart.Enable(out err)) { Console.Error.WriteLine("[x] 开启失败：" + err); return 6; }
            Console.WriteLine("已开启开机自启。");
            Console.WriteLine("  注册表： HKCU\\" + @"Software\Microsoft\Windows\CurrentVersion\Run" + "  →  PsuUpload");
            Console.WriteLine("  启动项： PsuUpload.exe --serve --no-console");
        } else {
            if (!Autostart.Disable(out err, remember: true)) { Console.Error.WriteLine("[x] 关闭失败：" + err); return 6; }
            Console.WriteLine("已关闭开机自启（并记住这个选择，以后不会自己加回来）。");
        }
        Console.WriteLine("  Steam 在跑的时候，游戏内按钮就能连上。");
        return 0;
    }

    static int DoStatus() {
        Console.WriteLine("PsuUpload 状态");
        Console.WriteLine("  开机自启  = " + (Autostart.IsOn() ? "开" : "关") + (Autostart.HasDeclined() ? "（玩家关过）" : ""));
        Console.WriteLine("  数据目录  = " + Paths.DataDir());
        Console.WriteLine("  历史记录  = " + Paths.HistoryFile());
        bool pipe = false;
        try {
            using (var c = new System.IO.Pipes.NamedPipeClientStream(".", Proto.PipeName, System.IO.Pipes.PipeDirection.InOut)) {
                c.Connect(600);
                var b = Encoding.UTF8.GetBytes("{\"op\":\"ping\"}\n");
                c.Write(b, 0, b.Length); c.Flush();
                var buf = new List<byte>(); int x;
                while ((x = c.ReadByte()) >= 0) { if (x == '\n') break; if (x != '\r') buf.Add((byte)x); }
                string s = Encoding.UTF8.GetString(buf.ToArray());
                pipe = s.Contains("\"ok\":true");
                Console.WriteLine("  常驻服务  = " + (pipe ? "在线" : "在线但回话异常：" + s));
            }
        } catch {
            Console.WriteLine("  常驻服务  = 没在跑（游戏内点按钮会提示启动它）");
        }
        return 0;
    }

    // SteamAPI.Init() 会抛 DllNotFoundException 而不是返回 false —— 缺 steam_api64.dll 时
    // 直接是一个未处理异常 + 一屏堆栈，玩家看不出来是什么问题。这里接住并说人话。
    static bool TryInitSteam(Action<string> log) {
        try {
            if (SteamAPI.Init()) return true;
            log("[x] SteamAPI.Init() 返回 false");
            log("    可能是：Steam 客户端没开 / 没登录 / steam_appid.txt 不对");
            return false;
        } catch (DllNotFoundException) {
            // 单文件发布时 Assembly.Location 是空的（IL3000），所以用 AppContext.BaseDirectory
            string dir = AppContext.BaseDirectory;
            if (string.IsNullOrEmpty(dir)) dir = Directory.GetCurrentDirectory();
            log("[x] 缺 steam_api64.dll（不在 " + dir + " 里）");
            log("    它是 Valve 的文件，不能随这个程序一起分发，得从游戏目录取：");
            log("    <Steam库>\\steamapps\\common\\Probably Stolen\\Probably Stolen_Data\\Plugins\\x86_64\\steam_api64.dll");
            log("    复制到上面那个目录，和 PsuUpload.exe 放在一起，再启动一次。");
            return false;
        } catch (Exception e) {
            log("[x] SteamAPI.Init() 抛异常：" + e.GetType().Name + ": " + e.Message);
            return false;
        }
    }

    static readonly object LogLock = new object();
    static void Log(string s) {
        lock (LogLock) {
            Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s);
        }
    }

    static void Usage() {
        Console.WriteLine("PsuUpload — Probably Stolen 创意工坊上传器");
        Console.WriteLine();
        Console.WriteLine("常驻模式（游戏内点按钮用这个）：");
        Console.WriteLine("  --serve               起命名管道服务，等游戏发上传请求");
        Console.WriteLine();
        Console.WriteLine("命令行模式（手动传）：");
        Console.WriteLine("  --folder <dir>        模组目录（必须含 manifest.xml）");
        Console.WriteLine("  --validate            只校验清单，不联 Steam");
        Console.WriteLine("  --id <n>              0=新建，非 0=更新");
        Console.WriteLine("  --visibility <n>      新建必填：0公开 1仅好友 2隐藏 3未列出");
        Console.WriteLine("  --desc-file <f>       工坊描述（UTF-8）");
        Console.WriteLine("  --note-file <f>       本次更新说明（UTF-8）");
        Console.WriteLine("  --lang <s>            schinese / english / 留空=默认");
        Console.WriteLine("  --set-desc            覆盖已有描述");
        Console.WriteLine("  --no-content          只改页面（必须同时给 --preview）");
        Console.WriteLine("  --preview <png>       封面，1280x720");
        Console.WriteLine("  --force               忽略目录卫生告警");
        Console.WriteLine();
        Console.WriteLine("常驻模式补丁（托盘）：");
        Console.WriteLine("  --tray                托盘常驻（等于 --serve --no-console）");
        Console.WriteLine("  --no-console          同上，不弹黑框");
        Console.WriteLine();
        Console.WriteLine("开机自启 / 排障：");
        Console.WriteLine("  --autostart-on        设为开机自启（写 HKCU Run，不用管理员）");
        Console.WriteLine("  --autostart-off       取消开机自启（并记住，不会自己加回来）");
        Console.WriteLine("  --status              看自启状态、常驻服务在不在");
    }

    static Dictionary<string,string> ParseArgs(string[] a) {
        var d = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < a.Length; i++) {
            string s = a[i];
            if (!s.StartsWith("--")) continue;
            string k = s.Substring(2).ToLowerInvariant();
            if (i + 1 < a.Length && !a[i + 1].StartsWith("--")) { d[k] = a[i + 1]; i++; }
            else d[k] = "1";
        }
        return d;
    }
    static string Get(Dictionary<string,string> d, string k, string def) { string v; return d.TryGetValue(k, out v) ? v : def; }
    static ulong ParseULong(string s) { ulong v; return ulong.TryParse(s, out v) ? v : 0; }

    static bool _createDone; static EResult _createResult; static PublishedFileId_t _createId; static bool _createEula;
    static bool DoCreate(uint appId, out PublishedFileId_t id, out string err) {
        id = new PublishedFileId_t(0); err = null; _createDone = false; _createResult = EResult.k_EResultNone; _createEula = false;
        var call = SteamUGC.CreateItem(new AppId_t(appId), EWorkshopFileType.k_EWorkshopFileTypeCommunity);
        var cr = CallResult<CreateItemResult_t>.Create((r, io) => {
            _createResult = r.m_eResult; _createId = r.m_nPublishedFileId; _createEula = r.m_bUserNeedsToAcceptWorkshopLegalAgreement; _createDone = true;
        });
        Keep.Add(cr); cr.Set(call);
        Pump(120000, () => _createDone, "CreateItem");
        if (!_createDone) { err = "等 120 秒没回调"; return false; }
        if (_createResult != EResult.k_EResultOK) {
            err = _createResult.ToString();
            if (_createEula) err += "（需要先在 Steam 里接受创意工坊法律协议）";
            return false;
        }
        id = _createId; return true;
    }

    static bool _submitDone; static EResult _submitResult; static bool _submitEula;
    static bool DoSubmit(UGCUpdateHandle_t h, string note, out string err) {
        err = null; _submitDone = false; _submitResult = EResult.k_EResultNone; _submitEula = false;
        var call = SteamUGC.SubmitItemUpdate(h, note);
        if (call.m_SteamAPICall == 0) { err = "SubmitItemUpdate 返回空 call"; return false; }
        var cr = CallResult<SubmitItemUpdateResult_t>.Create((r, io) => {
            _submitResult = r.m_eResult; _submitEula = r.m_bUserNeedsToAcceptWorkshopLegalAgreement; _submitDone = true;
        });
        Keep.Add(cr); cr.Set(call);

        var sw = Stopwatch.StartNew();
        string lastStatus = null;
        while (!_submitDone && sw.ElapsedMilliseconds < 300000) {
            SteamPump.Pump();
            ulong done, total;
            var st = SteamUGC.GetItemUpdateProgress(h, out done, out total);
            string s = statusText(st, done, total);
            if (s != lastStatus) { Console.WriteLine("   " + s); lastStatus = s; }
            Thread.Sleep(120);
        }
        if (!_submitDone) { err = "等 300 秒没回调"; return false; }
        if (_submitResult != EResult.k_EResultOK) {
            err = _submitResult.ToString();
            if (_submitEula) err += "（需要先在 Steam 里接受创意工坊法律协议）";
            if (_submitResult == EResult.k_EResultFail) err += "（多半是被限流，等 60 秒再试）";
            return false;
        }
        return true;
    }

    static string statusText(EItemUpdateStatus st, ulong done, ulong total) {
        switch (st) {
            case EItemUpdateStatus.k_EItemUpdateStatusPreparingConfig: return "准备配置...";
            case EItemUpdateStatus.k_EItemUpdateStatusPreparingContent: return "准备内容...";
            case EItemUpdateStatus.k_EItemUpdateStatusUploadingContent: return "上传内容 " + (total > 0 ? (done * 100 / total) + "%" : done + "B");
            case EItemUpdateStatus.k_EItemUpdateStatusUploadingPreviewFile: return "上传封面...";
            case EItemUpdateStatus.k_EItemUpdateStatusCommittingChanges: return "提交更改...";
            default: return "状态 " + st;
        }
    }

    static void Pump(int timeoutMs, Func<bool> done, string what) {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < timeoutMs) { SteamPump.Pump(); Thread.Sleep(60); }
    }
}
}