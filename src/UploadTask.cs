using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Steamworks;

namespace PsuUpload {

// 上传任务：从「收到请求」到「回话」的全过程
//
// 顺序是固定的，每一步都不能跳：
//   1. 请求 → 只认 modId，自己去找模组目录（请求里的路径一概不用）
//   2. 模组 → 复制成快照，在快照上算哈希
//   3. 目标物品 → 从 Steam 现查（标题 / 归属 / 可见性）
//   4. 确认窗口 → 玩家看到的是快照哈希 + 现查结果
//   5. 快照复验 → 传之前再算一次哈希，跟确认时一致才走
//   6. 上传 → 只从快照目录传
//   7. 记历史 → 时间 / 目标 / 哈希 / 结果
//
// 中间任何一步失败或超时，都走「拒绝」，不重试、不降级。

sealed class UploadHistory {
    public string Time;
    public string ModId, ModName, ModVersion;
    public ulong  TargetItemId;
    public bool   IsNew;
    public string ContentHash;
    public long   TotalBytes;
    public int    FileCount;
    public string Result;      // ok / denied / error
    public string Message;
}

static class UploadTask {

    static readonly object Busy = new object();
    static bool _running;

    public static Proto.Response Handle(Proto.Request req, Action<string> log) {
        switch (req.Op) {
            case Proto.ReqPing:
                return new Proto.Response { Ok = true, Code = "ok", Message = "上传器在线" };
            case Proto.ReqList:
                return HandleList(log);
            case Proto.ReqUpload:
                return HandleUpload(req, log);
            default:
                return new Proto.Response { Ok = false, Code = "error", Message = "未知操作：" + req.Op };
        }
    }

    // ── list：告诉游戏那边有哪些模组可以传 ──────────────────────
    static Proto.Response HandleList(Action<string> log) {
        var mods = ModLibrary.Scan();
        var sb = new StringBuilder();
        sb.Append("{\"ok\":true,\"code\":\"ok\",\"message\":").Append(FlatJson.Str("共 " + mods.Count + " 个模组"))
          .Append(",\"detail\":").Append(FlatJson.Str(
              string.Join("\n", mods.Select(m => m.Id + "\t" + m.Name + "\t" + m.Version + "\t" + (m.FromWorkshop ? "工坊" : "本地")))));
        sb.Append('}');
        log("  列模组：" + mods.Count + " 个");
        return new Proto.Response {
            Ok = true, Code = "ok", Message = "共 " + mods.Count + " 个模组",
            Detail = string.Join("\n", mods.Select(m => m.Id + "\t" + m.Name + "\t" + m.Version + "\t" + (m.FromWorkshop ? "工坊" : "本地")))
        };
    }

    // ── upload ─────────────────────────────────────────────────
    static Proto.Response HandleUpload(Proto.Request req, Action<string> log) {
        // 单任务：同一时间只允许一个上传在跑
        lock (Busy) {
            if (_running) {
                log("  拒绝：已有任务在跑");
                return new Proto.Response { Ok = false, Code = "busy", Message = "已经有一个上传任务在处理了，等它结束。" };
            }
            _running = true;
        }
        try {
            return DoUpload(req, log);
        } finally {
            lock (Busy) { _running = false; }
        }
    }

