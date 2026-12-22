using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SirenAtlas.Automation;
using SirenAtlas.Catalog;
using SirenAtlas.Ipc;
using SirenAtlas.Runtime;
using SirenAtlas.Ui;

namespace SirenAtlas;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/satlas";

    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly Configuration config;
    private readonly AtlasLogger logger;
    private readonly GameStateReader state;
    private readonly IpcBridge ipc;
    private readonly Orchestrator orchestrator;
    private readonly PackOpenerController packOpener;
    private readonly MainWindow mainWindow;
    private readonly PackTooltipHook packTooltip;
    private bool hooksRegistered;
    private bool needsInitialRefresh = true;
    private DateTime nextTickUtc = DateTime.MinValue;
    private DateTime nextPassiveRefreshUtc = DateTime.MinValue;

    public Plugin(
        IDalamudPluginInterface pi,
        ICommandManager commands,
        IFramework framework,
        IGameGui gui,
        IDataManager data,
        IClientState clientState,
        IObjectTable objects,
        ICondition condition,
        IFateTable fateTable,
        IAddonLifecycle addonLifecycle,
        IPluginLog log)
    {
        this.pi = pi;
        this.commands = commands;
        this.framework = framework;

        config = pi.GetPluginConfig() as Configuration ?? new Configuration();
        var pluginDir = pi.AssemblyLocation.DirectoryName ?? AppContext.BaseDirectory;
        logger = new AtlasLogger(pi.GetPluginConfigDirectory(), log);

        try
        {
            state = new GameStateReader(data, gui, clientState, objects, condition, log);
            var catalog = new AtlasCatalog(data, state, pluginDir, log);
            var aetherytes = new AetheryteResolver(data, state);
            ipc = new IpcBridge(pi, commands, log);
            var addons = new AddonHelper(gui, objects, logger);
            orchestrator = new Orchestrator(config, catalog, state, aetherytes, ipc, addons, fateTable, commands, logger);
            packOpener = new PackOpenerController(config, catalog, state, orchestrator, logger);
            packTooltip = new PackTooltipHook(addonLifecycle, gui, data, config, catalog, state, logger);
            mainWindow = new MainWindow(pi, config, catalog, state, ipc, orchestrator, packOpener, logger);

            commands.AddHandler(CommandName, new CommandInfo(OnCommand)
            {
                HelpMessage = "打开 Siren Atlas 幻卡编排器；/satlas start 启动巡航；/satlas mount 启动 1-312 坐骑成就专项巡航；/satlas unlock 一键解锁前置；/satlas openpacks 自动开卡包；/satlas stop 急停。",
            });

            pi.UiBuilder.Draw += mainWindow.Draw;
            pi.UiBuilder.OpenMainUi += Show;
            pi.UiBuilder.OpenConfigUi += Show;
            framework.Update += OnUpdate;
            hooksRegistered = true;

            logger.Info("Init", $"SirenAtlas 初始化完成，日志文件：{logger.LogFilePath}");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Show() => mainWindow.Visible = true;

    private void OnCommand(string command, string args)
    {
        var arg = args.Trim().ToLowerInvariant();
        switch (arg)
        {
            case "stop":
                packOpener.Stop("命令 /satlas stop 急停");
                orchestrator.Stop("命令 /satlas stop 急停");
                break;
            case "start":
                packOpener.Stop("启动主巡航");
                mainWindow.Visible = true;
                orchestrator.StartCampaign();
                break;
            case "mount":
            case "312":
                packOpener.Stop("启动 1-312 成就巡航");
                mainWindow.Visible = true;
                orchestrator.StartMountCampaign();
                break;
            case "unlock":
                packOpener.Stop("启动一键解锁");
                mainWindow.Visible = true;
                orchestrator.StartUnlockAllQuests();
                break;
            case "openpacks":
            case "packs":
                mainWindow.Visible = true;
                packOpener.Start();
                break;
            default:
                mainWindow.Visible = !mainWindow.Visible;
                if (mainWindow.Visible)
                    orchestrator.RefreshCatalogNow();
                break;
        }
    }

    private void OnUpdate(IFramework _)
    {
        if (needsInitialRefresh)
        {
            needsInitialRefresh = false;
            if (state.IsPlayerAvailable)
                orchestrator.RefreshCatalogNow();
        }

        var now = DateTime.UtcNow;
        if (now < nextTickUtc) return;
        nextTickUtc = now.AddMilliseconds(100);

        orchestrator.Tick();
        packOpener.Tick();

        if (mainWindow.Visible && !orchestrator.CampaignRunning && !packOpener.Running && now >= nextPassiveRefreshUtc)
        {
            nextPassiveRefreshUtc = now.AddSeconds(5);
            if (state.IsPlayerAvailable)
                orchestrator.RefreshCatalogNow();
        }
    }

    public void Dispose()
    {
        if (hooksRegistered)
        {
            hooksRegistered = false;
            framework.Update -= OnUpdate;
            pi.UiBuilder.Draw -= mainWindow.Draw;
            pi.UiBuilder.OpenMainUi -= Show;
            pi.UiBuilder.OpenConfigUi -= Show;
            commands.RemoveHandler(CommandName);
        }
        packOpener?.Stop("插件卸载");
        packTooltip?.Dispose();
        orchestrator?.Dispose();
        ipc?.Dispose();
        logger?.Dispose();
    }
}
