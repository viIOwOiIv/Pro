using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Steamworks;

namespace PsuUpload {

// 从 Steam 现查一个工坊物品的真实信息。
//
// 为什么必须现查：请求里带来的「目标物品 ID」只是一个数字。
// 这个数字到底指向谁的物品、是不是公开的、现在长什么样 —— 只能问 Steam。
// 确认窗口上显示的这一栏如果读不到，就必须显示「读不到」，不能默认成「没问题」。
sealed class ItemInfo {
    public ulong  Id;
    public string Title;
    public ulong  OwnerSteamId;
    public string OwnerName;          // 只有是好友/自己才拿得到
    public int    Visibility = -1;
    public long   FileSize;
    public DateTime UpdatedUtc;
    public bool   Banned;
    public EResult Result;
    public bool   Ok;                 // 查询本身成功
    public string Error;

    public bool IsMine(ulong mySteamId) { return OwnerSteamId != 0 && OwnerSteamId == mySteamId; }
}

static class ItemQuery {

    // 同步查一批物品。超时返回已拿到的部分，没拿到的标记 Error。
    public static Dictionary<ulong, ItemInfo> Query(IEnumerable<ulong> ids, int timeoutMs = 15000) {
        var result = new Dictionary<ulong, ItemInfo>();
        var list = ids.Distinct().Where(i => i != 0).ToList();
        foreach (var id in list) result[id] = new ItemInfo { Id = id, Error = "未查询" };
        if (list.Count == 0) return result;

        UGCQueryHandle_t handle = UGCQueryHandle_t.Invalid;
        try {
            handle = SteamUGC.CreateQueryUGCDetailsRequest(
                list.Select(i => new PublishedFileId_t(i)).ToArray(), (uint)list.Count);
            if (handle == UGCQueryHandle_t.Invalid) {
                foreach (var id in list) { result[id].Error = "CreateQueryUGCDetailsRequest 返回空句柄"; }
                return result;
            }

            bool done = false;
            SteamAPICall_t call = SteamUGC.SendQueryUGCRequest(handle);
            var cr = CallResult<SteamUGCQueryCompleted_t>.Create((r, io) => { done = true; });
            // 需要保住 cr 不被 GC
            Holder.Add(cr);
            cr.Set(call);

            var sw = Stopwatch.StartNew();
            while (!done && sw.ElapsedMilliseconds < timeoutMs) {
                SteamPump.Pump();
                Thread.Sleep(50);
            }
            if (!done) {
                foreach (var id in list) result[id].Error = "查询超时（" + timeoutMs + "ms）";
                return result;
            }

            for (uint i = 0; i < list.Count; i++) {
                var d = new SteamUGCDetails_t();
                if (!SteamUGC.GetQueryUGCResult(handle, i, out d)) {
                    result[list[(int)i]].Error = "GetQueryUGCResult 失败";
                    continue;
                }
                var info = result[list[(int)i]];
                info.Result = d.m_eResult;
                info.Ok = d.m_eResult == EResult.k_EResultOK;
                if (!info.Ok) { info.Error = "Steam 返回 " + d.m_eResult; continue; }
                info.Title = d.m_rgchTitle;
                info.OwnerSteamId = d.m_ulSteamIDOwner;
                info.Visibility = (int)d.m_eVisibility;
                info.FileSize = d.m_nFileSize;
                info.UpdatedUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(d.m_rtimeUpdated).ToLocalTime();
                info.Banned = d.m_bBanned;
                info.Error = null;
                try {
                    var fid = new CSteamID(info.OwnerSteamId);
                    if (fid.IsValid()) {
                        string n = SteamFriends.GetFriendPersonaName(fid);
                        // 陌生人会返回 [unknown]，那不是名字，显示 SteamID 更有用
                        if (!string.IsNullOrEmpty(n) && n != "[unknown]") info.OwnerName = n;
                    }
                } catch { }
            }
            return result;
        } catch (Exception e) {
            foreach (var id in list) if (!result[id].Ok) result[id].Error = "异常：" + e.Message;
            return result;
        } finally {
            try { if (handle != UGCQueryHandle_t.Invalid) SteamUGC.ReleaseQueryUGCRequest(handle); } catch { }
        }
    }

    public static ItemInfo One(ulong id, int timeoutMs = 15000) {
        var d = Query(new[] { id }, timeoutMs);
        return d.ContainsKey(id) ? d[id] : null;
    }

    // CallResult 必须有人持有，否则被 GC 掉就收不到回调
    static readonly List<object> Holder = new List<object>();
}
}
