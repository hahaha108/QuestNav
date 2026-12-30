using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace QuestNav.Services;

public enum NavState { Idle, Travelling }

public sealed class NavService
{
    private readonly ICallGateSubscriber<bool> _isReady;
    private readonly ICallGateSubscriber<Vector3, int, float, ulong> _moveTo;
    private readonly ICallGateSubscriber<object> _moveStop;
    private readonly ICallGateSubscriber<ulong> _currentPlanId;

    public NavState State { get; private set; } = NavState.Idle;
    public string Status { get; private set; } = "待机";
    public Vector3? Target { get; private set; }
    public string TargetQuestName { get; private set; } = "";
    public DateTime StartedAt { get; private set; }
    private DateTime _lastMountTry = DateTime.MinValue;
    private DateTime _lastDismountTry = DateTime.MinValue;

    public NavService()
    {
        _isReady = Plugin.PluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
        _moveTo = Plugin.PluginInterface.GetIpcSubscriber<Vector3, int, float, ulong>("Navex.Move.To");
        _moveStop = Plugin.PluginInterface.GetIpcSubscriber<object>("Navex.Move.Stop");
        _currentPlanId = Plugin.PluginInterface.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
    }

    public bool NavexAvailable
    {
        get
        {
            try { return _isReady.HasFunction; }
            catch { return false; }
        }
    }

    public bool MeshReady
    {
        get
        {
            try { return _isReady.HasFunction && _isReady.InvokeFunc(); }
            catch { return false; }
        }
    }

    /// <summary>检查是否被游戏状态阻止，返回 null 表示可出发。</summary>
    public string? GetBlockReason(QuestEntry q)
    {
        if (!Plugin.ClientState.IsLoggedIn || Plugin.ObjectTable.LocalPlayer == null) return "未登录";
        if (!NavexAvailable) return "未安装/未加载 Navex";
        if (!MeshReady) return "导航网格准备中…";
        if (Plugin.Condition[ConditionFlag.Unconscious]) return "角色死亡";
        if (IsBusy()) return "对话/过场中";
        if (Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56]) return "副本中不可用";
        if (Plugin.Condition[ConditionFlag.InCombat]) return "战斗中不可用";
        if (q == null) return "未选择任务";
        if (!q.Target.HasValue) return "目标不在本地图";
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

    public bool Start(QuestEntry q)
    {
        var block = GetBlockReason(q);
        if (block != null)
        {
            Status = block;
            return false;
        }

        if (State == NavState.Travelling) StopInternal("重新开始", false);

        var target = q.Target!.Value;
        var player0 = Plugin.ObjectTable.LocalPlayer;
        if (player0 != null)
        {
            var d0 = HorizontalDistance(player0.Position, target);
            if (d0 <= 3f && Math.Abs(player0.Position.Y - target.Y) <= 4f)
            {
                Status = $"已在「{q.Name}」附近（{d0:F0} 米）";
                return false;
            }
        }

        ulong planId = 0;
        try
        {
            planId = _moveTo.InvokeFunc(target, 1, 2.0f); // mode 1 = Ground
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "[QuestNav] Navex Move.To failed");
            Status = "启动寻路失败：" + e.Message;
            return false;
        }

