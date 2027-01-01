using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;

namespace QuestNav.Services;

public enum NavState { Idle, Travelling }

/// <summary>
/// 传给 MappingTheRealm 的移动选项子集（字段名与 MTR 的 MovementOptions 一致）。
/// 默认只步行 / 坐骑 / 城内传送网；花钱的大水晶传送由配置开关决定。
/// </summary>
public sealed class MtrMoveOptions
{
    public bool? UseAethernet { get; set; }
    public bool? UseAetherytes { get; set; }
    public bool? UseChocoboPorter { get; set; }
    public bool? PreferCheapest { get; set; }
    public bool? PreferFastest { get; set; }
    public bool? ReplaceOwnRoute { get; set; }
    public bool? QueueIfBusy { get; set; }
}

public sealed class NavService
{
    private readonly ICallGateSubscriber<int> _apiVersion;
    private readonly ICallGateSubscriber<bool> _isReady;
    private readonly ICallGateSubscriber<uint, Vector3, float, bool, MtrMoveOptions, Task> _pathToArea;
    private readonly ICallGateSubscriber<uint, Vector3, uint, float, MtrMoveOptions, Task> _pathToInteractable;
    private readonly ICallGateSubscriber<uint, MtrMoveOptions, Task> _pathToTerritory;
    private readonly ICallGateSubscriber<object> _stop;
    private readonly ICallGateSubscriber<string> _getStatus;

    public NavState State { get; private set; } = NavState.Idle;
    public string Status { get; private set; } = "待机";
    public Vector3? Target { get; private set; }
    public string TargetQuestName { get; private set; } = "";
    public DateTime StartedAt { get; private set; }

    private Task? _task;
    private QuestEntry? _quest;
    private readonly Queue<(uint Territory, Vector3? Pos)> _candidates = new();
    private bool _crossLeg;
    private bool _crossArrivesAtTarget;
    private Vector3? _crossTargetPos;
    private bool _localUnderwater;
    private bool _localIncludeHeight;
    private bool _localUsedInteractable;
    private bool _interactableTried;
    private bool _underwaterRetryDone;
    private bool _noHeightRetryDone;
    private bool _movementStarted;
    private uint _legTerritory;
    private DateTime _legStartedAt;
    private DateTime _playerMissingSince;
    private const double PlayerMissingTimeoutSeconds = 20;
    /// <summary>普通本地目标：在目标周围 4m 的圆形区域内找可行走点。</summary>
    private const float LocalAreaRadius = 4f;
    /// <summary>水下目标：MTR 无法寻路到水下，放大到 200m 让它在目标附近找一块可达陆地（通常是岸边）。</summary>
    private const float UnderwaterAreaRadius = 200f;
    /// <summary>MTR 开始后一直停留在规划阶段（没有开始移动）超过该秒数则判定为目标不可达。</summary>
    private const double PlanningTimeoutSeconds = 15;

    public NavService()
    {
        _apiVersion = Plugin.PluginInterface.GetIpcSubscriber<int>("MappingTheRealm.ApiVersion");
        _isReady = Plugin.PluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsReady");
        _pathToArea = Plugin.PluginInterface.GetIpcSubscriber<uint, Vector3, float, bool, MtrMoveOptions, Task>("MappingTheRealm.PathToArea");
        _pathToInteractable = Plugin.PluginInterface.GetIpcSubscriber<uint, Vector3, uint, float, MtrMoveOptions, Task>("MappingTheRealm.PathToInteractable");
        _pathToTerritory = Plugin.PluginInterface.GetIpcSubscriber<uint, MtrMoveOptions, Task>("MappingTheRealm.PathToTerritory");
        _stop = Plugin.PluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop");
        _getStatus = Plugin.PluginInterface.GetIpcSubscriber<string>("MappingTheRealm.GetNavigationStatus");
    }

    public bool MtrAvailable
    {
        get
        {
            try { return _apiVersion.HasFunction; }
            catch { return false; }
        }
    }

    public bool Ready
    {
        get
        {
            try { return MtrAvailable && _isReady.InvokeFunc(); }
            catch { return false; }
        }
    }

