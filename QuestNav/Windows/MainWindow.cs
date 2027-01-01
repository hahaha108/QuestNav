using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using QuestNav.Services;

namespace QuestNav.Windows;

public sealed class MainWindow : Window, IDisposable
{
    private readonly Plugin _plugin;

    public MainWindow(Plugin plugin)
        : base("任务指路 QuestNav###QuestNavMain")
    {
        _plugin = plugin;
        Flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(300, 0),
            MaximumSize = new Vector2(600, 400),
        };
    }

    public void Dispose() { }

    public override void Draw()
    {
        var quests = _plugin.Quests;
        var sel = _plugin.SelectedQuest;
        var nav = _plugin.Nav;
        var traveling = nav.State == NavState.Travelling;

        // ---- quest dropdown ----
        var preview = sel == null ? "（没有进行中的任务）" : (sel.IsMsq ? "[主线] " : "") + sel.Name;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.BeginCombo("##questSel", preview))
        {
            if (quests.Count == 0)
            {
                ImGui.Selectable("（没有进行中的任务）", false);
            }
            else
            {
                foreach (var q in quests)
                {
                    var label = (q.IsMsq ? "[主线] " : "") + q.Name;
                    if (!q.Target.HasValue) label += "   (不在本地图)";
                    var isSel = sel != null && sel.RowId == q.RowId;
                    if (ImGui.Selectable(label + $"##q{q.RowId}", isSel))
                    {
                        _plugin.SelectQuest(q);
                        sel = q;
                    }
                    if (isSel) ImGui.SetItemDefaultFocus();
                }
            }
            ImGui.EndCombo();
        }

        // ---- start/stop button ----
        // 阻塞原因由 Plugin 每 700ms 刷新到缓存里，这里不每帧重算（避免每帧 IPC 与全表扫描）。
        var block = nav.CachedBlockReason;
        if (traveling)
        {
            if (ImGui.Button("停止", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
            {
                nav.Stop("已手动停止");
            }
        }
        else
        {
            var disabled = block != null;
            ImGui.BeginDisabled(disabled);
            if (ImGui.Button($"出发（{HotkeyLabel()}）", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
            {
                _plugin.ToggleTravel();
            }
            ImGui.EndDisabled();
        }

        // ---- status line ----
        var status = traveling ? nav.Status : (block ?? "就绪");
        if (block != null && !traveling)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.75f, 0.2f, 1f));
            ImGui.TextWrapped(status);
            ImGui.PopStyleColor();
        }
        else
        {
            ImGui.TextWrapped($"状态：{nav.Status}");
        }

        // ---- cross-map paid teleport toggle ----
        var allowTp = _plugin.Config.AllowTeleport;
        if (ImGui.Checkbox("跨图时允许付费传送（消耗金币）", ref allowTp))
        {
            _plugin.Config.AllowTeleport = allowTp;
            _plugin.Config.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("允许 MappingTheRealm 在跨图路线中使用大水晶传送；关闭时只走不花钱的路线。");

        if (sel != null && sel.Target.HasValue && Plugin.ObjectTable.LocalPlayer != null)
        {
            var d = Vector3.Distance(Plugin.ObjectTable.LocalPlayer.Position, sel.Target.Value);
            ImGui.TextDisabled($"目标距离：{d:F0} 米");
        }
        else if (sel != null)
        {
            ImGui.TextDisabled("目标不在本地图：出发会先跨图前往目标所在区域");
        }
    }

    private string HotkeyLabel()
    {
        var cfg = _plugin.Config;
        var s = "";
        if (cfg.HotkeyCtrl) s += "Ctrl+";
        if (cfg.HotkeyAlt) s += "Alt+";
        if (cfg.HotkeyShift) s += "Shift+";
        s += KeyName(cfg.HotkeyVk);
        return s;
    }

    private static string KeyName(int vk) => vk switch
    {
        0x51 => "Q",
        0x57 => "W",
        0x45 => "E",
        0x52 => "R",
        0x46 => "F",
        0x5A => "Z",
        0x58 => "X",
        0x43 => "C",
        0x56 => "V",
        0x47 => "G",
        _ => $"VK{(vk):X2}",
    };
}
