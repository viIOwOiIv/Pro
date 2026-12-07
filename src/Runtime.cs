using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Steamworks;

namespace PsuUpload {

// Steam 回调泵。
// 为什么要有这个类：托盘线程要更新「Steam 已连接 / 掉线」，上传时又要在等回调的循环里
// 自己泵。两个地方同时调 SteamAPI.RunCallbacks() 不是保证线程安全的，
// 所以全部收口到一把锁里。锁很便宜，5 个调用点全换掉不费事。
static class SteamPump {

    static readonly object L = new object();
    static volatile bool _want;

    public static void Pump() {
        lock (L) { try { SteamAPI.RunCallbacks(); } catch { } }
    }

    // 托盘模式下起一个后台泵，200ms 一次。
    public static void Start() {
        if (_want) return;
        _want = true;
        var t = new Thread(() => {
            while (_want) {
                Pump();
                Thread.Sleep(200);
            }
        }) { IsBackground = true, Name = "steam-pump" };
        t.Start();
    }

    public static void Stop() { _want = false; }

    public static bool LoggedOn() {
        try { return SteamUser.BLoggedOn(); } catch { return false; }
    }
}

// 单实例：开两次只留一个管道服务。
// 第二个实例不报错也不弹窗，静悄悄退掉即可——玩家双击两次图标不该看见报错。
static class SingleInstance {
    static Mutex _m;
    public static bool Claim() {
        try {
            bool created;
            _m = new Mutex(true, @"Local\PsuUpload_single", out created);
            return created;
        } catch { return true; }   // 拿不到就当作可以跑，不要因为一个锁把功能挡死
    }
}

// 输出通道。
// 这个程序是 WinExe：双击启动时不该弹黑框。但从 cmd / PowerShell 手动跑的时候
// 得能看见输出，否则排障全靠猜。
//
// 关键坑（踩过）：PowerShell 调用外部程序时是用管道捕获输出的，这时
// Console.IsOutputRedirected 为 true，stdout 已经是可用的管道 —— 别去 AttachConsole，
// 一旦 attach 到自己父进程的控制台缓冲区，字节会按控制台代码页解释，满屏乱码。
static class ConsoleAttach {

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AllocConsole();

    public static void TryAttach() {
        try {
            if (Console.IsOutputRedirected) {
                // 父进程给了管道，直接写。.NET 默认 StreamWriter 就是 UTF-8。
                var o = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                Console.SetOut(o);
                Console.SetError(o);
                return;
            }
            // 没有重定向：要么是控制台程序，要么压根没有控制台（双击）。
            const int ATTACH_PARENT_PROCESS = -1;
            if (AttachConsole(ATTACH_PARENT_PROCESS)) {
                var o = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                Console.SetOut(o);
                Console.SetError(o);
                try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            }
            // Attach 失败 = 双击起的，没控制台。正常，什么都不用做。
        } catch { }
    }
}

}
