# QuestNav（任务指路）

一个面向 **最终幻想 XIV（国服 / 卫月 Dalamud）** 的小插件：在屏幕上放一个小窗口，**选一个进行中的任务，点一下（或按热键）就自动走到任务目标点**。

它只做“走到目标旁边”这件事：不自动对话、不自动接/交任务、不跳字幕、不自动完成任务。

- 源码仓库：<https://github.com/hahaha108/QuestNav>
- 发布包：<https://github.com/hahaha108/QuestNav/releases>
- 自定义插件仓库地址（装/更新用，见下文「安装」）：

```
https://raw.githubusercontent.com/hahaha108/QuestNav/main/pluginmaster.json
```

国内网络访问 raw 慢或失败时改用：

```
https://cdn.jsdelivr.net/gh/hahaha108/QuestNav@main/pluginmaster.json
```

> ⚠️ 第三方插件违反游戏用户协议；本插件会**自动移动角色**（还可能在开始时自动召唤坐骑），属于自动化操作。
> 是否使用、用什么账号使用，风险请自行承担。详见文末「风险提示」。

---

## 功能

- **任务下拉框**：列出当前进行中的任务（中文任务名），**默认优先选中主线任务**（按任务分类「主线任务」判断，而非硬编码任务 ID）；不在当前地图的目标会标注「(不在本地图)」。
- **一键出发**：点「出发」按钮，或按热键（默认 `Alt+Q`，可改）。
- **屏幕小窗**：显示当前状态、目标距离、是否可出发。
- **自动坐骑**：目标距离 > 30 米且允许骑乘时自动召唤一只已解锁的坐骑；快到终点（12 米内）自动下坐骑；中途被打下坐骑且距离仍 > 40 米时会自动重新召唤。
- **用户一动就停**：寻路过程中检测到 WASD / 方向键会立即取消。
- **自动取消条件**：进入战斗、角色死亡、进入对话/过场/事件、登出、卸载插件、寻路计划结束。
- **安全状态拦截**：未登录、死亡、副本中、战斗中、对话/过场中、导航网格未就绪、Navex 未加载、目标不在本地图 —— 这些情况下按钮置灰并给出原因，热键也只会提示一句话。

---

## 依赖

