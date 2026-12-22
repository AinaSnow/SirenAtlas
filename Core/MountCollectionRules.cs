using System.Numerics;

namespace SirenAtlas.Core;

public enum MountCardSourceKind
{
    NpcDuel,
    CombatDuty,
    CombatFate,
    CombatManual,
    ShopDirect,
    ShopPack,
    TournamentPack,
    Achievement,
    StarterDeck,
    Other,
}

public sealed record CardAchievementSource(
    uint AchievementId,
    string Name,
    string Description,
    bool? IsComplete);

public sealed record MountCardSourceEntry(
    MountCardSourceKind Kind,
    string SourceLabel,
    string Detail,
    bool IsAutoActionable,
    int SortRank,
    NpcRecord? Npc = null,
    NpcAvailability NpcAvail = NpcAvailability.Completed,
    CombatTargetRecord? Combat = null,
    DutyExecutionPlan? DutyPlan = null,
    ShopCardRecord? Shop = null,
    CardAchievementSource? Achievement = null);

public sealed record MountCardProgressItem(
    CardEntry Card,
    MountCardSourceEntry PrimarySource,
    MountCardSourceEntry[] AllSources,
    bool CanAutoFarm,
    bool HasNpcSource,
    bool HasCombatSource,
    bool HasPrimaryShopOrPack,
    bool HasAchievementSource,
    bool IsManualOrLocked);

public sealed record MountCollectionSummary(
    int Total,
    int Owned,
    int Missing,
    int InBagUnregistered,
    int AutoFarmMissing,
    int NpcMissing,
    int CombatAutoMissing,
    int ShopDirectMissing,
    int PackMissing,
    int AchievementMissing,
    int ManualOrLockedMissing,
    MountCardProgressItem[] Items);

public static class MountCollectionRules
{
    public const ushort MaxMountOrder = 312;
    public const uint MountAchievementId = 2819;      // A Card in the Hand / 生粋のカードマニア
    public const uint MountQuestId = 69617;           // The Adventurer with All the Cards / カードコレクターへの贈り物
    public const uint MountId = 254;                  // Magicked Card / マジックカード
    public const uint MountQuestIssuerEnpcId = 1010448;
    public const uint MountQuestTerritoryId = 144;    // The Gold Saucer
    public const uint MountQuestMapId = 196;
    public static readonly Vector3 MountQuestIssuerPos = new(-54.0f, 1.6f, 30.7f);

    public static bool IsMountAchievementCard(CardEntry card) =>
        IsMountAchievementCard(card.Order, card.UiPriority);

    public static bool IsMountAchievementCard(ushort order, byte uiPriority) =>
        uiPriority == 0 && order is >= 1 and <= MaxMountOrder;

