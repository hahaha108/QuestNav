using System.Numerics;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace QuestNav.Services;

/// <summary>
/// 通过游戏碰撞检测判断某个目标点是否在水下：
/// 从目标正上方 400m 向下打一条射线，若命中水面材质且命中点高于目标，则目标位于水下。
/// 与 MappingTheRealm 的 DiveMovement.FindSurfaceAbove 使用同一水面材质。
/// 远距离时碰撞可能未加载、材质也未必匹配，因此额外提供一条近距离探测作为补充。
/// </summary>
internal static unsafe class Underwater
{
    private const int WaterMaterial = 48128;

    public static bool IsUnderwater(Vector3 pos) => IsUnderwater(pos, out _);

    public static bool IsUnderwater(Vector3 pos, out string detail) => Probe(pos, 400f, out detail);

    /// <summary>
    /// 近距离探测：从目标正上方 60m 向下打射线。远距离碰撞未加载时 400m 探测会落空，
    /// 但玩家已经走到目标附近后，短距离探测更容易命中真实水面材质。
    /// </summary>
    public static bool IsUnderwaterNear(Vector3 pos, out string detail) => Probe(pos, 60f, out detail);

    private static bool Probe(Vector3 pos, float range, out string detail)
    {
        detail = "";
        try
        {
            var framework = Framework.Instance();
            if (framework == null || framework->BGCollisionModule == null)
            {
                detail = "no collision module";
                return false;
            }

            var origin = pos + Vector3.UnitY * range;
            var direction = -Vector3.UnitY;
            RaycastHit hit;
            var filter = new RaycastMaterialFilter { Mask = (uint)WaterMaterial, Value = (uint)WaterMaterial };
            if (!framework->BGCollisionModule->RaycastMaterialFilter(&hit, &origin, &direction, range, -1, (int*)&filter))
            {
                detail = $"no water hit from y={origin.Y:F1} down {range:F0}";
                return false;
            }
            detail = $"hit mat={hit.Material} at ({hit.Point.X:F1},{hit.Point.Y:F1},{hit.Point.Z:F1})";
            if ((hit.Material & (uint)WaterMaterial) != (uint)WaterMaterial)
                return false;
            return hit.Point.Y > pos.Y + 1.5f;
        }
        catch (Exception e)
        {
            detail = "raycast failed: " + e.Message;
            return false;
        }
    }
}
