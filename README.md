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

> ⚠️ 第三方插件违反游戏用户协议；本插件会**自动移动角色**（移动方式由 MappingTheRealm 决定，坐骑/飞行/传送等均在 MTR 侧），属于自动化操作。
> 是否使用、用什么账号使用，风险请自行承担。详见文末「风险提示」。

---

## 功能

- **任务下拉框**：列出当前进行中的任务（中文任务名），**默认优先选中主线任务**（按任务分类「主线任务」判断，而非硬编码任务 ID）。
- **一键出发**：点「出发」按钮，或按热键（默认 `Alt+Q`，可改）。
- **屏幕小窗**：显示当前状态、目标距离、是否可出发。
- **区域型目标精确定位**：任务目标是“区域圈”（如“在指定区域调查/等待”）时，自动从内嵌的 `spots.json` 中取该区域内的精确交互点，而不是只走到区域圆心。
- **多目标优先最近**：同一任务有多个并行目标时，优先前往离玩家最近的那个。
- **跨地图导航**：目标不在当前地图时，会根据任务地点/接取点/点位表推测目标区域，交给 MappingTheRealm 跨图前往，到达后继续走到精确目标点。
- **用户一动就停**：寻路过程中检测到 WASD / 方向键会立即取消。
- **自动取消条件**：进入战斗、角色死亡、进入对话/过场、登出、卸载插件、寻路失败/超时。
- **安全状态拦截**：未登录、死亡、副本中、战斗中、对话/过场中、MappingTheRealm 未就绪、找不到目标 —— 这些情况下按钮置灰并给出原因，热键也只会提示一句话。
- **付费传送开关**：可选是否允许跨图路线使用消耗金币的大水晶传送（默认关闭）。

---

## 依赖

