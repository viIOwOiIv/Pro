# 怎么编

## 你需要

- Windows x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（是 SDK，不是运行时）
- 《Probably Stolen》装在本地（要从它里面取一个 dll）

## 一条命令

```bat
dotnet build -c Release -p:GameDir="<Steam库>\steamapps\common\Probably Stolen"
```

产物在 `bin\Release\PsuUpload.exe`。

`GameDir` 也可以不写命令行，改成设一个环境变量 `PROBABLY_STOLEN_DIR`。

**不给它会直接报错**，不会瞎猜路径 —— 猜错了会链到别的游戏的 `com.rlabrecque.steamworks.net.dll`，编译能过、跑起来行为不对。

### 为什么从游戏目录取那个 dll

唯一的第三方依赖是 `com.rlabrecque.steamworks.net.dll`（Steamworks.NET）。它随游戏发布、不开源到 NuGet 上对应的版本，所以直接从游戏里拿最稳 —— 版本一定和游戏本体对得上。

Linux / macOS 编不了，`UseWindowsForms=true` 且要那个 Windows 的 dll。

## 打包给人用

### A. 框架依赖版（221 KB）

```bat
dotnet publish -c Release -o publish -p:GameDir="..."
```

`publish\` 里挑这 5 个：

```
PsuUpload.exe
PsuUpload.dll
PsuUpload.deps.json
PsuUpload.runtimeconfig.json
com.rlabrecque.steamworks.net.dll
```

再配上仓库里的 `启动上传器.bat` 和 `steam_appid.txt`，打成一个 zip。用户那边要装 .NET 8 桌面运行时。

### B. 自包含单文件（68.5 MB）

```bat
dotnet publish -c Release -o publish-single -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:GameDir="..."
```

用户那边不用装任何运行时。第一次启动要解压到临时目录（实测 7~10 秒），之后不到 1 秒。

### 两个都别做的事

- **不要 `-p:PublishTrimmed=true`** —— `error NETSDK1175: 启用剪裁时，不支持或不推荐使用 Windows 窗体`
- **不要把 `steam_api64.dll` 打进包** —— 那是 Valve 的文件，随游戏分发，不能再分发。`启动上传器.bat` 会自己从用户本机的游戏目录找

### 顺带：`UnityEngine.CoreModule.dll` 已经自动不复制了

`com.rlabrecque.steamworks.net.dll` 引用了 `UnityEngine.CoreModule`，默认会把 `UnityEngine.CoreModule.dll`（1.2 MB）和 `UnityEngine.SharedInternalsModule.dll`（30 KB）一起带到输出目录。这个项目一行 Unity 代码都没有。

`PsuUpload.csproj` 里有个 `DropUnityEngineDeps` target 把它们从复制清单里摘掉了，所以 `bin\Release\` 只有这 5 个文件：

```
PsuUpload.exe  138,752
PsuUpload.dll   54,784
PsuUpload.deps.json  3,574
PsuUpload.runtimeconfig.json  458
com.rlabrecque.steamworks.net.dll  413,952
```

要是我这个 target 出问题（比如 .NET 改了 target 名），手动删那两个 dll 也行，实测删掉后两种模式都正常。

## 自测

```bat
:: 只校验清单，不联 Steam
bin\Release\PsuUpload.exe --folder "D:\...\Mods\某个模组" --validate

