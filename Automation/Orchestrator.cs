using System.Numerics;
using Dalamud.Plugin.Services;
using SirenAtlas.Catalog;
using SirenAtlas.Core;
using SirenAtlas.Ipc;
using SirenAtlas.Runtime;

namespace SirenAtlas.Automation;

public enum OrchestratorPhase
{
    Idle,
    SelectingTarget,
    UnlockingQuest,
    TravelingToZone,
    ExecutingRoute,
    QueuingBattlehall,
    ApproachingNpc,
    PreparingDeck,
    InteractingNpc,
    DuelingNpc,
    HandlingResult,
    RunningDuty,
    WatchingFate,
    FightingFate,
    RegisteringCards,
}

public sealed class Orchestrator : IDisposable
{
    private static readonly TimeSpan NavMeshBuildTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MountAttemptTimeout = TimeSpan.FromSeconds(8);

    private readonly Configuration config;
    private readonly AtlasCatalog catalog;
    private readonly GameStateReader state;
    private readonly AetheryteResolver aetherytes;
    private readonly IpcBridge ipc;
    private readonly AddonHelper addons;
    private readonly IFateTable fateTable;
    private readonly ICommandManager commands;
    private readonly AtlasLogger logger;
    private readonly DeckRecommendClient deckClient = new();

    public FuseTracker Fuses { get; } = new();
    public OrchestratorPhase Phase { get; private set; } = OrchestratorPhase.Idle;
    public ScheduledTarget? CurrentTarget { get; private set; }
    public bool CampaignRunning { get; private set; }
    public bool SingleTargetOnly { get; private set; }
    public bool UnlockAllOnly { get; private set; }
    public bool MountOnlyScope { get; private set; }
    public string StatusMessage { get; private set; } = "就绪";

    // Session metrics
    public int MatchesPlayedThisNpc { get; private set; }
    public int ConsecutiveLossesThisNpc { get; private set; }
    public int CardsRegisteredThisSession { get; private set; }
    public int QuestsCompletedThisSession { get; private set; }
    public int NpcsUnlockedThisSession { get; private set; }

    // Internal timers & state
    private DateTime phaseEnteredUtc = DateTime.UtcNow;
    private DateTime nextActionUtc = DateTime.MinValue;

    // Travel plan state (direct + city subzone aethernet)
    private TravelPlan? activeTravelPlan;
    private bool travelTeleportIssued;
    private bool travelAethernetIssued;
    private bool travelAethernetCompleted;
    private Vector3 travelAethernetStartPos = Vector3.Zero;
    private DateTime travelStepIssuedUtc = DateTime.MinValue;

    // Multi-area route state
    private MultiAreaRouteDef? activeRoute;
    private int routeStepIndex;
    private bool routeStepDispatched;
    private DateTime routeStepStartedUtc = DateTime.UtcNow;
    private bool routeNavMeshWasReady = true;
    private DateTime routeNavBuildStartedUtc = DateTime.UtcNow;
    private bool routeMountAttemptDone;
    private DateTime routeMountStartedUtc = DateTime.MinValue;
    private int routePathAttempts;

    // Approach NPC navmesh / mount / pathfind state
    private bool navMeshWasReady = true;
    private DateTime navBuildStartedUtc = DateTime.UtcNow;
    private DateTime navMoveStartedUtc = DateTime.UtcNow;
    private bool mountAttemptDone;
    private DateTime mountAttemptStartedUtc = DateTime.MinValue;
    private int approachPathAttempts;
    private Vector3 lastPathStartPlayerPos = Vector3.Zero;
    private Vector3 progressAnchorPos = Vector3.Zero;
    private Vector3 stuckSamplePos = Vector3.Zero;
    private DateTime stuckSampleUtc = DateTime.UtcNow;
    private DateTime pathfindStartedUtc = DateTime.MinValue;
    private int stuckRecoveryCount;
    private bool forceGroundApproach;
    private bool pendingGroundAfterLanding;
    private bool coverCheckedForApproach;
    private Vector3? stagedOutdoorLanding;
    private int activeLandingSector = -1;
    private readonly HashSet<int> blockedLandingSectors = [];
    private int sectorEscapeCount;
    private Vector3 wallBumpAnchorPos = Vector3.Zero;
    private DateTime wallBumpAnchorUtc = DateTime.UtcNow;

    // Duel & deck state
    private bool duelObservedActive;
    private DateTime boardDisappearedUtc = DateTime.MinValue;
    private bool resultProcessedForCurrentAddon;
    private string lastLoggedMenuSummary = "";
    private DateTime lastInteractProgressUtc = DateTime.UtcNow;
    private int interactAttemptsWithoutUi;
    private bool unlockQuestDispatched;
    private string pendingDeckCacheKey = "";
    private string appliedDeckCacheKey = "";
    private bool regionalRulesCheckedForTarget;
    private Task<DeckRecommendResult>? pendingDeckTask;
    private CancellationTokenSource? deckCts;

    // Combat state
    private uint activeFateId;
    private bool dutyRunIssued;
    private bool dutyObservedActive;
    private bool dutyObservedInDuty;
    private int dutyLoopsCompleted;
    private DateTime dutyRunIssuedUtc = DateTime.MinValue;

    public Orchestrator(
        Configuration config,
        AtlasCatalog catalog,
        GameStateReader state,
        AetheryteResolver aetherytes,
        IpcBridge ipc,
        AddonHelper addons,
        IFateTable fateTable,
        ICommandManager commands,
        AtlasLogger logger)
    {
        this.config = config;
        this.catalog = catalog;
        this.state = state;
        this.aetherytes = aetherytes;
        this.ipc = ipc;
        this.addons = addons;
        this.fateTable = fateTable;
        this.commands = commands;
        this.logger = logger;

        foreach (var k in config.ManualSkipKeys)
            Fuses.MarkSkipped(k, "用户手动跳过");
    }

    public void StartCampaign(bool mountOnlyScope = false)
    {
        if (!state.IsPlayerAvailable) { logger.Warn("Ctrl", "未登录角色，无法启动。"); return; }
        SyncManualSkips();
        CampaignRunning = true;
        SingleTargetOnly = false;
        UnlockAllOnly = false;
        MountOnlyScope = mountOnlyScope;
        CurrentTarget = null;
        EnterPhase(OrchestratorPhase.SelectingTarget, mountOnlyScope ? "启动 1-312 坐骑成就专项巡航" : "启动全自动采集巡航");
    }

    public void StartMountCampaign() => StartCampaign(mountOnlyScope: true);

    public void StartUnlockAllQuests(bool mountOnlyScope = false)
    {
        if (!state.IsPlayerAvailable) { logger.Warn("Ctrl", "未登录角色，无法启动。"); return; }
        if (!ipc.Questionable.IsAvailable)
        {
            StatusMessage = "Questionable 未加载，无法执行一键前置解锁";
            logger.Warn("Quest", StatusMessage);
            return;
        }
        SyncManualSkips();
        CampaignRunning = true;
        SingleTargetOnly = false;
        UnlockAllOnly = true;
        MountOnlyScope = mountOnlyScope;
        CurrentTarget = null;
        QuestsCompletedThisSession = 0;
        NpcsUnlockedThisSession = 0;
        EnterPhase(OrchestratorPhase.SelectingTarget, mountOnlyScope ? "启动一键解锁 1-312 坐骑成就缺卡 NPC 前置任务" : "启动一键自动解锁全部未解锁前置任务");
    }

    public void StartUnlockMountQuests() => StartUnlockAllQuests(mountOnlyScope: true);

    public void StartSingleNpc(NpcRecord npc, bool mountOnlyScope = false)
    {
        if (!state.IsPlayerAvailable) { logger.Warn("Ctrl", "未登录角色，无法启动。"); return; }
        Fuses.ClearSkip(TargetScheduler.NpcKey(npc.TriadRowId));
        CampaignRunning = true;
        SingleTargetOnly = true;
        UnlockAllOnly = false;
        MountOnlyScope = mountOnlyScope;
        BeginTarget(new ScheduledTarget(
            CollectionTrack.NpcDuel,
            TargetScheduler.NpcKey(npc.TriadRowId),
            npc.Name,
            npc.TerritoryTypeId,
            Npc: npc,
            NeedsQuestUnlock: !npc.IsUnlocked && config.EnableQuestionableUnlock && npc.IsQuestionableUnlockable,
            Reason: mountOnlyScope ? "1-312 成就单目标启动" : "单目标手动启动"));
    }

    public void StartSingleCombat(CombatTargetRecord target, bool mountOnlyScope = false)
    {
        if (!state.IsPlayerAvailable) { logger.Warn("Ctrl", "未登录角色，无法启动。"); return; }
        Fuses.ClearSkip(target.Key);
        CampaignRunning = true;
        SingleTargetOnly = true;
        UnlockAllOnly = false;
        MountOnlyScope = mountOnlyScope;
        var track = target.Tier == CombatAutomationTier.FateAuto ? CollectionTrack.CombatFate : CollectionTrack.CombatDuty;
        BeginTarget(new ScheduledTarget(track, target.Key, target.DisplayName, target.TerritoryTypeId, Combat: target, Reason: mountOnlyScope ? "1-312 成就单目标启动" : "单目标手动启动"));
    }

    public void StartNavigateToMountQuestNpc()
    {
        if (!state.IsPlayerAvailable) { logger.Warn("Ctrl", "未登录角色，无法启动。"); return; }
        var pos = catalog.MountQuestPosition;
        var questNpc = new NpcRecord(
            TriadRowId: 0,
            ENpcDataId: catalog.MountQuestIssuerEnpcId,
            Name: catalog.MountQuestNpcName,
            TerritoryTypeId: catalog.MountQuestTerritoryId,
            MapId: catalog.MountQuestMapId,
            PlaceName: catalog.MountQuestPlaceName,
            WorldX: pos.X,
            WorldY: pos.Y,
            WorldZ: pos.Z,
            HasWorldPosition: true,
            StartTimeRaw: 0,
            EndTimeRaw: 0,
            UsesRegionalRules: false,
            FixedRules: [],
            DeckCardIds: [],
            RequiredQuestIds: [],
            RequireAllQuests: false,
            Fee: 0,
            Rewards: [],
            AccessKind: NpcAccessKind.Direct,
            RouteId: null,
            IsUnlocked: true,
            IsQuestionableUnlockable: false,
            NextUnlockQuestId: 0,
            BeatenOnce: false);

        CampaignRunning = true;
        SingleTargetOnly = true;
        UnlockAllOnly = false;
        MountOnlyScope = false;
        BeginTarget(new ScheduledTarget(
            CollectionTrack.NpcShop,
            $"quest:{MountCollectionRules.MountQuestId}",
            $"{catalog.MountQuestNpcName}（{catalog.MountQuestName}）",
            catalog.MountQuestTerritoryId,
            Npc: questNpc,
            Reason: "前往领取 1-312 坐骑成就任务"));
    }

    public void StartNavigateToShopNpc(ShopCardRecord shop)
    {
        if (!state.IsPlayerAvailable) { logger.Warn("Ctrl", "未登录角色，无法启动。"); return; }
        if (!shop.HasWorldPosition || shop.TerritoryTypeId == 0)
        {
            StatusMessage = $"未找到兑换 NPC {shop.NpcName} 的地图坐标";
            logger.Warn("Nav", StatusMessage);
            return;
        }
        if (shop.AccessKind == NpcAccessKind.ManualZone && state.CurrentTerritoryId != shop.TerritoryTypeId)
        {
            StatusMessage = $"请先手动进入 {shop.PlaceName}，再点击前往 {shop.NpcName}";
            logger.Info("Nav", StatusMessage);
            return;
        }

        var vendorNpc = new NpcRecord(
            TriadRowId: 0,
            ENpcDataId: shop.ENpcDataId,
            Name: shop.NpcName,
            TerritoryTypeId: shop.TerritoryTypeId,
            MapId: shop.MapId,
            PlaceName: shop.PlaceName,
            WorldX: shop.WorldX,
            WorldY: shop.WorldY,
            WorldZ: shop.WorldZ,
            HasWorldPosition: shop.HasWorldPosition,
            StartTimeRaw: 0,
            EndTimeRaw: 0,
            UsesRegionalRules: false,
            FixedRules: [],
            DeckCardIds: [],
            RequiredQuestIds: [],
            RequireAllQuests: false,
            Fee: 0,
            Rewards: [],
            AccessKind: shop.AccessKind,
            RouteId: shop.RouteId,
            IsUnlocked: true,
            IsQuestionableUnlockable: false,
            NextUnlockQuestId: 0,
            BeatenOnce: false);

        CampaignRunning = true;
        SingleTargetOnly = true;
        UnlockAllOnly = false;
        MountOnlyScope = false;
        BeginTarget(new ScheduledTarget(
            CollectionTrack.NpcShop,
            shop.Key,
            $"{shop.NpcName} ({shop.CardName})",
            shop.TerritoryTypeId,
            Npc: vendorNpc,
            Reason: "前往兑换 NPC"));
    }

    public void Stop(string reason = "用户停止")
    {
        CancelDeckTask();
        CampaignRunning = false;
        SingleTargetOnly = false;
        UnlockAllOnly = false;
        MountOnlyScope = false;
        CurrentTarget = null;
        ResetTravelAndRouteState();
        duelObservedActive = false;
        ResetDutyRunState();
        activeFateId = 0;
        ipc.EmergencyStopAll();
        EnterPhase(OrchestratorPhase.Idle, reason);
    }

    public void RefreshCatalogNow()
    {
        catalog.Refresh(
            tid => ipc.AutoDuty.ContentHasPath(tid),
            qid => ipc.Questionable.IsQuestReadyAndSupported(qid),
            qid => ipc.Questionable.IsQuestUnobtainable(qid),
            qid => ipc.Questionable.HasQuestPath(qid),
            qid => ipc.Questionable.GetLockedReason(qid));
    }

