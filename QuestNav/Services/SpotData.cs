using System.Numerics;
using System.Reflection;
using System.Text.Json;

namespace QuestNav.Services;

/// <summary>
/// 区域型目标的精确点位表（spots.json，随插件内嵌）。
/// 由 scripts/build_spots.js 从 Questionable QuestPaths + 游戏数据导出的 area-keys.json 生成：
/// 只包含游戏里目标为“区域圈”（Level Type=51、半径 >= 20）的任务步骤；
/// 普通对话/拾取等目标有确定的游戏坐标，运行时直接读游戏 HUD 标记，不在表里。
/// key = "&lt;QuestId&gt;:&lt;Sequence&gt;"（QuestId 为 QuestWork.QuestId，不是 0x10000| 后的 RowId）。
/// 每条记录: [territoryId, x, y, z, dataId]；同一序列可能对应多个区域圈/多个候选点。
/// </summary>
public static class SpotData
{
    private static Dictionary<string, Spot[]>? _spots;
    private static int _total;
    private static Dictionary<string, Spot[]>? _fallbackSpots;
    private static int _fallbackTotal;

    public readonly record struct Spot(ushort Territory, Vector3 Position, uint DataId);

    private static Dictionary<string, Spot[]> Load() => LoadResource("spots.json", out _total, "spots");

    private static Dictionary<string, Spot[]> LoadFallback() => LoadResource("fallback_spots.json", out _fallbackTotal, "fallback spots");