    static Proto.Response DoUpload(Proto.Request req, Action<string> log) {
        // ── 1. 找模组 ──
        var mod = ModLibrary.FindById(req.ModId);
        if (mod == null) {
            log("  拒绝：找不到模组 " + req.ModId);
            return new Proto.Response { Ok = false, Code = "notfound",
                Message = "上传器里找不到 ID 为「" + req.ModId + "」的模组。\n" +
                          "只有 Steam 库里 Mods\\ 和创意工坊 content\\ 下的模组能传。" };
        }
        log("  模组：" + mod.Label + "  @ " + mod.Folder);

        // ── 2. 快照 ──
        var snap = Snapshot.Create(mod, Paths.StagingRoot());
        if (snap.Error != null) {
            log("  拒绝：快照失败 " + snap.Error);
            return new Proto.Response { Ok = false, Code = "error", Message = "做快照失败：" + snap.Error };
        }
        try {
            log("  快照：" + snap.Files.Count + " 文件 / " + snap.TotalBytes + " 字节 / " + snap.ContentHash.Substring(0, 16) + "…");

            // ── 3. 现查目标物品 ──
            ulong mySteamId = 0;
            string myPersona = null;
            ItemInfo target = null;
            try {
                mySteamId = SteamUser.GetSteamID().m_SteamID;
                myPersona = SteamFriends.GetPersonaName();
            } catch { }

            if (req.TargetItemId != 0) {
                target = ItemQuery.One(req.TargetItemId, 15000);
                if (target == null || !target.Ok) {
                    log("  拒绝：查不到目标物品 " + req.TargetItemId);
                    return new Proto.Response { Ok = false, Code = "error",
                        Message = "查不到工坊物品 " + req.TargetItemId + "。\n" +
                                  (target?.Error ?? "Steam 没返回结果") + "\n\n" +
                                  "更新一个查不到的物品是危险的，已拒绝。" };
                }
                if (!target.IsMine(mySteamId)) {
                    log("  拒绝：物品不属于当前账号");
                    return new Proto.Response { Ok = false, Code = "denied",
                        Message = "工坊物品 " + req.TargetItemId + " 不属于当前 Steam 账号（" +
                                  (target.OwnerName ?? target.OwnerSteamId.ToString()) + "）。\n" +
                                  "这个工具只能更新自己发布的物品。" };
                }
                if (target.Banned) {
                    log("  拒绝：物品已被封禁");
                    return new Proto.Response { Ok = false, Code = "denied", Message = "这个工坊物品已被 Steam 封禁，不能更新。" };
                }
                log("  目标：" + target.Title + "  可见性=" + target.Visibility + "  归属=自己");
            } else {
                log("  目标：新建物品");
            }

            // ── 4. 确认窗口 ──
            var cr = new ConfirmRequest {
                ModName = snap.ModName,
                ModId = snap.ModId,
                ModVersion = snap.ModVersion,
                SourceDir = mod.Folder,
                TargetItemId = req.TargetItemId,
                TargetItemTitle = target?.Title,
                TargetItemOwner = target == null ? null : (target.OwnerName ?? target.OwnerSteamId.ToString()),
                CurrentVisibility = target == null ? -1 : target.Visibility,
                RequestedVisibility = req.Visibility,
                ContentHash = snap.ContentHash,
                TotalBytes = snap.TotalBytes,
                Files = snap.Files,
                RequesterNote = BuildNote(req),
                SteamPersona = myPersona,
                SteamId = mySteamId,
                TimeoutSeconds = 60,
            };

            bool ok = ConfirmDialog.Ask(cr);
            if (!ok) {
                log("  玩家取消");
                History.Append(new UploadHistory {
                    Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ModId = snap.ModId, ModName = snap.ModName, ModVersion = snap.ModVersion,
                    TargetItemId = req.TargetItemId, IsNew = req.TargetItemId == 0,
                    ContentHash = snap.ContentHash, TotalBytes = snap.TotalBytes, FileCount = snap.Files.Count,
                    Result = "denied", Message = "玩家取消或超时"
                });
                return new Proto.Response { Ok = false, Code = "denied", Message = "玩家取消了这次上传。" };
            }

            // ── 5. 快照复验 ──
            string detail;
            if (!snap.VerifyUnchanged(out detail)) {
                log("  拒绝：快照在确认后被改动 " + detail);
                return new Proto.Response { Ok = false, Code = "error",
                    Message = "快照在确认之后被改动了，已中止。\n" + detail + "\n\n" +
                              "这不应该发生。如果反复出现，说明有别的东西在动暂存目录。" };
            }
            log("  快照复验通过");

            // ── 6. 上传 ──
            var res = Uploader.Submit(snap, req, target, log);
            History.Append(new UploadHistory {
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ModId = snap.ModId, ModName = snap.ModName, ModVersion = snap.ModVersion,
                TargetItemId = res.Ok ? res.ItemId : req.TargetItemId,
                IsNew = req.TargetItemId == 0,
                ContentHash = snap.ContentHash, TotalBytes = snap.TotalBytes, FileCount = snap.Files.Count,
                Result = res.Ok ? "ok" : "error", Message = res.Message
            });
            return res;
        } finally {
            snap.Dispose();
        }
    }

    static string BuildNote(Proto.Request req) {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(req.Caller)) parts.Add("请求方：" + req.Caller.Trim());
        if (!string.IsNullOrWhiteSpace(req.Note)) parts.Add(req.Note.Trim());
        // WinForms 的 TextBox 只在 \r\n 处换行，单独的 \n 不换行
        return parts.Count == 0 ? null : string.Join("\r\n", parts);
    }
}

