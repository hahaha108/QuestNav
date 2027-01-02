using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace QuestNav.Services;

public sealed class QuestEntry
{
    public ushort GameId;      // QuestWork.QuestId
    public uint RowId;         // 0x10000 | GameId (Quest sheet RowId)
    public string Name = "";
    public bool IsMsq;
    public byte Sequence;

    // resolved target (current territory only)
    public Vector3? Target;
    public string TargetSource = "";
    public uint TargetIcon;
    public float TargetRadius;
    public uint TargetObjectId; // 交互物/对象 DataId（EObj/ENpc baseId），无则为 0
    public int ActiveMarkers;  // 当前地图上属于该任务的活跃 HUD 标记数量（0 = 标记缺失，走了兜底）
}

public static unsafe class QuestService
{
    // ---------- Excel sheet 缓存（静态游戏数据，可长期缓存） ----------

    private static ExcelSheet<Quest>? _questSheet;
    private static ExcelSheet<Level>? _levelSheet;
    private static ExcelSheet<TerritoryType>? _ttSheet;

    private static ExcelSheet<Quest>? QuestSheet => _questSheet ??= Plugin.DataManager.GetExcelSheet<Quest>();
    private static ExcelSheet<Level>? LevelSheet => _levelSheet ??= Plugin.DataManager.GetExcelSheet<Level>();
    private static ExcelSheet<TerritoryType>? TtSheet => _ttSheet ??= Plugin.DataManager.GetExcelSheet<TerritoryType>();

    // ---------- 任务元数据缓存（失败不写入，避免永久缓存错误结果） ----------

    private static readonly Dictionary<uint, (bool isMsq, string name)> QuestMetaCache = [];

    public static string GetQuestName(uint rowId)
    {
        if (QuestMetaCache.TryGetValue(rowId, out var meta)) return meta.name;
        EnsureMeta(rowId);
        return QuestMetaCache.TryGetValue(rowId, out meta) ? meta.name : "";
    }

    public static bool IsMsq(uint rowId)
    {
        if (!QuestMetaCache.ContainsKey(rowId)) EnsureMeta(rowId);
        return QuestMetaCache.TryGetValue(rowId, out var meta) && meta.isMsq;
    }

    private static bool ContainsCjk(string s)
    {
        foreach (var c in s)
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        return false;
    }

    /// <summary>读取任务名与主线标记。只有成功读到数据才写缓存；失败下次重试。</summary>
    private static void EnsureMeta(uint rowId)
    {
        var sheet = QuestSheet;
        if (sheet == null) return;

        string name;
        bool msq;
        try
        {
            var row = sheet.GetRow(rowId);
            name = row.Name.ToString();

            // 主线判定：优先用分类名（国服中文）；分类名不是中文时回退到 JournalCategory 行号范围。
            msq = false;
            try
            {
                var catName = row.JournalGenre.Value.JournalCategory.Value.Name.ToString();
                if (catName.Contains("外传")) msq = false;
                else if (catName.Contains("主线")) msq = true;
                else if (!ContainsCjk(catName))
                {
                    // 非中文客户端：1..15 = 主线
                    msq = row.JournalGenre.Value.JournalCategory.RowId is >= 1 and <= 15;
                }
            }
            catch
            {
                try { msq = row.JournalGenre.Value.JournalCategory.RowId is >= 1 and <= 15; } catch { }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] EnsureMeta({rowId:X}) failed: {e.Message}");
            return; // 不写缓存，下次重试
        }

        QuestMetaCache[rowId] = (msq, name);
    }

    /// <summary>当前进行中的任务（含每日/支线），主线排前面，其余保持游戏内顺序。</summary>
    public static List<QuestEntry> GetActiveQuests()
    {
        var list = new List<QuestEntry>();
        var qm = QuestManager.Instance();
        if (qm == null) return list;

        var span = qm->NormalQuests;
        foreach (ref var q in span)
        {
            if (q.QuestId == 0) continue;
            var rowId = 0x10000u | q.QuestId;
            var e = new QuestEntry
            {
                GameId = q.QuestId,
                RowId = rowId,
                Name = GetQuestName(rowId),
                IsMsq = IsMsq(rowId),
                Sequence = q.Sequence,
            };
            if (string.IsNullOrEmpty(e.Name)) e.Name = $"任务 {rowId}";
            list.Add(e);
        }

        // OrderByDescending 是稳定排序：主线优先，其余保留游戏内任务槽顺序（近似接取顺序）。
        return list.OrderByDescending(x => x.IsMsq).ToList();
    }