    public async Task<string> TestRecommendEngineAsync()
    {
        try
        {
            var url = ResolveServiceUrl();
            var owned = catalog.GetOwnedCardIds();
            if (owned.Length < 5) return $"当前已收集卡牌不足 5 张 ({owned.Length})，无法测试配牌。";
            var sampleNpc = catalog.Npcs.FirstOrDefault(n => n.DeckCardIds.Length >= 5);
            if (sampleNpc == null) return "未找到可用示例 NPC。";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var res = await deckClient.RecommendAsync(url, owned, sampleNpc.DeckCardIds, sampleNpc.FixedRules,
                "__diag__|" + Guid.NewGuid(), cts.Token);
            var msg = $"连接成功 ({url})：对 {sampleNpc.Name} 推荐 [{string.Join(", ", res.CardIds)}]，评分 {res.Score:F1}";
            logger.Info("Deck", msg);
            return msg;
        }
        catch (Exception ex)
        {
            logger.Warn("Deck", $"TTC_Siren 配牌测试失败：{ex.Message}");
            return "连接失败：" + ex.Message;
        }
    }

    public void Tick()
    {
        if (!CampaignRunning || Phase == OrchestratorPhase.Idle)
            return;

        if (!state.IsLoggedIn)
        {
            Stop("角色离线，自动停止");
            return;
        }

        // During zone loading screens (BetweenAreas), LocalPlayer temporarily becomes null while still logged in.
        if (!state.IsPlayerAvailable)
        {
            Throttle(400);
            return;
        }

        if (DateTime.UtcNow < nextActionUtc)
            return;

        try
        {
            switch (Phase)
            {
                case OrchestratorPhase.SelectingTarget: TickSelectTarget(); break;
                case OrchestratorPhase.UnlockingQuest: TickUnlockQuest(); break;
                case OrchestratorPhase.TravelingToZone: TickTravelToZone(); break;
                case OrchestratorPhase.ExecutingRoute: TickExecuteRoute(); break;
                case OrchestratorPhase.QueuingBattlehall: TickQueueBattlehall(); break;
                case OrchestratorPhase.ApproachingNpc: TickApproachNpc(); break;
                case OrchestratorPhase.PreparingDeck: TickPrepareDeck(); break;
                case OrchestratorPhase.InteractingNpc: TickInteractNpc(); break;
                case OrchestratorPhase.DuelingNpc: TickDuelNpc(); break;
                case OrchestratorPhase.HandlingResult: TickHandleResult(); break;
                case OrchestratorPhase.RunningDuty: TickRunningDuty(); break;
                case OrchestratorPhase.WatchingFate: TickWatchingFate(); break;
                case OrchestratorPhase.FightingFate: TickFightingFate(); break;
                case OrchestratorPhase.RegisteringCards: TickRegisterCards(); break;
            }
        }
        catch (Exception ex)
        {
            logger.Error("FSM", $"状态 {Phase} 执行异常", ex);
            Stop($"运行异常已急停：{ex.Message}");
        }
    }

    private SchedulerOptions BuildActiveSchedulerOptions()
    {
        var opts = config.ToSchedulerOptions(state.PlayerLevel);
        if (MountOnlyScope)
            opts.TargetCardIds = catalog.MountCardIds;
        return opts;
    }

    private bool AreTargetRewardsAccountedFor(NpcRewardCard[] rewards)
    {
        if (!MountOnlyScope)
            return rewards.All(r => r.IsOwned || r.InInventory);
        var scoped = rewards.Where(r => catalog.MountCardIds.Contains(r.CardId)).ToArray();
        return scoped.Length > 0
            ? scoped.All(r => r.IsOwned || r.InInventory)
            : rewards.All(r => r.IsOwned || r.InInventory);
    }

    private int CountActiveMissingRewards(NpcRewardCard[] rewards) =>
        TargetScheduler.CountTargetMissingCards(rewards, MountOnlyScope ? catalog.MountCardIds : null);

    private void TickSelectTarget()
    {
        if (UnlockAllOnly)
        {
            RefreshCatalogNow();
            var nextUnlock = TargetScheduler.SelectNextUnlockOnly(
                catalog.Npcs,
                state.CurrentTerritoryId,
                EorzeaTime.GetCurrentMinutesOfDay(DateTime.UtcNow),
                BuildActiveSchedulerOptions(),
                Fuses);

            if (nextUnlock == null)
            {
                var scopePrefix = MountOnlyScope ? "1-312 成就" : "";
                Stop($"{scopePrefix}一键前置解锁完成（共完成 {QuestsCompletedThisSession} 个任务，解锁 {NpcsUnlockedThisSession} 位 NPC）");
                return;
            }

            BeginTarget(nextUnlock);
            return;
        }

        if (config.AutoRegisterDroppedCards && catalog.FindUnregisteredInventoryCard() != null && !state.IsBoundByDuty)
        {
            EnterPhase(OrchestratorPhase.RegisteringCards, "先登记背包中未注册幻卡");
            return;
        }

        if (state.GetFreeInventorySlots() < config.MinFreeInventorySlots)
        {
            Stop($"背包剩余空位不足 ({state.GetFreeInventorySlots()}/{config.MinFreeInventorySlots})，已暂停");
            return;
        }

        RefreshCatalogNow();
        var activeFates = fateTable.Select(f => (uint)f.FateId).ToHashSet();
        var next = TargetScheduler.SelectNext(
            catalog.Npcs,
            catalog.CombatTargets,
            state.CurrentTerritoryId,
            EorzeaTime.GetCurrentMinutesOfDay(DateTime.UtcNow),
            BuildActiveSchedulerOptions(),
            Fuses,
            activeFates);

        if (next == null)
        {
            Stop(MountOnlyScope
                ? "1-312 坐骑成就范围内没有更多可自动执行的目标，采集结束"
                : "当前筛选范围内没有更多可自动执行的目标，采集结束");
            return;
        }

        BeginTarget(next);
    }

    private void BeginTarget(ScheduledTarget target)
    {
        CancelDeckTask();
        appliedDeckCacheKey = "";
        regionalRulesCheckedForTarget = false;
        CurrentTarget = target;
        MatchesPlayedThisNpc = 0;
        ConsecutiveLossesThisNpc = 0;
        duelObservedActive = false;
        resultProcessedForCurrentAddon = false;
        lastLoggedMenuSummary = "";
        lastInteractProgressUtc = DateTime.UtcNow;
        interactAttemptsWithoutUi = 0;
        unlockQuestDispatched = false;
        ResetDutyRunState();
        activeFateId = 0;
        ResetTravelAndRouteState();

        logger.Info("Target", $"选中目标：{target.DisplayName} [{target.TargetKey}] Territory={target.TerritoryTypeId} (当前 Territory={state.CurrentTerritoryId}) | {target.Reason}");

        if (target.Track is CollectionTrack.NpcDuel or CollectionTrack.NpcShop && target.Npc is { } npc)
        {
            if (target.Track == CollectionTrack.NpcDuel)
            {
                if (state.GetMgp() < Math.Max(config.MinMgpThreshold, npc.Fee))
                {
                    Stop($"MGP 低于保护阈值 ({state.GetMgp()})，已暂停");
                    return;
                }

                if (target.NeedsQuestUnlock && npc.NextUnlockQuestId != 0)
                {
                    EnterPhase(OrchestratorPhase.UnlockingQuest, $"准备通过 Questionable 解锁任务 #{npc.NextUnlockQuestId}");
                    return;
                }

                if (npc.AccessKind == NpcAccessKind.Battlehall && state.CurrentTerritoryId != npc.TerritoryTypeId)
                {
                    EnterPhase(OrchestratorPhase.QueuingBattlehall, "准备进入幻卡对局室");
                    return;
                }
            }

            if (IsInTargetTerritory(state.CurrentTerritoryId, npc))
            {
                // Even if already in a mount-forbidden city (e.g. Solution Nine / Old Sharlayan / Ul'dah),
                // take a nearby City Aethernet Shard when it saves >= 60m or crosses disconnected plazas.
                if (npc.HasWorldPosition && ipc.Lifestream.IsAvailable)
                {
                    var destPos = npc.GetWorldPositionForTerritory(state.CurrentTerritoryId);
                    if (aetherytes.FindCloserCityShardPlan(state.CurrentTerritoryId, state.PlayerPosition, destPos, 60f) is { } shardPlan)
                    {
                        activeTravelPlan = shardPlan;
                        logger.Info("Travel", $"同城以太网加速：{npc.Name} 附近都市传送网 {shardPlan.AethernetShardName} (#{shardPlan.AethernetShardId}) 更近，先切网传送");
                        EnterPhase(OrchestratorPhase.TravelingToZone, $"通过都市传送网前往 {shardPlan.AethernetShardName}");
                        return;
                    }
                }
                EnterApproachNpc(npc);
                return;
            }

            if (npc.AccessKind == NpcAccessKind.MultiAreaRoute)
            {
                activeRoute = catalog.Routes.FindRouteById(npc.RouteId);
                if (activeRoute != null)
                {
                    if (activeRoute.DirectAetheryteId != 0 && aetherytes.IsAetheryteUnlocked(activeRoute.DirectAetheryteId))
                    {
                        activeTravelPlan = aetherytes.BuildDirectTeleportPlan(activeRoute.DirectAetheryteId);
                        logger.Info("Route", $"{activeRoute.Name} 直达水晶 #{activeRoute.DirectAetheryteId} ({activeTravelPlan.TeleportName}, Terr={activeTravelPlan.TeleportTerritoryId}) 已解锁，改为直接传送");
                        EnterPhase(OrchestratorPhase.TravelingToZone, $"直飞已解锁水晶前往 {npc.PlaceName}");
                    }
                    else
                    {
                        InitRouteExecution(activeRoute);
                        EnterPhase(OrchestratorPhase.ExecutingRoute, $"执行多段路由：{activeRoute.Name} (共 {activeRoute.Steps.Count} 步)");
                    }
                    return;
                }
            }

            EnterPhase(OrchestratorPhase.TravelingToZone, $"规划前往 {npc.PlaceName} (#{npc.TerritoryTypeId})");
            return;
        }

        if (target.Track == CollectionTrack.CombatDuty && target.Combat is { } duty)
        {
            if (!ipc.AutoDuty.IsAvailable)
            {
                FuseAndAdvance(target.TargetKey, "AutoDuty 未加载");
                return;
            }
            if (!ipc.AutoDuty.ContentHasPath(duty.TerritoryTypeId))
            {
                FuseAndAdvance(target.TargetKey, "AutoDuty 无此副本路径");
                return;
            }
            var dutyPlan = DutyModeSelector.Resolve(duty, config.DutySupportMinLevel, config.PreferTrustOverSupport);
            if (!dutyPlan.CanAutoRun)
            {
                FuseAndAdvance(target.TargetKey, dutyPlan.Reason);
                return;
            }
            EnterPhase(OrchestratorPhase.RunningDuty, $"准备由 AutoDuty [{dutyPlan.DisplayLabel}] 运行 {duty.DisplayName}");
            return;
        }

        if (target.Track == CollectionTrack.CombatFate && target.Combat is { } fateTarget)
        {
            if (state.CurrentTerritoryId != fateTarget.TerritoryTypeId)
                EnterPhase(OrchestratorPhase.TravelingToZone, $"前往 FATE 地图 {fateTarget.ZoneName}");
            else
                EnterPhase(OrchestratorPhase.WatchingFate, $"蹲守目标 FATE：{fateTarget.DisplayName}");
        }
    }

