# PsuUpload — 《Probably Stolen》创意工坊上传器

在游戏里点一个按钮，把本地模组传上创意工坊，不用退出游戏、不用敲命令行。

配套模组：[工坊上传桥](https://steamcommunity.com/sharedfiles/filedetails/?id=3851735165)（创意工坊）

**下载**：[Releases](https://github.com/viIOwOiIv/PsuUpload/releases/latest) 页里有 `PsuUpload-slim.zip` 和 `PsuUpload-single.exe` 两个包，功能完全一样，挑一个下。源码就在这个仓库里，自己编译也行（见 [BUILD.md](BUILD.md)）。

---

## 它是干什么的

《Probably Stolen》自己不允许模组调用 `SteamUGC` 的上传接口 —— 扫描器和运行时守卫两层都封死了，这是官方的设计，绕不过去。所以「在游戏里点一下就上传」这件事，只能拆成两半：

- **游戏里的模组**（工坊上传桥）：只负责把「我想传这个模组」这句话递出去，它不碰 Steam、不碰文件；
- **这个程序**（PsuUpload）：在游戏外面跑，真正做打包和上传。**确认窗口在它这里弹，你点了确认它才动手。**

两个通过本机命名管道说一句话，就这样。没有网络、没有账号、没有后台服务。

---

## 为什么确认窗口不在游戏里

游戏进程加载了你所有的模组，其中可能就有恶意的那个。游戏里显示的任何信息、玩家的任何一次点击，都无法保证没被模组改过或劫持。

所以「授权」这件事必须发生在游戏进程之外。游戏只能发出**请求**，请求不是授权。这个程序收到请求之后，会自己重新算一遍事实：

| 显示的东西 | 从哪来 |
|---|---|
| 模组名、ID、版本 | 从暂存副本里的 `manifest.xml` 读，不是请求里带来的 |
| 源目录 | 上传器自己匹配到的，不是请求里带来的 |
| 目标工坊物品的标题 / 作者 / 当前可见性 | 向 Steam 现查 |
| 文件清单 | 从暂存副本列，不是从源目录列 |
| 内容 SHA-256 | 打包时现算，**你确认的是这一串字节，不是某个目录名** |

确认之后、真正上传之前，还会再验一次哈希 —— 暂存副本和确认时不一致就中止。

请求方可以在附言里写任何话，那一栏是明确标注「来自游戏进程，未经核实，只作参考」的。它影响不了上面任何一项。

---

## 它能做什么 / 不能做什么

**能**
- 传一个本地模组（`Mods\<名字>\`）
- 传一个工坊模组（`content\4348910\<ID>\`）
- 更新你自己已经发布的工坊物品
- 命令行模式手动传（`--folder <目录>`）

**不能**
- **删除工坊物品** —— 这个能力被刻意移除了。删除不可撤销，而这个程序会被游戏内按钮调用；一旦带上 `DeleteItem`，任何能碰到它进程的东西都能删你账号下的东西。要删去创意工坊页面手动删，一次一次点，删错了也看得见。
- 传别人的工坊物品 —— 收货前会先查归属，不是自己的直接拒
- 传 Steam 库以外任何位置的文件夹
- 修改已有物品的可见性（新建时才能设）

---

## 安装

### 1. 下载

下哪个？看你要不要装 .NET：

| 版本 | 体积 | 需要装东西吗 |
|---|---|---|
| **`PsuUpload-slim.zip`** | 227 KB | 需要 [.NET 8 桌面运行时](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows x64 那个，装一次就行） |
| **`PsuUpload-single.exe`** | 68.5 MB | 不用，双击就能跑 |

两个功能完全一样。第一版先试试 slim，跑不起来（提示缺运行时）再换 single。

> single 版第一次启动要解压到临时目录，实测 7~10 秒；之后再启动不到 1 秒。介意的话用 slim。

### 2. 解压

解压到一个固定的地方，别放在 Steam 目录里，也别放在下载文件夹里（会被清理掉）。

```
D:\PsuUpload\
  ├─ PsuUpload.exe
  ├─ PsuUpload.dll
  ├─ PsuUpload.deps.json
  ├─ PsuUpload.runtimeconfig.json
  ├─ com.rlabrecque.steamworks.net.dll
  ├─ steam_appid.txt
  └─ 启动上传器.bat          ← 双击这个
```

**这 7 个文件必须放在一起**，少一个都跑不起来。解压后合计 598 KB（含 bat），`steam_api64.dll` 由脚本后来补上 310 KB。

### 2.5 关于 `steam_api64.dll`

压缩包里**没有**这个文件 —— 它是 Valve 的东西，随游戏分发，我不能打包再分发。

第一次跑 `启动上传器.bat` 的时候它会自己去找：

```
  steam_api64.dll not found. Looking for your game folder...
  Copied from: <Steam库>\steamapps\common\Probably Stolen\Probably Stolen_Data\Plugins\x86_64
```

找到就自动复制过来，之后不用管了。

找不到的话（游戏装在别的库/别的盘）会提示你手动复制，文件在这个位置：

```
<Steam库>\steamapps\common\Probably Stolen\Probably Stolen_Data\Plugins\x86_64\steam_api64.dll
```

> **注意**：不是游戏根目录。游戏根目录里没有这个文件，它在 `Probably Stolen_Data\Plugins\x86_64\` 下面 — 我第一版 README 就写错了。

### 3. 装模组

订阅工坊里的[工坊上传桥](https://steamcommunity.com/sharedfiles/filedetails/?id=3851735165)，或在游戏里启用它。

### 4. 启动

双击 `启动上传器.bat`。

**第一次跑会变成托盘图标**，在右下角。看到蓝底白箭头的图标就成了，右键它能看到状态：

```
Steam：你的名字
游戏连接：等待中…
──────────
✓ 开机自动启动（已开）
打开上传记录
打开数据目录
──────────
退出
```

**第一次运行会自动设成开机自启**，之后开机它自己就在，你不用管。不想这样的话，右键菜单里取消勾选「开机自动启动」就行——**取消之后它就不会再自己加回来**（会记一笔）。

**这个图标别退**，退了就传不了。可以先开上传器再开游戏，也可以反过来。

> 想看见日志（排障用）：命令行跑 `PsuUpload.exe --serve`，会是一个带输出的控制台窗口，不会进托盘。

### 5. 上传

游戏里 → 模组列表 → 点一个本地模组 → 点【上传到创意工坊】。

然后会弹一个确认框（**会抢到最前面**），看清楚再点。

---

## 确认框里看什么

```
操作账号    你的名字  (76561198…)
模组        存档清理
模组 ID     dsk.save_guard
版本        0.5.8
源目录      <Steam库>\...\Mods\SaveGuard

目标        新建物品（上传后由 Steam 分配 ID）
可见性      隐藏

── 谁会在意这次上传 ─────────────
这是个新物品，暂时没有订阅者。可见性 隐藏…

── 请求方附言（来自游戏进程，未经核实，只作参考）──
从游戏内模组列表发起
```

四件事必须对得上：

1. **模组名和源目录是你要传的那个** —— 名字对但目录不对，说明有人在冒名
2. **可见性** —— 新建时是 `隐藏` 就对了，想公开再单独改
3. **是不是「更新」且「当前可见性 = 公开」** —— 如果是，会有一条红字警告：你的更新会直接推给所有订阅者。先确认那是你的物品
4. **内容指纹** —— 窗口下半部分有完整 SHA-256。如果它是从别处（比如群里）拿到的一个「请帮忙传一下」的东西，对一下哈希

**默认按钮是【取消】**，回车不会误确认，60 秒没动自动取消。

---

## 常见问题

**提示「游戏外的上传程序没在运行」**
看右下角有没有那个蓝底白箭头图标。没有就双击 `启动上传器.bat`，起来之后再点一次按钮。

**提示「找不到 ID 为 xxx 的模组」**
只认 Steam 库里 `<Steam库>\steamapps\common\Probably Stolen\Mods\` 和 `<Steam库>\steamapps\workshop\content\4348910\` 这两处。模组放在别处不会被认。

**更新了模组文件但传上去还是旧的**
上传前会复制一份到暂存目录并从副本打包，所以改完文件直接点上传就行，不用重启游戏。但如果改的是 `manifest.xml` 里的名字，游戏里显示的还是旧的（游戏缓存了），传上去的标题会跟着新的走。

**卡在「已有任务在跑」**
一次只处理一个上传。等前一个结束，或右键托盘图标退出重开。

**不想让它开机自启**
右键托盘图标 → 点一下「开机自动启动（已开）」取消掉。取消会被记住，以后不会自己加回来。

**点了确认但失败了**
看上传器窗口里的红字。常见几种：
- `k_EResultFail` —— Steam 限流，等 60 秒再试
- `需要先在 Steam 里接受创意工坊法律协议` —— 去 Steam 客户端同意一次
- `提交超时` —— 网络问题，重试

**上传记录在哪**
`%LOCALAPPDATA%\PsuUpload\history.txt`，每次点确认/取消/失败都记一行。
暂存副本在 `%LOCALAPPDATA%\PsuUpload\staging\`，超过 24 小时的自动清掉。

---

## 安全说明

这个程序做的事，说白了就三件：读模组文件夹、弹一个窗口问你、调 Steam 的上传接口。它不联网、不上报、不读你的其它文件。

几条边界，写在这里是为了让你能核：

- **管道只对本机、只对当前用户开放**。ACL 里只有你一个 SID 的允许规则，别的身份一条都没有，连接阶段就会被拒（远程 / 网络登录的身份 SID 不同，同样过不了这道）。
- **一次只处理一个请求**，不做并发。
- **只认两个根目录**，请求里写路径没用 —— 它只收模组 ID，路径自己拼。
- **没有删除能力**。
- **上传前复制到暂存目录**，从副本打包；确认后不再回读源目录（避免确认完源文件被换掉）。
- **确认绑定内容哈希**，不是绑定目录路径。
- **写注册表只有一处**：开机自启那个 `HKCU\...\Run\PsuUpload` 值，右键菜单里随时能取消。别的什么都不写。

不能保证的部分，也说清楚：

- 它和游戏是**同一个用户权限**在跑。如果有个恶意模组能在你账号权限下直接控制这个进程，或者能骗你去点确认，那这套设计挡不住。
- 这个程序**不扫描模组内容**。它上传的是你自己的东西，扫不扫没有意义；但如果你是「帮别人传」，请自己看一遍再点确认。
- **别把上传器给别人用**。它的确认窗口是基于「当前登录的 Steam 账号就是物品作者」这个前提，换个人登录，保护就失效了。

---

## 命令行用法

不装模组也能用，纯命令行手动传：

```bat
:: 只校验清单，不联 Steam（改完 manifest 先跑这个）
PsuUpload.exe --folder "D:\...\Mods\我的模组" --validate

:: 更新已有物品
PsuUpload.exe --folder "D:\...\Mods\我的模组" --id 1234567890 ^
  --note-file note.txt --desc-file desc.txt --set-desc ^
  --preview preview.png --lang schinese

:: 新建物品（--visibility 0公开 1仅好友 2隐藏 3未列出）
PsuUpload.exe --folder "D:\...\Mods\我的模组" --id 0 --visibility 2 ^
  --note-file note.txt --desc-file desc.txt ^
  --preview preview.png --lang schinese
```

`--validate` 会检查这些，比 Steam 报错早：

```
manifest OK
  id       = dsk.xxx
  name     = xxx
  version  = 1.0.0
  caps     = files
  games    = 0.46D
  dll size = Xxx.dll -> 135168 bytes
  files    = 4 (212 KB)
  hygiene  = OK（扩展名白名单内、无备份、无未声明的可执行文件）

VALIDATE OK（未联 Steam）
```

几个容易踩的：

- **目录里不能留备份文件**（`.bak` / `.orig` / `.old`），会被扫描器判 `payload-file`，整个模组不加载
- **`--desc-file` 不加 `--set-desc` 不会覆盖已有描述**
- **封面必须 1280×720**，`--validate` 不查这个，Steam 会
- **`--no-content` 必须同时给 `--preview`**，Steam 的规矩
- **中文描述要单独跑一轮 `--lang schinese`**

---

## 卸载

1. 右键右下角托盘图标 → **退出**
2. 删掉解压的那个文件夹
3. 如果不想留痕：`reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v PsuUpload /f`

游戏里的模组单独取消订阅。

数据目录 `%LOCALAPPDATA%\PsuUpload\` 可以一起删（里面有上传记录、日志、暂存副本），不影响任何东西。

---

## 许可

MIT。源码在 [GitHub](https://github.com/viIOwOiIv/PsuUpload)。

用的第三方库：[Steamworks.NET](https://github.com/rlabrecque/Steamworks.NET)（MIT）。

> `steam_api64.dll` 由启动脚本自动从游戏目录取，不用手动管。

---

## 踩过的坑（给想改源码的人）

- **`AccessTools.Method(t, ...)` 传变量会被判 computed type**，必须把 `typeof(X)` 字面量内联进去
- **`Task.Run` 命中 `threads` 规则**，改用 `Stream.ReadAsync` + `Wait`
- **`Process.Start` 在模组里是硬拒的**，`Application.OpenURL` 只有参数是 `https://` 字面量才放行
- **`<Capabilities>` 空也能加载**，只要不碰那些要声明的类型
- **`GUIUtility.systemCopyBuffer` 零规则**，不需要任何 capability
- **越出读档页 plate 那 900 宽框线的按钮根本不渲染**（不是被裁，是不画）
- **模组目录留 `.bak` 会判 `payload-file`，整个模组不加载**
