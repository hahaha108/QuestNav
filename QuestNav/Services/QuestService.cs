using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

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
}

public static unsafe class QuestService
{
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

    private static void EnsureMeta(uint rowId)
    {
        string name = "";
        bool msq = false;
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Quest>();
            if (sheet != null)
            {
                var row = sheet.GetRow(rowId);
                name = row.Name.ToString();
                try
                {
                    var catName = row.JournalGenre.Value.JournalCategory.Value.Name.ToString();
                    msq = catName.Contains("主线") && !catName.Contains("外传");
                }
                catch
                {
                    // fall back to JournalCategory id range (1..15 = MSQ)
                    try { msq = row.JournalGenre.Value.JournalCategory.RowId is >= 1 and <= 15; } catch { }
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] EnsureMeta({rowId:X}) failed: {e.Message}");
        }

        QuestMetaCache[rowId] = (msq, name);
    }

    /// <summary>当前进行中的任务（含每日/支线），主线排前面。</summary>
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

        // MSQ first, then by level desc? keep stable: msq first then name
        return list.OrderByDescending(x => x.IsMsq).ThenBy(x => x.RowId).ToList();
    }

    /// <summary>当前地图的 Map 行号（MapMarkerData.MapId 用）。</summary>
    private static uint GetCurrentMapId(ushort territory)
    {
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>();
            if (sheet != null)
            {
                var row = sheet.GetRow(territory);
                return row.Map.RowId;
            }
        }
        catch { }
        return 0;
    }

    /// <summary>HUD 标记半径达到该值视为“区域圈”（游戏 Level Type=51 的圆圈，最小 101 左右）。</summary>
    private const float AreaMarkerRadius = 20f;

    private readonly record struct TodoTarget(uint Territory, uint Map, Vector3 Position, byte Type, float Radius);

    /// <summary>
    /// 读取游戏任务表 Quest.TodoParams 中当前步骤（ToDoCompleteSeq == 当前 Sequence）的目标位置。
    /// 这是游戏自己给出的“当前步骤要去哪”，可能在其他地图（例如跨图找 NPC），比 PlaceName 猜测可靠。
    /// </summary>
    private static List<TodoTarget> GetTodoTargets(QuestEntry q)
    {
        var list = new List<TodoTarget>();
        try
        {
            var questSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Quest>();
            var levelSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Level>();
            if (questSheet == null || levelSheet == null) return list;
            var row = questSheet.GetRow(q.RowId);
            foreach (var tp in row.TodoParams)
            {
                if (tp.ToDoCompleteSeq != q.Sequence) continue;
                foreach (var lr in tp.ToDoLocation)
                {
                    if (lr.RowId == 0) continue;
                    var lv = levelSheet.GetRow(lr.RowId);
                    var terr = lv.Territory.RowId;
                    if (terr == 0) continue;
                    list.Add(new TodoTarget(terr, lv.Map.RowId, new Vector3(lv.X, lv.Y, lv.Z), lv.Type, lv.Radius));
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] TodoParams scan failed: {e.Message}");
        }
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

        var curTerr = (ushort)Plugin.ClientState.TerritoryType;

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return;
        var me = player.Position;
        var territory = curTerr;
        var mapId = GetCurrentMapId(territory);
        var hud = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentHUD.Instance();
        if (hud == null) return;

        // 1) HUD map markers belonging to this quest: MapMarkerData.DataId == QuestWork.QuestId
        //    同一任务可能有多个并行目标（多个 HUD 标记），对每个标记先换算成实际要去的点：
        //    - 普通目标（半径 < 20）：标记本身就是精确点（NPC/物体等）；
        //    - 区域圈（半径 >= 20）：用 spots 表里落在该圈内、离玩家最近的精确点，找不到则用圈心。
        //    然后在这些实际目标点里选离玩家最近的一个（多目标优先去最近的）。
        var foundMarker = false;
        try
        {
            float best = float.MaxValue;
            foreach (ref var m in hud->MapMarkers)
            {
                if (m.DataId != q.GameId && m.ObjectiveId != q.GameId) continue;
                if (mapId != 0 && m.MapId != 0 && m.MapId != mapId) continue;

                var pos = m.Position;
                var source = "marker(quest)";
                var icon = m.IconId;
                var radius = m.Radius;
                var objId = 0u;
                if (m.Radius >= AreaMarkerRadius)
                {
                    if (SpotData.TryPickInCircle(q.GameId, q.Sequence, territory, m.Position, m.Radius, me, out var spot))
                    {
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
                    foundMarker = true;
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] marker scan failed: {e.Message}");
        }

        if (foundMarker)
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
                    if (SpotData.TryPickInCircle(q.GameId, q.Sequence, territory, t.Position, t.Radius, me, out var spot))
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
        if (q.Target == null)
        {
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

    /// <summary>若目标来自 HUD 标记（没有对象 ID），用兜底点位表按位置反查该交互物的 DataId，
    /// 供后续调用 MappingTheRealm.PathToInteractable 使用。</summary>
    private static void ResolveObjectId(QuestEntry q, ushort territory)
    {
        if (q.TargetObjectId == 0 && q.Target.HasValue
            && SpotData.TryFindDataId(q.GameId, q.Sequence, territory, q.Target.Value, out var foundId))
            q.TargetObjectId = foundId;
    }

    // ---------- 跨图候选区域 ----------

    private static readonly Dictionary<(uint RowId, byte Sequence, uint Current), List<(uint Territory, Vector3? Pos)>> CandidateCache = [];

    public static bool HasCandidateTargets(QuestEntry q) => GetCandidateTerritories(q).Count > 0;

    /// <summary>
    /// 目标不在当前地图时，按可信度列出可能所在的其他区域（territory）。
    /// 依据：Quest.PlaceName（任务地点名）匹配 TerritoryType.PlaceName → 同 Zone 的其它城区（仅当该 Zone 很小，如三大主城城区）→ Quest.IssuerLocation（接取点 Level 行的 Territory + 坐标）。
    /// </summary>
    public static List<(uint Territory, Vector3? Pos)> GetCandidateTerritories(QuestEntry q)
    {
        var cur = (uint)Plugin.ClientState.TerritoryType;
        var key = (q.RowId, q.Sequence, cur);
        if (CandidateCache.TryGetValue(key, out var cached)) return cached;

        var result = new List<(uint, Vector3?)>();
        void Add(uint terr, Vector3? pos)
        {
            if (terr == 0 || terr == cur) return;
            for (var i = 0; i < result.Count; i++)
                if (result[i].Item1 == terr) return;
            result.Add((terr, pos));
        }

        // 0) 游戏任务表 TodoParams 给出的当前步骤目标（最权威，可能在其他地图；跨图优先用它）
        var hasTodoTarget = false;
        try
        {
            foreach (var t in GetTodoTargets(q))
            {
                if (t.Territory == cur) continue;
                var pos = t.Position;
                if (t.Type == 51 || t.Radius >= AreaMarkerRadius)
                {
                    // 区域圈：优先用 spots 表里同一目标地图的精确点
                    foreach (var s in SpotData.Get(q.GameId, q.Sequence))
                    {
                        if (s.Territory == t.Territory)
                        {
                            pos = s.Position;
                            break;
                        }
                    }
                }
                Add(t.Territory, pos);
                hasTodoTarget = true;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] TodoParams cross-map target failed: {e.Message}");
        }
        if (hasTodoTarget)
        {
            if (result.Count > 4) result.RemoveRange(4, result.Count - 4);
            CandidateCache[key] = result;
            return result;
        }

        // 0.5) 当前步骤是区域型、且 spots 表给出精确目标（可能在别的图，优先）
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

        try
        {
            var questSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Quest>();
            var ttSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>();
            var lvlSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Level>();
            if (questSheet != null && ttSheet != null)
            {
                var row = questSheet.GetRow(q.RowId);

                // 1) 任务地点名 → 对应 TerritoryType（最贴近任务本身所在地）
                uint placeRow = 0;
                try { placeRow = row.PlaceName.RowId; } catch { }
                var byPlace = new List<uint>();
                if (placeRow != 0)
                {
                    foreach (var tt in ttSheet)
                    {
                        try
                        {
                            if (tt.RowId != 0 && tt.PlaceName.RowId == placeRow) byPlace.Add(tt.RowId);
                        }
                        catch { }
                    }
                }
                foreach (var t in byPlace) Add(t, null);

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
                if (issuerTerr is uint it) Add(it, issuerPos);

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
                    foreach (var tt in ttSheet)
                    {
                        try
                        {
                            if (tt.RowId != 0 && zoneIds.Contains(tt.PlaceNameZone.RowId)) siblings.Add(tt.RowId);
                        }
                        catch { }
                    }
                    if (siblings.Count <= 4)
                        foreach (var s in siblings) Add(s, null);
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] candidate territories failed: {e.Message}");
        }

        if (result.Count > 4) result.RemoveRange(4, result.Count - 4);
        CandidateCache[key] = result;
        return result;
    }

    public static string DumpDebug()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== QuestNav debug ===");
        try
        {
            sb.AppendLine($"Territory={Plugin.ClientState.TerritoryType} (0x{Plugin.ClientState.TerritoryType:X}) mapId={GetCurrentMapId((ushort)Plugin.ClientState.TerritoryType)}");
            var hud = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentHUD.Instance();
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
                sb.AppendLine($"Quest {q.Name} rowId={q.RowId}(0x{q.RowId:X}) gameId={q.GameId} msq={q.IsMsq} seq={q.Sequence} -> {(q.Target.HasValue ? $"{q.TargetSource} ({q.Target.Value.X:F1},{q.Target.Value.Y:F1},{q.Target.Value.Z:F1}) r={q.TargetRadius:F0} icon={q.TargetIcon} objId={q.TargetObjectId}" : "NO TARGET")} cand={candText}");
            }
        }
        catch (Exception e)
        {
            sb.AppendLine("ERR " + e);
        }

        return sb.ToString();
    }
}