    private void TickUnlockQuest()
    {
        if (CurrentTarget?.Npc is not { } npc || npc.NextUnlockQuestId == 0) { AdvanceOrFinish(); return; }

        if (state.IsQuestComplete(npc.NextUnlockQuestId))
        {
            ipc.DialogCompat.SetTextAdvanceExternal(false);
            unlockQuestDispatched = false;
            QuestsCompletedThisSession++;
            logger.Info("Quest", $"前置任务 #{npc.NextUnlockQuestId} ({catalog.GetQuestName(npc.NextUnlockQuestId)}) 已完成，刷新 NPC 解锁状态");
            RefreshCatalogNow();
            if (catalog.FindNpc(npc.TriadRowId) is { } updated)
            {
                if (updated.IsUnlocked)
                {
                    NpcsUnlockedThisSession++;
                    if (UnlockAllOnly)
                    {
                        logger.Info("Quest", $"{updated.Name} 已完全解锁（累计解锁 {NpcsUnlockedThisSession} 位 NPC），继续解锁下一位前置任务");
                        AdvanceOrFinish();
                        return;
                    }
                    logger.Info("Quest", $"{updated.Name} 已完全解锁，转入对战流程！");
                    BeginTarget(CurrentTarget with { Npc = updated, NeedsQuestUnlock = false });
                    return;
                }
                if (updated.IsQuestionableUnlockable && updated.NextUnlockQuestId != 0 && updated.NextUnlockQuestId != npc.NextUnlockQuestId)
                {
                    logger.Info("Quest", $"{updated.Name} 仍有下一环前置任务 #{updated.NextUnlockQuestId} ({catalog.GetQuestName(updated.NextUnlockQuestId)})，继续由 Questionable 自动推进");
                    BeginTarget(CurrentTarget with
                    {
                        Npc = updated,
                        NeedsQuestUnlock = true,
                        Reason = $"前置任务链：#{updated.NextUnlockQuestId}",
                    });
                    return;
                }
            }
            FuseAndAdvance(CurrentTarget.TargetKey, $"前置任务完成，但 {npc.Name} 仍需手动解锁剩余前置");
            return;
        }

        if (PhaseElapsed > TimeSpan.FromMinutes(config.UnlockQuestTimeoutMinutes))
        {
            ipc.Questionable.Stop();
            ipc.DialogCompat.SetTextAdvanceExternal(false);
            FuseAndAdvance(CurrentTarget.TargetKey, $"前置任务 #{npc.NextUnlockQuestId} 超时未完成");
            return;
        }

        if (!ipc.Questionable.IsAvailable) { FuseAndAdvance(CurrentTarget.TargetKey, "Questionable 未加载"); return; }

        if (ipc.Questionable.IsWaitingOnPlayer())
        {
            var reason = ipc.Questionable.GetStopReason();
            ipc.DialogCompat.SetTextAdvanceExternal(false);
            FuseAndAdvance(CurrentTarget.TargetKey, $"Questionable 需要人工处理：{(string.IsNullOrEmpty(reason) ? "等待玩家操作" : reason)}");
            return;
        }

        if (ipc.Questionable.IsRunning())
        {
            // Never sit idle waiting for a stale previous quest if we haven't dispatched the current quest yet!
            if (!unlockQuestDispatched)
            {
                if (ipc.Questionable.IsCurrentQuest(npc.NextUnlockQuestId))
                {
                    unlockQuestDispatched = true;
                }
                else
                {
                    logger.Warn("Quest", $"Questionable 仍在执行旧任务 ({ipc.Questionable.GetCurrentQuestId() ?? "?"})，先停止再派发 #{npc.NextUnlockQuestId}");
                    ipc.Questionable.Stop();
                    Throttle(1000);
                    return;
                }
            }
            StatusMessage = $"Questionable 正在执行解锁任务：{catalog.GetQuestName(npc.NextUnlockQuestId)} (#{npc.NextUnlockQuestId})";
            Throttle(1000);
            return;
        }

        if (unlockQuestDispatched && PhaseElapsed > TimeSpan.FromSeconds(8))
        {
            var stopReason = ipc.Questionable.GetStopReason();
            ipc.DialogCompat.SetTextAdvanceExternal(false);
            FuseAndAdvance(CurrentTarget.TargetKey, $"Questionable 已停止且任务 #{npc.NextUnlockQuestId} 未完成{(string.IsNullOrEmpty(stopReason) ? "" : $" ({stopReason})")}");
            return;
        }

        if (!unlockQuestDispatched)
        {
            // Release all dialog pause locks before handing control to Questionable + TextAdvance.
            ipc.DialogCompat.ReleaseAll();
        }

        if (config.UseTextAdvanceForUnlockQuests)
            ipc.DialogCompat.SetTextAdvanceExternal(true);

        if (!ipc.Questionable.StartQuest(npc.NextUnlockQuestId))
        {
            ipc.DialogCompat.SetTextAdvanceExternal(false);
            var lockedReason = ipc.Questionable.GetLockedReason(npc.NextUnlockQuestId);
            FuseAndAdvance(CurrentTarget.TargetKey, $"Questionable 无法启动任务 #{npc.NextUnlockQuestId} ({catalog.GetQuestName(npc.NextUnlockQuestId)}){(string.IsNullOrEmpty(lockedReason) ? "" : $": {lockedReason}")}");
            return;
        }

        unlockQuestDispatched = true;
        logger.Info("Quest", $"已派发 Questionable 解锁任务：{catalog.GetQuestName(npc.NextUnlockQuestId)} (#{npc.NextUnlockQuestId})");
        Throttle(2000);
    }

    private bool IsInTargetTerritory(uint currentTid, NpcRecord npc)
    {
        if (currentTid == 0) return false;
        if (npc.MatchesTerritory(currentTid)) return true;
        if (npc.AccessKind == NpcAccessKind.MultiAreaRoute
            && catalog.Routes.FindRouteById(npc.RouteId) is { } route
            && route.ArrivalTerritoryIds.Contains(currentTid))
        {
            return true;
        }
        return false;
    }

    private void TickTravelToZone()
    {
        if (CurrentTarget == null) { AdvanceOrFinish(); return; }
        if (state.IsTransitioningOrBusy || ipc.Lifestream.IsBusy()) { Throttle(400); return; }

        var targetTid = CurrentTarget.TerritoryTypeId;
        var arrived = CurrentTarget.Npc is { } targetNpc
            ? IsInTargetTerritory(state.CurrentTerritoryId, targetNpc)
            : state.CurrentTerritoryId == targetTid;

        // If we arrived in a mount-forbidden city and the plan includes a closer City Aethernet Shard,
        // complete that shard hop via Lifestream before switching to walking navigation.
        if (arrived && activeTravelPlan is { HasAethernet: true } sameZonePlan && !travelAethernetCompleted)
        {
            var destPos = CurrentTarget.Npc is { HasWorldPosition: true } np
                ? np.GetWorldPositionForTerritory(state.CurrentTerritoryId)
                : Vector3.Zero;
            var curDist2 = destPos != Vector3.Zero
                ? Vector2.Distance(new Vector2(state.PlayerPosition.X, state.PlayerPosition.Z), new Vector2(destPos.X, destPos.Z))
                : 0f;
            var shardDist2 = sameZonePlan.AethernetShardPos is { } sp && destPos != Vector3.Zero
                ? Vector2.Distance(new Vector2(sp.X, sp.Z), new Vector2(destPos.X, destPos.Z))
                : float.MaxValue;

            if (!travelAethernetIssued && curDist2 > shardDist2 + 45f && ipc.Lifestream.IsAvailable)
            {
                travelAethernetIssued = true;
                travelAethernetStartPos = state.PlayerPosition;
                travelStepIssuedUtc = DateTime.UtcNow;
                var ok = ipc.Lifestream.ExecuteCommand(sameZonePlan.AethernetShardName);
                logger.Info("Travel", $"同城以太网传送：Lifestream.ExecuteCommand(\"{sameZonePlan.AethernetShardName}\") [shard #{sameZonePlan.AethernetShardId}, 当前距目标 {curDist2:F0}m -> 碎片 {shardDist2:F0}m] => {ok}");
                StatusMessage = $"通过都市传送网前往 {sameZonePlan.AethernetShardName}";
                Throttle(2500);
                return;
            }

            if (travelAethernetIssued)
            {
                var moved = Vector3.Distance(state.PlayerPosition, travelAethernetStartPos);
                if (moved >= 20f || DateTime.UtcNow - travelStepIssuedUtc > TimeSpan.FromSeconds(6))
                {
                    logger.Info("Travel", $"同城以太网阶段结束 ({sameZonePlan.AethernetShardName}, 位移 {moved:F1}m)");
                    travelAethernetCompleted = true;
                }
                else
                {
                    Throttle(500);
                    return;
                }
            }
            else
            {
                travelAethernetCompleted = true;
            }
        }

        if (arrived)
        {
            logger.Info("Travel", $"已抵达目标区域 #{state.CurrentTerritoryId}");
            if (CurrentTarget.Track == CollectionTrack.CombatFate)
                EnterPhase(OrchestratorPhase.WatchingFate, $"已到达 {CurrentTarget.Combat?.ZoneName}，开始监听目标 FATE");
            else if (CurrentTarget.Npc is { } npc)
                EnterApproachNpc(npc);
            else
                AdvanceOrFinish();
            return;
        }

        if (PhaseElapsed > TimeSpan.FromSeconds(config.NavigationTimeoutSeconds))
        {
            FuseAndAdvance(CurrentTarget.TargetKey, $"跨图传送至 #{targetTid} 超时");
            return;
        }

        if (!ipc.Lifestream.IsAvailable)
        {
            Stop("Lifestream 未加载，无法自动传送");
            return;
        }

        if (activeTravelPlan == null)
        {
            if (CurrentTarget.Npc is { AccessKind: NpcAccessKind.MultiAreaRoute } routeNpc
                && catalog.Routes.FindRouteById(routeNpc.RouteId) is { DirectAetheryteId: > 0 } directRoute
                && aetherytes.IsAetheryteUnlocked(directRoute.DirectAetheryteId))
            {
                activeTravelPlan = aetherytes.BuildDirectTeleportPlan(directRoute.DirectAetheryteId);
            }
            else
            {
                var destPos = CurrentTarget.Npc is { HasWorldPosition: true } n
                    ? new Vector3(n.WorldX, n.WorldY, n.WorldZ)
                    : Vector3.Zero;
                activeTravelPlan = aetherytes.PlanTravel(targetTid, destPos);
            }
            logger.Info("Travel", $"行程规划 (#{targetTid}): Teleport={activeTravelPlan.TeleportName}(#{activeTravelPlan.TeleportAetheryteId}, Terr={activeTravelPlan.TeleportTerritoryId}), Aethernet={activeTravelPlan.AethernetShardName}(#{activeTravelPlan.AethernetShardId})");

            if (!activeTravelPlan.IsValid)
            {
                FuseAndAdvance(CurrentTarget.TargetKey, $"未找到区域 #{targetTid} 的已解锁水晶或以太之光网路线");
                return;
            }
        }

        var plan = activeTravelPlan;

        // Step A: Need to reach the main/hub territory via Teleport first
        if (plan.HasTeleport && state.CurrentTerritoryId != plan.TeleportTerritoryId)
        {
            if (!travelTeleportIssued || DateTime.UtcNow - travelStepIssuedUtc > TimeSpan.FromSeconds(10))
            {
                travelTeleportIssued = true;
                travelAethernetIssued = false;
                travelStepIssuedUtc = DateTime.UtcNow;
                var ok = ipc.Lifestream.Teleport(plan.TeleportAetheryteId);
                logger.Info("Travel", $"调用 Lifestream.Teleport(#{plan.TeleportAetheryteId} {plan.TeleportName}) => {ok}");
                StatusMessage = $"通过 Lifestream 传送至 {plan.TeleportName}";
                Throttle(3000);
                return;
            }
            Throttle(500);
            return;
        }

        // Step B: Already in hub territory, need Aethernet shard to enter target sub-zone (e.g. Upper Decks / Old Gridania / Steps of Thal / Pillars / Hinterlands)
        if (plan.HasAethernet && state.CurrentTerritoryId != targetTid)
        {
            if (!travelAethernetIssued || DateTime.UtcNow - travelStepIssuedUtc > TimeSpan.FromSeconds(15))
            {
                travelAethernetIssued = true;
                travelStepIssuedUtc = DateTime.UtcNow;
                var ok = ipc.Lifestream.ExecuteCommand(plan.AethernetShardName);
                logger.Info("Travel", $"调用 Lifestream.ExecuteCommand(\"{plan.AethernetShardName}\") [shard #{plan.AethernetShardId}] => {ok}");
                StatusMessage = $"通过城市以太之光网前往 {plan.AethernetShardName}";
                Throttle(2500);
                return;
            }
            Throttle(500);
            return;
        }

        FuseAndAdvance(CurrentTarget.TargetKey, $"已到达中转区域 #{state.CurrentTerritoryId}，但无法进一步进入 #{targetTid}");
    }

    private void InitRouteExecution(MultiAreaRouteDef route)
    {
        activeRoute = route;
        routeStepIndex = 0;
        routeStepDispatched = false;
        routeStepStartedUtc = DateTime.UtcNow;
        routeNavMeshWasReady = true;
        routeNavBuildStartedUtc = DateTime.UtcNow;
        routeMountAttemptDone = false;
        routeMountStartedUtc = DateTime.MinValue;
        routePathAttempts = 0;

        // Smart skip: if player is already inside an intermediate step's territory (e.g. already in The Pillars 419 for Fortemps Manor),
        // jump directly to the MoveTo step for that territory!
        for (var i = route.Steps.Count - 1; i >= 0; i--)
        {
            var s = route.Steps[i];
            if (s.Kind == "MoveTo" && s.TerritoryTypeId == state.CurrentTerritoryId)
            {
                routeStepIndex = i;
                logger.Info("Route", $"玩家已位于中转区域 #{state.CurrentTerritoryId}，直接从路由第 {i + 1} 步 ({s.Kind}) 开始");
                break;
            }
        }
    }

    private void AdvanceRouteStep(string note)
    {
        logger.Info("Route", $"路由 {activeRoute?.Name} 步骤 {routeStepIndex + 1} 完成：{note}");
        routeStepIndex++;
        routeStepDispatched = false;
        routeStepStartedUtc = DateTime.UtcNow;
        routeNavMeshWasReady = true;
        routeNavBuildStartedUtc = DateTime.UtcNow;
        routeMountAttemptDone = false;
        routeMountStartedUtc = DateTime.MinValue;
        routePathAttempts = 0;
    }