// 上传执行：只从快照目录传
static class Uploader {

    public static Proto.Response Submit(Snapshot snap, Proto.Request req, ItemInfo target, Action<string> log) {
        uint appId = SteamUtils.GetAppID().m_AppId;
        PublishedFileId_t fileId;

        if (req.TargetItemId == 0) {
            log("  CreateItem …");
            string err;
            if (!SteamOps.Create(appId, out fileId, out err)) {
                log("  失败：" + err);
                return new Proto.Response { Ok = false, Code = "error", Message = "新建工坊物品失败：" + err };
            }
            log("  新物品 ID = " + fileId.m_PublishedFileId);
        } else {
            fileId = new PublishedFileId_t(req.TargetItemId);
            log("  更新 " + req.TargetItemId);
        }

        var h = SteamUGC.StartItemUpdate(new AppId_t(appId), fileId);
        if (h.m_UGCUpdateHandle == 0) {
            log("  失败：StartItemUpdate 空句柄");
            return new Proto.Response { Ok = false, Code = "error", Message = "StartItemUpdate 返回空句柄。" };
        }

        // 标题跟快照里的 manifest 走（不是请求里的）
        SteamUGC.SetItemTitle(h, snap.ModName);
        if (!string.IsNullOrWhiteSpace(req.Desc)) SteamUGC.SetItemDescription(h, req.Desc.Trim());

        // 内容只从快照目录取
        if (!SteamUGC.SetItemContent(h, snap.StageDir)) {
            log("  失败：SetItemContent");
            return new Proto.Response { Ok = false, Code = "error", Message = "SetItemContent 失败。" };
        }
        log("  content = " + snap.StageDir);

        string prev = snap.PreviewPath;
        if (prev != null && File.Exists(prev)) {
            if (!SteamUGC.SetItemPreview(h, prev)) {
                log("  失败：SetItemPreview");
                return new Proto.Response { Ok = false, Code = "error", Message = "SetItemPreview 失败。" };
            }
            log("  preview = " + prev);
        } else {
            if (req.TargetItemId == 0) {
                log("  失败：新建必须有 preview.png");
                return new Proto.Response { Ok = false, Code = "error",
                    Message = "新建物品必须有 preview.png（Steam 要求），但快照里没有。" };
            }
            log("  preview = (没有，保留原来的)");
        }

        // 可见性：只在新建时设置。更新时一律不动 —— 防止「偷偷改可见性」
        if (req.TargetItemId == 0) {
            var vis = (ERemoteStoragePublishedFileVisibility)req.Visibility;
            SteamUGC.SetItemVisibility(h, vis);
            log("  visibility = " + vis);
        } else {
            log("  visibility = 保持不变（更新不改可见性）");
        }

        string note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim();
        log("  SubmitItemUpdate …");
        string serr;
        if (!SteamOps.Submit(h, note, log, out serr)) {
            log("  失败：" + serr);
            return new Proto.Response { Ok = false, Code = "error", Message = "提交失败：" + serr, ItemId = fileId.m_PublishedFileId };
        }

        log("  完成 id=" + fileId.m_PublishedFileId);
        return new Proto.Response {
            Ok = true, Code = "ok", ItemId = fileId.m_PublishedFileId,
            Message = (req.TargetItemId == 0 ? "已新建工坊物品 " : "已更新工坊物品 ") + fileId.m_PublishedFileId,
            Detail = "https://steamcommunity.com/sharedfiles/filedetails/?id=" + fileId.m_PublishedFileId
        };
    }
}

// Steam 操作（从旧 Program.cs 抽出来，逻辑不变）
static class SteamOps {
    static readonly List<object> Keep = new List<object>();