        Target = target;
        TargetQuestName = q.Name;
        State = NavState.Travelling;
        StartedAt = DateTime.UtcNow;
        _lastMountTry = DateTime.MinValue;
        _lastDismountTry = DateTime.MinValue;
        Status = $"前往「{q.Name}」…";

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player != null)
        {
            var d = HorizontalDistance(player.Position, target);
            if (d > 30f) TryMount();
        }

        Plugin.Log.Information($"[QuestNav] Start -> {q.Name} at {target} plan={planId}");
        return true;
    }

    public void Stop(string reason, bool notify = true)
    {
        if (State == NavState.Idle && string.IsNullOrEmpty(reason)) return;
        StopInternal(reason, notify);
    }

    private void StopInternal(string reason, bool notify = true)
    {
        try { _moveStop.InvokeAction(); }
        catch (Exception e) { Plugin.Log.Warning(e, "[QuestNav] Navex Move.Stop failed"); }
        State = NavState.Idle;
        Status = reason;
        Target = null;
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
            StopInternal("已中断（未登录）");
            return;
        }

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

        if (IsBusy() && (DateTime.UtcNow - StartedAt).TotalSeconds > 1.5)
        {
            StopInternal("对话/过场中，已取消");
            return;
        }

        if (Target == null)
        {
            StopInternal("无目标");
            return;
        }

        var pos = player.Position;
        var tgt = Target.Value;
        var dH = HorizontalDistance(pos, tgt);
        if (dH <= 3f && Math.Abs(pos.Y - tgt.Y) <= 4f)
        {
            StopInternal($"已到达「{TargetQuestName}」附近");
            return;
        }

        if (IsManualMovePressed())
        {
            StopInternal("检测到手动移动，已取消");
            return;
        }

        // 快到了就自动下坐骑，方便交互
        if (dH <= 12f)
        {
            if (Plugin.Condition[ConditionFlag.Mounted])
            {
                TryDismount();
            }
        }
        else if (dH > 40f && (DateTime.UtcNow - _lastMountTry).TotalSeconds > 4.0)
        {
            // 中途被打下坐骑时自动再召唤（TryMount 内部会自己判断能不能骑）
            TryMount();
        }

        // plan 自己结束了(卡住/不可达) —— 启动 2 秒后再判断
        if ((DateTime.UtcNow - StartedAt).TotalSeconds > 2.0)
        {
            try
            {
                var pid = _currentPlanId.InvokeFunc();
                if (pid == 0 && State == NavState.Travelling)
                {
                    StopInternal("寻路已结束（可能无法到达）");
                }
            }
            catch { }
        }
    }

    // ---------- mount ----------

    private static string? _mountName;
    private static bool _mountNameResolved;

    private unsafe void TryMount()
    {
        _lastMountTry = DateTime.UtcNow;
        if (Plugin.Condition[ConditionFlag.Mounted]) return;
        if (Plugin.Condition[ConditionFlag.Casting] || Plugin.Condition[ConditionFlag.MountOrOrnamentTransition]) return;
        if (Plugin.Condition[ConditionFlag.InCombat]) return;

        try
        {
            var am = ActionManager.Instance();
            if (am == null) return;
            if (am->GetActionStatus(ActionType.GeneralAction, 9) != 0) return;

            var name = GetAnyUnlockedMountName();
            if (name == null) return;

            Plugin.Log.Information($"[QuestNav] summoning mount: {name}");
            Plugin.CommandManager.ProcessCommand($"/mount \"{name}\"");
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "[QuestNav] TryMount failed");
        }
    }

    private unsafe void TryDismount()
    {
        if ((DateTime.UtcNow - _lastDismountTry).TotalSeconds < 2.0) return;
        _lastDismountTry = DateTime.UtcNow;
        try
        {
            if (!Plugin.Condition[ConditionFlag.Mounted]) return;
            if (Plugin.Condition[ConditionFlag.Casting] || Plugin.Condition[ConditionFlag.MountOrOrnamentTransition]) return;

            var am = ActionManager.Instance();
            if (am == null) return;
            Plugin.Log.Information("[QuestNav] dismounting near target");
            am->UseAction(ActionType.GeneralAction, 9); // 再按一次坐骑键 = 下坐骑
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "[QuestNav] TryDismount failed");
        }
    }

    private static unsafe string? GetAnyUnlockedMountName()
    {
        if (_mountNameResolved) return _mountName;
        _mountNameResolved = true;
        try
        {
            var ps = PlayerState.Instance();
            if (ps == null) return null;
            var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Mount>();
            if (sheet == null) return null;

            foreach (var row in sheet)
            {
                if (row.RowId == 0) continue;
                string n;
                try { n = row.Singular.ToString(); } catch { continue; }
                if (string.IsNullOrWhiteSpace(n)) continue;
                if (!ps->IsMountUnlocked(row.RowId)) continue;
                _mountName = n;
                break;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "[QuestNav] GetAnyUnlockedMountName failed");
        }

        return _mountName;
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