    private void TickExecuteRoute()
    {
        if (CurrentTarget?.Npc is not { } npc || activeRoute == null) { AdvanceOrFinish(); return; }

        if (activeRoute.ArrivalTerritoryIds.Contains(state.CurrentTerritoryId) || state.CurrentTerritoryId == npc.TerritoryTypeId)
        {
            ipc.Vnavmesh.StopPath();
            logger.Info("Route", $"多段路由 {activeRoute.Name} 已抵达目标区域 #{state.CurrentTerritoryId}");
            EnterApproachNpc(npc);
            return;
        }

        if (state.IsTransitioningOrBusy || ipc.Lifestream.IsBusy()) { Throttle(400); return; }

        // Handle gatekeeper / pilot / ferryman dialogues automatically during route transitions
        if (addons.IsTalkVisible) { addons.TryAdvanceTalk(); Throttle(250); return; }
        if (addons.IsSelectYesnoVisible)
        {
            logger.Info("Route", "自动确认路由传送对话框 (SelectYesno=Yes)");
            addons.TryConfirmSelectYesno(true);
            Throttle(450);
            return;
        }
        if (addons.IsSelectStringVisible)
        {
            if (addons.TrySelectRouteMenuEntry(out var picked))
                logger.Info("Route", $"自动选择路由菜单项：{picked}");
            Throttle(450);
            return;
        }

        if (routeStepIndex >= activeRoute.Steps.Count)
        {
            FuseAndAdvance(CurrentTarget.TargetKey, $"多段路由 {activeRoute.Name} 所有步骤已执行但未进入目标区域 #{npc.TerritoryTypeId}");
            return;
        }

        var step = activeRoute.Steps[routeStepIndex];
        var stepElapsed = DateTime.UtcNow - routeStepStartedUtc;

        switch (step.Kind)
        {
            case "Teleport":
                if (state.CurrentTerritoryId == step.TerritoryTypeId)
                {
                    AdvanceRouteStep($"已在区域 #{step.TerritoryTypeId}");
                    return;
                }
                if (stepElapsed > TimeSpan.FromSeconds(45))
                {
                    FuseAndAdvance(CurrentTarget.TargetKey, $"路由 {activeRoute.Name} 传送水晶 #{step.AetheryteId} 超时");
                    return;
                }
                if (!routeStepDispatched || stepElapsed > TimeSpan.FromSeconds(12))
                {
                    routeStepDispatched = true;
                    var aName = aetherytes.GetAetheryteName(step.AetheryteId);
                    var ok = ipc.Lifestream.Teleport(step.AetheryteId);
                    logger.Info("Route", $"[{activeRoute.Name}] Step {routeStepIndex + 1} Teleport #{step.AetheryteId} ({aName}) => {ok}");
                    StatusMessage = $"路由 {activeRoute.Name}：传送至 {aName}";
                    Throttle(3000);
                }
                else
                {
                    Throttle(500);
                }
                break;

            case "Aethernet":
            case "LifestreamCommand":
            {
                var shardId = step.AethernetShardId != 0 ? step.AethernetShardId : step.FallbackAethernetShardId;
                var shardName = shardId != 0 ? aetherytes.GetAethernetShardName(shardId) : (step.Command ?? "");
                if (string.IsNullOrWhiteSpace(shardName)) shardName = step.Command ?? "";

                // If non-optional and we are already in the expected territory (different from previous hub), step is satisfied.
                if (routeStepDispatched && !ipc.Lifestream.IsBusy())
                {
                    var arrivedExpected = step.ExpectedTerritoryIds.Count == 0 || step.ExpectedTerritoryIds.Contains(state.CurrentTerritoryId);
                    if (arrivedExpected && stepElapsed > TimeSpan.FromSeconds(2.5))
                    {
                        AdvanceRouteStep($"以太网传送完成 ({shardName}, 当前区域 #{state.CurrentTerritoryId})");
                        return;
                    }
                }

                if (stepElapsed > TimeSpan.FromSeconds(30))
                {
                    if (step.Optional)
                    {
                        logger.Warn("Route", $"[{activeRoute.Name}] 可选以太网步骤 ({shardName}) 超时，改由步行继续");
                        AdvanceRouteStep("可选以太网跳过");
                    }
                    else
                    {
                        FuseAndAdvance(CurrentTarget.TargetKey, $"路由 {activeRoute.Name} 以太网传送 ({shardName}) 超时");
                    }
                    return;
                }

                if (string.IsNullOrWhiteSpace(shardName))
                {
                    if (step.Optional) { AdvanceRouteStep("未解析到可选小水晶名，改步行"); return; }
                    FuseAndAdvance(CurrentTarget.TargetKey, $"路由 {activeRoute.Name} 无法解析小水晶 #{shardId} 的客户端本地化名称");
                    return;
                }

                if (!routeStepDispatched)
                {
                    routeStepDispatched = true;
                    var ok = ipc.Lifestream.ExecuteCommand(shardName);
                    logger.Info("Route", $"[{activeRoute.Name}] Step {routeStepIndex + 1} Aethernet \"{shardName}\" (shard=#{shardId}) => {ok}");
                    StatusMessage = $"路由 {activeRoute.Name}：以太之光网 -> {shardName}";
                    Throttle(2000);
                    return;
                }

                Throttle(500);
                break;
            }

            case "MoveTo":
            {
                if (step.TerritoryTypeId != 0 && state.CurrentTerritoryId != step.TerritoryTypeId)
                {
                    if (stepElapsed > TimeSpan.FromSeconds(20))
                    {
                        FuseAndAdvance(CurrentTarget.TargetKey, $"路由 {activeRoute.Name} 期望在区域 #{step.TerritoryTypeId}，当前仍在 #{state.CurrentTerritoryId}");
                        return;
                    }
                    Throttle(500);
                    return;
                }

                // Wait for vnavmesh navmesh build WITHOUT consuming movement timeout
                if (!ipc.Vnavmesh.IsNavReady())
                {
                    if (routeNavMeshWasReady)
                    {
                        routeNavMeshWasReady = false;
                        routeNavBuildStartedUtc = DateTime.UtcNow;
                        logger.Info("Nav", $"[{activeRoute.Name}] 等待 vnavmesh 构建区域 #{state.CurrentTerritoryId} 导航网格...");
                    }
                    ipc.Vnavmesh.EnsureMeshLoading();
                    var p = ipc.Vnavmesh.GetBuildProgress();
                    StatusMessage = $"路由 {activeRoute.Name}：等待导航网格构建 ({(p >= 0 ? p.ToString("P0") : "...")})";
                    if (DateTime.UtcNow - routeNavBuildStartedUtc > NavMeshBuildTimeout)
                        FuseAndAdvance(CurrentTarget.TargetKey, $"路由 {activeRoute.Name} 导航网格构建超时");
                    Throttle(600);
                    return;
                }

                if (!routeNavMeshWasReady)
                {
                    routeNavMeshWasReady = true;
                    routeStepStartedUtc = DateTime.UtcNow;
                    routeMountAttemptDone = false;
                    routePathAttempts = 0;
                    logger.Info("Nav", $"[{activeRoute.Name}] vnavmesh 导航网格构建完成，继续执行寻路");
                }

                var liveObj = addons.FindFirstObjectByDataIds(step.GetCandidateObjectIds());
                Vector3 worldTarget;
                if (liveObj != null)
                {
                    worldTarget = liveObj.Position;
                }
                else if (step.IsMapCoords)
                {
                    worldTarget = aetherytes.MapCoordsToWorld(step.TerritoryTypeId, step.X, step.Y, state.PlayerPosition.Y) ?? Vector3.Zero;
                }
                else
                {
                    worldTarget = new Vector3(step.X, step.Y, step.Z);
                }

                var dist = liveObj != null
                    ? Vector3.Distance(state.PlayerPosition, worldTarget)
                    : Vector2.Distance(new Vector2(state.PlayerPosition.X, state.PlayerPosition.Z), new Vector2(worldTarget.X, worldTarget.Z));

                if (dist <= step.Range)
                {
                    ipc.Vnavmesh.StopPath();
                    AdvanceRouteStep($"已到达交互点附近 (dist={dist:F1}m)");
                    return;
                }

                if (DateTime.UtcNow - routeStepStartedUtc > TimeSpan.FromSeconds(config.NavigationTimeoutSeconds))
                {
                    ipc.Vnavmesh.StopPath();
                    FuseAndAdvance(CurrentTarget.TargetKey, $"路由 {activeRoute.Name} 寻路至入口超时");
                    return;
                }

                if (step.Fly && dist > 35f && !state.IsMounted && !routeMountAttemptDone && !ipc.Vnavmesh.IsMoving())
                {
                    if (!TryHandleMountStep(ref routeMountAttemptDone, ref routeMountStartedUtc))
                        return;
                }

                if (!ipc.Vnavmesh.IsMoving())
                {
                    routePathAttempts++;
                    var useFly = step.Fly && state.IsMounted && state.CanFlyInCurrentTerritory() && dist > 12f;
                    var point = ipc.Vnavmesh.ResolveSafeDestination(worldTarget, routePathAttempts >= 3, routePathAttempts >= 3 ? 6f : 3.5f);
                    var started = routePathAttempts >= 4
                        ? ipc.Vnavmesh.PathfindAndMoveTo(point, useFly)
                        : ipc.Vnavmesh.PathfindAndMoveCloseTo(point, useFly, Math.Max(step.Range - 0.5f, 2f));
                    logger.Info("Nav", $"[{activeRoute.Name}] Pathfind #{routePathAttempts} -> ({point.X:F1},{point.Y:F1},{point.Z:F1}) fly={useFly} dist={dist:F1}m => {started}");
                    StatusMessage = $"路由 {activeRoute.Name}：前往入口 (距离 {dist:F0}m)";
                    Throttle(1500);
                    return;
                }

                Throttle(400);
                break;
            }

            case "Interact":
                if (step.Dismount && state.IsMounted)
                {
                    state.TryDismount();
                    Throttle(600);
                    return;
                }
                if (stepElapsed > TimeSpan.FromSeconds(25))
                {
                    FuseAndAdvance(CurrentTarget.TargetKey, $"路由 {activeRoute.Name} 无法找到或交互入口 NPC");
                    return;
                }
                if (addons.TryInteractWithAnyObject(step.GetCandidateObjectIds()))
                {
                    AdvanceRouteStep("已触发入口 NPC 交互");
                    Throttle(800);
                }
                else
                {
                    StatusMessage = $"路由 {activeRoute.Name}：等待入口 NPC 加载...";
                    Throttle(600);
                }
                break;

            case "WaitZone":
                if (step.ExpectedTerritoryIds.Contains(state.CurrentTerritoryId))
                {
                    AdvanceRouteStep($"已切图至 #{state.CurrentTerritoryId}");
                    return;
                }
                if (stepElapsed > TimeSpan.FromSeconds(12) && routeStepIndex > 0 && activeRoute.Steps[routeStepIndex - 1].Kind == "Interact" && !routeStepDispatched)
                {
                    // Retry interact once in case the first interaction was swallowed while dismounting
                    routeStepDispatched = true;
                    logger.Warn("Route", $"[{activeRoute.Name}] 等待切图未触发，重新尝试交互入口 NPC");
                    addons.TryInteractWithAnyObject(activeRoute.Steps[routeStepIndex - 1].GetCandidateObjectIds());
                    Throttle(1000);
                    return;
                }
                if (stepElapsed > TimeSpan.FromSeconds(30))
                {
                    FuseAndAdvance(CurrentTarget.TargetKey, $"路由 {activeRoute.Name} 等待切图超时（请检查是否已解锁该区域）");
                    return;
                }
                Throttle(500);
                break;

            default:
                AdvanceRouteStep($"忽略未知步骤 {step.Kind}");
                break;
        }
    }

    private void TickQueueBattlehall()
    {
        if (CurrentTarget?.Npc is not { } npc) { AdvanceOrFinish(); return; }
        if (state.CurrentTerritoryId == catalog.Routes.Data.BattlehallTerritoryId)
        {
            EnterApproachNpc(npc);
            return;
        }

        if (PhaseElapsed > TimeSpan.FromSeconds(180))
        {
            FuseAndAdvance(CurrentTarget.TargetKey, "进入幻卡对局室超时");
            return;
        }

        if (addons.IsAddonVisible("ContentsFinderConfirm"))
        {
            logger.Info("Battlehall", "检测到对局室匹配就绪，自动点击确认进入");
            addons.TryConfirmDutyCommence();
            Throttle(1000);
            return;
        }

        if (!addons.IsAddonVisible("ContentsFinder"))
        {
            addons.TryQueueDutyFinderContent(catalog.Routes.Data.BattlehallCfcId);
            StatusMessage = "已打开幻卡对局室任务搜索器，请点击参加或等待自动匹配确认";
            Throttle(3000);
        }
        else
        {
            Throttle(1000);
        }
    }

    private void EnterApproachNpc(NpcRecord npc)
    {
        navMeshWasReady = ipc.Vnavmesh.IsNavReady();
        navBuildStartedUtc = DateTime.UtcNow;
        navMoveStartedUtc = DateTime.UtcNow;
        mountAttemptDone = false;
        mountAttemptStartedUtc = DateTime.MinValue;
        approachPathAttempts = 0;
        lastPathStartPlayerPos = state.PlayerPosition;
        progressAnchorPos = state.PlayerPosition;
        stuckSamplePos = state.PlayerPosition;
        stuckSampleUtc = DateTime.UtcNow;
        wallBumpAnchorPos = state.PlayerPosition;
        wallBumpAnchorUtc = DateTime.UtcNow;
        pathfindStartedUtc = DateTime.MinValue;
        stuckRecoveryCount = 0;
        forceGroundApproach = false;
        pendingGroundAfterLanding = false;
        coverCheckedForApproach = false;
        stagedOutdoorLanding = null;
        activeLandingSector = -1;
        blockedLandingSectors.Clear();
        sectorEscapeCount = 0;
        EnterPhase(OrchestratorPhase.ApproachingNpc, $"在当前地图寻路至 {npc.Name}");
    }

