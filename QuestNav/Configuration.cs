using Dalamud.Configuration;

namespace QuestNav;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool ShowWindow { get; set; } = true;

    // hotkey: modifiers + virtual key
    public bool HotkeyAlt { get; set; } = true;
    public bool HotkeyCtrl { get; set; } = false;
    public bool HotkeyShift { get; set; } = false;
    public int HotkeyVk { get; set; } = 0x51; // Q

    /// <summary>允许使用需要花费金币的大水晶传送（跨大区时可能用到）。默认关闭。</summary>
    public bool AllowTeleport { get; set; } = false;

    /// <summary>RowId (0x10000 | questWork.QuestId) of last selected quest, 0 = none.</summary>
    public uint SelectedQuestRowId { get; set; }

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