    // ---------- TerritoryType 派生索引（静态数据，只建一次） ----------

    private static Dictionary<uint, uint>? _territoryMap;                 // territory -> Map rowId
    private static Dictionary<uint, List<uint>>? _territoriesByPlaceName; // PlaceName -> territories
    private static Dictionary<uint, List<uint>>? _territoriesByZone;      // PlaceNameZone -> territories

    private static void EnsureTerritoryIndex()
    {
        if (_territoryMap != null) return;
        var sheet = TtSheet;
        if (sheet == null) return;

        var map = new Dictionary<uint, uint>();
        var byPlace = new Dictionary<uint, List<uint>>();
        var byZone = new Dictionary<uint, List<uint>>();
        try
        {
            foreach (var tt in sheet)
            {
                if (tt.RowId == 0) continue;
                try { map[tt.RowId] = tt.Map.RowId; } catch { }

                try
                {
                    var p = tt.PlaceName.RowId;
                    if (p != 0)
                    {
                        if (!byPlace.TryGetValue(p, out var l)) byPlace[p] = l = [];
                        l.Add(tt.RowId);
                    }
                }
                catch { }

                try
                {
                    var z = tt.PlaceNameZone.RowId;
                    if (z != 0)
                    {
                        if (!byZone.TryGetValue(z, out var l2)) byZone[z] = l2 = [];
                        l2.Add(tt.RowId);
                    }
                }
                catch { }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] territory index build failed: {e.Message}");
            return; // 下次重试
        }

        _territoriesByPlaceName = byPlace;
        _territoriesByZone = byZone;
        _territoryMap = map;
    }

    /// <summary>当前地图的 Map 行号（MapMarkerData.MapId 用）。</summary>
    private static uint GetCurrentMapId(ushort territory)
    {
        EnsureTerritoryIndex();
        if (_territoryMap != null && _territoryMap.TryGetValue(territory, out var m)) return m;
        return 0;
    }

    /// <summary>HUD 标记半径达到该值视为“区域圈”（游戏 Level Type=51 的圆圈，最小 101 左右）。</summary>
    private const float AreaMarkerRadius = 20f;

    private readonly record struct TodoTarget(byte Sequence, uint Territory, uint Map, Vector3 Position, byte Type, float Radius);

    private static readonly Dictionary<uint, List<TodoTarget>> TodoCache = [];