    private void TickApproachNpc()
    {
        if (CurrentTarget?.Npc is not { } npc) { AdvanceOrFinish(); return; }
        if (state.IsTransitioningOrBusy || state.IsPlayingTripleTriad || ipc.Lifestream.IsBusy()) { Throttle(400); return; }

        if (!IsInTargetTerritory(state.CurrentTerritoryId, npc))
        {
            logger.Warn("Nav", $"当前区域 #{state.CurrentTerritoryId} 与目标 NPC 区域 #{npc.TerritoryTypeId} 不符，切回跨图传送");
            ResetTravelAndRouteState();
            EnterPhase(OrchestratorPhase.TravelingToZone, $"重新前往 {npc.PlaceName}");
            return;
        }

        var liveObj = addons.FindFirstObjectByDataIds(npc.GetAllENpcDataIds());
        var dest = liveObj != null ? liveObj.Position : npc.GetWorldPositionForTerritory(state.CurrentTerritoryId);
        var dist = Vector3.Distance(state.PlayerPosition, dest);
        var deltaY = state.PlayerPosition.Y - dest.Y;

        // Once close enough and on the ground (not midair/diving), stop & prepare deck (or finish shop navigation).
        var arrivalDist = CurrentTarget.Track == CollectionTrack.NpcShop ? 4.5f : 3.8f;
        if (liveObj != null && !state.IsInFlight && !state.IsDiving && dist <= arrivalDist && MathF.Abs(deltaY) <= 2.5f)
        {
            ipc.Vnavmesh.StopPath();
            if (state.IsMounted)
            {
                state.TryDismount();
                Throttle(500);
                return;
            }
            logger.Info("Nav", $"已到达 {npc.Name} 面前 (dist={dist:F1}m)");
            if (CurrentTarget.Track == CollectionTrack.NpcShop)
            {
                Stop($"已到达兑换 NPC {npc.Name} 面前，可直接对话兑换");
                return;
            }
            EnterPhase(OrchestratorPhase.PreparingDeck, $"已贴近 {npc.Name}，准备最优卡组");
            return;
        }

        if (!ipc.Vnavmesh.IsAvailable)
        {
            Stop("vnavmesh 未加载，无法寻路");
            return;
        }

        // Phase 1: Wait for navmesh build (dedicated 5-min timer; NEVER burns NavigationTimeoutSeconds!)
        if (!ipc.Vnavmesh.IsNavReady())
        {
            if (navMeshWasReady)
            {
                navMeshWasReady = false;
                navBuildStartedUtc = DateTime.UtcNow;
                logger.Info("Nav", $"区域 #{state.CurrentTerritoryId} 导航网格尚未就绪，等待 vnavmesh 构建...");
            }
            ipc.Vnavmesh.EnsureMeshLoading();
            var prog = ipc.Vnavmesh.GetBuildProgress();
            StatusMessage = $"等待 vnavmesh 构建当前地图网格 ({(prog >= 0 ? prog.ToString("P0") : "加载中")})";

            if (DateTime.UtcNow - navBuildStartedUtc > NavMeshBuildTimeout)
            {
                FuseAndAdvance(CurrentTarget.TargetKey, $"区域 #{state.CurrentTerritoryId} vnavmesh 网格构建超时");
                return;
            }
            Throttle(600);
            return;
        }

        // Transition: navmesh JUST finished building -> reset movement timer & mount state and continue immediately!
        if (!navMeshWasReady)
        {
            navMeshWasReady = true;
            navMoveStartedUtc = DateTime.UtcNow;
            mountAttemptDone = false;
            mountAttemptStartedUtc = DateTime.MinValue;
            approachPathAttempts = 0;
            progressAnchorPos = state.PlayerPosition;
            stuckSamplePos = state.PlayerPosition;
            stuckSampleUtc = DateTime.UtcNow;
            wallBumpAnchorPos = state.PlayerPosition;
            wallBumpAnchorUtc = DateTime.UtcNow;
            pathfindStartedUtc = DateTime.MinValue;
            stuckRecoveryCount = 0;
            forceGroundApproach = false;
            pendingGroundAfterLanding = false;
            coverCheckedForApproach = false;
            stagedOutdoorLanding = null;
            activeLandingSector = -1;
            blockedLandingSectors.Clear();
            sectorEscapeCount = 0;
            logger.Info("Nav", $"区域 #{state.CurrentTerritoryId} 导航网格构建完成，继续前往 {npc.Name} (距离 {dist:F1}m)");
        }

        if (DateTime.UtcNow - navMoveStartedUtc > TimeSpan.FromSeconds(config.NavigationTimeoutSeconds))
        {
            ipc.Vnavmesh.StopPath();
            FuseAndAdvance(CurrentTarget.TargetKey, $"寻路至 {npc.Name} 超时 (剩余距离 {dist:F1}m)");
            return;
        }

        // Reset stuck/attempt counters whenever genuine progress (>= 15m) is made so early hiccups never steal late retries.
        if (Vector3.Distance(state.PlayerPosition, progressAnchorPos) >= 15f)
        {
            progressAnchorPos = state.PlayerPosition;
            stuckRecoveryCount = 0;
            approachPathAttempts = 0;
        }

        // Complete pending ground-mode transition as soon as our forced landing touches down.
        if (pendingGroundAfterLanding && !state.IsInFlight && !state.IsDiving)
        {
            pendingGroundAfterLanding = false;
            forceGroundApproach = true;
            ipc.Vnavmesh.StopPath();
            stuckSamplePos = state.PlayerPosition;
            stuckSampleUtc = DateTime.UtcNow;
            wallBumpAnchorPos = state.PlayerPosition;
            wallBumpAnchorUtc = DateTime.UtcNow;
            if (dist <= 15f && state.IsMounted)
            {
                logger.Info("Nav", $"降落完成 (距 {npc.Name} {dist:F1}m)，下马切换地面步行");
                state.TryDismount();
                Throttle(800);
                return;
            }
            logger.Info("Nav", $"降落完成 (距 {npc.Name} {dist:F1}m)，切换地面寻路穿越洞口/建筑");
        }

        // Proactive Indoor / Canopy Stage-1 Planning:
        // Before flying straight onto an NPC hidden inside a house or under a tent/canopy,
        // pick a verified open-sky, same-elevation outdoor landing point 10-24m away so we land cleanly
        // outside and walk in along the 2D ground mesh instead of landing on the roof or slamming the wall.
        if (!coverCheckedForApproach
            && !forceGroundApproach
            && stagedOutdoorLanding == null
            && state.CanFlyInCurrentTerritory()
            && !state.IsDiving
            && dist > 14f)
        {
            coverCheckedForApproach = true;
            if (ipc.Vnavmesh.IsPointUnderRoofOrCanopy(dest))
            {
                var landing = ipc.Vnavmesh.FindOpenSkyLandingPoint(dest, state.PlayerPosition, blockedLandingSectors, out var sector);
                if (landing is { } lp)
                {
                    stagedOutdoorLanding = lp;
                    activeLandingSector = sector;
                    logger.Info("Nav", $"检测到 {npc.Name} 位于室内/棚下，先飞往室外空旷着陆点 ({lp.X:F1},{lp.Y:F1},{lp.Z:F1}) [sector={sector}] 再地面步入");
                }
            }
        }

        // Stage-1 Arrival Check: once landed cleanly on the outdoor staging point, switch to 2D ground walk-in.
        if (stagedOutdoorLanding is { } stagePt)
        {
            var stageDist = Vector3.Distance(state.PlayerPosition, stagePt);
            var stageDeltaY = MathF.Abs(state.PlayerPosition.Y - stagePt.Y);
            if (!state.IsInFlight && !state.IsDiving && stageDist <= 4.5f && stageDeltaY <= 2.0f)
            {
                stagedOutdoorLanding = null;
                forceGroundApproach = true;
                ipc.Vnavmesh.StopPath();
                approachPathAttempts = 0;
                lastPathStartPlayerPos = state.PlayerPosition;
                stuckSamplePos = state.PlayerPosition;
                stuckSampleUtc = DateTime.UtcNow;
                wallBumpAnchorPos = state.PlayerPosition;
                wallBumpAnchorUtc = DateTime.UtcNow;
                if (dist <= 18f && state.IsMounted)
                {
                    logger.Info("Nav", $"已在室外空旷点着陆 (距 {npc.Name} {dist:F1}m)，下马切换地面步行进入室内/棚下");
                    state.TryDismount();
                    Throttle(800);
                    return;
                }
                logger.Info("Nav", $"已在室外空旷点着陆 (距 {npc.Name} {dist:F1}m)，切换地面网格步入室内/棚下");
            }
        }

        // Phase 1.5: vnavmesh is actively computing a path (long flying paths take 6-15s) -> DO NOT count as stuck!
        if (ipc.Vnavmesh.IsPathfindInProgress())
        {
            if (pathfindStartedUtc == DateTime.MinValue)
                pathfindStartedUtc = DateTime.UtcNow;
            stuckSamplePos = state.PlayerPosition;
            stuckSampleUtc = DateTime.UtcNow;
            wallBumpAnchorPos = state.PlayerPosition;
            wallBumpAnchorUtc = DateTime.UtcNow;

            if (DateTime.UtcNow - pathfindStartedUtc > TimeSpan.FromSeconds(25))
            {
                logger.Warn("Nav", $"vnavmesh 路径计算超过 25s ({npc.Name}, 距离 {dist:F1}m)，重置路径重试");
                ipc.Vnavmesh.StopPath();
                pathfindStartedUtc = DateTime.MinValue;
                stuckRecoveryCount++;
                if (stuckRecoveryCount >= 6)
                {
                    FuseAndAdvance(CurrentTarget.TargetKey, $"vnavmesh 路径计算反复超时，无法抵达 {npc.Name} (剩余 {dist:F1}m)");
                    return;
                }
                Throttle(800);
                return;
            }

            StatusMessage = stagedOutdoorLanding != null
                ? $"正在计算前往室外着陆点的路径 -> {npc.Name}（距离 {dist:F0}m）"
                : $"正在计算前往 {npc.Name} 的路径（距离 {dist:F0}m）";
            Throttle(400);
            return;
        }
        pathfindStartedUtc = DateTime.MinValue;

        // Active Anti-Stuck & Wall-Bump Oscillation Watchdog ONLY while a computed path is actually executing
        if (ipc.Vnavmesh.IsPathRunning())
        {
            if (Vector3.Distance(state.PlayerPosition, stuckSamplePos) >= 1.0f)
            {
                stuckSamplePos = state.PlayerPosition;
                stuckSampleUtc = DateTime.UtcNow;
            }
            if (Vector3.Distance(state.PlayerPosition, wallBumpAnchorPos) >= 3.0f)
            {
                wallBumpAnchorPos = state.PlayerPosition;
                wallBumpAnchorUtc = DateTime.UtcNow;
            }

            var stalledHard = DateTime.UtcNow - stuckSampleUtc > TimeSpan.FromSeconds(7);
            var wallOscillating = NavPointGuard.IsWallBumpOscillating(state.PlayerPosition, wallBumpAnchorPos, DateTime.UtcNow - wallBumpAnchorUtc);
            if (stalledHard || wallOscillating)
            {
                var stuckKind = wallOscillating && !stalledHard ? "撞墙往复抖动 (10s 净位移 < 3m)" : "寻路停滞 (7s 位移 < 1m)";
                stuckRecoveryCount++;
                ipc.Vnavmesh.StopPath();
                stuckSamplePos = state.PlayerPosition;
                stuckSampleUtc = DateTime.UtcNow;
                wallBumpAnchorPos = state.PlayerPosition;
                wallBumpAnchorUtc = DateTime.UtcNow;

                if (stuckRecoveryCount >= 6)
                {
                    FuseAndAdvance(CurrentTarget.TargetKey, $"vnavmesh 连续 {stuckRecoveryCount} 次{stuckKind}，无法抵达 {npc.Name} (剩余 {dist:F1}m)");
                    return;
                }

                // Case 0: Stalled while approaching a staged outdoor landing point -> pick another compass side.
                if (stagedOutdoorLanding != null)
                {
                    stagedOutdoorLanding = null;
                    if (TryStartSectorEscape(npc, dest, $"前往室外着陆点发生{stuckKind}"))
                    {
                        Throttle(800);
                        return;
                    }
                }

                // Case 1: Stuck while airborne -> NEVER call TryDismount midair! Fly to nearest landable floor first.
                if (state.IsInFlight)
                {
                    var landSpot = (dist <= 45f ? ipc.Vnavmesh.FindOpenSkyLandingPoint(dest, state.PlayerPosition, blockedLandingSectors, out _) : null)
                        ?? ipc.Vnavmesh.PointOnFloor(state.PlayerPosition, allowUnlandable: false, halfExtentXz: 14f)
                        ?? ipc.Vnavmesh.PointOnFloor(dest, allowUnlandable: false, halfExtentXz: 10f);
                    if (landSpot is { } lp)
                    {
                        if (dist <= 85f) pendingGroundAfterLanding = true;
                        logger.Warn("Nav", $"空中{stuckKind} (第 {stuckRecoveryCount} 次，距 {npc.Name} {dist:F1}m)，先降落至附近地面 ({lp.X:F1},{lp.Y:F1},{lp.Z:F1})");
                        ipc.Vnavmesh.PathfindAndMoveTo(lp, fly: true);
                        Throttle(1500);
                        return;
                    }
                }

                // Case 2: Wall-bumping along a building exterior or trapped on a canopy roof in a flyable zone ->
                // rotate to a perpendicular/opposite compass sector around the building to locate the real doorway.
                if (!state.IsInFlight && !state.IsDiving && dist <= 55f
                    && (forceGroundApproach || wallOscillating || NavPointGuard.IsTrappedOnCanopyRoof(state.IsInFlight, state.IsDiving, dist, deltaY))
                    && TryStartSectorEscape(npc, dest, $"检测到{stuckKind} (距 {npc.Name} {dist:F1}m, dY={deltaY:F1}m)"))
                {
                    Throttle(700);
                    return;
                }

                // Case 3: Stuck on ground/dry bubble near caves, tunnels, subways, ruins (<= 85m) -> switch to 2D ground navmesh!
                if (!state.IsInFlight && !state.IsDiving && dist <= 85f && !forceGroundApproach)
                {
                    forceGroundApproach = true;
                    if (dist <= 15f && state.IsMounted)
                    {
                        logger.Warn("Nav", $"检测到{stuckKind} (第 {stuckRecoveryCount} 次，距离 {dist:F1}m)，下马改步行贴近 {npc.Name}");
                        state.TryDismount();
                        Throttle(900);
                        return;
                    }
                    logger.Warn("Nav", $"检测到飞行{stuckKind} (第 {stuckRecoveryCount} 次，距离 {dist:F1}m)，切换地面网格绕过洞口/遮挡");
                    Throttle(600);
                    return;
                }

                // Case 4: Stuck in ground mode on a roof/ledge above or below the NPC -> re-enable flying to escape!
                if (forceGroundApproach && MathF.Abs(deltaY) > 2.0f && state.CanFlyInCurrentTerritory())
                {
                    forceGroundApproach = false;
                    mountAttemptDone = false;
                    logger.Warn("Nav", $"地面{stuckKind}且存在高差 (dY={deltaY:F1}m)，重新启用飞行脱离屋顶/台阶");
                    Throttle(600);
                    return;
                }

                // In no-fly cities/interiors, bump approachPathAttempts so the next retry uses radial doorway/desk offsets.
                if (wallOscillating)
                    approachPathAttempts++;
                logger.Warn("Nav", $"检测到{stuckKind} (第 {stuckRecoveryCount} 次，剩余 {dist:F1}m)，重置路径重试");
                Throttle(600);
                return;
            }

            // Close-range dismount ONLY when already on the ground (never while InFlight, Diving, or heading to a staging spot!)
            if (stagedOutdoorLanding == null
                && NavPointGuard.ShouldSwitchToGroundApproach(state.IsMounted, state.IsInFlight, state.IsDiving, dist, deltaY, approachPathAttempts))
            {
                forceGroundApproach = true;
                ipc.Vnavmesh.StopPath();
                logger.Info("Nav", $"已贴近 {npc.Name} (dist={dist:F1}m, dY={deltaY:F1}m)，下马切换地面步行");
                state.TryDismount();
                Throttle(800);
                return;
            }

            StatusMessage = stagedOutdoorLanding != null
                ? $"飞往室外着陆点 -> {npc.Name}（剩余 {dist:F0}m）"
                : $"移动中 -> {npc.Name}（剩余 {dist:F0}m）";
            Throttle(400);
            return;
        }

        // Canopy / Roof Trap Escape when idle above an NPC (e.g. landed on a tent awning directly over the NPC)
        if (stagedOutdoorLanding == null
            && NavPointGuard.IsTrappedOnCanopyRoof(state.IsInFlight, state.IsDiving, dist, deltaY)
            && (approachPathAttempts >= 2 || stuckRecoveryCount > 0 || dist <= 8f)
            && TryStartSectorEscape(npc, dest, $"检测到落在棚顶/屋顶 (dist={dist:F1}m, dY={deltaY:F1}m)"))
        {
            Throttle(600);
            return;
        }

        // If stopped close to the NPC on the ground while mounted, dismount & walk on foot
        if (stagedOutdoorLanding == null
            && NavPointGuard.ShouldSwitchToGroundApproach(state.IsMounted, state.IsInFlight, state.IsDiving, dist, deltaY, approachPathAttempts))
        {
            forceGroundApproach = true;
            logger.Info("Nav", $"近距离停滞 ({dist:F1}m)，下马改用地面步行贴近 {npc.Name}");
            state.TryDismount();
            Throttle(800);
            return;
        }

        // Phase 2: Try mounting once for long distances or outdoor staging flights; never stall if mounting is disallowed!
        var needsMount = stagedOutdoorLanding != null
            ? state.CanFlyInCurrentTerritory() && !state.IsMounted && !mountAttemptDone && !state.IsInCombat
            : !forceGroundApproach && dist > 35f && !state.IsMounted && !mountAttemptDone && !state.IsInCombat;
        if (needsMount)
        {
            if (!TryHandleMountStep(ref mountAttemptDone, ref mountAttemptStartedUtc))
                return;
        }

        // Phase 3A: Fly/move to staged open-sky outdoor landing point first
        if (stagedOutdoorLanding is { } stageGoal)
        {
            approachPathAttempts++;
            if (approachPathAttempts >= 3 && Vector3.Distance(state.PlayerPosition, lastPathStartPlayerPos) < 2f)
            {
                stagedOutdoorLanding = null;
                if (TryStartSectorEscape(npc, dest, "室外着陆点无法规划路径"))
                {
                    Throttle(700);
                    return;
                }
                approachPathAttempts = 0;
            }
            else
            {
                var stageDist = Vector3.Distance(state.PlayerPosition, stageGoal);
                var useFlyStage = (state.IsMounted && state.CanFlyInCurrentTerritory() && (stageDist > 6f || MathF.Abs(state.PlayerPosition.Y - stageGoal.Y) > 1.5f))
                    || state.IsInFlight
                    || state.IsDiving;
                var startedStage = ipc.Vnavmesh.PathfindAndMoveTo(stageGoal, useFlyStage);
                stuckSamplePos = state.PlayerPosition;
                stuckSampleUtc = DateTime.UtcNow;
                pathfindStartedUtc = DateTime.UtcNow;
                logger.Info("Nav", $"阶段1寻路 #{approachPathAttempts} -> 室外着陆点 ({stageGoal.X:F1},{stageGoal.Y:F1},{stageGoal.Z:F1}) [sector={activeLandingSector}] fly={useFlyStage} stageDist={stageDist:F1}m => {startedStage}");
                StatusMessage = $"先飞往室外着陆点 -> {npc.Name}（距离 {stageDist:F0}m）";
                lastPathStartPlayerPos = state.PlayerPosition;
                Throttle(1500);
                return;
            }
        }

        // Phase 3B: Kick off vnavmesh pathfinding toward the NPC using height-guarded safe coordinates
        approachPathAttempts++;

        // If stuck in ground mode with repeated empty paths (e.g. walled off or trapped on a roof), try rotating to another outdoor side first!
        if (forceGroundApproach && approachPathAttempts == 4 && Vector3.Distance(state.PlayerPosition, lastPathStartPlayerPos) < 2f && state.CanFlyInCurrentTerritory())
        {
            if (TryStartSectorEscape(npc, dest, "地面寻路连续 3 次无进展"))
            {
                Throttle(600);
                return;
            }
            forceGroundApproach = false;
            mountAttemptDone = false;
            logger.Warn("Nav", $"地面寻路连续 3 次无进展，尝试重新起飞绕行至 {npc.Name}");
            Throttle(600);
            return;
        }

        // Never pass fly=false while still InFlight or Diving!
        var useFly = (!forceGroundApproach && state.IsMounted && state.CanFlyInCurrentTerritory() && dist > 12f)
            || state.IsInFlight
            || state.IsDiving;

        var rawTarget = approachPathAttempts >= 2 && Vector3.Distance(state.PlayerPosition, lastPathStartPlayerPos) < 2f
            ? NavPointGuard.GetRetryDestination(dest, approachPathAttempts)
            : dest;
        // CRITICAL: when walking on the 2D ground mesh (!useFly / forceGroundApproach), ALWAYS allow unlandable
        // polygons so indoor & under-canopy floors are never rejected or snapped up onto the roof!
        var allowUnlandable = !useFly || forceGroundApproach || approachPathAttempts >= 3 || state.IsDiving;
        var searchRadius = approachPathAttempts >= 3 ? 6f : 3.5f;
        var point = ipc.Vnavmesh.ResolveSafeDestination(rawTarget, allowUnlandable, searchRadius);

        var started = approachPathAttempts >= 3 || dist <= 6f
            ? ipc.Vnavmesh.PathfindAndMoveTo(point, useFly)
            : ipc.Vnavmesh.PathfindAndMoveCloseTo(point, useFly, 2.2f);

        stuckSamplePos = state.PlayerPosition;
        stuckSampleUtc = DateTime.UtcNow;
        if (Vector3.Distance(state.PlayerPosition, wallBumpAnchorPos) >= 3.0f)
        {
            wallBumpAnchorPos = state.PlayerPosition;
            wallBumpAnchorUtc = DateTime.UtcNow;
        }
        pathfindStartedUtc = DateTime.UtcNow;
        logger.Info("Nav", $"寻路请求 #{approachPathAttempts} -> {npc.Name} ({point.X:F1},{point.Y:F1},{point.Z:F1}) [rawY={dest.Y:F1}] fly={useFly} unland={allowUnlandable} mounted={state.IsMounted} flight={state.IsInFlight} dive={state.IsDiving} dist={dist:F1}m => {started}");
        StatusMessage = $"正在前往 {npc.Name}（距离 {dist:F0}m，{(useFly ? "飞行" : "地面")}）";

        if (approachPathAttempts >= 7 && Vector3.Distance(state.PlayerPosition, lastPathStartPlayerPos) < 2f)
        {
            FuseAndAdvance(CurrentTarget.TargetKey, $"vnavmesh 连续 {approachPathAttempts} 次无法规划至 {npc.Name} 的路径");
            return;
        }
        lastPathStartPlayerPos = state.PlayerPosition;
        Throttle(1500);
    }

