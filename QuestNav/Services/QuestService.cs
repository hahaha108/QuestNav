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

    /// <summary>为任务在当前地图解析目标位置。</summary>
    public static void ResolveTarget(QuestEntry q)
    {
        q.Target = null;
        q.TargetSource = "";
        q.TargetIcon = 0;

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return;
        var me = player.Position;
        var territory = (ushort)Plugin.ClientState.TerritoryType;
        var mapId = GetCurrentMapId(territory);
        var hud = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentHUD.Instance();
        if (hud == null) return;

        // 1) HUD map markers belonging to this quest: MapMarkerData.DataId == QuestWork.QuestId
        try
        {
            float best = float.MaxValue;
            foreach (ref var m in hud->MapMarkers)
            {
                if (m.DataId != q.GameId && m.ObjectiveId != q.GameId) continue;
                if (mapId != 0 && m.MapId != 0 && m.MapId != mapId) continue;
                var d = Vector3.DistanceSquared(me, m.Position);
                if (d < best)
                {
                    best = d;
                    q.Target = m.Position;
                    q.TargetSource = "marker(quest)";
                    q.TargetIcon = m.IconId;
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] marker scan failed: {e.Message}");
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
                sb.AppendLine($"Quest {q.Name} rowId={q.RowId}(0x{q.RowId:X}) gameId={q.GameId} msq={q.IsMsq} seq={q.Sequence} -> {(q.Target.HasValue ? $"{q.TargetSource} ({q.Target.Value.X:F1},{q.Target.Value.Y:F1},{q.Target.Value.Z:F1}) icon={q.TargetIcon}" : "NO TARGET")}");
            }
        }
        catch (Exception e)
        {
            sb.AppendLine("ERR " + e);
        }

        return sb.ToString();
    }
}