    /// <summary>
    /// 读取游戏任务表 Quest.TodoParams 的全部步骤目标位置（按 RowId 缓存，静态数据）。
    /// 调用方按当前 Sequence 过滤。这是游戏自己给出的“当前步骤要去哪”，可能在其他地图。
    /// </summary>
    private static List<TodoTarget> GetAllTodoTargets(uint rowId)
    {
        if (TodoCache.TryGetValue(rowId, out var cached)) return cached;

        var list = new List<TodoTarget>();
        try
        {
            var questSheet = QuestSheet;
            var levelSheet = LevelSheet;
            if (questSheet == null || levelSheet == null) return list; // 不缓存，下次重试
            var row = questSheet.GetRow(rowId);
            foreach (var tp in row.TodoParams)
            {
                foreach (var lr in tp.ToDoLocation)
                {
                    if (lr.RowId == 0) continue;
                    var lv = levelSheet.GetRow(lr.RowId);
                    var terr = lv.Territory.RowId;
                    if (terr == 0) continue;
                    list.Add(new TodoTarget(tp.ToDoCompleteSeq, terr, lv.Map.RowId, new Vector3(lv.X, lv.Y, lv.Z), lv.Type, lv.Radius));
                }
            }
            TodoCache[rowId] = list;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] TodoParams scan failed: {e.Message}");
        }
        return list;
    }

    /// <summary>当前步骤（ToDoCompleteSeq == 当前 Sequence）的 TodoParams 目标。</summary>
    private static List<TodoTarget> GetTodoTargets(QuestEntry q)
    {
        var all = GetAllTodoTargets(q.RowId);
        if (all.Count == 0) return all;
        var list = new List<TodoTarget>();
        foreach (var t in all)
            if (t.Sequence == q.Sequence) list.Add(t);
        return list;
    }

    /// <summary>为任务在当前地图解析目标位置。多步骤任务以游戏当前步骤的 HUD 标记为准；仅区域型目标才查 spots 精确点位。</summary>
    public static void ResolveTarget(QuestEntry q)
    {
        q.Target = null;
        q.TargetSource = "";
        q.TargetIcon = 0;
        q.TargetRadius = 0;
        q.TargetObjectId = 0;
        q.ActiveMarkers = 0;

        var curTerr = (ushort)Plugin.ClientState.TerritoryType;

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return;
        var me = player.Position;
        var territory = curTerr;
        var mapId = GetCurrentMapId(territory);
        var hud = AgentHUD.Instance();
        if (hud == null) return;

        // 1) HUD map markers belonging to this quest: MapMarkerData.DataId == QuestWork.QuestId
        //    同一任务可能有多个并行目标（多个 HUD 标记）。已完成的目标其 HUD 标记会消失，
        //    所以只从“当前仍然活跃”的标记解析目标，天然排除了已完成目标的点位。
        //    每个区域圈标记（半径 >= 20）与 spots 表里的精确点做一对一分配（离圈心最近，同层优先），
        //    避免两个标记抢同一个点位或某些点位永远轮不到；标记没有匹配到点位时才退回圈心。
        //    最后在这些实际目标点里选离玩家最近的一个（多目标优先去最近的）。
        //    MapId 过滤：先严格匹配当前地图；找不到时再放行 MapId==0 的标记（部分标记不带地图信息）。
        if (ScanMarkers(q, hud, mapId, territory, me, strictMap: true)
            || ScanMarkers(q, hud, mapId, territory, me, strictMap: false))
        {
            ResolveObjectId(q, territory);
            return;
        }

        // 1.7) 当前地图没有该任务的 HUD 标记时，先用游戏任务表 TodoParams 给当前步骤的目标位置兜底
        //      （包括区域圈与普通 NPC/物体目标；只取当前地图的目标）。
        try
        {
            var bestD = float.MaxValue;
            var foundTodo = false;
            Vector3 bestPos = default;
            var bestSrc = "";
            var bestIcon = 0u;
            var bestRadius = 0f;
            var bestObjId = 0u;
            foreach (var t in GetTodoTargets(q))
            {
                if (t.Territory != territory) continue;
                var pos = t.Position;
                var src = "todo(local)";
                var icon = 0u;
                var radius = 0f;
                var objId = 0u;
                if (t.Type == 51 || t.Radius >= AreaMarkerRadius)
                {
                    src = "todo(area)";
                    if (SpotData.TryPickInCircle(q.GameId, q.Sequence, territory, t.Position, t.Radius, out var spot))
                    {
                        pos = spot.Position;
                        src = "spot(circle)";
                        icon = spot.DataId;
                        objId = spot.DataId;
                    }
                    else radius = t.Radius;
                }
                var d = Vector3.DistanceSquared(me, pos);
                if (d < bestD)
                {
                    bestD = d;
                    bestPos = pos;
                    bestSrc = src;
                    bestIcon = icon;
                    bestRadius = radius;
                    bestObjId = objId;
                    foundTodo = true;
                }
            }
            if (foundTodo)
            {
                q.Target = bestPos;
                q.TargetSource = bestSrc;
                q.TargetIcon = bestIcon;
                q.TargetRadius = bestRadius;
                q.TargetObjectId = bestObjId;
                ResolveObjectId(q, territory);
                return;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] TodoParams local target failed: {e.Message}");
        }

        // 1.8) 当前步骤是区域型、且在本地图有精确点位时，用离玩家最近的点位兜底
        //      （标记缺失时仍能走到区域内正确位置）。
        if (SpotData.TryPickNearest(q.GameId, q.Sequence, territory, me, out var localSpot))
        {
            q.Target = localSpot.Position;
            q.TargetSource = "spot(local)";
            q.TargetIcon = localSpot.DataId;
            q.TargetRadius = 0;
            q.TargetObjectId = localSpot.DataId;
            ResolveObjectId(q, territory);
            return;
        }

        // 2) 退一步：仅接受 tooltip 文本与任务名完全相同的标记（不再按图标猜"最近的同类任务"，
        //    否则会把其它任务的 NPC 当成目标）。
        try
        {
            float best = float.MaxValue;
            foreach (ref var m in hud->MapMarkers)
            {
                if (m.DataId != 0 || m.ObjectiveId != 0) continue;
                if (mapId != 0 && m.MapId != 0 && m.MapId != mapId) continue;
                string tip;
                try { tip = m.TooltipString == null ? "" : m.TooltipString->ToString().Trim(); } catch { continue; }
                if (tip.Length == 0 || !string.Equals(tip, q.Name, StringComparison.Ordinal)) continue;
                var d = Vector3.DistanceSquared(me, m.Position);
                if (d < best)
                {
                    best = d;
                    q.Target = m.Position;
                    q.TargetSource = "marker(name)";
                    q.TargetIcon = m.IconId;
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] name marker scan failed: {e.Message}");
        }

        // 3) 最后兜底：游戏数据没给出目标（HUD 标记/TodoParams/区域型 spots 都没有）时，
        //    用 Questionable 中当前 Sequence 的步骤点位（例如只有场景交互物、TodoParams 为空的步骤）。
        if (q.Target == null && SpotData.TryPickFallback(q.GameId, q.Sequence, territory, me, out var fallbackSpot))
        {
            q.Target = fallbackSpot.Position;
            q.TargetSource = "spot(fallback)";
            q.TargetIcon = fallbackSpot.DataId;
            q.TargetRadius = 0;
            q.TargetObjectId = fallbackSpot.DataId;
        }

        ResolveObjectId(q, territory);
    }

    /// <summary>HUD 标记快照（只拷贝解析需要的字段，便于后续做多标记分配）。</summary>
    private readonly record struct MarkerInfo(Vector3 Pos, float Radius, uint Icon, bool Area);

    /// <summary>
    /// 扫描当前地图上属于该任务、仍然活跃的 HUD 标记，并选出离玩家最近的实际目标点。
    /// 只使用活跃标记，所以已完成目标的点位不会进入候选；区域圈标记与精确点位一对一分配。
    /// strictMap=true 时只接受 MapId 与当前地图一致的标记；否则放行 MapId==0 的标记。
    /// </summary>
    private static bool ScanMarkers(QuestEntry q, AgentHUD* hud, uint mapId, ushort territory, Vector3 me, bool strictMap)
    {
        try
        {
            var markers = new List<MarkerInfo>(4);
            foreach (ref var m in hud->MapMarkers)
            {
                if (m.DataId != q.GameId && m.ObjectiveId != q.GameId) continue;
                if (mapId != 0)
                {
                    if (strictMap)
                    {
                        if (m.MapId != mapId) continue;
                    }
                    else if (m.MapId != 0 && m.MapId != mapId) continue;
                }
                markers.Add(new MarkerInfo(m.Position, m.Radius, m.IconId, m.Radius >= AreaMarkerRadius));
            }
            if (markers.Count == 0) return false;

            q.ActiveMarkers = markers.Count;

            // 区域圈标记 → 精确点位（一对一分配；未分配为 -1，退回圈心）
            var spots = SpotData.Get(q.GameId, q.Sequence);
            var spotIdx = AssignAreaSpots(q, markers, spots, territory);

            float best = float.MaxValue;
            for (var i = 0; i < markers.Count; i++)
            {
                var m = markers[i];
                var pos = m.Pos;
                var source = "marker(quest)";
                var icon = m.Icon;
                var radius = m.Radius;
                var objId = 0u;
                if (m.Area)
                {
                    if (spotIdx[i] >= 0)
                    {
                        var spot = spots[spotIdx[i]];
                        pos = spot.Position;
                        source = "spot(circle)";
                        icon = spot.DataId;
                        objId = spot.DataId;
                        radius = 0;
                    }
                    else source = "marker(area)";
                }

                var d = Vector3.DistanceSquared(me, pos);
                if (d < best)
                {
                    best = d;
                    q.Target = pos;
                    q.TargetSource = source;
                    q.TargetIcon = icon;
                    q.TargetRadius = radius;
                    q.TargetObjectId = objId;
                }
            }
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] marker scan failed: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// 给每个区域圈标记分配一个互不重复的精确点位：圈内、以离圈心水平距离最小为目标，
    /// 高度差仅作近似平手时的次级参考；允许某些标记不分配（代价惩罚项，退回圈心）。
    /// 返回长度与 markers 相同的数组：值为点位在 spots 中的下标，未分配为 -1。
    /// </summary>
    private static int[] AssignAreaSpots(QuestEntry q, List<MarkerInfo> markers, SpotData.Spot[] spots, ushort territory)
    {
        var result = new int[markers.Count];
        for (var i = 0; i < result.Length; i++) result[i] = -1;
        if (spots.Length == 0) return result;

        var areas = new List<int>();
        for (var i = 0; i < markers.Count; i++)
            if (markers[i].Area) areas.Add(i);
        if (areas.Count == 0) return result;

        const float FloorPenalty = 0.001f; // 高度差只做近似平手的次级参考
        const float UnassignedPenalty = 1e6f; // 少匹配一个标记的惩罚，远大于任何真实距离
        const int NodeBudget = 50000;

        var options = new List<(int Spot, float Cost)>[areas.Count];
        for (var a = 0; a < areas.Count; a++)
        {
            var m = markers[areas[a]];
            var list = new List<(int Spot, float Cost)>();
            var limit = m.Radius + 5f;
            var limitSq = limit * limit;
            for (var s = 0; s < spots.Length; s++)
            {
                var sp = spots[s];
                if (sp.Territory != territory) continue;
                var dx = sp.Position.X - m.Pos.X;
                var dz = sp.Position.Z - m.Pos.Z;
                var hSq = dx * dx + dz * dz;
                if (hSq > limitSq) continue;
                var h = MathF.Sqrt(hSq);
                var v = MathF.Abs(sp.Position.Y - m.Pos.Y);
                list.Add((s, h + v * FloorPenalty));
            }
            if (list.Count > 1) list.Sort((x, y) => x.Cost.CompareTo(y.Cost));
            options[a] = list;
        }

        // 先处理候选最少的标记，回溯剪枝更高效
        var order = new List<int>();
        for (var a = 0; a < areas.Count; a++) if (options[a].Count > 0) order.Add(a);
        if (order.Count == 0) return result;
        order.Sort((x, y) => options[x].Count.CompareTo(options[y].Count));

        var used = new bool[spots.Length];
        // 未参与匹配（圈内没有候选点位）的标记必须保持 -1，否则会被误当成 spots[0]（可能恰好是已完成目标的点）。
        var current = new int[areas.Count];
        for (var a = 0; a < current.Length; a++) current[a] = -1;
        var best = new int[areas.Count];
        for (var a = 0; a < best.Length; a++) best[a] = -1;
        var bestTotal = float.MaxValue;
        var nodes = 0;

        void Dfs(int depth, float total)
        {
            if (nodes++ > NodeBudget) return;
            if (depth == order.Count)
            {
                if (total < bestTotal)
                {
                    bestTotal = total;
                    Array.Copy(current, best, current.Length);
                }
                return;
            }
            if (total >= bestTotal) return;

            var a = order[depth];
            foreach (var (spot, cost) in options[a])
            {
                if (used[spot]) continue;
                used[spot] = true;
                current[a] = spot;
                Dfs(depth + 1, total + cost);
                used[spot] = false;
            }

            // 允许该标记不分配，退回圈心（防止某个标记占不到点位时整组都匹配失败）
            current[a] = -1;
            Dfs(depth + 1, total + UnassignedPenalty);
        }

        Dfs(0, 0f);

        for (var a = 0; a < areas.Count; a++) result[areas[a]] = best[a];
        return result;
    }

    /// <summary>若目标来自 HUD 标记（没有对象 ID），用兜底点位表按位置反查该交互物的 DataId，
    /// 供后续调用 MappingTheRealm.PathToInteractable 使用。</summary>
    private static void ResolveObjectId(QuestEntry q, ushort territory)
    {
        if (q.TargetObjectId == 0 && q.Target.HasValue
            && SpotData.TryFindDataId(q.GameId, q.Sequence, territory, q.Target.Value, out var foundId))
            q.TargetObjectId = foundId;
    }

    // ---------- 跨图候选区域 ----------

    private const double CandidateTtlSeconds = 120;
    private const int CandidateCacheMax = 256;

    private static readonly Dictionary<(uint RowId, byte Sequence, uint Current), (DateTime At, List<(uint Territory, Vector3? Pos)> List)> CandidateCache = [];

    public static bool HasCandidateTargets(QuestEntry q) => GetCandidateTerritories(q).Count > 0;

    /// <summary>丢弃候选缓存（任务步骤变化或需要强制重算时调用）。</summary>
    public static void InvalidateCandidates()
    {
        if (CandidateCache.Count > 0) CandidateCache.Clear();
    }

    /// <summary>
    /// 目标不在当前地图时，按可信度列出可能所在的其他区域（territory）。
    /// 优先级：Quest.TodoParams 当前步骤目标 → 区域型 spots → Questionable 兜底点位
    ///        → Quest.PlaceName 匹配 TerritoryType.PlaceName → Quest.IssuerLocation → 同 Zone 的其它城区。
    /// </summary>
    public static List<(uint Territory, Vector3? Pos)> GetCandidateTerritories(QuestEntry q)
    {
        var cur = (uint)Plugin.ClientState.TerritoryType;
        var key = (q.RowId, q.Sequence, cur);
        if (CandidateCache.TryGetValue(key, out var cached))
        {
            if ((DateTime.UtcNow - cached.At).TotalSeconds < CandidateTtlSeconds) return cached.List;
            CandidateCache.Remove(key);
        }

        var result = new List<(uint, Vector3?)>();
        var curMap = GetCurrentMapId((ushort)cur);

        void Add(uint terr, Vector3? pos)
        {
            if (terr == 0 || terr == cur) return;
            for (var i = 0; i < result.Count; i++)
                if (result[i].Item1 == terr) return;
            result.Add((terr, pos));
        }

        /// <summary>启发式候选（PlaceName / Zone 兄弟区域）：若与当前 territory 共用同一张 Map，
        /// 说明只是同一张地图的副本区域，不是真正的跨图，直接跳过。</summary>
        void AddHeuristic(uint terr, Vector3? pos)
        {
            if (terr == 0 || terr == cur) return;
            if (curMap != 0 && GetCurrentMapId((ushort)terr) == curMap) return;
            Add(terr, pos);
        }

        // 0) 游戏任务表 TodoParams 给出的当前步骤目标（最权威，可能在其他地图；跨图优先用它）
        try
        {
            foreach (var t in GetTodoTargets(q))
            {
                if (t.Territory == cur) continue;
                var pos = t.Position;
                if (t.Type == 51 || t.Radius >= AreaMarkerRadius)
                {
                    // 区域圈：用 spots 表里落在该圈内的精确点（离圈心最近的一个），而不是“第一个同 territory 的点”
                    if (SpotData.TryPickInCircle(q.GameId, q.Sequence, (ushort)t.Territory, t.Position, t.Radius, out var s))
                        pos = s.Position;
                    else
                    {
                        foreach (var s2 in SpotData.Get(q.GameId, q.Sequence))
                        {
                            if (s2.Territory == t.Territory) { pos = s2.Position; break; }
                        }
                    }
                }
                Add(t.Territory, pos);
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] TodoParams cross-map target failed: {e.Message}");
        }

        // 0.5) 当前步骤是区域型、且 spots 表给出精确目标（可能在别的图）
        try
        {
            foreach (var s in SpotData.Get(q.GameId, q.Sequence))
                Add(s.Territory, s.Position);
        }
        catch { }

        // 0.6) Questionable 全部步骤兜底点位（TodoParams/区域型 spots 没有目标时，例如普通交互物步骤）
        try
        {
            foreach (var s in SpotData.GetFallback(q.GameId, q.Sequence))
                Add(s.Territory, s.Position);
        }
        catch { }

        // 0.8) 以上都不可达时，再退到启发式候选（PlaceName / 接取点 / 同 Zone 城区）。
        //      注意：TodoParams 有目标时不再提前返回，这样权威目标走不通时仍有机会试其它候选。
        try
        {
            EnsureTerritoryIndex();
            var questSheet = QuestSheet;
            var ttSheet = TtSheet;
            var lvlSheet = LevelSheet;
            if (questSheet != null && ttSheet != null && _territoriesByPlaceName != null && _territoriesByZone != null)
            {
                var row = questSheet.GetRow(q.RowId);

                // 1) 任务地点名 → 对应 TerritoryType（最贴近任务本身所在地）
                uint placeRow = 0;
                try { placeRow = row.PlaceName.RowId; } catch { }
                var byPlace = new List<uint>();
                if (placeRow != 0 && _territoriesByPlaceName.TryGetValue(placeRow, out var pl)) byPlace.AddRange(pl);
                foreach (var t in byPlace) AddHeuristic(t, null);

                // 2) 接取点（IssuerLocation 指向一条 Level：带 Territory 与坐标）
                uint? issuerTerr = null;
                Vector3? issuerPos = null;
                try
                {
                    var li = row.IssuerLocation;
                    if (li.RowId != 0 && lvlSheet != null)
                    {
                        var lv = lvlSheet.GetRow(li.RowId);
                        var terr = lv.Territory.RowId;
                        if (terr != 0)
                        {
                            issuerTerr = terr;
                            issuerPos = new Vector3(lv.X, lv.Y, lv.Z);
                        }
                    }
                }
                catch { }
                if (issuerTerr is uint it) AddHeuristic(it, issuerPos);

                // 3) 同一 PlaceNameZone 的其它区域，仅当该 Zone 很小（主城城区：2~4 个区域）才采用
                var zoneIds = new HashSet<uint>();
                void CollectZone(uint terr)
                {
                    try
                    {
                        var z = ttSheet.GetRow(terr).PlaceNameZone.RowId;
                        if (z != 0) zoneIds.Add(z);
                    }
                    catch { }
                }
                foreach (var t in byPlace) CollectZone(t);
                if (issuerTerr is uint it2) CollectZone(it2);
                if (zoneIds.Count > 0)
                {
                    var siblings = new List<uint>();
                    foreach (var z in zoneIds)
                        if (_territoriesByZone.TryGetValue(z, out var l)) siblings.AddRange(l);
                    if (siblings.Count <= 4)
                        foreach (var s in siblings) AddHeuristic(s, null);
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] candidate territories failed: {e.Message}");
        }

        if (result.Count > 6) result.RemoveRange(6, result.Count - 6);

        // 空结果不缓存：数据可能只是暂时没就绪，缓存空列表会让该步骤永久无候选。
        if (result.Count > 0)
        {
            if (CandidateCache.Count >= CandidateCacheMax) CandidateCache.Clear();
            CandidateCache[key] = (DateTime.UtcNow, result);
        }
        return result;
    }

    public static string DumpDebug()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== QuestNav debug ===");
        try
        {
            sb.AppendLine($"Territory={Plugin.ClientState.TerritoryType} (0x{Plugin.ClientState.TerritoryType:X}) mapId={GetCurrentMapId((ushort)Plugin.ClientState.TerritoryType)}");
            var hud = AgentHUD.Instance();
            if (hud != null)
            {
                var n = 0;
                foreach (ref var m in hud->MapMarkers)
                {
                    n++;
                    var tip = "";
                    try { tip = m.TooltipString == null ? "" : m.TooltipString->ToString(); } catch { }
                    sb.AppendLine($"HUDMarker[{n}] icon={m.IconId} map={m.MapId} data={m.DataId} obj={m.ObjectiveId} type={m.MarkerType} pos=({m.Position.X:F1},{m.Position.Y:F1},{m.Position.Z:F1}) tip={tip}");
                }
                sb.AppendLine($"HUD markers total={n}");
            }
            else sb.AppendLine("AgentHUD null");

            foreach (var q in GetActiveQuests())
            {
                ResolveTarget(q);
                var cand = GetCandidateTerritories(q);
                var candText = cand.Count == 0 ? "[]" : "[" + string.Join(", ", cand.Select(c => c.Territory + (c.Pos.HasValue ? $"@({c.Pos.Value.X:F0},{c.Pos.Value.Z:F0})" : ""))) + "]";
                sb.AppendLine($"Quest {q.Name} rowId={q.RowId}(0x{q.RowId:X}) gameId={q.GameId} msq={q.IsMsq} seq={q.Sequence} markers={q.ActiveMarkers} -> {(q.Target.HasValue ? $"{q.TargetSource} ({q.Target.Value.X:F1},{q.Target.Value.Y:F1},{q.Target.Value.Z:F1}) r={q.TargetRadius:F0} icon={q.TargetIcon} objId={q.TargetObjectId}" : "NO TARGET")} cand={candText}");
            }
        }
        catch (Exception e)
        {
            sb.AppendLine("ERR " + e);
        }

        return sb.ToString();
    }
}