    private bool TryStartSectorEscape(NpcRecord npc, Vector3 dest, string reason)
    {
        if (!state.CanFlyInCurrentTerritory() || state.IsDiving || sectorEscapeCount >= 4)
            return false;

        if (activeLandingSector >= 0)
            blockedLandingSectors.Add(activeLandingSector);

        var horizDist = Vector2.Distance(
            new Vector2(dest.X, dest.Z),
            new Vector2(state.PlayerPosition.X, state.PlayerPosition.Z));
        if (horizDist >= 3.0f)
            blockedLandingSectors.Add(NavPointGuard.GetCompassSector(dest, state.PlayerPosition));

        var escPt = ipc.Vnavmesh.FindOpenSkyLandingPoint(dest, state.PlayerPosition, blockedLandingSectors, out var nextSector);
        if (escPt is not { } lp)
            return false;

        sectorEscapeCount++;
        stagedOutdoorLanding = lp;
        activeLandingSector = nextSector;
        forceGroundApproach = false;
        pendingGroundAfterLanding = false;
        mountAttemptDone = false;
        mountAttemptStartedUtc = DateTime.MinValue;
        approachPathAttempts = 0;
        lastPathStartPlayerPos = state.PlayerPosition;
        stuckSamplePos = state.PlayerPosition;
        stuckSampleUtc = DateTime.UtcNow;
        wallBumpAnchorPos = state.PlayerPosition;
        wallBumpAnchorUtc = DateTime.UtcNow;
        logger.Warn("Nav", $"{reason} -> 换侧飞往室外空旷着陆点 ({lp.X:F1},{lp.Y:F1},{lp.Z:F1}) [sector={nextSector}, 第 {sectorEscapeCount}/4 次]");
        return true;
    }

    // Returns true if caller should immediately proceed to pathfinding; false if caller should wait for mount cast.
    private bool TryHandleMountStep(ref bool doneFlag, ref DateTime startedUtc)
    {
        if (state.IsMounted)
        {
            doneFlag = true;
            return true;
        }

        if (!state.CanMountInCurrentTerritory())
        {
            logger.Info("Nav", $"区域 #{state.CurrentTerritoryId} 不允许骑乘坐骑，改用步行寻路");
            doneFlag = true;
            return true;
        }

        if (startedUtc != DateTime.MinValue && DateTime.UtcNow - startedUtc > MountAttemptTimeout)
        {
            logger.Warn("Nav", "坐骑召唤超过 8 秒未完成，改用步行继续寻路");
            doneFlag = true;
            return true;
        }

        if (state.IsMountTransitioning || state.IsTransitioningOrBusy)
        {
            Throttle(400);
            return false;
        }

        if (startedUtc == DateTime.MinValue)
            startedUtc = DateTime.UtcNow;

        if (state.TryMountUp(out var reason))
        {
            logger.Info("Nav", $"坐骑召唤：{reason}");
            StatusMessage = "正在召唤坐骑...";
            Throttle(1200);
            return false;
        }

        logger.Warn("Nav", $"跳过坐骑直接步行：{reason}");
        doneFlag = true;
        return true;
    }

    private void TickPrepareDeck()
    {
        if (CurrentTarget?.Npc is not { } npc) { AdvanceOrFinish(); return; }

        if (!config.EnableAutoDeckRecommend)
        {
            EnterPhase(OrchestratorPhase.InteractingNpc, $"跳过自动配牌，直接挑战 {npc.Name}");
            return;
        }

        var ownedIds = catalog.GetOwnedCardIds();
        if (ownedIds.Length < 5)
        {
            EnterPhase(OrchestratorPhase.InteractingNpc, "已收集卡牌不足 5 张，使用默认卡组");
            return;
        }

        var cacheKey = DeckRecommendClient.BuildCacheKey(npc.TriadRowId, ownedIds.Length, npc.FixedRules);
        if (pendingDeckTask != null && pendingDeckCacheKey != cacheKey)
            CancelDeckTask();

        if (pendingDeckTask == null && deckClient.TryGetCached(cacheKey, out var cached))
        {
            ApplyRecommendedDeck(cached, npc, cacheKey);
            EnterPhase(OrchestratorPhase.InteractingNpc, $"已套用缓存卡组（评分 {cached.Score:F1}），挑战 {npc.Name}");
            return;
        }

        if (pendingDeckTask == null)
        {
            deckCts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var url = ResolveServiceUrl();
            pendingDeckCacheKey = cacheKey;
            logger.Info("Deck", $"请求 TTC_Siren 配牌：{npc.Name} owned={ownedIds.Length} npcDeck={npc.DeckCardIds.Length} rules=[{string.Join(',', npc.FixedRules)}]");
            pendingDeckTask = deckClient.RecommendAsync(url, ownedIds, npc.DeckCardIds, npc.FixedRules, cacheKey, deckCts.Token);
            StatusMessage = $"正在向 TTC_Siren 请求 {npc.Name} 的最优卡组…";
            Throttle(200);
            return;
        }

        if (!pendingDeckTask.IsCompleted) { Throttle(200); return; }

        var finished = pendingDeckTask;
        var finishedKey = pendingDeckCacheKey;
        CancelDeckTask();
        try
        {
            var res = finished.GetAwaiter().GetResult();
            ApplyRecommendedDeck(res, npc, finishedKey);
            logger.Info("Deck", $"TTC_Siren 配牌完成：{npc.Name} -> [{string.Join(',', res.CardIds)}] (评分 {res.Score:F1})");
        }
        catch (Exception ex)
        {
            logger.Warn("Deck", $"TTC_Siren 配牌失败，回退使用第 {config.DedicatedDeckSlot + 1} 槽既有卡组：{ex.Message}");
        }

        EnterPhase(OrchestratorPhase.InteractingNpc, $"准备与 {npc.Name} 对话开战");
    }