| 依赖 | 说明 |
|---|---|
| XIVLauncherCN（蓝月）或其它带 Dalamud 的启动器 | 插件框架，API 等级 **15** |
| [Navex](https://github.com/AtmoOmen/Navex) | 寻路引擎。本插件通过 IPC（`Navex.Move.To` / `Navex.Move.Stop` / `Navex.Move.CurrentPlanID` / `Navex.Nav.IsReady`）驱动移动，必须安装并加载 |

Navex 的第三方仓库地址：

```
https://plugins.atmoomen.top/pluginmaster.json
```

在游戏内 `/xlsettings` → 第三方插件仓库 添加，或把它写进 `dalamudConfig.json` 的 `ThirdRepoList`，然后在 `/xlplugins` 里安装 **Navex**。
首次进入一张新地图时 Navex 会构建导航网格（几十秒），网格没建好之前本插件会显示「导航网格准备中…」。

---

## 安装

### 方式一：从自定义插件仓库安装（推荐）

适合普通使用：装完以后 Dalamud 会**自动检查更新**，不用自己管文件。

1. **先装 Navex**（必须）：`/xlsettings` → 第三方插件仓库 → 粘贴 `https://plugins.atmoomen.top/pluginmaster.json` → 点 `+` → 保存 → `/xlplugins` 搜索并安装 **Navex**，进游戏确认 `/nx` 能打开、导航网格就绪。
2. 在 `/xlsettings` → 第三方插件仓库 里再添加本插件的仓库地址（二选一）：

   ```
   https://raw.githubusercontent.com/hahaha108/QuestNav/main/pluginmaster.json
   ```

   ```
   https://cdn.jsdelivr.net/gh/hahaha108/QuestNav@main/pluginmaster.json
   ```

   （前者是源站、更新最快；国内访问 raw 慢或报错时用后者，jsDelivr 有缓存，版本刚发布时可能要等一会儿才刷新。）
3. 打开 `/xlplugins` → 在「全部插件」里搜索 **QuestNav** → 点安装 → 启用。
4. 进游戏后输入 `/qnav` 打开小窗口；`/qnav debug` 可输出调试信息。

> 插件不会自动帮你装 Navex。没装 Navex 或 Navex 未加载时，窗口会显示「未安装/未加载 Navex」，出发按钮置灰。

### 方式二：直接用编译好的 DLL 作为开发插件加载（自用/开发）

1. 编译，或者取仓库的 release 包，得到 `QuestNav.dll` 和 `QuestNav.json`（必须放在同一目录）。
2. 放到任意固定目录，例如 `D:\QuestNav\build\`。
3. 打开 Dalamud 配置 `%appdata%\XIVLauncherCN\dalamudConfig.json`，加入开发插件位置：

   ```json
   "DevMode": true,
   "DevPluginLoadLocations": {
     "$type": "System.Collections.Generic.List`1[[Dalamud.Configuration.DevPluginLocationSettings, Dalamud]], System.Private.CoreLib",
     "$values": [
       {
         "$type": "Dalamud.Configuration.DevPluginLocationSettings, Dalamud",
         "Path": "D:\\QuestNav\\build\\QuestNav.dll",
         "IsEnabled": true,
         "Nickname": null
       }
     ]
   }
   ```

   （修改前请先退出游戏，否则会被运行中的 Dalamud 覆盖。）
4. 启动游戏，打开 `/xlplugins` → 「已安装 / 开发工具」里能看到 **QuestNav**。**第一次加载它是禁用状态**（新开发插件默认未启用），点开它点「启用」即可；之后再启动会自动保持启用。
5. 进游戏后输入 `/qnav` 打开窗口。

### 方式三：从源码编译

环境要求：

- Windows x64、游戏装好且用蓝月启动器运行过一次（这样 `%appdata%\XIVLauncherCN\addon\Hooks\dev\` 里会下载好 Dalamud 开发库）；
- [.NET SDK 10](https://dotnet.microsoft.com/download)（工程 `TargetFramework` 为 `net10.0-windows`）。

编译：

```powershell
cd QuestNav
dotnet build -c Release
```

产物在 `..\build\QuestNav.dll`（工程里 `OutputPath` 指向 `..\build\`）。

工程里的 Dalamud 引用路径默认是：

```xml
<DalamudLibPath>$(appdata)\XIVLauncherCN\addon\Hooks\dev\</DalamudLibPath>
```

如果你用的是国际服（目录为 `XIVLauncher`）或自定义数据目录，改这一行即可。

> 编译完 DLL 被替换时，Dalamud 开发插件会自动重载；游戏运行中也可以直接重新编译（新版本会在日志里出现 `Unloading/Loading QuestNav`）。

---

## 使用方法

| 操作 | 说明 |
|---|---|
| `/qnav` | 开关「任务指路 QuestNav」窗口 |
| `/qnav debug` | 把当前所有 HUD 地图标记、每个进行中任务的解析结果写入日志（`/xllog` 或 `dalamud.log`），用来排查“为什么某个任务找不到目标” |
| `Alt+Q`（可改） | 出发 / 停止（仅在游戏窗口为前台且没在打字时生效） |
| 点窗口「出发」 | 开始走向下拉框里选中的任务目标 |
| 点窗口「停止」 | 立即停止 |
| 按 WASD / 方向键 | 开始后只要检测到你按了移动键，立刻取消 |

窗口内容：

- **下拉框**：当前进行中的任务，主线带 `[主线]` 前缀，不在本图的带 `(不在本地图)`；默认选中主线。
- **出发 / 停止**：不可出发时按钮置灰，下方黄字写明原因（如「对话/过场中」「副本中不可用」「目标不在本地图」）。
- **状态行**：`前往「xxx」…`、`已到达「xxx」附近`、`检测到手动移动，已取消` 等。
- **目标距离**：到当前所选任务目标的直线距离。

### 配置

配置文件在 `%appdata%\XIVLauncherCN\pluginConfigs\QuestNav.json`（首次保存后生成），字段：

| 字段 | 默认 | 含义 |
|---|---|---|
| `HotkeyAlt` / `HotkeyCtrl` / `HotkeyShift` | `true` / `false` / `false` | 热键修饰键 |
| `HotkeyVk` | `81`（`Q`） | 热键主键的虚拟键码（`Q`=0x51、`F`=0x46、`G`=0x47 …） |
| `SelectedQuestRowId` | 0 | 上次选中的任务（`0x10000 \| QuestId`），用于恢复选择 |

改完请重载插件（或在游戏里改回 `SelectedQuestRowId` 对应的选择）。

---

## 工作原理（给想改代码的人）

1. **任务列表**：读 `QuestManager.Instance()->NormalQuests` 里的 `QuestId`，用 `0x10000 | QuestId` 查 Lumina `Quest` 表得到中文任务名；是否主线看 `JournalGenre → JournalCategory` 的名字里是否含「主线」（并排除「外传」），失败时退回分类 ID 1–15 的区间判断。
2. **目标位置**：读 `AgentHUD.Instance()->MapMarkers`（`MapMarkerData`）。任务标记的 `DataId`（或 `ObjectiveId`）正好等于该任务的 `QuestId`，再限制 `MapId` 为当前地图，取最近的一个；若没有任务 ID 匹配，仅当 marker 的 tooltip 文本与任务名完全相同才采用。
   **不会**按“最近的主线/支线图标”去猜目标（那会指向别的任务的 NPC），找不到就判定为「目标不在本地图」。
3. **移动**：`Navex.Move.To(目标坐标, 1 /*Ground*/, 2.0f)`，到达判定为「水平距离 ≤ 3 米且高度差 ≤ 4 米」；然后 `Navex.Move.Stop` / `Navex.Move.CurrentPlanID == 0` 判断是否结束。
4. **坐骑**：`/mount "已解锁坐骑名"`；可骑状态用 `ActionManager.GetActionStatus(GeneralAction, 9) == 0` 判断；下坐骑通过再触发一次 `GeneralAction 9`（等价于再按一次坐骑键）。
5. **取消**：`GetAsyncKeyState` 轮询 WASD / 方向键；`ConditionFlag` 判断战斗、死亡、对话/过场、事件；`ClientState.IsLoggedIn` 判断登出。

项目结构：

```
QuestNav/
  QuestNav.csproj          工程与 Dalamud 引用
  QuestNav.json            插件清单（Dalamud 开发插件用）
  Plugin.cs                入口：/qnav 命令、菜单、Framework 循环
  Configuration.cs         配置
  Services/QuestService.cs 任务列表、主线判定、目标解析（HUD 标记）
  Services/NavService.cs   Navex IPC、坐骑/下马、取消条件、热键
  Windows/MainWindow.cs    ImGui 小窗口
```

---

## 发布新版本（维护者备忘）

1. 改 `QuestNav/QuestNav.json` 的 `AssemblyVersion`（四段数字，递增）与 `QuestNav.csproj` 的 `<Version>`；
2. `dotnet build -c Release` 后把 `build/QuestNav.dll` + `build/QuestNav.json` 打包成 `QuestNav-vX.Y.Z.zip`；
3. 新建 GitHub Release（tag `vX.Y.Z`）并上传该 zip；
4. 更新仓库根目录 `pluginmaster.json`：`AssemblyVersion`、`DownloadLinkInstall` / `DownloadLinkUpdate`（指向新 zip）、`Changelog`、`LastUpdate`（unix 时间戳）→ 提交推送；
5. 用户在 `/xlplugins` 里刷新即可看到更新（jsDelivr 地址由于缓存，可能延迟一会儿）。

---

## 已知限制

- **仅同一张地图内的地面移动**；跨地图、跨楼层/不同层、传送、坐飞艇等不做处理。目标不在本地图时只提示「目标不在本地图」。
- 目标是“去某地”“调查某处”但游戏没在地图上打任务标记的步骤，可能解析不到目标（显示 `NO TARGET`）。
- 目标所在位置 Navex 地面网格走不过去（如高台、只能飞的区域）会较快显示「寻路已结束（可能无法到达）」，需要自己看路或改用 Navex 的其它模式。
- 依赖 Navex；Navex 没加载 / 网格未就绪时不可用。
- 游戏版本更新、Dalamud API 升级后需要重新编译；插件清单里的 `DalamudApiLevel` 也要同步改。

---

## 风险提示

- 本插件属于第三方插件，违反《最终幻想 XIV》用户协议及国服相关条例（国服处罚细则把使用非官方授权的第三方软件、插件列为违规，最低 30 天、最高永久封禁）。
- 它**自动控制角色移动**（含自动召唤/下坐骑），属于自动化行为，处罚风险高于纯界面/提示类插件。
- 请勿无人值守挂机、勿直播或录屏展示界面、勿使用主力账号冒险。使用本插件造成的一切后果由使用者自行承担。

---

## 致谢

- [AtmoOmen/Navex](https://github.com/AtmoOmen/Navex)：寻路引擎与 IPC。
- [NightmareXIV/TextAdvance](https://github.com/NightmareXIV/TextAdvance)：早期思路参考（任务实体判定、坐骑召唤写法）。
- [goatcorp/Dalamud](https://github.com/goatcorp/Dalamud)、[FFXIVClientStructs](https://github.com/aers/FFXIVClientStructs)、[Lumina](https://github.com/NotAdam/Lumina)：框架与游戏数据结构。

本项目以 [MIT License](LICENSE) 开源，仅供学习交流。
