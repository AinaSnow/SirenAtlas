using SirenAtlas.Catalog;
using SirenAtlas.Core;
using SirenAtlas.Runtime;

namespace SirenAtlas.Automation;

/// <summary>
/// Standalone background runner for opening Triple Triad card packs from inventory,
/// registering newly dropped unowned cards, and stopping automatically based on user policy.
/// </summary>
public sealed class PackOpenerController(
    Configuration config,
    AtlasCatalog catalog,
    GameStateReader state,
    Orchestrator orchestrator,
    AtlasLogger logger)
{
    public bool Running { get; private set; }
    public uint TargetPackItemId { get; private set; }
    public int PacksOpened { get; private set; }
    public int CardsRegistered { get; private set; }
    public string StatusMessage { get; private set; } = "就绪";

    private PackOpenActionKind pendingAction = PackOpenActionKind.Wait;
    private uint pendingItemId;
    private int pendingBeforeCount;
    private string pendingLabel = "";
    private DateTime nextActionUtc = DateTime.MinValue;
    private int consecutiveStalls;
    private bool dirtyCatalog;

    public int GetTotalBagPackCount(uint targetPackItemId = 0)
    {
        if (!state.IsPlayerAvailable) return 0;
        var total = 0;
        foreach (var pack in ShopCatalogRules.AllTriadPacks)
        {
            if (targetPackItemId != 0 && pack.PackItemId != targetPackItemId) continue;
            total += state.GetItemCount(pack.PackItemId);
        }
        return total;
    }

    public int GetBagPackCount(uint packItemId) =>
        state.IsPlayerAvailable ? state.GetItemCount(packItemId) : 0;

    public void Start(uint targetPackItemId = 0)
    {
        if (!state.IsPlayerAvailable)
        {
            StatusMessage = "未登录角色，无法自动开卡包";
            logger.Warn("Pack", StatusMessage);
            return;
        }
        if (orchestrator.CampaignRunning)
        {
            StatusMessage = "主巡航正在运行，请先停止巡航再自动开卡包";
            logger.Warn("Pack", StatusMessage);
            return;
        }

        TargetPackItemId = targetPackItemId;
        PacksOpened = 0;
        CardsRegistered = 0;
        pendingAction = PackOpenActionKind.Wait;
        pendingItemId = 0;
        pendingBeforeCount = 0;
        pendingLabel = "";
        consecutiveStalls = 0;
        dirtyCatalog = false;
        nextActionUtc = DateTime.MinValue;
        Running = true;
        StatusMessage = "正在检查背包幻卡包…";
        logger.Info("Pack", $"启动自动开卡包（目标={(targetPackItemId == 0 ? "全部" : $"Item#{targetPackItemId}")}, 策略={config.PackOpenStopMode}, 顺手登记={config.AutoRegisterCardsWhileOpeningPacks}）");
    }

    public void Stop(string reason = "已手动停止开包")
    {
        var wasRunning = Running;
        Running = false;
        pendingAction = PackOpenActionKind.Wait;
        pendingItemId = 0;
        pendingBeforeCount = 0;
        pendingLabel = "";

        if (wasRunning)
        {
            StatusMessage = PacksOpened > 0 || CardsRegistered > 0
                ? $"{reason}（本次已开 {PacksOpened} 包，登记新卡 {CardsRegistered} 张）"
                : reason;
            logger.Info("Pack", StatusMessage);
            if (dirtyCatalog && state.IsPlayerAvailable)
            {
                dirtyCatalog = false;
                orchestrator.RefreshCatalogNow();
            }
        }
    }

    public void Tick()
    {
        if (!Running)
            return;

        if (!state.IsLoggedIn)
        {
            Stop("角色离线，自动停止开包");
            return;
        }
        if (orchestrator.CampaignRunning)
        {
            Stop("主巡航已启动，自动停止开包");
            return;
        }
        if (state.IsInCombat || state.IsPlayingTripleTriad)
        {
            Stop("进入战斗或幻卡对局，已自动停止开包");
            return;
        }

        // Wait cleanly while casting (opening pack / registering card) or zoning.
        if (state.IsTransitioningOrBusy)
            return;

        var now = DateTime.UtcNow;
        if (now < nextActionUtc)
            return;

        // Verify whether the previous UseItem actually consumed an item.
        if (pendingAction is PackOpenActionKind.OpenPack or PackOpenActionKind.RegisterCard && pendingItemId != 0)
        {
            var currentCount = state.GetItemCount(pendingItemId);
            if (currentCount < pendingBeforeCount)
            {
                consecutiveStalls = 0;
                dirtyCatalog = true;
                if (pendingAction == PackOpenActionKind.OpenPack)
                {
                    PacksOpened++;
                }
                else
                {
                    CardsRegistered++;
                    logger.Info("Pack", $"自动登记开出的新卡：{pendingLabel}");
                    orchestrator.RefreshCatalogNow();
                }
            }
            else
            {
                consecutiveStalls++;
            }

            pendingAction = PackOpenActionKind.Wait;
            pendingItemId = 0;
            pendingBeforeCount = 0;
            pendingLabel = "";
        }

        if (state.IsMounted)
        {
            StatusMessage = "等待下坐骑后再继续开卡包…";
            nextActionUtc = now.AddMilliseconds(500);
            return;
        }
        if (state.IsOccupiedByNpcOrEvent)
        {
            StatusMessage = "等待关闭商店或 NPC 对话窗口后再继续开卡包…";
            nextActionUtc = now.AddMilliseconds(500);
            return;
        }

        var invItems = state.ReadInventoryItemIds();
        var liveUnreg = catalog.FindLiveUnregisteredInventoryCard(invItems);
        (uint ItemId, string Name)? unregTuple = liveUnreg is { } u ? (u.ItemId, u.Name) : null;

        var bagPacks = new List<BagPackCandidate>(ShopCatalogRules.AllTriadPacks.Length);
        foreach (var pack in ShopCatalogRules.AllTriadPacks)
        {
            var count = state.GetItemCount(pack.PackItemId);
            if (count <= 0) continue;
            var statuses = catalog.BuildLivePackCardStatuses(pack.PackItemId, invItems);
            var summary = PackTooltipFormatter.Summarize(statuses);
            var name = catalog.GetPackLocalizedName(pack.PackItemId, pack.FallbackName);
            bagPacks.Add(new BagPackCandidate(pack.PackItemId, name, count, summary));
        }

        var decision = PackOpenerPolicy.Evaluate(
            unregTuple,
            bagPacks,
            TargetPackItemId,
            config.PackOpenStopMode,
            config.AutoRegisterCardsWhileOpeningPacks,
            state.GetFreeInventorySlots(),
            consecutiveStalls);

        switch (decision.Action)
        {
            case PackOpenActionKind.Complete:
                dirtyCatalog = true;
                Stop(decision.Reason);
                return;

            case PackOpenActionKind.StopBlocked:
                logger.Warn("Pack", decision.Reason);
                dirtyCatalog = true;
                Stop(decision.Reason);
                return;

            case PackOpenActionKind.RegisterCard:
            case PackOpenActionKind.OpenPack:
                var beforeCount = state.GetItemCount(decision.ItemId);
                if (beforeCount <= 0)
                {
                    nextActionUtc = now.AddMilliseconds(300);
                    return;
                }
                if (state.TryUseInventoryItem(decision.ItemId))
                {
                    pendingAction = decision.Action;
                    pendingItemId = decision.ItemId;
                    pendingBeforeCount = beforeCount;
                    pendingLabel = decision.Label;
                    StatusMessage = $"{decision.Reason}｜本次已开 {PacksOpened} 包，登记新卡 {CardsRegistered} 张";
                    nextActionUtc = now.AddMilliseconds(1350);
                }
                else
                {
                    consecutiveStalls++;
                    nextActionUtc = now.AddMilliseconds(700);
                }
                return;

            default:
                nextActionUtc = now.AddMilliseconds(400);
                return;
        }
    }
}