    private void ApplyRecommendedDeck(DeckRecommendResult res, NpcRecord npc, string cacheKey)
    {
        var slot = Math.Clamp(config.DedicatedDeckSlot, 0, 4);
        var label = string.IsNullOrWhiteSpace(config.DedicatedDeckName) ? $"{npc.Name} Auto" : config.DedicatedDeckName;
        var ok = state.TryWriteProfileDeck(slot, res.CardIds, label);
        if (ok) appliedDeckCacheKey = cacheKey;
        logger.Info("Deck", $"写入卡组槽 {slot + 1} ({label}) => {ok}");
    }

    private void TickInteractNpc()
    {
        if (CurrentTarget?.Npc is not { } npc) { AdvanceOrFinish(); return; }

        if (config.PauseYesAlreadyDuringAutomation)
            ipc.DialogCompat.SetYesAlreadyPaused(true);

        if (addons.IsTriadBoardVisible || addons.IsTriadDeckSelectVisible)
        {
            duelObservedActive = false;
            boardDisappearedUtc = DateTime.MinValue;
            resultProcessedForCurrentAddon = false;
            EnterPhase(OrchestratorPhase.DuelingNpc, $"已进入 {npc.Name} 对局流程");
            return;
        }

        if (DateTime.UtcNow - lastInteractProgressUtc > TimeSpan.FromSeconds(22) || PhaseElapsed > TimeSpan.FromSeconds(60))
        {
            FuseAndAdvance(CurrentTarget.TargetKey, $"与 {npc.Name} 发起幻卡对战超时（可能未解锁、距离受阻或时间窗已过）");
            return;
        }

        if (addons.IsJournalAcceptVisible)
        {
            addons.TryCloseJournalAccept();
            logger.Warn("Triad", $"与 {npc.Name} 交互弹出了任务接取窗口 (JournalAccept)，重新核验前置任务状态");
            RefreshCatalogNow();
            if (catalog.FindNpc(npc.TriadRowId) is { } updated && !updated.IsUnlocked)
            {
                if (config.EnableQuestionableUnlock && updated.IsQuestionableUnlockable && updated.NextUnlockQuestId != 0)
                {
                    logger.Info("Quest", $"{updated.Name} 需完成前置任务 #{updated.NextUnlockQuestId} ({catalog.GetQuestName(updated.NextUnlockQuestId)})，转交 Questionable 自动解锁");
                    BeginTarget(CurrentTarget with { Npc = updated, NeedsQuestUnlock = true });
                    return;
                }
                FuseAndAdvance(CurrentTarget.TargetKey, $"{updated.Name} 尚未解锁前置任务 #{updated.NextUnlockQuestId} ({catalog.GetQuestName(updated.NextUnlockQuestId)})");
                return;
            }
            FuseAndAdvance(CurrentTarget.TargetKey, $"{npc.Name} 交互弹出未接任务窗口 (JournalAccept)，请先清掉该 NPC 处阻塞支线");
            return;
        }

        if (addons.IsTriadRequestVisible)
        {
            lastInteractProgressUtc = DateTime.UtcNow;
            interactAttemptsWithoutUi = 0;

            if (config.EnableAutoDeckRecommend && !regionalRulesCheckedForTarget)
            {
                var ownedIds = catalog.GetOwnedCardIds();
                if (ownedIds.Length >= 5)
                {
                    var liveRules = addons.ReadTriadRequestRuleTexts()
                        .Select(catalog.TryResolveCanonicalRule)
                        .Where(r => !string.IsNullOrEmpty(r))
                        .Select(r => r!)
                        .Concat(npc.FixedRules)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    var liveKey = DeckRecommendClient.BuildCacheKey(npc.TriadRowId, ownedIds.Length, liveRules);

                    if (liveKey != appliedDeckCacheKey && DeckRecommendClient.HasAdditionalTacticalRules(npc.FixedRules, liveRules))
                    {
                        if (pendingDeckTask == null && deckClient.TryGetCached(liveKey, out var cachedLive))
                        {
                            ApplyRecommendedDeck(cachedLive, npc, liveKey);
                            logger.Info("Deck", $"检测到区域流行规则 [{string.Join(',', liveRules)}]，已套用缓存卡组");
                            regionalRulesCheckedForTarget = true;
                        }
                        else if (pendingDeckTask == null)
                        {
                            deckCts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                            pendingDeckCacheKey = liveKey;
                            logger.Info("Deck", $"检测到区域流行规则，重新配牌：{npc.Name} rules=[{string.Join(',', liveRules)}] (原固定=[{string.Join(',', npc.FixedRules)}])");
                            pendingDeckTask = deckClient.RecommendAsync(ResolveServiceUrl(), ownedIds, npc.DeckCardIds, liveRules, liveKey, deckCts.Token);
                            StatusMessage = $"检测到区域规则，正在重配 {npc.Name} 最优卡组…";
                            Throttle(200);
                            return;
                        }
                        else if (!pendingDeckTask.IsCompleted)
                        {
                            Throttle(200);
                            return;
                        }
                        else
                        {
                            var done = pendingDeckTask;
                            var doneKey = pendingDeckCacheKey;
                            CancelDeckTask();
                            try
                            {
                                var res = done.GetAwaiter().GetResult();
                                ApplyRecommendedDeck(res, npc, doneKey);
                                logger.Info("Deck", $"区域规则重配完成：{npc.Name} -> [{string.Join(',', res.CardIds)}] (评分 {res.Score:F1})");
                            }
                            catch (Exception ex)
                            {
                                logger.Warn("Deck", $"区域规则重配失败，沿用当前卡组：{ex.Message}");
                            }
                            regionalRulesCheckedForTarget = true;
                        }
                    }
                    else
                    {
                        regionalRulesCheckedForTarget = true;
                    }
                }
                else
                {
                    regionalRulesCheckedForTarget = true;
                }
            }

            logger.Info("Triad", $"检测到 TripleTriadRequest，确认挑战 {npc.Name}");
            addons.TryAcceptTriadRequest();
            Throttle(500);
            return;
        }

        if (addons.IsSelectYesnoVisible)
        {
            lastInteractProgressUtc = DateTime.UtcNow;
            interactAttemptsWithoutUi = 0;
            addons.TryConfirmSelectYesno(true);
            Throttle(400);
            return;
        }

        if (addons.IsSelectStringVisible)
        {
            lastInteractProgressUtc = DateTime.UtcNow;
            interactAttemptsWithoutUi = 0;
            var clicked = addons.TrySelectTriadMenuEntry(out var hadMenuWithoutTriad, out var menuSummary);
            if (!string.IsNullOrEmpty(menuSummary) && menuSummary != lastLoggedMenuSummary)
            {
                lastLoggedMenuSummary = menuSummary;
                logger.Info("Triad", $"NPC 菜单识别 ({npc.Name}) matched={clicked} | {menuSummary}");
            }

            if (clicked)
            {
                Throttle(500);
                return;
            }
            if (hadMenuWithoutTriad && PhaseElapsed > TimeSpan.FromSeconds(6))
            {
                FuseAndAdvance(CurrentTarget.TargetKey, $"{npc.Name} 菜单中未匹配到幻卡对战选项 ({menuSummary})");
                return;
            }
        }

        if (addons.IsTalkVisible)
        {
            lastInteractProgressUtc = DateTime.UtcNow;
            interactAttemptsWithoutUi = 0;
            addons.TryAdvanceTalk();
            Throttle(250);
            return;
        }

        if (ipc.Vnavmesh.IsMoving())
        {
            Throttle(300);
            return;
        }

        var allNpcIds = npc.GetAllENpcDataIds();
        var liveObj = addons.FindFirstObjectByDataIds(allNpcIds);
        if (liveObj == null)
        {
            FuseAndAdvance(CurrentTarget.TargetKey, $"当前场景找不到 NPC {npc.Name} (BaseIds=[{string.Join(',', allNpcIds)}])");
            return;
        }

        interactAttemptsWithoutUi++;
        var dist = Vector3.Distance(state.PlayerPosition, liveObj.Position);
        if (interactAttemptsWithoutUi >= 3 && dist > 2.2f && ipc.Vnavmesh.IsNavReady())
        {
            logger.Info("Nav", $"与 {npc.Name} 交互无响应 (dist={dist:F1}m)，尝试贴近至 1.8m 后再交互");
            ipc.Vnavmesh.PathfindAndMoveCloseTo(liveObj.Position, false, 1.8f);
            interactAttemptsWithoutUi = 0;
            Throttle(1000);
            return;
        }

        addons.TryInteractWithAnyObject(allNpcIds);
        Throttle(900);
    }

    private void TickDuelNpc()
    {
        if (CurrentTarget?.Npc is not { } npc) { AdvanceOrFinish(); return; }

        if (!ipc.SirenTriad.IsAvailable)
        {
            Stop("SirenTriad 未加载或版本低于 0.1.2，无法自动出牌");
            return;
        }

        if (addons.IsTriadResultVisible)
        {
            ipc.SirenTriad.SetAutoPlay(false);
            resultProcessedForCurrentAddon = false;
            EnterPhase(OrchestratorPhase.HandlingResult, $"结算 {npc.Name} 对局结果");
            return;
        }

        if (addons.IsTriadRequestVisible)
        {
            addons.TryAcceptTriadRequest();
            Throttle(500);
            return;
        }

        if (addons.IsTriadDeckSelectVisible)
        {
            var slot = Math.Clamp(config.DedicatedDeckSlot, 0, 4);
            addons.TrySelectDeckSlot(slot);
            StatusMessage = $"自动选择第 {slot + 1} 号卡组…";
            Throttle(600);
            return;
        }

        if (addons.IsTriadBoardVisible)
        {
            duelObservedActive = true;
            boardDisappearedUtc = DateTime.MinValue;
            if (ipc.SirenTriad.NeedsAck())
            {
                ipc.SirenTriad.SetAutoPlay(false);
                FuseAndAdvance(CurrentTarget.TargetKey, "SirenTriad 触发 5 秒落子未确认保护锁");
                return;
            }

            if (!ipc.SirenTriad.IsAutoPlay())
            {
                logger.Info("Triad", $"棋盘已展开，通过 IPC 开启 SirenTriad 自动出牌 ({npc.Name})");
                ipc.SirenTriad.SetAutoPlay(true);
            }

            StatusMessage = $"对局中 ({npc.Name} · 第 {MatchesPlayedThisNpc + 1} 局) | SirenTriad: {ipc.SirenTriad.GetStatus()}";
            Throttle(300);
            return;
        }

        if (addons.IsTalkVisible) { addons.TryAdvanceTalk(); Throttle(250); return; }

        if (duelObservedActive)
        {
            if (boardDisappearedUtc == DateTime.MinValue)
                boardDisappearedUtc = DateTime.UtcNow;

            // Wait up to 5s after the board closes so TripleTriadResult has time to animate open.
            if (DateTime.UtcNow - boardDisappearedUtc > TimeSpan.FromSeconds(5))
            {
                ipc.SirenTriad.SetAutoPlay(false);
                EnterPhase(OrchestratorPhase.RegisteringCards, "对局窗口已关闭，检查掉落与登记");
            }
            else
            {
                Throttle(250);
            }
        }
        else if (PhaseElapsed > TimeSpan.FromSeconds(30))
        {
            ipc.SirenTriad.SetAutoPlay(false);
            FuseAndAdvance(CurrentTarget.TargetKey, "等待幻卡棋盘超时");
        }
    }

    private void TickHandleResult()
    {
        if (CurrentTarget?.Npc is not { } npc) { AdvanceOrFinish(); return; }

        if (!addons.IsTriadResultVisible)
        {
            if (addons.IsTriadRequestVisible || addons.IsTriadDeckSelectVisible || addons.IsTriadBoardVisible)
            {
                duelObservedActive = false;
                boardDisappearedUtc = DateTime.MinValue;
                EnterPhase(OrchestratorPhase.DuelingNpc, $"开始与 {npc.Name} 的下一局");
                return;
            }
            if (addons.IsTalkVisible) { addons.TryAdvanceTalk(); Throttle(250); return; }
            EnterPhase(OrchestratorPhase.RegisteringCards, $"结束 {npc.Name} 连战，准备登记新卡");
            return;
        }

        // Wait briefly for the result banner and newly dropped inventory items to settle.
        if (!resultProcessedForCurrentAddon && PhaseElapsed < TimeSpan.FromMilliseconds(450))
        {
            Throttle(150);
            return;
        }

        if (!resultProcessedForCurrentAddon)
        {
            resultProcessedForCurrentAddon = true;
            MatchesPlayedThisNpc++;
            var outcome = addons.ReadTriadResultOutcome();
            if (outcome == MatchOutcome.Win) ConsecutiveLossesThisNpc = 0;
            else if (outcome == MatchOutcome.Loss) ConsecutiveLossesThisNpc++;
            var label = outcome switch
            {
                MatchOutcome.Win => "胜",
                MatchOutcome.Loss => "负",
                MatchOutcome.Draw => "平",
                _ => "未识别",
            };
            logger.Info("Triad", $"第 {MatchesPlayedThisNpc} 局结算 ({npc.Name})：{label}，当前连败={ConsecutiveLossesThisNpc}");
            RefreshCatalogNow();
        }

        var latestNpc = catalog.FindNpc(npc.TriadRowId) ?? npc;
        var allAccountedFor = AreTargetRewardsAccountedFor(latestNpc.Rewards);

        var shouldStopNpc = allAccountedFor
            || ConsecutiveLossesThisNpc >= config.MaxConsecutiveLosses
            || MatchesPlayedThisNpc >= config.MaxGamesWithoutDropBeforeFuse
            || state.GetFreeInventorySlots() < config.MinFreeInventorySlots
            || state.GetMgp() < Math.Max(config.MinMgpThreshold, npc.Fee);

        if (shouldStopNpc)
        {
            if (!allAccountedFor && ConsecutiveLossesThisNpc >= config.MaxConsecutiveLosses)
                Fuses.MarkSkipped(CurrentTarget.TargetKey, $"连败 {ConsecutiveLossesThisNpc} 局熔断");
            else if (!allAccountedFor && MatchesPlayedThisNpc >= config.MaxGamesWithoutDropBeforeFuse)
                Fuses.MarkSkipped(CurrentTarget.TargetKey, $"连续 {MatchesPlayedThisNpc} 局未掉全熔断");
            else if (allAccountedFor)
                logger.Info("Triad", $"{npc.Name} 全部目标幻卡已到手（共 {MatchesPlayedThisNpc} 局）！");

            addons.TryFireResultQuit();
            Throttle(600);
            return;
        }

        StatusMessage = $"{npc.Name} 仍缺卡，自动再来一局（已完成 {MatchesPlayedThisNpc} 局）";
        addons.TryFireResultRematch();
        Throttle(700);
    }