    private MtrMoveOptions BuildOptions()
    {
        return new MtrMoveOptions
        {
            UseAethernet = true,
            UseAetherytes = Plugin.Instance?.Config?.AllowTeleport ?? false,
            UseChocoboPorter = false,
            PreferCheapest = false,
            PreferFastest = true,
            ReplaceOwnRoute = true,
            QueueIfBusy = false,
        };
    }

    /// <summary>检查是否被游戏状态阻止，返回 null 表示可出发。</summary>
    public string? GetBlockReason(QuestEntry q)
    {
        if (!Plugin.ClientState.IsLoggedIn || Plugin.ObjectTable.LocalPlayer == null) return "未登录";
        if (!MtrAvailable) return "未安装/未加载 MappingTheRealm";
        if (!Ready) return "MappingTheRealm 正在加载…";
        if (Plugin.Condition[ConditionFlag.Unconscious]) return "角色死亡";
        if (IsBusy()) return "对话/过场中";
        if (Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56]) return "副本中不可用";
        if (Plugin.Condition[ConditionFlag.InCombat]) return "战斗中不可用";
        if (q == null) return "未选择任务";
        if (!q.Target.HasValue && !QuestService.HasCandidateTargets(q)) return "目标不在本地图（找不到可前往的区域）";
        return null;
    }

    private static bool IsBusy()
    {
        return Plugin.Condition[ConditionFlag.Occupied]
            || Plugin.Condition[ConditionFlag.Occupied30]
            || Plugin.Condition[ConditionFlag.Occupied33]
            || Plugin.Condition[ConditionFlag.Occupied38]
            || Plugin.Condition[ConditionFlag.Occupied39]
            || Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent]
            || Plugin.Condition[ConditionFlag.OccupiedInEvent]
            || Plugin.Condition[ConditionFlag.OccupiedInQuestEvent]
            || Plugin.Condition[ConditionFlag.OccupiedSummoningBell]
            || Plugin.Condition[ConditionFlag.WatchingCutscene]
            || Plugin.Condition[ConditionFlag.WatchingCutscene78]
            || Plugin.Condition[ConditionFlag.BetweenAreas]
            || Plugin.Condition[ConditionFlag.BetweenAreas51];
    }

    /// <summary>
    /// 行进中真正需要中断的对话/过场状态。
    /// 不包含 Occupied/OccupiedInEvent/BetweenAreas 等：MTR 自己使用传送门、电梯、城内传送网、
    /// 切图时会短暂置上这些状态，不能因此把正在执行的路线取消。
    /// </summary>
    private static bool IsInterruptBusy()
    {
        return Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent]
            || Plugin.Condition[ConditionFlag.WatchingCutscene]
            || Plugin.Condition[ConditionFlag.WatchingCutscene78];
    }

    private string ReadRawStatus()
    {
        try { return _getStatus.InvokeFunc() ?? ""; }
        catch { return ""; }
    }

    /// <summary>MTR 正在进行传送/切图/传送门等步骤时，不按“对话/过场”中断。</summary>
    private static bool IsTransitionStatus(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        var s = raw.ToLowerInvariant();
        return s.Contains("teleport") || s.Contains("warp") || s.Contains("portal")
            || s.Contains("aether") || s.Contains("territory") || s.Contains("moon")
            || s.Contains("eventpath") || s.Contains("chocobo") || s.Contains("return")
            || s.Contains("transfer") || s.Contains("zone");
    }

    public bool Start(QuestEntry q)
    {
        var block = GetBlockReason(q);
        if (block != null)
        {
            Status = block;
            return false;
        }

        if (State == NavState.Travelling) StopInternal("重新开始", false);

        _quest = q;
        TargetQuestName = q.Name;

        var player = Plugin.ObjectTable.LocalPlayer;
        if (q.Target.HasValue && player != null)
        {
            var t = q.Target.Value;
            var d = HorizontalDistance(player.Position, t);
            if (d <= 3f && Math.Abs(player.Position.Y - t.Y) <= 4f)
            {
                Status = $"已在「{q.Name}」附近（{d:F0} 米）";
                return false;
            }
        }

        _candidates.Clear();
        foreach (var c in QuestService.GetCandidateTerritories(q)) _candidates.Enqueue(c);

        State = NavState.Travelling;
        StartedAt = DateTime.UtcNow;
        _interactableTried = false;
        _underwaterRetryDone = false;
        _noHeightRetryDone = false;

        if (q.Target.HasValue) return StartLocalLeg(q.Target.Value);
        return StartNextCandidateLeg();
    }

    private bool StartLocalLeg(Vector3 pos, bool forceUnderwater = false, bool? includeHeight = null, bool? useInteractable = null)
    {
        var territory = (uint)Plugin.ClientState.TerritoryType;
        var probe = "";
        var underwater = forceUnderwater || Underwater.IsUnderwater(pos, out probe);
        var radius = underwater ? UnderwaterAreaRadius : LocalAreaRadius;
        // 普通目标优先要求 3D 高度匹配（includeHeight=true），避免多层地形里走到目标正上方/正下方的错误楼层；
        // 失败后再回退到旧的 includeHeight=false 逻辑。水下目标 MTR 到不了水下，保持忽略高度 + 放大半径。
        var useHeight = !underwater && (includeHeight ?? true);
        // 交互物目标（有 DataId 时）优先走 PathToInteractable（与 Questionable 一致），
        // 让 MTR 使用实际 NPC/物体位置、交互距离和交互接近点；失败再回退 PathToArea。
        var objId = _quest?.TargetObjectId ?? 0u;
        var wantInteractable = useInteractable
            ?? (!underwater && !_interactableTried && objId != 0 && _pathToInteractable.HasFunction);
        try
        {
            if (wantInteractable)
            {
                _task = _pathToInteractable.InvokeFunc(territory, pos, objId, 0f, BuildOptions());
                _interactableTried = true;
            }
            else
            {
                _task = _pathToArea.InvokeFunc(territory, pos, radius, useHeight, BuildOptions());
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "[QuestNav] MappingTheRealm route request failed");
            StopInternal("启动寻路失败：" + e.Message);
            return false;
        }

        _crossLeg = false;
        _crossArrivesAtTarget = false;
        _crossTargetPos = null;
        _localUnderwater = underwater;
        _localIncludeHeight = useHeight;
        _localUsedInteractable = wantInteractable;
        _movementStarted = false;
        _legTerritory = territory;
        Target = pos;
        _legStartedAt = DateTime.UtcNow;
        Status = wantInteractable
            ? $"前往「{TargetQuestName}」（交互目标）…"
            : underwater ? $"前往「{TargetQuestName}」附近最近可达处（水下目标）…" : $"前往「{TargetQuestName}」…";
        Plugin.Log.Information($"[QuestNav] Start local -> {TargetQuestName} at {pos} (territory {territory}, underwater={underwater}, radius={radius}, includeHeight={useHeight}, interactable={wantInteractable}, baseId={objId}, forced={forceUnderwater}, probe={probe})");
        return true;
    }

    private bool StartNextCandidateLeg()
    {
        var current = (uint)Plugin.ClientState.TerritoryType;
        while (_candidates.Count > 0)
        {
            var (territory, pos) = _candidates.Dequeue();
            if (territory == current) continue;
            try
            {
                _task = pos.HasValue
                    ? _pathToArea.InvokeFunc(territory, pos.Value, 4f, false, BuildOptions())
                    : _pathToTerritory.InvokeFunc(territory, BuildOptions());
            }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, $"[QuestNav] MappingTheRealm travel to territory {territory} failed");
                continue;
            }

            _crossLeg = true;
            _crossArrivesAtTarget = pos.HasValue;
            _crossTargetPos = pos;
            _localUnderwater = false;
            _localUsedInteractable = false;
            _movementStarted = false;
            _legTerritory = territory;
            _legStartedAt = DateTime.UtcNow;
            Target = null;
            Status = $"跨区域前往目标（区域 {territory}）…";
            Plugin.Log.Information($"[QuestNav] Start cross-zone leg -> territory {territory} pos={(pos.HasValue ? pos.Value.ToString() : "auto")}");
            return true;
        }

        StopInternal("无法前往目标所在区域（没有可用的跨图路线）");
        return false;
    }

    public void Stop(string reason, bool notify = true)
    {
        if (State == NavState.Idle && string.IsNullOrEmpty(reason)) return;
        StopInternal(reason, notify);
    }

    private void StopInternal(string reason, bool notify = true)
    {
        try { _stop.InvokeAction(); }
        catch (Exception e) { Plugin.Log.Debug(e, "[QuestNav] MappingTheRealm Stop failed"); }
        State = NavState.Idle;
        Status = reason;
        Target = null;
        _task = null;
        _quest = null;
        _candidates.Clear();
        _crossLeg = false;
        _crossArrivesAtTarget = false;
        _crossTargetPos = null;
        _localUnderwater = false;
        _localIncludeHeight = false;
        _localUsedInteractable = false;
        _interactableTried = false;
        _underwaterRetryDone = false;
        _noHeightRetryDone = false;
        _movementStarted = false;
        _playerMissingSince = default;
        Plugin.Log.Information($"[QuestNav] Stop: {reason}");
        if (notify && !string.IsNullOrEmpty(reason))
        {
            try { Plugin.ChatGui.Print($"[QuestNav] {reason}"); } catch { }
        }
    }

    private static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    public void Tick()
    {
        if (State != NavState.Travelling) return;

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null || !Plugin.ClientState.IsLoggedIn)
        {
            var now = DateTime.UtcNow;
            if (_playerMissingSince == default) _playerMissingSince = now;
            var missing = (now - _playerMissingSince).TotalSeconds;
            var zoning = Plugin.Condition[ConditionFlag.BetweenAreas]
                || Plugin.Condition[ConditionFlag.BetweenAreas51];
            // 传送/切图读条期间 LocalPlayer 可能短暂为 null 或 IsLoggedIn 为 false：
            // 只要还在切图/传送状态、正在跨图途中，或刚进入该状态不足 3 秒，就等待而不要取消路线。
            if (missing < PlayerMissingTimeoutSeconds && (zoning || _crossLeg || IsTransitionStatus(ReadRawStatus()) || missing < 3))
            {
                Status = "传送/切换地图中…";
                return;
            }
            StopInternal("已中断（未登录）");
            return;
        }
        _playerMissingSince = default;

        if (Plugin.Condition[ConditionFlag.InCombat])
        {
            StopInternal("进入战斗，已取消");
            return;
        }

        if (Plugin.Condition[ConditionFlag.Unconscious])
        {
            StopInternal("角色死亡，已取消");
            return;
        }

        if (IsBusy() && (DateTime.UtcNow - StartedAt).TotalSeconds > 1.5 && IsInterruptBusy() && !IsTransitionStatus(ReadRawStatus()))
        {
            StopInternal("对话/过场中，已取消");
            return;
        }

        if (IsManualMovePressed())
        {
            StopInternal("检测到手动移动，已取消");
            return;
        }

        if (_task == null)
        {
            StopInternal("无寻路任务");
            return;
        }

        if (_task.IsFaulted)
        {
            var ex = _task.Exception?.GetBaseException();
            Plugin.Log.Warning($"[QuestNav] route failed (crossLeg={_crossLeg}): {ex?.Message}");
            if (_crossLeg)
            {
                // 跨图 PathToArea 已经落到目标区域、但本地段走不通（例如目标在水下）：
                // 改用本地寻路重试，届时会识别水下目标并放大半径。
                if (_crossTargetPos is { } cp
                    && (uint)Plugin.ClientState.TerritoryType == _legTerritory)
                {
                    var forceUw = LooksUnderwater(cp);
                    Plugin.Log.Information($"[QuestNav] cross leg failed after landing, retrying local leg -> {cp} (underwater={forceUw})");
                    _underwaterRetryDone = forceUw;
                    _noHeightRetryDone = false;
                    StartLocalLeg(cp, forceUnderwater: forceUw);
                    return;
                }
                // 这条跨图路线走不通，试下一个候选区域
                StartNextCandidateLeg();
            }
            else
            {
                // PathToInteractable 失败：回退到 PathToArea 再试一次。
                if (_localUsedInteractable && Target is { } tpi)
                {
                    Plugin.Log.Information($"[QuestNav] PathToInteractable failed, falling back to PathToArea -> {tpi}");
                    StartLocalLeg(tpi, includeHeight: true, useInteractable: false);
                    return;
                }
                // 普通 4m 寻路失败：如果目标明显在水下（低于玩家/在水里），用 200m 半径重试一次，
                // 让 MTR 在目标附近找一块可达陆地。
                if (!_underwaterRetryDone && Target is { } tp && LooksUnderwater(tp))
                {
                    Plugin.Log.Information($"[QuestNav] local route failed, retrying with underwater radius {UnderwaterAreaRadius} -> {tp}");
                    _underwaterRetryDone = true;
                    StartLocalLeg(tp, forceUnderwater: true);
                    return;
                }
                // 严格要求高度的寻路失败：回退到旧逻辑（忽略高度）再试一次，兼容坐标略偏离地面的标记。
                // 仅当目标附近 3D 半径内完全没有地面（0 个候选点，坐标略偏离网格）时才回退忽略高度；
                // 如果是有地面但走不通（例如在另一层楼/悬崖下），不要回退去走上方的错误楼层。
                if (_localIncludeHeight && !_noHeightRetryDone && Target is { } tp2
                    && (ex?.Message?.Contains("from 0 ground candidate(s)") ?? false))
                {
                    Plugin.Log.Information($"[QuestNav] local strict-height route failed, retrying includeHeight=false -> {tp2}");
                    _noHeightRetryDone = true;
                    StartLocalLeg(tp2, includeHeight: false);
                    return;
                }
                StopInternal("寻路失败（可能无法到达）");
            }
            return;
        }

        if (_task.IsCanceled)
        {
            StopInternal("寻路被取消");
            return;
        }

        if (_task.IsCompleted)
        {
            if (_crossLeg)
            {
                Plugin.Log.Information($"[QuestNav] arrived territory {_legTerritory}, territory now {Plugin.ClientState.TerritoryType}");
                if (_crossArrivesAtTarget)
                {
                    // 目标在水下时，MTR 可能只走到目标正上方/附近的地面就判完成：
                    // 若高度差很大，改走本地寻路（识别水下后放大半径，送到最近可达陆地）。
                    if (_crossTargetPos is { } cp
                        && MathF.Abs(player.Position.Y - cp.Y) > 8f)
                    {
                        var forceUw = LooksUnderwater(cp);
                        Plugin.Log.Information($"[QuestNav] cross leg ended far above/below target, switching to local leg -> {cp} (underwater={forceUw})");
                        _underwaterRetryDone = forceUw;
                        _noHeightRetryDone = false;
                        StartLocalLeg(cp, forceUnderwater: forceUw);
                        return;
                    }
                    StopInternal($"已到达「{TargetQuestName}」附近");
                    return;
                }
                if (_quest != null) QuestService.ResolveTarget(_quest);
                if (_quest?.Target is { } t)
                {
                    StartLocalLeg(t);
                }
                else
                {
                    StartNextCandidateLeg();
                }
                return;
            }

            StopInternal(LocalArrivalMessage(player.Position));
            return;
        }

        // 进行中：刷新状态 + 规划超时保护
        UpdateRunningStatus();
        var elapsed = (DateTime.UtcNow - _legStartedAt).TotalSeconds;
        if (!_movementStarted && elapsed > PlanningTimeoutSeconds)
        {
            var raw = ReadRawStatus();
            Plugin.Log.Warning($"[QuestNav] planning timeout after {elapsed:F1}s (crossLeg={_crossLeg}, status='{raw}')");
            if (_crossLeg)
            {
                StartNextCandidateLeg();
                return;
            }
            StopInternal($"寻路规划超时（{PlanningTimeoutSeconds:F0} 秒内未规划出路线，目标可能无法到达）");
            return;
        }
        if (elapsed > 300)
        {
            StopInternal("寻路超时，已取消");
            return;
        }
    }

    /// <summary>MTR 仍处于规划/等待阶段（尚未开始任何移动）。</summary>
    private static bool IsPlanningStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var s = raw.Trim().ToLowerInvariant();
        return s is "planning" or "pathfinding" or "waitingformesh" or "searching" or "idle" or "none" or "queued";
    }

    /// <summary>
    /// 是否按“水下目标”处理：优先用水面射线检测；检测不到时（如某些水域材质未命中），
    /// 若目标明显低于玩家所在高度或玩家正在游泳/潜水，也视为水下目标。
    /// </summary>
    private static bool LooksUnderwater(Vector3 target)
    {
        if (Underwater.IsUnderwater(target)) return true;
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        if (target.Y < player.Position.Y - 8f) return true;
        return Plugin.Condition[ConditionFlag.Swimming] || Plugin.Condition[ConditionFlag.Diving];
    }

    /// <summary>本地路线结束时的提示：水下目标只送到最近可达陆地，明确告知还需自己游过去并下潜。</summary>
    private string LocalArrivalMessage(Vector3 playerPos)
    {
        if (!Target.HasValue)
            return $"已到达「{TargetQuestName}」附近";

        var t = Target.Value;
        var horizontal = HorizontalDistance(playerPos, t);
        if (_localUnderwater)
        {
            var below = MathF.Max(0f, playerPos.Y - t.Y);
            return $"已到「{TargetQuestName}」附近最近可达处（距目标约 {horizontal:F0} 米，目标在下方约 {below:F0} 米，请游过去并下潜）";
        }

        // 普通目标：如果 MTR 只走到水平 4m 内但高度差很大，说明实际没到目标所在楼层，别误报已到达。
        var gap = MathF.Abs(playerPos.Y - t.Y);
        if (gap > 6f)
            return $"已到「{TargetQuestName}」附近，但高度差约 {gap:F0} 米（目标可能在下方/另一层，请确认）";
        return $"已到达「{TargetQuestName}」附近";
    }

    private void UpdateRunningStatus()
    {
        string raw;
        try { raw = _getStatus.InvokeFunc() ?? ""; }
        catch { raw = ""; }
        if (!IsPlanningStatus(raw)) _movementStarted = true;
        var s = TranslateStatus(raw);
        Status = _crossLeg ? $"跨区域前往「{TargetQuestName}」：{s}" : $"前往「{TargetQuestName}」：{s}";
    }

    private static string TranslateStatus(string raw)
    {
        return raw switch
        {
            "Walking" or "Move" => "步行中",
            "Flying" => "飞行中",
            "Pathfinding" or "Planning" => "规划路线",
            "WaitingForMesh" => "等待地图数据",
            "Teleporting" => "传送中",
            "WaitingForTerritory" => "切换地图中",
            "UseAethernet" => "使用城内传送网",
            "UseChocoboPorter" => "乘陆行鸟",
            "UseWarp" or "UsePortal" or "UseMoonTravel" or "UseEventPathMove" => "使用捷径/传送门",
            "" => "移动中",
            _ => raw,
        };
    }

    // ---------- input ----------

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private static bool _wasDown;

    public static bool IsForegroundGame()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out var pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch { return false; }
    }

    public static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public static bool IsManualMovePressed()
    {
        return IsKeyDown(0x57) || IsKeyDown(0x41) || IsKeyDown(0x53) || IsKeyDown(0x44) // WASD
            || IsKeyDown(0x26) || IsKeyDown(0x28) || IsKeyDown(0x25) || IsKeyDown(0x27); // arrows
    }

    // ---------- hotkey ----------

    public static bool HotkeyPressedEdge(Configuration cfg)
    {
        bool mod = true;
        if (cfg.HotkeyAlt && !IsKeyDown(0x12)) mod = false;   // VK_MENU
        if (cfg.HotkeyCtrl && !IsKeyDown(0x11)) mod = false;  // VK_CONTROL
        if (cfg.HotkeyShift && !IsKeyDown(0x10)) mod = false; // VK_SHIFT
        if (!cfg.HotkeyAlt && !cfg.HotkeyCtrl && !cfg.HotkeyShift) mod = !(IsKeyDown(0x12) || IsKeyDown(0x11) || IsKeyDown(0x10));

        var down = mod && IsKeyDown(cfg.HotkeyVk);
        var edge = down && !_wasDown;
        _wasDown = down;
        return edge && IsForegroundGame();
    }
}
