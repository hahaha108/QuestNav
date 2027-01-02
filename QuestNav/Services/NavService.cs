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

    /// <summary>UI 用的阻塞原因缓存（由 Plugin 每 700ms 刷新一次，避免每帧 IPC + 全表扫描）。</summary>
    public string? CachedBlockReason { get; private set; }

    private Task? _task;
    private QuestEntry? _quest;
    private byte _plannedSequence;
    private readonly Queue<(uint Territory, Vector3? Pos)> _candidates = new();
    private bool _crossLeg;
    private bool _crossArrivesAtTarget;
    private bool _crossIncludeHeight;
    private bool _crossHeightRetryDone;
    private Vector3? _crossTargetPos;
    private bool _localUnderwater;
    private bool _localIncludeHeight;
    private bool _localUsedInteractable;
    private bool _localWide;
    private bool _interactableTried;
    private bool _underwaterRetryDone;
    private bool _noHeightRetryDone;
    private bool _wideRetryDone;
    private bool _optionsFallbackTried;
    private bool _movementStarted;
    private uint _legTerritory;
    private DateTime _legStartedAt;
    private float _legPlanDistance;
    private DateTime _playerMissingSince;
    private DateTime _stuckSince;
    private Vector3 _stuckPos;
    private bool _mtrStarted;
    private const double PlayerMissingTimeoutSeconds = 20;
    /// <summary>普通本地目标：在目标周围 4m 的圆形区域内找可行走点。</summary>
    private const float LocalAreaRadius = 4f;
    /// <summary>水下目标：MTR 无法寻路到水下，放大到 200m 让它在目标附近找一块可达陆地（通常是岸边）。</summary>
    private const float UnderwaterAreaRadius = 200f;
    /// <summary>常规寻路全部失败后的最后兜底：放大半径找一块离目标最近的可达地面（不预设目标在水下）。</summary>
    private const float WideAreaRadius = 60f;
    /// <summary>GetBlockReason 在本地无目标且无跨图候选时返回的提示（Start 里遇到它会先重解析目标再判断）。</summary>
    private const string NoTargetBlockReason = "目标不在本地图（找不到可前往的区域）";
    /// <summary>MTR 开始后一直停留在规划阶段（没有开始移动）超过该秒数则判定为目标不可达（近距离基准）。</summary>
    private const double PlanningTimeoutSeconds = 15;
    /// <summary>规划超时随目标直线距离增加，每米增加 0.025 秒（长距离/复杂地形 MTR 规划耗时更长）。</summary>
    private const double PlanningTimeoutSecondsPerMeter = 0.025;
    /// <summary>规划超时上限；超过后仍无结果则走回退链或判定失败。</summary>
    private const double PlanningTimeoutMaxSeconds = 45;
    /// <summary>等待地图网格加载（刚进图/切图后）的宽限时间。</summary>
    private const double MeshWaitTimeoutSeconds = 45;
    /// <summary>整个寻路过程（跨多段）的总超时。</summary>
    private const double TotalTimeoutSeconds = 300;
    /// <summary>被对话/事件占用且角色完全不动超过该秒数，判定为玩家自己触发的对话并取消。</summary>
    private const double EventStuckSeconds = 4;

    private DateTime _readyCheckedAt;
    private bool _readyCached;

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

    /// <summary>MTR 是否就绪（1 秒缓存，避免每帧 IPC）。</summary>
    public bool Ready
    {
        get
        {
            var now = DateTime.UtcNow;
            if ((now - _readyCheckedAt).TotalMilliseconds < 1000) return _readyCached;
            _readyCheckedAt = now;
            try { _readyCached = MtrAvailable && _isReady.InvokeFunc(); }
            catch { _readyCached = false; }
            return _readyCached;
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

    /// <summary>调用 MTR IPC；若带选项调用失败（字段名不匹配等），退回到不带任何选项的调用再试一次。</summary>
    private Task InvokeWithFallback(Func<MtrMoveOptions, Task> call)
    {
        try
        {
            return call(BuildOptions());
        }
        catch (Exception e) when (!_optionsFallbackTried)
        {
            _optionsFallbackTried = true;
            Plugin.Log.Warning(e, "[QuestNav] MTR call failed with options, retrying with default options");
            return call(new MtrMoveOptions());
        }
    }

    /// <summary>检查是否被游戏状态阻止，返回 null 表示可出发。</summary>
    public string? GetBlockReason(QuestEntry? q)
    {
        if (!Plugin.ClientState.IsLoggedIn || Plugin.ObjectTable.LocalPlayer == null) return "未登录";
        if (!MtrAvailable) return "未安装/未加载 MappingTheRealm";
        if (!Ready) return "MappingTheRealm 正在加载…";
        if (Plugin.Condition[ConditionFlag.Unconscious]) return "角色死亡";
        if (IsBusy()) return "对话/过场中";
        if (Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56]) return "副本中不可用";
        if (Plugin.Condition[ConditionFlag.InCombat]) return "战斗中不可用";
        if (q == null) return "未选择任务";
        if (!q.Target.HasValue && !QuestService.HasCandidateTargets(q)) return NoTargetBlockReason;
        return null;
    }

    /// <summary>刷新 UI 用的阻塞原因缓存（由 Plugin 的 700ms 刷新调用）。</summary>
    public void RefreshBlockReason(QuestEntry? q) => CachedBlockReason = GetBlockReason(q);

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

    /// <summary>真正的过场动画（一定会打断寻路）。</summary>
    private static bool IsCutscene()
    {
        return Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent]
            || Plugin.Condition[ConditionFlag.WatchingCutscene]
            || Plugin.Condition[ConditionFlag.WatchingCutscene78];
    }

    /// <summary>对话/事件占用（可能是 MTR 自己在用传送门/电梯，也可能是玩家自己触发了对话）。</summary>
    private static bool IsEventOccupied()
    {
        return Plugin.Condition[ConditionFlag.Occupied]
            || Plugin.Condition[ConditionFlag.Occupied30]
            || Plugin.Condition[ConditionFlag.Occupied33]
            || Plugin.Condition[ConditionFlag.Occupied38]
            || Plugin.Condition[ConditionFlag.Occupied39]
            || Plugin.Condition[ConditionFlag.OccupiedInEvent]
            || Plugin.Condition[ConditionFlag.OccupiedInQuestEvent]
            || Plugin.Condition[ConditionFlag.OccupiedSummoningBell];
    }

    private string ReadRawStatus()
    {
        try { return _getStatus.InvokeFunc() ?? ""; }
        catch { return ""; }
    }

    /// <summary>MTR 正在进行传送/切图/传送门/事件路径等步骤时，不按“对话/过场”中断。</summary>
    private static bool IsTransitionStatus(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        var s = raw.ToLowerInvariant();
        return s.Contains("teleport") || s.Contains("warp") || s.Contains("portal")
            || s.Contains("aether") || s.Contains("territory") || s.Contains("moon")
            || s.Contains("eventpath") || s.Contains("event") || s.Contains("chocobo")
            || s.Contains("return") || s.Contains("transfer") || s.Contains("zone")
            || s.Contains("door") || s.Contains("gate") || s.Contains("elevator") || s.Contains("lift");
    }

    public bool Start(QuestEntry q)
    {
        var block = GetBlockReason(q);
        // 目标暂不可用也先现场重解析：可能刚好有目标完成/标记消失，重解析后才有准确结论。
        // 其余阻塞原因（未登录/战斗中/MTR 不可用等）直接返回。
        if (block != null && block != NoTargetBlockReason)
        {
            Status = block;
            return false;
        }

        if (State == NavState.Travelling) StopInternal("重新开始", false);

        // 点击“出发”时按当前 HUD 标记现场重解析一次目标：多目标并行时只取仍然活跃的标记对应的点位，
        // 已完成目标的点位不会被选中；同时避免使用最多 700ms 前的缓存结果。
        QuestService.ResolveTarget(q);
        if (q.ActiveMarkers == 0 && q.Target.HasValue)
            Plugin.Log.Information($"[QuestNav] no active HUD marker; fallback target {q.TargetSource} {q.Target.Value}");
        else
            Plugin.Log.Information($"[QuestNav] start resolve -> {q.TargetSource} {q.Target} markers={q.ActiveMarkers} objId={q.TargetObjectId}");

        block = GetBlockReason(q);
        if (block != null)
        {
            Status = block;
            return false;
        }

        _quest = q;
        _plannedSequence = q.Sequence;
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
        _crossHeightRetryDone = false;
        _wideRetryDone = false;
        _localWide = false;
        _optionsFallbackTried = false;
        _mtrStarted = true;

        if (q.Target.HasValue) return StartLocalLeg(q.Target.Value);
        return StartNextCandidateLeg();
    }

    private bool StartLocalLeg(Vector3 pos, bool forceUnderwater = false, bool? includeHeight = null, bool? useInteractable = null, float? forceRadius = null)
    {
        var territory = (uint)Plugin.ClientState.TerritoryType;
        var probe = "";
        var underwater = forceUnderwater || LooksUnderwater(pos, out probe);
        var radius = forceRadius ?? (underwater ? UnderwaterAreaRadius : LocalAreaRadius);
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
                _task = InvokeWithFallback(o => _pathToInteractable.InvokeFunc(territory, pos, objId, 0f, o));
                _interactableTried = true;
            }
            else
            {
                _task = InvokeWithFallback(o => _pathToArea.InvokeFunc(territory, pos, radius, useHeight, o));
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
        _localWide = forceRadius.HasValue && !underwater;
        _movementStarted = false;
        _stuckSince = default;
        _legTerritory = territory;
        Target = pos;
        _legStartedAt = DateTime.UtcNow;
        var fromPos = Plugin.ObjectTable.LocalPlayer?.Position ?? pos;
        _legPlanDistance = HorizontalDistance(fromPos, pos);
        Status = wantInteractable
            ? $"前往「{TargetQuestName}」（交互目标）…"
            : underwater ? $"前往「{TargetQuestName}」附近最近可达处（水下目标）…"
            : _localWide ? $"前往「{TargetQuestName}」附近最近可达处…"
            : $"前往「{TargetQuestName}」…";
        Plugin.Log.Information($"[QuestNav] Start local -> {TargetQuestName} at {pos} (territory {territory}, underwater={underwater}, radius={radius}, includeHeight={useHeight}, interactable={wantInteractable}, baseId={objId}, forced={forceUnderwater}, wide={_localWide}, probe={probe})");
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
                // 跨图第一段也优先要求高度匹配，避免落在目标正上方/正下方的错误楼层。
                _task = pos.HasValue
                    ? InvokeWithFallback(o => _pathToArea.InvokeFunc(territory, pos.Value, 4f, true, o))
                    : InvokeWithFallback(o => _pathToTerritory.InvokeFunc(territory, o));
            }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, $"[QuestNav] MappingTheRealm travel to territory {territory} failed");
                continue;
            }

            _crossLeg = true;
            _crossArrivesAtTarget = pos.HasValue;
            _crossIncludeHeight = true;
            _crossHeightRetryDone = false;
            _crossTargetPos = pos;
            _localUnderwater = false;
            _localUsedInteractable = false;
            _movementStarted = false;
            _stuckSince = default;
            _legTerritory = territory;
            _legStartedAt = DateTime.UtcNow;
            _legPlanDistance = 0f;
            Target = null;
            Status = $"跨区域前往目标（区域 {territory}）…";
            Plugin.Log.Information($"[QuestNav] Start cross-zone leg -> territory {territory} pos={(pos.HasValue ? pos.Value.ToString() : "auto")} includeHeight=true");
            return true;
        }

        StopInternal("无法前往目标所在区域（没有可用的跨图路线）");
        return false;
    }

    public void Stop(string reason, bool notify = true)
    {
        // 空闲时不调用 MTR Stop，避免掐掉其它插件或玩家手动发起的 MTR 路线。
        if (State == NavState.Idle)
        {
            if (!string.IsNullOrEmpty(reason)) Status = reason;
            return;
        }
        StopInternal(reason, notify);
    }

    private void StopInternal(string reason, bool notify = true)
    {
        if (_mtrStarted)
        {
            try { _stop.InvokeAction(); }
            catch (Exception e) { Plugin.Log.Debug(e, "[QuestNav] MappingTheRealm Stop failed"); }
        }
        _mtrStarted = false;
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
        _localWide = false;
        _interactableTried = false;
        _underwaterRetryDone = false;
        _noHeightRetryDone = false;
        _wideRetryDone = false;
        _crossHeightRetryDone = false;
        _movementStarted = false;
        _playerMissingSince = default;
        _stuckSince = default;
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

    /// <summary>
    /// 把 _quest 换成 Plugin.Quests 里同 RowId 的最新实例（每 700ms 刷新会重建对象）。
    /// 任务消失（完成/放弃）→ 取消；步骤推进 → 重新规划。
    /// </summary>
    private bool SyncQuest()
    {
        var cur = _quest;
        if (cur == null) return false;

        QuestEntry? fresh = null;
        var quests = Plugin.Instance?.Quests;
        // 任务列表瞬时为空（切图/读条期间 QuestManager 可能暂时读不到）时不要判定为“任务已结束”，
        // 否则跨图途中会被误取消。只有在读到非空列表且里面没有该任务时，才认为任务真的结束/被放弃。
        if (quests != null && quests.Count > 0)
        {
            foreach (var q in quests)
            {
                if (q.RowId == cur.RowId) { fresh = q; break; }
            }
            if (fresh == null)
            {
                StopInternal("任务已结束或已放弃，已取消");
                return false;
            }
        }
        else
        {
            // 列表暂时为空：保持当前路线，等下一次刷新再判断。
            return true;
        }

        _quest = fresh;
        if (fresh.Sequence == _plannedSequence) return true;

        Plugin.Log.Information($"[QuestNav] quest sequence changed {_plannedSequence} -> {fresh.Sequence}, replanning");
        // 步骤推进后按最新 HUD 标记重解析目标，避免用到刷新时残留的旧目标
        QuestService.ResolveTarget(fresh);
        _plannedSequence = fresh.Sequence;
        _interactableTried = false;
        _underwaterRetryDone = false;
        _noHeightRetryDone = false;
        _wideRetryDone = false;
        _crossHeightRetryDone = false;
        QuestService.InvalidateCandidates();
        _candidates.Clear();
        foreach (var c in QuestService.GetCandidateTerritories(fresh)) _candidates.Enqueue(c);

        if (fresh.Target.HasValue) StartLocalLeg(fresh.Target.Value);
        else StartNextCandidateLeg();
        return State == NavState.Travelling;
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

        var rawStatus = ReadRawStatus();
        var transitioning = IsTransitionStatus(rawStatus);

        // 真正的过场动画：直接取消。
        if (IsCutscene() && (DateTime.UtcNow - StartedAt).TotalSeconds > 1.5 && !transitioning)
        {
            StopInternal("对话/过场中，已取消");
            return;
        }

        // 事件/对话占用：可能是 MTR 自己在用传送门/电梯，也可能是玩家自己触发了对话。
        // 只有在“MTR 已经真正开始移动过、之后角色完全不动持续一段时间、且 MTR 不处于过渡状态”时，
        // 才判定为玩家触发的对话并取消，避免误杀 MTR 自己的等待（等船、等门禁等）。
        if (IsEventOccupied() && !transitioning && _movementStarted)
        {
            var now = DateTime.UtcNow;
            if (_stuckSince == default || Vector3.DistanceSquared(player.Position, _stuckPos) > 0.25f)
            {
                _stuckSince = now;
                _stuckPos = player.Position;
            }
            else if ((now - _stuckSince).TotalSeconds > EventStuckSeconds)
            {
                StopInternal("检测到对话/事件占用，已取消");
                return;
            }
        }
        else _stuckSince = default;

        // 手动移动：必须游戏窗口在前台，否则玩家在别的窗口打字（按住 W 等）会误取消路线。
        if (IsManualMovePressed() && IsForegroundGame())
        {
            StopInternal("检测到手动移动，已取消");
            return;
        }

        if (!SyncQuest()) return;

        if (_task == null)
        {
            StopInternal("无寻路任务");
            return;
        }

        if (_task.IsFaulted)
        {
            var ex = _task.Exception?.GetBaseException();
            var msg = ex?.Message ?? "";
            Plugin.Log.Warning($"[QuestNav] route failed (crossLeg={_crossLeg}): {msg}");
            if (_crossLeg)
            {
                // 跨图 PathToArea 已经落到目标区域、但本地段走不通（例如目标在水下）：
                // 改用本地寻路重试，届时会识别水下目标并放大半径。
                if (_crossTargetPos is { } cp
                    && (uint)Plugin.ClientState.TerritoryType == _legTerritory)
                {
                    var forceUw = LooksUnderwater(cp, out var uwp);
                    Plugin.Log.Information($"[QuestNav] cross leg failed after landing, retrying local leg -> {cp} (underwater={forceUw}, probe={uwp})");
                    _underwaterRetryDone = forceUw;
                    _noHeightRetryDone = false;
                    StartLocalLeg(cp, forceUnderwater: forceUw);
                    return;
                }
                // 严格高度失败：先用忽略高度重试同一个候选，再考虑换候选区域。
                if (_crossIncludeHeight && !_crossHeightRetryDone && _crossTargetPos is { } cp2 && IsNoGroundError(msg))
                {
                    Plugin.Log.Information($"[QuestNav] cross leg strict-height failed ({msg}), retrying includeHeight=false -> {cp2}");
                    _crossHeightRetryDone = true;
                    _crossIncludeHeight = false;
                    try
                    {
                        _task = InvokeWithFallback(o => _pathToArea.InvokeFunc(_legTerritory, cp2, 4f, false, o));
                        _movementStarted = false;
                        _legStartedAt = DateTime.UtcNow;
                        return;
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.Warning(e, "[QuestNav] cross leg height fallback failed");
                    }
                }
                // 这条跨图路线走不通，试下一个候选区域
                StartNextCandidateLeg();
            }
            else
            {
                if (TryLocalFallback(msg)) return;
                StopInternal(string.IsNullOrEmpty(msg)
                    ? "寻路失败（可能无法到达）"
                    : $"寻路失败（可能无法到达）：{msg}");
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
                    // 目标在水下或错层时，MTR 可能只走到目标正上方/附近的地面就判完成：
                    // 若高度差明显，改走本地寻路（识别水下后放大半径，送到最近可达陆地）。
                    if (_crossTargetPos is { } cp
                        && MathF.Abs(player.Position.Y - cp.Y) > 5f)
                    {
                        var forceUw = LooksUnderwater(cp, out var uwp);
                        Plugin.Log.Information($"[QuestNav] cross leg ended far above/below target, switching to local leg -> {cp} (underwater={forceUw}, probe={uwp})");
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
        UpdateRunningStatus(rawStatus);
        var elapsed = (DateTime.UtcNow - _legStartedAt).TotalSeconds;
        var waitingMesh = rawStatus.Trim().ToLowerInvariant().Contains("waitingformesh");
        // 规划超时按起终点直线距离自适应：近距离 15 秒，越远给得越多，上限 45 秒。
        // MTR 对 1km 以上的复杂地形（跳跃/落差/多层）规划可能明显超过 15 秒，超时不应直接判死。
        var planLimit = waitingMesh ? MeshWaitTimeoutSeconds : PlanningLimitForDistance(_legPlanDistance);
        if (!_movementStarted && elapsed > planLimit)
        {
            Plugin.Log.Warning($"[QuestNav] planning timeout after {elapsed:F1}s (limit={planLimit:F1}s, distance={_legPlanDistance:F0}m, crossLeg={_crossLeg}, status='{rawStatus}')");
            if (_crossLeg)
            {
                StartNextCandidateLeg();
                return;
            }
            // 规划超时也按失败回退链处理：先换 PathToArea，再失败放大半径找最近可达地面，而不是直接放弃。
            try { _stop.InvokeAction(); }
            catch (Exception e) { Plugin.Log.Debug(e, "[QuestNav] MappingTheRealm Stop failed"); }
            if (TryLocalFallback(null)) return;
            StopInternal($"寻路规划超时（{planLimit:F0} 秒内未规划出路线，目标可能无法到达）");
            return;
        }
        if ((DateTime.UtcNow - StartedAt).TotalSeconds > TotalTimeoutSeconds)
        {
            StopInternal("寻路超时，已取消");
            return;
        }
    }

    /// <summary>按起终点直线距离计算本地规划超时：15 秒起步，每米 +0.025 秒，最多 45 秒。</summary>
    private static double PlanningLimitForDistance(float distance)
    {
        var extra = Math.Max(0f, distance) * PlanningTimeoutSecondsPerMeter;
        return Math.Min(PlanningTimeoutMaxSeconds, PlanningTimeoutSeconds + extra);
    }

    /// <summary>
    /// 本地寻路失败或规划超时后的回退链：PathToInteractable → PathToArea → 水下 200m 半径 →
    /// 忽略高度（仅 MTR 明确报无地面时）→ 60m 宽范围兜底。返回 true 表示已发起新的尝试。
    /// </summary>
    /// <param name="msg">MTR 报错信息；规划超时传 null（此时不做“无地面”判定）。</param>
    private bool TryLocalFallback(string? msg)
    {
        // PathToInteractable 失败：回退到 PathToArea 再试一次。
        if (_localUsedInteractable && Target is { } tpi)
        {
            Plugin.Log.Information($"[QuestNav] PathToInteractable failed, falling back to PathToArea -> {tpi}");
            StartLocalLeg(tpi, includeHeight: true, useInteractable: false);
            return true;
        }
        // 普通 4m 寻路失败：如果目标确实在水下，用 200m 半径重试一次，
        // 让 MTR 在目标附近找一块可达陆地。
        if (!_underwaterRetryDone && Target is { } tp && LooksUnderwater(tp, out var probe2))
        {
            Plugin.Log.Information($"[QuestNav] local route failed, retrying with underwater radius {UnderwaterAreaRadius} -> {tp} (probe={probe2})");
            _underwaterRetryDone = true;
            StartLocalLeg(tp, forceUnderwater: true);
            return true;
        }
        // 严格要求高度的寻路失败：仅当目标附近 3D 半径内完全没有地面时才回退忽略高度；
        // 如果是有地面但走不通（例如在另一层楼/悬崖下），不要回退去走上方的错误楼层。
        if (msg != null && _localIncludeHeight && !_noHeightRetryDone && Target is { } tp2 && IsNoGroundError(msg))
        {
            Plugin.Log.Information($"[QuestNav] local strict-height route failed ({msg}), retrying includeHeight=false -> {tp2}");
            _noHeightRetryDone = true;
            StartLocalLeg(tp2, includeHeight: false);
            return true;
        }
        // 最后兜底：常规路线都走不通时，放大到 60m 找一块离目标最近的可达地面。
        // 不预设目标在水下（可能是崖下、地下室、封闭区域等），提示里也不会谎称“请下潜”。
        if (!_wideRetryDone && !_underwaterRetryDone && Target is { } tp3)
        {
            Plugin.Log.Information($"[QuestNav] all normal attempts failed, retrying with wide radius {WideAreaRadius} -> {tp3}");
            _wideRetryDone = true;
            StartLocalLeg(tp3, includeHeight: false, useInteractable: false, forceRadius: WideAreaRadius);
            return true;
        }
        return false;
    }

    /// <summary>MTR 报错是否表示“目标附近完全没有地面/网格”（可以安全地回退到忽略高度）。</summary>
    private static bool IsNoGroundError(string msg)
    {
        if (string.IsNullOrEmpty(msg)) return false;
        var s = msg.ToLowerInvariant();
        return s.Contains("0 ground candidate")
            || s.Contains("no ground candidate")
            || s.Contains("no ground")
            || s.Contains("off mesh")
            || s.Contains("offmesh")
            || s.Contains("not on mesh");
    }

    /// <summary>MTR 仍处于规划/等待阶段（尚未开始任何移动）。</summary>
    private static bool IsPlanningStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var s = raw.Trim().ToLowerInvariant();
        return s is "planning" or "pathfinding" or "waitingformesh" or "searching" or "idle" or "none" or "queued";
    }

    /// <summary>
    /// 是否按“水下目标”处理：必须拿到水面的正面证据，避免把“目标在崖下/地下室/另一层楼”误判成水下。
    /// 判定依据（任一成立）：
    /// 1. 远距离水面射线命中水面材质且水面高于目标；
    /// 2. 近距离（60m）水面射线命中（远距离碰撞未加载时的补充）；
    /// 3. 玩家当前正在游泳/潜水，且目标确实低于玩家。
    /// </summary>
    private static bool LooksUnderwater(Vector3 target, out string detail)
    {
        if (Underwater.IsUnderwater(target, out detail)) return true;
        if (Underwater.IsUnderwaterNear(target, out var near)) { detail = "near: " + near; return true; }
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player != null
            && target.Y < player.Position.Y - 3f
            && (Plugin.Condition[ConditionFlag.Swimming] || Plugin.Condition[ConditionFlag.Diving]))
        {
            detail = "player swimming/diving and target below player";
            return true;
        }
        detail = "no water evidence (" + detail + " / " + near + ")";
        return false;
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

        if (_localWide)
        {
            var gapW = MathF.Abs(playerPos.Y - t.Y);
            return $"常规路线走不通，已送到「{TargetQuestName}」附近最近可达处（水平约 {horizontal:F0} 米，高度差约 {gapW:F0} 米），剩下请手动前往";
        }

        // 普通目标：如果 MTR 只走到水平 4m 内但高度差很大，说明实际没到目标所在楼层，别误报已到达。
        var gap = MathF.Abs(playerPos.Y - t.Y);
        if (gap > 6f)
            return $"已到「{TargetQuestName}」附近，但高度差约 {gap:F0} 米（目标可能在下方/另一层，请确认）";
        return $"已到达「{TargetQuestName}」附近";
    }

    private void UpdateRunningStatus(string raw)
    {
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