| 依赖 | 说明 |
|---|---|
| XIVLauncherCN（蓝月）或其它带 Dalamud 的启动器 | 插件框架，API 等级 **15** |
| [MappingTheRealm](https://dalamud-plugins.senither.com/plugin/MappingTheRealm)（MTR） | 导航引擎。本插件通过 IPC（`MappingTheRealm.PathToArea` / `PathToTerritory` / `Stop` / `GetNavigationStatus` / `IsReady`）驱动移动，必须安装并加载 |

MappingTheRealm 的第三方仓库地址：

```
https://love.puni.sh/ment.json
```

在游戏内 `/xlsettings` → 第三方插件仓库 添加，或把它写进 `dalamudConfig.json` 的 `ThirdRepoList`，然后在 `/xlplugins` 里安装 **MappingTheRealm**。
MTR 会为地图构建导航网格并缓存（默认在 MTR 设置的缓存目录，本机示例为 `D:\meshcache`）；跨图时还需要它自己的世界旅行数据。路线规划较慢时（尤其首次进入某张图）请稍等。

> 移动方式（步行、冲刺、坐骑/召唤/下坐骑、飞行、传送、城内传送网、跳跃/落差等）由 **MappingTheRealm** 根据它自己的设置和路线规划决定；QuestNav 只负责告诉它“去哪里”。

---

## 安装

### 方式一：从自定义插件仓库安装（推荐）

适合普通使用：装完以后 Dalamud 会**自动检查更新**，不用自己管文件。

1. **先装 MappingTheRealm**（必须）：`/xlsettings` → 第三方插件仓库 → 粘贴 `https://love.puni.sh/ment.json` → 点 `+` → 保存 → `/xlplugins` 搜索并安装 **MappingTheRealm**。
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

> 插件不会自动帮你装 MappingTheRealm。没装 MTR 或 MTR 未加载时，窗口会显示「未安装/未加载 MappingTheRealm」，出发按钮置灰。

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

- **下拉框**：当前进行中的任务，主线带 `[主线]` 前缀，不在当前地图的带 `(不在本地图)`；默认选中主线。
- **出发 / 停止**：不可出发时按钮置灰，下方黄字写明原因（如「对话/过场中」「副本中不可用」「找不到可前往的区域」）。
- **状态行**：`前往「xxx」…`、`跨区域前往「xxx」…`、`已到达「xxx」附近`、`检测到手动移动，已取消` 等。
- **目标距离**：到当前所选任务目标的直线距离；目标不在本图时提示会先跨图前往。
- **跨图时允许付费传送**：勾选后允许 MTR 在跨图路线中使用大水晶传送（会花金币）；不勾选则只走免费路线。

### 配置

配置文件在 `%appdata%\XIVLauncherCN\pluginConfigs\QuestNav.json`（首次保存后生成），字段：

| 字段 | 默认 | 含义 |
|---|---|---|
| `HotkeyAlt` / `HotkeyCtrl` / `HotkeyShift` | `true` / `false` / `false` | 热键修饰键 |
| `HotkeyVk` | `81`（`Q`） | 热键主键的虚拟键码（`Q`=0x51、`F`=0x46、`G`=0x47 …） |
| `AllowTeleport` | `false` | 是否允许 MTR 跨图时使用付费大水晶传送（也可在窗口勾选） |
| `SelectedQuestRowId` | 0 | 上次选中的任务（`0x10000 \| QuestId`），用于恢复选择 |

---

## 工作原理（给想改代码的人）

职责划分：**QuestNav 负责“去哪 / 什么时候出发 / 什么时候停”，MappingTheRealm 负责“怎么走 / 实际移动”。**

1. **任务列表**：读 `QuestManager.Instance()->NormalQuests` 里的 `QuestId`，用 `0x10000 | QuestId` 查 Lumina `Quest` 表得到中文任务名；是否主线看 `JournalGenre → JournalCategory` 的名字里是否含「主线」（并排除「外传」），失败时退回分类 ID 1–15 的区间判断。
2. **目标解析**（`QuestService.ResolveTarget`）：
   - 读 `AgentHUD.Instance()->MapMarkers`，只取 `DataId` / `ObjectiveId` 等于该任务 `QuestId` 且 `MapId` 为当前地图的标记。
   - 普通标记（半径很小/为 0）：直接使用游戏坐标，**保证多步骤任务一步步来**（先对话找 NPC，不会被后续区域点带偏）。
   - 区域圈标记（半径 ≥ 20，对应游戏 `Level Type=51`）：与内嵌 `spots.json` 中落在该圈内的精确点位做**一对一分配**（优先同层、离圈心最近），没有记录才退回圈心。
   - 已完成的目标其 HUD 标记会消失；**只从当前活跃的标记解析目标**，因此已完成目标的点位不会进入候选。同一任务多个并行标记各自分配点位后，再统一选离玩家最近的那个。
   - **点击“出发”时会现场重解析一次目标**（不依赖最近一次 700ms 刷新的缓存），多目标刚完成一个就立刻再点也不会跑回已完成点位；任务步骤推进重新规划时同样重新解析。
   - 当前地图没有活跃标记时：本地残余点位兜底 → 按任务名匹配标记 → 跨图候选（spots 所在图、`Quest.PlaceName`、`Quest.IssuerLocation`、同 Zone 小城区）；走兜底时会在日志里记一条 `no active HUD marker; fallback target ...`。
3. **启动寻路**（`NavService`）：
   - 本地目标：`MappingTheRealm.PathToArea(当前地图, 坐标, 半径 4m, false, 选项)`（任务标记常略偏离可行走网格，用区域方式避免 `goal off mesh`）。
   - 跨图候选：`PathToTerritory(目标地图)`；如果候选带精确坐标则调目标地图的 `PathToArea`（MTR 内部会先跨图再走到点）。
   - 规划超时按起终点直线距离自适应：近距离 15 秒，每米 +0.025 秒，上限 45 秒（长距离/复杂地形 MTR 规划更耗时）。规划超时只停止并提示，不重跑回退链；`PathToInteractable → PathToArea → 水下 200m → 忽略高度（仅 MTR 报无地面时）→ 60m 宽范围` 的回退链仍只在 MTR 返回寻路失败时触发。
   - 传给 MTR 的选项：`UseAethernet=true`、`UseAetherytes=AllowTeleport`、`UseChocoboPorter=false`、`PreferCheapest=false`、`PreferFastest=true`、`ReplaceOwnRoute=true`、`QueueIfBusy=false`；坐骑/飞行/冲刺等其余项沿用 MTR 自己的配置。
4. **移动与反馈**：
   - 轮询 MTR 返回的 `Task` 与 `GetNavigationStatus` 更新状态文案。
   - 手动移动、进入战斗、角色死亡、真正进入过场/对话、超时（300 秒）会调用 `MappingTheRealm.Stop` 取消。
   - MTR 自己使用传送门/电梯/城内传送网/切图时产生的 `Occupied`、`BetweenAreas` 等状态不会误触发取消。
   - 本地 `Task` 完成 → 提示已到达；跨图 `Task` 完成 → 重新解析目标并继续本地最后一段；跨图失败 → 尝试下一个候选区域。

### 点位表 `spots.json`

- 只收录游戏里目标为**区域圈**的任务步骤：由 `scripts/area-keys.json` 指定（`Quest.TodoParams → ToDoLocation` 指向的 `Level` 行 `Type == 51` 且半径 ≥ 20，对应 `QuestWork.Sequence`）。
- 对每个区域型步骤，从 Questionable 的 `QuestPaths` 同序列步骤中取出落在区域圈内（按 Territory/Map 匹配）的坐标；排除接取/装备等与位置无关的步骤；多候选点全部保留。
- 例外：若一个区域型序列按上述规则过滤后一个点都不剩（例如整个序列只有 `CompleteQuest` 或 `SinglePlayerDuty` 一步），则该序列内这类带真实坐标的完成点/副本入口也会保留，避免整个 `QuestId:Sequence` 从表中消失。
- 生成结果约 2602 个任务步骤 / 4431 个候选点，作为嵌入资源随 DLL 发布；运行时不依赖 Questionable。
- 重新生成：`node scripts/build_spots.js <Questionable QuestPaths 目录> scripts/area-keys.json QuestNav/spots.json`
  （`scripts/area-keys.json` 由本地 Lumina 探针从游戏表导出，属于离线数据准备。）

项目结构：

```
QuestNav/
  QuestNav.csproj          工程与 Dalamud 引用（嵌入 spots.json）
  QuestNav.json            插件清单（Dalamud 开发插件用）
  spots.json               区域型目标精确点位表（嵌入资源）
  Plugin.cs                入口：/qnav 命令、任务下拉、Framework 循环
  Configuration.cs         配置
  Services/QuestService.cs 任务列表、主线判定、目标解析（HUD/区域圈/跨图候选）
  Services/SpotData.cs     读取 spots.json、按区域圈筛选候选点
  Services/NavService.cs   MappingTheRealm IPC、跨图候选、取消条件、热键
  Windows/MainWindow.cs    ImGui 小窗口
scripts/
  build_spots.js           从 QuestPaths + area-keys 生成 spots.json
  area-keys.json           区域型任务步骤白名单（游戏数据导出）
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

- 跨地图目的地是**推测**出来的：优先用 spots 表里的区域，其次任务地点名/接取点/同 Zone 城区；若任务涉及多张图或特殊副本入口，可能猜错或找不到候选。
- 区域型目标的精确点依赖 `spots.json`：未被 Questionable 收录的步骤或非区域型但游戏只给圈心的任务，可能只能走到区域圆心。
- 移动过程（坐骑、飞行、传送、跳跃/落差、是否绕路）完全由 MappingTheRealm 决定；MTR 在部分受限区域或含跳跃路线会下坐骑/步行，属于 MTR 的路线策略。
- 目标所在位置 MTR 地面网格走不过去（如高台、只能飞的区域、未解锁地图）时会显示「寻路失败（可能无法到达）」。
- 依赖 MappingTheRealm；MTR 没加载/未就绪时不可用。
- 游戏版本更新、Dalamud API 升级后需要重新编译；插件清单里的 `DalamudApiLevel` 也要同步改。

---

## 风险提示

- 本插件属于第三方插件，违反《最终幻想 XIV》用户协议及国服相关条例（国服处罚细则把使用非官方授权的第三方软件、插件列为违规，最低 30 天、最高永久封禁）。
- 它**自动控制角色移动**（坐骑/传送等由 MTR 执行），属于自动化行为，处罚风险高于纯界面/提示类插件。
- 请勿无人值守挂机、勿直播或录屏展示界面、勿使用主力账号冒险。使用本插件造成的一切后果由使用者自行承担。

---

## 致谢

- [MappingTheRealm](https://dalamud-plugins.senither.com/plugin/MappingTheRealm)：导航引擎与 IPC。
- [Questionable](https://github.com/CensoredFFXIV/Questionable)：`spots.json` 精确点位数据来源（离线生成）。
- [goatcorp/Dalamud](https://github.com/goatcorp/Dalamud)、[FFXIVClientStructs](https://github.com/aers/FFXIVClientStructs)、[Lumina](https://github.com/NotAdam/Lumina)：框架与游戏数据结构。

本项目以 [MIT License](LICENSE) 开源，仅供学习交流。
