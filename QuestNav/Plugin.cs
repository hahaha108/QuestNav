using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Interface.Windowing;
using QuestNav.Services;
using QuestNav.Windows;

namespace QuestNav;

public sealed class Plugin : IDalamudPlugin
{
    public string Name => "QuestNav";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;

    private const string CommandName = "/qnav";

    public Configuration Config { get; }

    public NavService Nav { get; } = new();

    public List<QuestEntry> Quests { get; private set; } = [];

    public QuestEntry? SelectedQuest { get; private set; }

    private readonly WindowSystem _windowSystem = new("QuestNav");
    private readonly MainWindow _mainWindow;

    private int _frame;
    private DateTime _lastRefresh = DateTime.MinValue;
    private HashSet<uint>? _knownQuestRowIds;

    /// <summary>当前插件实例（供服务读取配置）。</summary>
    internal static Plugin Instance { get; private set; } = null!;

    public Plugin()
    {
        Instance = this;
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        _mainWindow = new MainWindow(this);
        _windowSystem.AddWindow(_mainWindow);
        _mainWindow.IsOpen = Config.ShowWindow;

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "QuestNav: /qnav 开关窗口；/qnav debug 输出调试信息到日志",
            ShowInHelp = true,
        });

        PluginInterface.UiBuilder.Draw += _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFrameworkUpdate;

        Log.Information("[QuestNav] loaded");
    }

    public void Dispose()
    {
        try { if (Nav.State == NavState.Travelling) Nav.Stop("插件重载/卸载，已停止", false); } catch { }
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        CommandManager.RemoveHandler(CommandName);
        _windowSystem.RemoveAllWindows();
        _mainWindow.Dispose();
    }

    private void ToggleMainUi() => _mainWindow.Toggle();

    private void OnCommand(string command, string args)
    {
        args = (args ?? "").Trim().ToLowerInvariant();
        if (args == "debug")
        {
            var dump = QuestService.DumpDebug();
            Log.Information(dump);
            ChatGui.Print("[QuestNav] debug dump 已写入日志 (/xllog)");
            return;
        }

        _mainWindow.Toggle();
    }

    public void SelectQuest(QuestEntry q)
    {
        SelectedQuest = q;
        if (Config.SelectedQuestRowId != q.RowId)
        {
            Config.SelectedQuestRowId = q.RowId;
            Config.Save();
        }
    }

    private void RefreshQuests()
    {
        var list = QuestService.GetActiveQuests();
        foreach (var q in list) QuestService.ResolveTarget(q);

        Quests = list;

        // 检测刚刚接取的新任务：与上一次刷新相比新增的任务 ID。
        // 首次刷新只建立基线，不自动切换，避免启动时覆盖上次选择。
        QuestEntry? newlyAccepted = null;
        if (_knownQuestRowIds != null)
        {
            foreach (var q in list)
            {
                if (!_knownQuestRowIds.Contains(q.RowId))
                {
                    newlyAccepted = q;
                    break;
                }
            }
        }
        _knownQuestRowIds = list.Select(x => x.RowId).ToHashSet();

        // restore selection；若有新接取的任务，自动选中它
        QuestEntry? sel = newlyAccepted;
        if (sel == null && Config.SelectedQuestRowId != 0)
            sel = list.FirstOrDefault(x => x.RowId == Config.SelectedQuestRowId);
        sel ??= list.FirstOrDefault(x => x.IsMsq) ?? list.FirstOrDefault();
        SelectedQuest = sel;
        if (sel != null && Config.SelectedQuestRowId != sel.RowId)
        {
            Config.SelectedQuestRowId = sel.RowId;
            Config.Save();
            if (newlyAccepted != null)
                Log.Information($"[QuestNav] auto-selected newly accepted quest: {newlyAccepted.Name} ({newlyAccepted.RowId})");
        }

        // 阻塞原因与跨图候选在这里算一次，UI 每帧只读缓存（避免每帧 IPC + 全表扫描）。
        Nav.RefreshBlockReason(sel);

        // 记住窗口开合状态（ShowWindow 配置项此前从未被使用）。
        // 用户用窗口右上角关闭时也会走到这里。
        if (Config.ShowWindow != _mainWindow.IsOpen)
        {
            Config.ShowWindow = _mainWindow.IsOpen;
            Config.Save();
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        _frame++;

        try
        {
            // 固定 700ms 轮询。注意不要写成“任务列表为空时每帧刷新”，那会在没有任务时白白占用每帧开销。
            if ((DateTime.UtcNow - _lastRefresh).TotalMilliseconds > 700)
            {
                _lastRefresh = DateTime.UtcNow;
                RefreshQuests();
            }

            Nav.Tick();

            if (NavService.HotkeyPressedEdge(Config) && NavService.IsForegroundGame())
            {
                ToggleTravel();
            }
        }
        catch (Exception e)
        {
            Log.Error(e, "[QuestNav] framework tick error");
        }
    }

    public void ToggleTravel()
    {
        if (Nav.State == NavState.Travelling)
        {
            Nav.Stop("已手动停止");
            return;
        }

        if (SelectedQuest == null)
        {
            ChatGui.Print("[QuestNav] 没有可用的任务目标");
            return;
        }

        var ok = Nav.Start(SelectedQuest);
        if (!ok)
        {
            ChatGui.Print($"[QuestNav] {Nav.Status}");
            Log.Information($"[QuestNav] cannot start: {Nav.Status}");
        }
    }
}