    private static Dictionary<string, Spot[]> LoadResource(string fileName, out int total, string label)
    {
        var dict = new Dictionary<string, Spot[]>(StringComparer.OrdinalIgnoreCase);
        total = 0;
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
            if (resName == null)
            {
                Plugin.Log.Warning($"[QuestNav] {fileName} resource missing");
                return dict;
            }
            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null) return dict;
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return dict;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.StartsWith('_')) continue;
                if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                var list = new List<Spot>();
                foreach (var item in prop.Value.EnumerateArray())
                {
                    try
                    {
                        Spot s;
                        if (item.ValueKind == JsonValueKind.Array)
                        {
                            if (item.GetArrayLength() < 4) continue;
                            var terr = item[0].GetUInt16();
                            var x = item[1].GetSingle();
                            var y = item[2].GetSingle();
                            var z = item[3].GetSingle();
                            var dataId = item.GetArrayLength() >= 5 ? item[4].GetUInt32() : 0u;
                            s = new Spot(terr, new Vector3(x, y, z), dataId);
                        }
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            var terr = ReadUShort(item, "t", "territory");
                            var x = item.GetProperty("x").GetSingle();
                            var y = item.GetProperty("y").GetSingle();
                            var z = item.GetProperty("z").GetSingle();
                            var dataId = ReadUInt(item, "d", "dataId");
                            s = new Spot(terr, new Vector3(x, y, z), dataId);
                        }
                        else continue;
                        if (s.Territory == 0 || !float.IsFinite(s.Position.X) || !float.IsFinite(s.Position.Y) || !float.IsFinite(s.Position.Z)) continue;
                        list.Add(s);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.Warning($"[QuestNav] spot entry '{prop.Name}' invalid: {ex.Message}");
                    }
                }
                if (list.Count > 0)
                {
                    dict[prop.Name] = list.ToArray();
                    total += list.Count;
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[QuestNav] SpotData load failed: {e.Message}");
        }
        Plugin.Log.Information($"[QuestNav] {label} loaded: {total} points / {dict.Count} quest-steps");
        return dict;
    }

    private static ushort ReadUShort(JsonElement e, string a, string b)
    {
        if (e.TryGetProperty(a, out var p) && p.ValueKind == JsonValueKind.Number) return p.GetUInt16();
        if (e.TryGetProperty(b, out p) && p.ValueKind == JsonValueKind.Number) return p.GetUInt16();
        return 0;
    }

    private static uint ReadUInt(JsonElement e, string a, string b)
    {
        if (e.TryGetProperty(a, out var p) && p.ValueKind == JsonValueKind.Number) return p.GetUInt32();
        if (e.TryGetProperty(b, out p) && p.ValueKind == JsonValueKind.Number) return p.GetUInt32();
        return 0;
    }

    private static Dictionary<string, Spot[]> Spots => _spots ??= Load();

    private static Dictionary<string, Spot[]> FallbackSpots => _fallbackSpots ??= LoadFallback();

    public static int Count => Spots.Count == 0 ? 0 : _total;

    /// <summary>某个任务步骤（区域型目标）的全部候选精确点位。</summary>
    public static Spot[] Get(ushort gameId, byte sequence)
    {
        return Spots.TryGetValue($"{gameId}:{sequence}", out var arr) ? arr : Array.Empty<Spot>();
    }

    /// <summary>
    /// 在候选点中挑选属于当前 HUD 区域圈（territory 相同、水平距离在圈内）且离玩家最近的点位。
    /// 用于“区域型目标”的精准定位；多区域/多候选点序列也能正确落到当前所选区域圈里。
    /// 多层地形（塔、上下层）时优先选择与圈心同一高度层的点位，避免落到另一层楼。
    /// </summary>
    public static bool TryPickInCircle(ushort gameId, byte sequence, ushort territory, Vector3 center, float radius, Vector3 from, out Spot spot)
    {
        spot = default;
        var arr = Get(gameId, sequence);
        if (arr.Length == 0) return false;

        // 第一轮：要求与圈心高度差在容差内（同层）；第二轮：放宽到任意高度。
        for (var pass = 0; pass < 2; pass++)
        {
            var found = false;
            float best = float.MaxValue;
            foreach (var s in arr)
            {
                if (s.Territory != territory) continue;
                var dx = s.Position.X - center.X;
                var dz = s.Position.Z - center.Z;
                var d = dx * dx + dz * dz;
                var limit = radius + 5f;
                if (d > limit * limit) continue;
                if (pass == 0 && MathF.Abs(s.Position.Y - center.Y) > SameFloorTolerance) continue;
                var dxp = s.Position.X - from.X;
                var dzp = s.Position.Z - from.Z;
                var dp = dxp * dxp + dzp * dzp;
                if (dp < best)
                {
                    best = dp;
                    spot = s;
                    found = true;
                }
            }
            if (found) return true;
        }
        return false;
    }

    /// <summary>区域圈内“与圈心同层”的高度容差（米）。</summary>
    private const float SameFloorTolerance = 12f;

    /// <summary>某个任务步骤的兜底点位（来自 Questionable 全部步骤，仅在游戏数据没给出目标时使用）。</summary>
    public static Spot[] GetFallback(ushort gameId, byte sequence)
    {
        return FallbackSpots.TryGetValue($"{gameId}:{sequence}", out var arr) ? arr : Array.Empty<Spot>();
    }

    /// <summary>按位置匹配兜底点位，找回该交互物的 DataId（HUD 标记本身只有任务 ID，没有对象 ID）。</summary>
    public static bool TryFindDataId(ushort gameId, byte sequence, ushort territory, Vector3 pos, out uint dataId)
    {
        dataId = 0;
        var arr = GetFallback(gameId, sequence);
        if (arr.Length == 0) return false;
        var found = false;
        float best = 2.5f * 2.5f;
        foreach (var s in arr)
        {
            if (s.Territory != territory || s.DataId == 0) continue;
            var d = Vector3.DistanceSquared(s.Position, pos);
            if (d <= best)
            {
                best = d;
                dataId = s.DataId;
                found = true;
            }
        }
        return found;
    }

    /// <summary>在当前地图的兜底点位中选离玩家最近的一个。</summary>
    public static bool TryPickFallback(ushort gameId, byte sequence, ushort territory, Vector3 from, out Spot spot)
    {
        spot = default;
        var arr = GetFallback(gameId, sequence);
        if (arr.Length == 0) return false;
        var found = false;
        float best = float.MaxValue;
        foreach (var s in arr)
        {
            if (s.Territory != territory) continue;
            var dx = s.Position.X - from.X;
            var dz = s.Position.Z - from.Z;
            var d = dx * dx + dz * dz;
            if (d < best)
            {
                best = d;
                spot = s;
                found = true;
            }
        }
        return found;
    }

    /// <summary>在当前地图的候选点中选离玩家最近的一个（HUD 标记缺失时的兜底）。</summary>
    public static bool TryPickNearest(ushort gameId, byte sequence, ushort territory, Vector3 from, out Spot spot)
    {
        spot = default;
        var arr = Get(gameId, sequence);
        if (arr.Length == 0) return false;
        var found = false;
        float best = float.MaxValue;
        foreach (var s in arr)
        {
            if (s.Territory != territory) continue;
            var dx = s.Position.X - from.X;
            var dz = s.Position.Z - from.Z;
            var d = dx * dx + dz * dz;
            if (d < best)
            {
                best = d;
                spot = s;
                found = true;
            }
        }
        return found;
    }
}