    public static bool Create(uint appId, out PublishedFileId_t id, out string err) {
        id = new PublishedFileId_t(0); err = null;
        bool done = false; EResult res = EResult.k_EResultNone; PublishedFileId_t got = new PublishedFileId_t(0); bool eula = false;
        var call = SteamUGC.CreateItem(new AppId_t(appId), EWorkshopFileType.k_EWorkshopFileTypeCommunity);
        var cr = CallResult<CreateItemResult_t>.Create((r, io) => {
            res = r.m_eResult; got = r.m_nPublishedFileId; eula = r.m_bUserNeedsToAcceptWorkshopLegalAgreement; done = true;
        });
        Keep.Add(cr); cr.Set(call);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!done && sw.ElapsedMilliseconds < 120000) { SteamPump.Pump(); System.Threading.Thread.Sleep(60); }
        if (!done) { err = "等 120 秒没回调"; return false; }
        if (res != EResult.k_EResultOK) {
            err = res.ToString();
            if (eula) err += "（需要先在 Steam 里接受创意工坊法律协议）";
            return false;
        }
        id = got; return true;
    }

    public static bool Submit(UGCUpdateHandle_t h, string note, Action<string> log, out string err) {
        err = null;
        bool done = false; EResult res = EResult.k_EResultNone; bool eula = false;
        var call = SteamUGC.SubmitItemUpdate(h, note);
        if (call.m_SteamAPICall == 0) { err = "SubmitItemUpdate 返回空 call"; return false; }
        var cr = CallResult<SubmitItemUpdateResult_t>.Create((r, io) => {
            res = r.m_eResult; eula = r.m_bUserNeedsToAcceptWorkshopLegalAgreement; done = true;
        });
        Keep.Add(cr); cr.Set(call);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string last = null;
        while (!done && sw.ElapsedMilliseconds < 300000) {
            SteamPump.Pump();
            ulong d, t;
            var st = SteamUGC.GetItemUpdateProgress(h, out d, out t);
            string s = StatusText(st, d, t);
            if (s != last) { log("    " + s); last = s; }
            System.Threading.Thread.Sleep(120);
        }
        if (!done) { err = "等 300 秒没回调"; return false; }
        if (res != EResult.k_EResultOK) {
            err = res.ToString();
            if (eula) err += "（需要先在 Steam 里接受创意工坊法律协议）";
            if (res == EResult.k_EResultFail) err += "（多半是被限流，等 60 秒再试）";
            return false;
        }
        return true;
    }

    static string StatusText(EItemUpdateStatus st, ulong done, ulong total) {
        switch (st) {
            case EItemUpdateStatus.k_EItemUpdateStatusPreparingConfig: return "准备配置…";
            case EItemUpdateStatus.k_EItemUpdateStatusPreparingContent: return "准备内容…";
            case EItemUpdateStatus.k_EItemUpdateStatusUploadingContent: return "上传内容 " + (total > 0 ? (done * 100 / total) + "%" : done + "B");
            case EItemUpdateStatus.k_EItemUpdateStatusUploadingPreviewFile: return "上传封面…";
            case EItemUpdateStatus.k_EItemUpdateStatusCommittingChanges: return "提交更改…";
            default: return "状态 " + st;
        }
    }
}

// 路径与历史
static class Paths {
    public static string DataDir() {
        string d = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PsuUpload");
        Directory.CreateDirectory(d);
        return d;
    }
    public static string StagingRoot() {
        string d = Path.Combine(DataDir(), "staging");
        Directory.CreateDirectory(d);
        CleanStale(d);
        return d;
    }
    public static string HistoryFile() { return Path.Combine(DataDir(), "history.txt"); }

    // 清掉超过 24 小时的暂存目录（上次崩溃留下的）
    static void CleanStale(string root) {
        try {
            foreach (var d in Directory.GetDirectories(root)) {
                try {
                    if ((DateTime.Now - Directory.GetLastWriteTime(d)).TotalHours > 24) Directory.Delete(d, true);
                } catch { }
            }
        } catch { }
    }
}

static class History {
    static readonly object L = new object();
    public static void Append(UploadHistory h) {
        lock (L) {
            try {
                var sb = new StringBuilder();
                sb.Append(h.Time).Append('\t')
                  .Append(h.Result).Append('\t')
                  .Append(h.IsNew ? "新建" : "更新").Append('\t')
                  .Append(h.TargetItemId).Append('\t')
                  .Append(h.ModId).Append('\t')
                  .Append(h.ModName).Append('\t')
                  .Append(h.ModVersion).Append('\t')
                  .Append(h.FileCount).Append("文件/").Append(h.TotalBytes).Append("B\t")
                  .Append(h.ContentHash).Append('\t')
                  .Append((h.Message ?? "").Replace('\t', ' ').Replace('\n', ' '))
                  .Append('\n');
                File.AppendAllText(Paths.HistoryFile(), sb.ToString(), new UTF8Encoding(false));
            } catch { }
        }
    }
}
}