    public static MountCollectionSummary BuildSummary(
        IReadOnlyList<CardEntry> cards,
        IReadOnlyList<NpcRecord> npcs,
        IReadOnlyList<CombatTargetRecord> combats,
        IReadOnlyList<ShopCardRecord> shops,
        IReadOnlyDictionary<int, CardAchievementSource> achievementSources,
        IReadOnlySet<int> starterCardIds,
        int currentEtMinutes,
        SchedulerOptions options,
        FuseTracker fuses,
        uint currentTerritoryId)
    {
        var npcsByCard = new Dictionary<int, List<NpcRecord>>();
        foreach (var npc in npcs)
        {
            foreach (var r in npc.Rewards)
            {
                if (!npcsByCard.TryGetValue(r.CardId, out var list))
                {
                    list = [];
                    npcsByCard[r.CardId] = list;
                }
                list.Add(npc);
            }
        }

        var combatsByCard = new Dictionary<int, List<CombatTargetRecord>>();
        foreach (var c in combats)
        {
            foreach (var r in c.Rewards)
            {
                if (!combatsByCard.TryGetValue(r.CardId, out var list))
                {
                    list = [];
                    combatsByCard[r.CardId] = list;
                }
                list.Add(c);
            }
        }

        var shopsByCard = new Dictionary<int, List<ShopCardRecord>>();
        foreach (var s in shops)
        {
            if (!shopsByCard.TryGetValue(s.CardId, out var list))
            {
                list = [];
                shopsByCard[s.CardId] = list;
            }
            list.Add(s);
        }

        var mountCards = cards
            .Where(IsMountAchievementCard)
            .OrderBy(c => c.Order)
            .ThenBy(c => c.CardId)
            .ToList();

        var items = new List<MountCardProgressItem>(mountCards.Count);
        var owned = 0;
        var inBagUnreg = 0;
        var autoFarmMissing = 0;
        var npcMissing = 0;
        var combatAutoMissing = 0;
        var shopDirectMissing = 0;
        var packMissing = 0;
        var achievementMissing = 0;
        var manualOrLockedMissing = 0;

        foreach (var card in mountCards)
        {
            if (card.IsOwned) owned++;
            else if (card.InInventory) inBagUnreg++;

            var sources = new List<MountCardSourceEntry>();

            // 1. NPC duel sources
            if (npcsByCard.TryGetValue(card.CardId, out var npcList))
            {
                foreach (var npc in npcList)
                {
                    var avail = EvaluateNpcForCard(npc, card.IsOwned, currentEtMinutes, options, fuses, currentTerritoryId);
                    var autoOk = !card.IsOwned && avail is NpcAvailability.Ready or NpcAvailability.LockedUnlockable;
                    var rank = avail switch
                    {
                        NpcAvailability.Ready => 0,
                        NpcAvailability.LockedUnlockable => 3,
                        NpcAvailability.WaitingTimeWindow => 4,
                        NpcAvailability.Completed => 0,
                        _ => 8,
                    };
                    var winSuffix = npc.HasTimeWindow
                        ? $" · ET {EorzeaTime.FormatRawWindow(npc.StartTimeRaw, npc.EndTimeRaw)}"
                        : "";
                    sources.Add(new MountCardSourceEntry(
                        MountCardSourceKind.NpcDuel,
                        "NPC 对战",
                        $"{npc.Name}（{npc.PlaceName}）{winSuffix}",
                        autoOk,
                        rank,
                        Npc: npc,
                        NpcAvail: avail));
                }
            }

            // 2. Combat (Duty / FATE / Exploration / Manual)
            if (combatsByCard.TryGetValue(card.CardId, out var combatList))
            {
                foreach (var combat in combatList)
                {
                    if (combat.Tier == CombatAutomationTier.FateAuto)
                    {
                        var autoOk = !card.IsOwned && !fuses.IsSkipped(combat.Key) && combat.FateIds.Length > 0;
                        sources.Add(new MountCardSourceEntry(
                            MountCardSourceKind.CombatFate,
                            "FATE 直掉",
                            $"{combat.DisplayName}（{combat.ZoneName}）",
                            autoOk,
                            autoOk ? 1 : 10,
                            Combat: combat));
                    }
                    else if (combat.Tier == CombatAutomationTier.AutoDutyCandidate)
                    {
                        var plan = DutyModeSelector.Resolve(combat, options.DutySupportMinLevel, options.PreferTrustOverSupport);
                        var autoOk = !card.IsOwned && !fuses.IsSkipped(combat.Key) && combat.IsUnlocked && combat.AutoDutyHasPath && plan.CanAutoRun;
                        var modeHint = !combat.AutoDutyHasPath ? "无路径" : plan.DisplayLabel;
                        var lvText = combat.RequiredLevel > 0 ? $"Lv.{combat.RequiredLevel} · " : "";
                        sources.Add(new MountCardSourceEntry(
                            MountCardSourceKind.CombatDuty,
                            "副本掉落",
                            $"{combat.DisplayName}（{lvText}{modeHint}）",
                            autoOk,
                            autoOk ? 1 : 10,
                            Combat: combat,
                            DutyPlan: plan));
                    }
                    else
                    {
                        var label = combat.Tier == CombatAutomationTier.ExplorationZone ? "探索区/特殊" : "特殊战斗";
                        sources.Add(new MountCardSourceEntry(
                            MountCardSourceKind.CombatManual,
                            label,
                            combat.DisplayName,
                            false,
                            11,
                            Combat: combat));
                    }
                }
            }

            // 3. Shop direct exchange & Card Packs
            if (shopsByCard.TryGetValue(card.CardId, out var shopList))
            {
                foreach (var shop in shopList)
                {
                    if (shop.Kind == ShopAcquisitionKind.DirectExchange)
                    {
                        var rank = shop.IsUnlocked && shop.CanAfford ? 2
                            : shop.IsUnlocked ? 5
                            : 9;
                        var detail = shop.Costs.Length > 0
                            ? $"{shop.NpcName}（{shop.PlaceName}）· {shop.CostSummary}"
                            : $"{shop.NpcName}（{shop.PlaceName}）";
                        sources.Add(new MountCardSourceEntry(
                            MountCardSourceKind.ShopDirect,
                            $"兑换·{shop.CategoryLabel}",
                            detail,
                            false,
                            rank,
                            Shop: shop));
                    }
                    else if (shop.Costs.Length == 0)
                    {
                        sources.Add(new MountCardSourceEntry(
                            MountCardSourceKind.TournamentPack,
                            "大会卡包",
                            $"{shop.PackName}（大赛奖励）",
                            false,
                            12,
                            Shop: shop));
                    }
                    else
                    {
                        var packLabel = shop.IsPackExclusive ? "卡包(独占)" : "MGP 卡包";
                        sources.Add(new MountCardSourceEntry(
                            MountCardSourceKind.ShopPack,
                            packLabel,
                            $"{shop.PackName}（{shop.Costs[0].CostCount:N0} MGP/包）",
                            false,
                            shop.IsPackExclusive ? 6 : 7,
                            Shop: shop));
                    }
                }
            }

            // 4. Achievement reward
            if (achievementSources.TryGetValue(card.CardId, out var ach))
            {
                var detail = string.IsNullOrWhiteSpace(ach.Description)
                    ? ach.Name
                    : $"{ach.Name}：{ach.Description}";
                sources.Add(new MountCardSourceEntry(
                    MountCardSourceKind.Achievement,
                    "成就奖励",
                    detail,
                    false,
                    ach.IsComplete == true ? 2 : 7,
                    Achievement: ach));
            }

            // 5. Starter deck
            if (starterCardIds.Contains(card.CardId))
            {
                sources.Add(new MountCardSourceEntry(
                    MountCardSourceKind.StarterDeck,
                    "初始卡组",
                    "开启九宫幻卡后初始赠送",
                    false,
                    13));
            }

            // 6. Defensive fallback
            if (sources.Count == 0)
            {
                sources.Add(new MountCardSourceEntry(
                    MountCardSourceKind.Other,
                    "其他途径",
                    "见游戏内幻卡图鉴说明",
                    false,
                    14));
            }

            sources.Sort((a, b) =>
            {
                var c = a.SortRank.CompareTo(b.SortRank);
                if (c != 0) return c;
                return a.Kind.CompareTo(b.Kind);
            });

            var primary = sources[0];
            var canAutoFarm = !card.IsOwned && sources.Any(s => s.IsAutoActionable);
            var hasNpc = sources.Any(s => s.Kind == MountCardSourceKind.NpcDuel);
            var hasCombat = sources.Any(s => s.Kind is MountCardSourceKind.CombatDuty or MountCardSourceKind.CombatFate or MountCardSourceKind.CombatManual);
            var hasPrimaryShopOrPack = primary.Kind is MountCardSourceKind.ShopDirect or MountCardSourceKind.ShopPack or MountCardSourceKind.TournamentPack
                || sources.Any(s => s.Kind == MountCardSourceKind.ShopDirect || (s.Kind == MountCardSourceKind.ShopPack && s.Shop is { IsPackExclusive: true }));
            var hasAch = sources.Any(s => s.Kind == MountCardSourceKind.Achievement);
            var isManualOrLocked = !card.IsOwned && !canAutoFarm && IsSourceLockedOrManual(primary);

            if (!card.IsOwned)
            {
                if (canAutoFarm) autoFarmMissing++;

                switch (primary.Kind)
                {
                    case MountCardSourceKind.NpcDuel:
                        if (primary.IsAutoActionable || primary.NpcAvail == NpcAvailability.WaitingTimeWindow)
                            npcMissing++;
                        else
                            manualOrLockedMissing++;
                        break;
                    case MountCardSourceKind.CombatDuty:
                    case MountCardSourceKind.CombatFate:
                        if (primary.IsAutoActionable)
                            combatAutoMissing++;
                        else
                            manualOrLockedMissing++;
                        break;
                    case MountCardSourceKind.ShopDirect:
                        shopDirectMissing++;
                        break;
                    case MountCardSourceKind.ShopPack:
                    case MountCardSourceKind.TournamentPack:
                        packMissing++;
                        break;
                    case MountCardSourceKind.Achievement:
                        achievementMissing++;
                        break;
                    default:
                        manualOrLockedMissing++;
                        break;
                }
            }

            items.Add(new MountCardProgressItem(
                card,
                primary,
                sources.ToArray(),
                canAutoFarm,
                hasNpc,
                hasCombat,
                hasPrimaryShopOrPack,
                hasAch,
                isManualOrLocked));
        }

        return new MountCollectionSummary(
            Total: mountCards.Count,
            Owned: owned,
            Missing: mountCards.Count - owned,
            InBagUnregistered: inBagUnreg,
            AutoFarmMissing: autoFarmMissing,
            NpcMissing: npcMissing,
            CombatAutoMissing: combatAutoMissing,
            ShopDirectMissing: shopDirectMissing,
            PackMissing: packMissing,
            AchievementMissing: achievementMissing,
            ManualOrLockedMissing: manualOrLockedMissing,
            Items: items.ToArray());
    }