:: 起常驻模式（需要 Steam 开着并登录）
bin\Release\PsuUpload.exe --serve
```

`--serve` 起来的正常输出：

```
09:00:26.044  PsuUpload 常驻模式
09:00:26.090  数据目录：C:\Users\<你>\AppData\Local\PsuUpload
09:00:26.095  暂存目录：C:\Users\<你>\AppData\Local\PsuUpload\staging
09:00:26.126  允许的根目录：
09:00:26.127      <Steam库>\steamapps\common\Probably Stolen\Mods
09:00:26.128      <Steam库>\steamapps\workshop\content\4348910
09:00:26.298  Steam: <你的名字>  (7656119…)
09:00:26.310  AppID: 4348910
09:00:26.320  管道名：\\.\pipe\ProbablyStolenUpload_v1
09:00:26.321  只允许当前用户：S-1-5-21-…
09:00:26.330  等待连接…
```

## 代码结构

```
src/
  Program.cs         入口、参数解析、上传流程编排、TryInitSteam
  PipeServer.cs      命名管道服务端 + 协议（Proto.Request / Proto.Response）
  UploadTask.cs      一次上传的七步流程 + 历史记录 + 路径管理
  ModLibrary.cs      只认两个模组根，按 ID 找模组
  Snapshot.cs        复制到暂存目录、算内容哈希、确认后复验
  ItemQuery.cs       向 Steam 现查工坊物品（标题 / 归属 / 可见性）
  ConfirmDialog.cs   确认窗口 —— 整个方案唯一的安全边界
```

## 流程在上面这条链上的位置

```
游戏内模组 ──管道──> PipeServer ─> UploadTask.DoUpload
                                     1. ModLibrary.FindById(只认 ID，不认路径)
                                     2. Snapshot.Create(复制 + 算哈希)
                                     3. ItemQuery.One(现查目标物品)
                                     4. ConfirmDialog.Ask(★授权发生在这里)
                                     5. Snapshot.VerifyUnchanged(复验哈希)
                                     6. SteamUGC.SubmitItemUpdate(只从暂存目录)
                                     7. History.Append
```

中间任何一步失败或超时都走「拒绝」，不重试、不降级。

## 改代码时的几个硬约束

这些是设计本身，不是风格偏好：

- **`ConfirmDialog.Ask` 不能有「跳过」分支**。任何能绕开它的路径都是漏洞。
- **确认窗口显示的东西必须来自上传器自己算的结果**，不能来自请求。（请求里的东西只能进「请求方附言」那一栏，且明确标注未经核实。）
- **确认之后不许再回读源目录**。改了就变成 TOCTOU。
- **不许加 DeleteItem**。这个程序会被游戏内按钮调用，一旦有删除能力，任何能碰到它进程的东西都能删你账号下的东西。
- **`steam_api64.dll` 不进仓库、不进发布包。**

## 踩过的坑

写在这里省得下一个人再踩一遍。

- **`SteamAPI.Init()` 会抛 `DllNotFoundException` 而不是返回 `false`**。缺 dll 时原来是一屏 `Unhandled exception` 堆栈，玩家看不出是什么问题。用 `TryInitSteam` 接住。
- **单文件发布时 `Assembly.Location` 是空串**（warning IL3000）。要拿程序目录用 `AppContext.BaseDirectory`。
- **`NamedPipeServerStreamAcl.Create` 带自定义 security 时拿不到 `PIPE_REJECT_REMOTE_CLIENTS` 选项**。.NET 只在自己生成 ACL（`PipeOptions.CurrentUserOnly`）时才加它。所以这道防线只有 ACL 一条，不是两条 —— 别在文档里写成两条。
- **`PipeSecurity` 里不要加「拒绝 Everyone」**。Deny 优先级高于 Allow，会把当前用户自己也挡在外面（实测踩过）。ACL 里只写一条 Allow 就够了，没有规则等于没权限。
- **`--desc-file` 不带 `--set-desc` 不会覆盖已有描述**。这是刻意的：改描述比改内容危险。
- **`--no-content` 必须同时给 `--preview`**。Steam 的规矩。
- **可见性只在 `CreateItem` 之后能设**。更新已有物品时 `SetItemVisibility` 会被 Steam 忽略，所以确认窗口里更新分支写的是「当前可见性（更新不会改这一项）」。
- **中文描述要单独跑一轮 `--lang schinese`**，不能和英文一起搞定。
- **`for /d %%d in ("...")` 的引号会带进变量**（`DIR=["<Steam库>\..."]`），后续 `if exist` 全假。bat 里先拼普通变量再判断。
- **`.bat` 必须纯 ASCII + CRLF**。cmd 按当前代码页逐字节读文件，LF-only 会让 `if exist` 整个判断失效（表现是「明明文件在，脚本说没有」）。