    private void ResetDutyRunState()
    {
        dutyRunIssued = false;
        dutyObservedActive = false;
        dutyObservedInDuty = false;
        dutyLoopsCompleted = 0;
        dutyRunIssuedUtc = DateTime.MinValue;
    }

    private void TickRunningDuty()
    {
        if (CurrentTarget?.Combat is not { } duty) { AdvanceOrFinish(); return; }

        RefreshCatalogNow();
        var latest = catalog.FindCombatTarget(duty.Key) ?? duty;
        var allCardsObtained = AreTargetRewardsAccountedFor(latest.Rewards);
        var maxLoops = Math.Clamp(config.MaxDutyLoopsPerTarget, 1, 99);

        if (dutyRunIssued)
        {
            if (state.IsBoundByDuty)
            {
                dutyObservedActive = true;
                dutyObservedInDuty = true;
            }
            else if (!ipc.AutoDuty.IsStopped() || ipc.AutoDuty.IsLooping())
            {
                dutyObservedActive = true;
            }
        }

        if (allCardsObtained)
        {
            if (!state.IsBoundByDuty)
            {
                if (!ipc.AutoDuty.IsStopped() || ipc.AutoDuty.IsLooping())
                    ipc.AutoDuty.Stop();
                logger.Info("Duty", $"副本 {duty.DisplayName} 目标幻卡已全部掉落（共 {Math.Max(dutyLoopsCompleted, dutyObservedInDuty ? 1 : 0)} 局），已停止刷本并登记幻卡！");
                EnterPhase(OrchestratorPhase.RegisteringCards, "出本完成，登记新掉落幻卡");
            }
            else
            {
                // Do NOT call AutoDuty.Stop() while still inside the duty: StopAndResetAll cancels AutoExitDuty.
                // Because we launch AutoDuty with loops=1 and AutoExitDuty=True, it exits cleanly on its own and never re-queues.
                StatusMessage = "目标幻卡已掉落！等待 AutoDuty 自动退出当前副本后登记…";
            }
            Throttle(1200);
            return;
        }

        if (!dutyRunIssued)
        {
            if (state.IsBoundByDuty || state.IsTransitioningOrBusy) { Throttle(800); return; }
            var plan = DutyModeSelector.Resolve(duty, config.DutySupportMinLevel, config.PreferTrustOverSupport);
            if (!plan.CanAutoRun)
            {
                FuseAndAdvance(duty.Key, plan.Reason);
                return;
            }

            var (cfgOk, cfgDetail) = ipc.AutoDuty.ApplyDutyMode(plan.AutoDutyModeEnum, plan.Unsynced);
            if (!cfgOk)
                logger.Warn("Duty", $"AutoDuty 模式配置写入异常（{cfgDetail}），仍尝试启动 {duty.DisplayName}");

            // Always dispatch 1 loop at a time so AutoDuty exits cleanly after the final boss
            // and SirenAtlas decides immediately on exit whether to stop or queue the next run.
            if (!ipc.AutoDuty.Run(duty.TerritoryTypeId, loops: 1, bareMode: false))
            {
                FuseAndAdvance(duty.Key, "AutoDuty.Run 启动失败");
                return;
            }
            dutyRunIssued = true;
            dutyObservedActive = false;
            dutyObservedInDuty = false;
            dutyRunIssuedUtc = DateTime.UtcNow;
            logger.Info("Duty", $"已启动 AutoDuty 刷本第 {dutyLoopsCompleted + 1}/{maxLoops} 局：{duty.DisplayName} (Terr={duty.TerritoryTypeId}, 策略={plan.DisplayLabel}, {cfgDetail})");
            Throttle(2000);
            return;
        }

        // Wait briefly after dispatching AutoDuty.Run before treating IsStopped as finished.
        if (!dutyObservedActive && (DateTime.UtcNow - dutyRunIssuedUtc) < TimeSpan.FromSeconds(6))
        {
            StatusMessage = $"正在启动 AutoDuty 进入 {duty.DisplayName}（第 {dutyLoopsCompleted + 1}/{maxLoops} 局）…";
            Throttle(800);
            return;
        }

        if (ipc.AutoDuty.IsStopped() && !ipc.AutoDuty.IsLooping() && !state.IsBoundByDuty)
        {
            if (!dutyObservedInDuty)
            {
                FuseAndAdvance(duty.Key, "AutoDuty 未能进入副本（请检查装等、亲信等级或模式设置）");
                return;
            }

            dutyLoopsCompleted++;
            if (dutyLoopsCompleted >= maxLoops)
            {
                FuseAndAdvance(duty.Key, $"已刷满上限 {dutyLoopsCompleted} 局仍未掉齐目标幻卡");
                return;
            }

            // Card has not dropped yet: immediately schedule next single run.
            dutyRunIssued = false;
            dutyObservedActive = false;
            dutyObservedInDuty = false;
            StatusMessage = $"第 {dutyLoopsCompleted}/{maxLoops} 局未掉齐，准备自动进入下一局 {duty.DisplayName}…";
            Throttle(1500);
            return;
        }

        StatusMessage = $"AutoDuty 正在刷取 {duty.DisplayName}（第 {dutyLoopsCompleted + 1}/{maxLoops} 局，缺 {CountActiveMissingRewards(latest.Rewards)} 张卡）…";
        Throttle(1500);
    }

    private void TickWatchingFate()
    {
        if (CurrentTarget?.Combat is not { } target) { AdvanceOrFinish(); return; }
        if (state.IsTransitioningOrBusy) { Throttle(500); return; }

        RefreshCatalogNow();
        var latest = catalog.FindCombatTarget(target.Key) ?? target;
        if (AreTargetRewardsAccountedFor(latest.Rewards))
        {
            EnterPhase(OrchestratorPhase.RegisteringCards, $"FATE 幻卡已获取：{target.DisplayName}");
            return;
        }

        var liveFate = fateTable.FirstOrDefault(f => target.FateIds.Contains((uint)f.FateId));
        if (liveFate != null)
        {
            activeFateId = (uint)liveFate.FateId;
            mountAttemptDone = false;
            mountAttemptStartedUtc = DateTime.MinValue;
            EnterPhase(OrchestratorPhase.FightingFate, $"发现目标 FATE #{activeFateId}，前往参战");
            return;
        }

        StatusMessage = $"正在 {target.ZoneName} 蹲守目标 FATE：{target.DisplayName}";
        Throttle(2500);
    }

    private void TickFightingFate()
    {
        if (CurrentTarget?.Combat is not { } target) { AdvanceOrFinish(); return; }

        var liveFate = fateTable.FirstOrDefault(f => (uint)f.FateId == activeFateId);
        if (liveFate == null)
        {
            ipc.RotationSolver.RestoreIfOwned();
            ipc.BossMod.RestoreIfOwned();
            ipc.Vnavmesh.StopPath();
            activeFateId = 0;
            EnterPhase(OrchestratorPhase.RegisteringCards, "目标 FATE 已结束，检查掉落");
            return;
        }

        var dist = Vector3.Distance(state.PlayerPosition, liveFate.Position);
        if (dist > Math.Max(liveFate.Radius * 0.65f, 15f))
        {
            if (!ipc.Vnavmesh.IsNavReady()) { ipc.Vnavmesh.EnsureMeshLoading(); Throttle(500); return; }
            if (dist > 35f && !state.IsMounted && !mountAttemptDone && !state.IsInCombat && !ipc.Vnavmesh.IsMoving())
            {
                if (!TryHandleMountStep(ref mountAttemptDone, ref mountAttemptStartedUtc))
                    return;
            }
            if (!ipc.Vnavmesh.IsMoving())
            {
                var useFly = state.IsMounted && state.CanFlyInCurrentTerritory();
                ipc.Vnavmesh.PathfindAndMoveCloseTo(liveFate.Position, useFly, 12f);
            }
            StatusMessage = $"正在前往 FATE（距离 {dist:F0}m，进度 {liveFate.Progress}%）";
            Throttle(800);
            return;
        }

        ipc.Vnavmesh.StopPath();
        if (state.IsMounted) { state.TryDismount(); Throttle(500); return; }

        if (state.PlayerLevel > liveFate.Level + 5)
            commands.ProcessCommand("/levelsync on");

        if (config.EnableRsrInFates && !ipc.RotationSolver.IsActive())
            ipc.RotationSolver.EngageAuto();
        if (config.EnableBossModInFates)
            ipc.BossMod.EngagePreset(config.BossModCombatPreset);

        StatusMessage = $"FATE 战斗中（进度 {liveFate.Progress}%）";
        Throttle(1000);
    }

    private void TickRegisterCards()
    {
        ipc.DialogCompat.SetYesAlreadyPaused(false);
        if (state.IsTransitioningOrBusy || state.IsInCombat || state.IsPlayingTripleTriad || state.IsBoundByDuty)
        {
            Throttle(600);
            return;
        }

        RefreshCatalogNow();
        if (config.AutoRegisterDroppedCards && catalog.FindUnregisteredInventoryCard() is { } unreg)
        {
            if (state.TryUseInventoryItem(unreg.ItemId))
            {
                CardsRegisteredThisSession++;
                deckClient.ClearCache();
                logger.Info("Card", $"自动登记新幻卡：{unreg.Name} (#{unreg.CardId}, Item={unreg.ItemId})");
                Throttle(1800);
                return;
            }
        }

        AdvanceOrFinish();
    }

    private void AdvanceOrFinish()
    {
        ipc.DialogCompat.ReleaseAll();
        ipc.SirenTriad.SetAutoPlay(false);
        if (SingleTargetOnly)
        {
            Stop($"单目标任务结束：{CurrentTarget?.DisplayName ?? ""}");
            return;
        }
        CurrentTarget = null;
        EnterPhase(OrchestratorPhase.SelectingTarget, "切换下一采集目标…");
    }

    private void FuseAndAdvance(string key, string reason)
    {
        Fuses.MarkSkipped(key, reason);
        logger.Warn("Fuse", $"熔断跳过 [{key}]：{reason}");
        AdvanceOrFinish();
    }

    private void SyncManualSkips()
    {
        foreach (var k in config.ManualSkipKeys)
            Fuses.MarkSkipped(k, "用户手动跳过");
    }

    private void ResetTravelAndRouteState()
    {
        activeTravelPlan = null;
        travelTeleportIssued = false;
        travelAethernetIssued = false;
        travelAethernetCompleted = false;
        travelAethernetStartPos = Vector3.Zero;
        travelStepIssuedUtc = DateTime.MinValue;
        activeRoute = null;
        routeStepIndex = 0;
        routeStepDispatched = false;
        routeNavMeshWasReady = true;
        routeMountAttemptDone = false;
        routeMountStartedUtc = DateTime.MinValue;
        routePathAttempts = 0;
        navMeshWasReady = true;
        mountAttemptDone = false;
        mountAttemptStartedUtc = DateTime.MinValue;
        approachPathAttempts = 0;
        pathfindStartedUtc = DateTime.MinValue;
        pendingGroundAfterLanding = false;
        coverCheckedForApproach = false;
        stagedOutdoorLanding = null;
        activeLandingSector = -1;
        blockedLandingSectors.Clear();
        sectorEscapeCount = 0;
    }

    private string ResolveServiceUrl() =>
        !string.IsNullOrWhiteSpace(config.ServiceUrlOverride)
            ? config.ServiceUrlOverride.Trim()
            : ipc.SirenTriad.GetServiceUrl();

    private void EnterPhase(OrchestratorPhase next, string message)
    {
        if (Phase != next)
            logger.Info("Phase", $"{Phase} -> {next} | {message}");
        Phase = next;
        phaseEnteredUtc = DateTime.UtcNow;
        if (next == OrchestratorPhase.InteractingNpc)
        {
            lastInteractProgressUtc = DateTime.UtcNow;
            interactAttemptsWithoutUi = 0;
        }
        StatusMessage = message;
    }

    private TimeSpan PhaseElapsed => DateTime.UtcNow - phaseEnteredUtc;
    private void Throttle(int ms) => nextActionUtc = DateTime.UtcNow.AddMilliseconds(ms);

    private void CancelDeckTask()
    {
        deckCts?.Cancel();
        deckCts?.Dispose();
        deckCts = null;
        if (pendingDeckTask != null)
            _ = pendingDeckTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        pendingDeckTask = null;
        pendingDeckCacheKey = "";
    }

    public void Dispose()
    {
        Stop("插件卸载");
        deckClient.Dispose();
    }
}