    public static bool MatchesFilter(MountCardProgressItem item, int filterIndex) => filterIndex switch
    {
        // 0 = 仅看缺卡
        0 => !item.Card.IsOwned,
        // 1 = 缺卡 · 可自动刷取（NPC + 副本/FATE）
        1 => !item.Card.IsOwned && item.CanAutoFarm,
        // 2 = 缺卡 · NPC 对战
        2 => !item.Card.IsOwned && item.HasNpcSource,
        // 3 = 缺卡 · 副本 / FATE / 特殊战斗
        3 => !item.Card.IsOwned && item.HasCombatSource,
        // 4 = 缺卡 · 商店直兑 / 独占卡包
        4 => !item.Card.IsOwned && item.HasPrimaryShopOrPack,
        // 5 = 缺卡 · 成就奖励
        5 => !item.Card.IsOwned && item.HasAchievementSource,
        // 6 = 缺卡 · 需手动 / 前置未解锁
        6 => !item.Card.IsOwned && item.IsManualOrLocked,
        // 7 = 全部 312 张（含已拥有）
        7 => true,
        // 8 = 已拥有
        8 => item.Card.IsOwned,
        _ => !item.Card.IsOwned,
    };

    public static bool MatchesSearch(MountCardProgressItem item, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        if (CardNumberHelper.MatchesCardQuery(query, item.Card.Name, item.Card.CardNumber))
            return true;

        var q = query.Trim();
        foreach (var src in item.AllSources)
        {
            if (src.SourceLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                || src.Detail.Contains(q, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static NpcAvailability EvaluateNpcForCard(
        NpcRecord npc,
        bool cardOwned,
        int currentEtMinutes,
        SchedulerOptions options,
        FuseTracker fuses,
        uint currentTerritoryId)
    {
        if (cardOwned)
            return NpcAvailability.Completed;

        // Evaluate against this card specifically (ignoring any unrelated TargetCardIds on options)
        var cardOpts = new SchedulerOptions
        {
            Mode = options.Mode,
            EnableQuestionableUnlock = options.EnableQuestionableUnlock,
            PrioritizeQuestionableUnlocks = options.PrioritizeQuestionableUnlocks,
            IncludeBattlehall = options.IncludeBattlehall,
            IncludeMultiAreaRoutes = options.IncludeMultiAreaRoutes,
            PreferUnsyncDuties = options.PreferUnsyncDuties,
            DutySupportMinLevel = options.DutySupportMinLevel,
            PreferTrustOverSupport = options.PreferTrustOverSupport,
            IncludeFateDrops = options.IncludeFateDrops,
            SkipCardsAvailableFromNpcInCombat = options.SkipCardsAvailableFromNpcInCombat,
            PlayerLevel = options.PlayerLevel,
            TargetCardIds = null,
        };
        return TargetScheduler.EvaluateNpc(npc, currentEtMinutes, cardOpts, fuses, currentTerritoryId);
    }

    private static bool IsSourceLockedOrManual(MountCardSourceEntry src) => src.Kind switch
    {
        MountCardSourceKind.NpcDuel => src.NpcAvail is NpcAvailability.LockedManual or NpcAvailability.ManualZoneNeeded or NpcAvailability.SkippedOrFused,
        MountCardSourceKind.CombatDuty => !src.IsAutoActionable,
        MountCardSourceKind.CombatFate => !src.IsAutoActionable,
        MountCardSourceKind.CombatManual => true,
        MountCardSourceKind.ShopDirect => src.Shop is { IsUnlocked: false },
        MountCardSourceKind.TournamentPack => true,
        MountCardSourceKind.Achievement => src.Achievement is not { IsComplete: true },
        MountCardSourceKind.StarterDeck => true,
        MountCardSourceKind.Other => true,
        _ => false,
    };
}
