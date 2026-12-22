using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using SirenAtlas.Core;
using TriadSheet = Lumina.Excel.Sheets.TripleTriad;

namespace SirenAtlas.Catalog;

public sealed class AtlasCatalog
{
    private static readonly string[] CanonicalRules =
    [
        "", "天选", "全明牌", "三明牌", "同数", "不胜不休", "加算", "随机",
        "秩序", "混乱", "逆转", "王牌杀手", "同类强化", "同类弱化", "交换", "选拔",
    ];

    private readonly IDataManager data;
    private readonly GameStateReader state;
    private readonly IPluginLog log;
    private readonly CombatSourceStore combatStore;
    private readonly RouteStore routeStore;

    // Static Lumina indices built once on load
    private readonly Dictionary<int, StaticCard> staticCards = [];
    private readonly Dictionary<uint, int> itemIdToCardId = [];
    private readonly List<StaticNpc> staticNpcs = [];
    private readonly List<StaticCombatTarget> staticCombats = [];
    private List<StaticShopCard> staticShopCards = [];
    private readonly Dictionary<uint, List<(int CardId, bool IsExclusive)>> staticPackEntries = [];
    private readonly Dictionary<int, StaticCardAchievement> staticCardAchievements = [];
    private readonly HashSet<int> staticStarterCardIds = [];
    private readonly HashSet<int> staticMountCardIds = [];
    private readonly Dictionary<uint, string> questNames = [];
    private readonly Dictionary<uint, QuestNodeInfo> questGraph = [];
    private readonly Dictionary<string, string> localizedRuleToCanonical = new(StringComparer.OrdinalIgnoreCase);

    // Live refreshed views
    public IReadOnlyList<CardEntry> Cards { get; private set; } = [];
    public IReadOnlyList<NpcRecord> Npcs { get; private set; } = [];
    public IReadOnlyList<CombatTargetRecord> CombatTargets { get; private set; } = [];
    public IReadOnlyList<ShopCardRecord> ShopCards { get; private set; } = [];
    public IReadOnlyList<string> ShopCategories { get; private set; } = [];
    public IReadOnlyDictionary<int, CardAchievementSource> CardAchievementSources { get; private set; } = new Dictionary<int, CardAchievementSource>();
    public IReadOnlySet<int> StarterCardIds => staticStarterCardIds;
    public IReadOnlySet<int> MountCardIds => staticMountCardIds;
    public DateTime LastRefreshUtc { get; private set; } = DateTime.MinValue;
    public int OwnedCardCount { get; private set; }
    public int TotalCardCount => staticCards.Count;
    public int MountOwnedCardCount { get; private set; }
    public int MountTotalCardCount => staticMountCardIds.Count;
    public bool? IsMountAchievementComplete { get; private set; }
    public bool IsMountQuestComplete { get; private set; }
    public string MountAchievementName { get; private set; } = "纯正的幻卡迷";
    public string MountAchievementDescription { get; private set; } = "收集 No.1 ～ No.312 全部幻卡";
    public string MountRewardName { get; private set; } = "魔法幻卡";
    public string MountQuestName { get; private set; } = "献给幻卡收藏家的礼物";
    public string MountQuestNpcName { get; private set; } = "金碟游乐场接待员";
    public string MountQuestPlaceName { get; private set; } = "金碟游乐场";
    public uint MountQuestIssuerEnpcId { get; private set; } = MountCollectionRules.MountQuestIssuerEnpcId;
    public uint MountQuestTerritoryId { get; private set; } = MountCollectionRules.MountQuestTerritoryId;
    public uint MountQuestMapId { get; private set; } = MountCollectionRules.MountQuestMapId;
    public Vector3 MountQuestPosition { get; private set; } = MountCollectionRules.MountQuestIssuerPos;
    public CombatSourceStore CombatSources => combatStore;
    public RouteStore Routes => routeStore;

    public AtlasCatalog(IDataManager data, GameStateReader state, string pluginDir, IPluginLog log)
    {
        this.data = data;
        this.state = state;
        this.log = log;
        combatStore = CombatSourceStore.LoadFromFile(Path.Combine(pluginDir, "Data", "combat_card_sources.json"));
        routeStore = RouteStore.LoadFromFile(Path.Combine(pluginDir, "Data", "special_routes.json"));
        BuildStaticIndices();
    }

    public string GetQuestName(uint questId) => questNames.GetValueOrDefault(questId) ?? $"任务 #{questId}";

    public string? TryResolveCanonicalRule(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var key = rawText.Trim();
        return localizedRuleToCanonical.TryGetValue(key, out var canonical) ? canonical : null;
    }

    public int[] GetOwnedCardIds() => Cards.Where(c => c.IsOwned).Select(c => c.CardId).ToArray();

    public CardEntry? FindUnregisteredInventoryCard() => Cards.FirstOrDefault(c => !c.IsOwned && c.InInventory && c.ItemId != 0);

    public (int CardId, uint ItemId, string Name)? FindLiveUnregisteredInventoryCard(IReadOnlySet<uint> inventoryItems)
    {
        foreach (var itemId in inventoryItems)
        {
            if (!itemIdToCardId.TryGetValue(itemId, out var cardId))
                continue;
            if (state.IsCardOwned(cardId))
                continue;
            var name = staticCards.TryGetValue(cardId, out var sc) ? sc.Name : $"卡牌 #{cardId}";
            return (cardId, itemId, name);
        }
        return null;
    }

    public string GetPackLocalizedName(uint packItemId, string fallback) =>
        staticShopCards.FirstOrDefault(s => s.Kind == ShopAcquisitionKind.CardPack && s.PackItemId == packItemId)?.PackName
        is { Length: > 0 } name ? name : fallback;

    public NpcRecord? FindNpc(uint triadRowId) => Npcs.FirstOrDefault(n => n.TriadRowId == triadRowId);

    public CombatTargetRecord? FindCombatTarget(string key) => CombatTargets.FirstOrDefault(c => c.Key == key);

    public PackCardStatus[] BuildLivePackCardStatuses(uint packItemId, IReadOnlySet<uint> inventoryItems)
    {
        if (!staticPackEntries.TryGetValue(packItemId, out var entries) || entries.Count == 0)
            return [];

        var list = new List<PackCardStatus>(entries.Count);
        foreach (var (cardId, isExclusive) in entries)
        {
            if (!staticCards.TryGetValue(cardId, out var sc))
                continue;
            var owned = state.IsCardOwned(cardId);
            var inBag = !owned && sc.ItemId != 0 && inventoryItems.Contains(sc.ItemId);
            list.Add(new PackCardStatus(sc.CardId, sc.Name, sc.Stars, owned, inBag, isExclusive, sc.CardNumber));
        }
        return list.ToArray();
    }

    public void Refresh(
        Func<uint, bool>? isAutoDutyPathAvailable = null,
        Func<uint, bool>? isQuestionableReadyOrSupported = null,
        Func<uint, bool>? isQuestUnobtainable = null,
        Func<uint, bool>? hasQuestionableQuestPath = null,
        Func<uint, string>? getQuestionableLockedReason = null)
    {
        var invItems = state.ReadInventoryItemIds();

        // 1. Cards
        var cardList = new List<CardEntry>(staticCards.Count);
        var cardMap = new Dictionary<int, CardEntry>(staticCards.Count);
        var owned = 0;
        var mountOwned = 0;
        foreach (var sc in staticCards.Values.OrderBy(c => c.CardId))
        {
            var isOwned = state.IsCardOwned(sc.CardId);
            if (isOwned)
            {
                owned++;
                if (staticMountCardIds.Contains(sc.CardId))
                    mountOwned++;
            }
            var inBag = sc.ItemId != 0 && invItems.Contains(sc.ItemId);
            var entry = new CardEntry(
                sc.CardId, sc.ItemId, sc.Name, sc.Stars, sc.CardTypeId,
                sc.Top, sc.Right, sc.Bottom, sc.Left, sc.SaleValue, isOwned, inBag,
                sc.Order, sc.UiPriority, sc.CardNumber);
            cardList.Add(entry);
            cardMap[sc.CardId] = entry;
        }
        Cards = cardList;
        OwnedCardCount = owned;
        MountOwnedCardCount = mountOwned;

        // 2. NPCs
        var npcList = new List<NpcRecord>(staticNpcs.Count);
        foreach (var sn in staticNpcs)
        {
            var rewards = sn.RewardCardIds
                .Where(cardMap.ContainsKey)
                .Select(cid =>
                {
                    var ce = cardMap[cid];
                    return new NpcRewardCard(ce.CardId, ce.ItemId, ce.Name, ce.IsOwned, ce.InInventory, ce.CardNumber);
                })
                .ToArray();

            var beaten = state.IsNpcBeaten(sn.TriadRowId);
            var resolution = QuestUnlockResolver.Resolve(
                sn.RequiredQuestIds,
                sn.RequireAllQuests,
                beaten,
                questGraph,
                state.IsQuestComplete,
                isQuestionableReadyOrSupported,
                isQuestUnobtainable,
                hasQuestionableQuestPath,
                getQuestionableLockedReason);

            npcList.Add(new NpcRecord(
                sn.TriadRowId,
                sn.ENpcDataId,
                sn.Name,
                sn.TerritoryTypeId,
                sn.MapId,
                sn.PlaceName,
                sn.WorldX,
                sn.WorldY,
                sn.WorldZ,
                sn.HasWorldPosition,
                sn.StartTimeRaw,
                sn.EndTimeRaw,
                sn.UsesRegionalRules,
                sn.FixedRules,
                sn.DeckCardIds,
                sn.RequiredQuestIds,
                sn.RequireAllQuests,
                sn.Fee,
                rewards,
                sn.AccessKind,
                sn.RouteId,
                resolution.IsUnlocked,
                resolution.IsQuestionableUnlockable,
                resolution.NextQuestId,
                beaten,
                sn.PhaseLocations,
                resolution.BlockReason));
        }
        Npcs = npcList;

        // 3. Combat targets (grouped by Duty CFC or FATE card)
        var combatList = new List<CombatTargetRecord>(staticCombats.Count);
        foreach (var sc in staticCombats)
        {
            var rewards = sc.RewardCardIds
                .Where(cardMap.ContainsKey)
                .Select(cid =>
                {
                    var ce = cardMap[cid];
                    return new NpcRewardCard(ce.CardId, ce.ItemId, ce.Name, ce.IsOwned, ce.InInventory, ce.CardNumber);
                })
                .ToArray();

            if (rewards.Length == 0) continue;

            var unlocked = sc.InstanceContentId == 0 || state.IsInstanceUnlocked(sc.InstanceContentId);
            var hasPath = sc.Tier == CombatAutomationTier.AutoDutyCandidate
                && sc.TerritoryTypeId != 0
                && isAutoDutyPathAvailable != null
                && isAutoDutyPathAvailable(sc.TerritoryTypeId);

            combatList.Add(new CombatTargetRecord(
                sc.Key,
                sc.Kind,
                sc.Tier,
                sc.ContentFinderConditionId,
                sc.TerritoryTypeId,
                sc.FateIds,
                sc.DisplayName,
                sc.ZoneName,
                sc.RequiredLevel,
                sc.AllowUndersized,
                unlocked,
                hasPath,
                rewards,
                sc.SupportsDutySupport,
                sc.SupportsTrust));
        }
        CombatTargets = combatList;

        // 4. Shop / Exchange & MGP Pack cards
        var currencyCounts = new Dictionary<uint, int>();
        int GetCachedCurrency(uint itemId)
        {
            if (currencyCounts.TryGetValue(itemId, out var c)) return c;
            c = state.GetItemCount(itemId);
            currencyCounts[itemId] = c;
            return c;
        }

        var shopList = new List<ShopCardRecord>(staticShopCards.Count);
        foreach (var sc in staticShopCards)
        {
            if (!cardMap.TryGetValue(sc.CardId, out var ce)) continue;
            var costs = sc.Costs
                .Select(c => new ShopCostItem(c.ItemId, c.CurrencyName, c.CostCount, GetCachedCurrency(c.ItemId)))
                .ToArray();
            var questUnlocked = sc.RequiredQuestIds.Length == 0 || sc.RequiredQuestIds.All(state.IsQuestComplete);
            var linkUnlocked = sc.RequiredUnlockLinkId == 0 || state.IsUnlockLinkUnlocked(sc.RequiredUnlockLinkId);
            var achUnlocked = sc.RequiredAchievementId == 0 ? (bool?)true : state.TryIsAchievementComplete(sc.RequiredAchievementId);

            shopList.Add(new ShopCardRecord(
                sc.Key,
                ce.CardId,
                ce.ItemId,
                ce.Name,
                ce.Stars,
                ce.IsOwned,
                ce.InInventory,
                sc.Kind,
                sc.CategoryLabel,
                sc.ShopId,
                sc.PackName,
                sc.IsPackExclusive,
                costs,
                sc.ENpcDataId,
                sc.NpcName,
                sc.TerritoryTypeId,
                sc.MapId,
                sc.PlaceName,
                sc.WorldX,
                sc.WorldY,
                sc.WorldZ,
                sc.HasWorldPosition,
                sc.AccessKind,
                sc.RouteId,
                sc.RequiredQuestIds,
                sc.RequiredUnlockLinkId,
                sc.RequiredAchievementId,
                sc.RequiredAchievementName,
                questUnlocked,
                linkUnlocked,
                achUnlocked,
                sc.PackItemId,
                ce.CardNumber));
        }
        ShopCards = shopList;

        // 5. Achievement-rewarded cards & 1-312 mount achievement / quest status
        var achSources = new Dictionary<int, CardAchievementSource>(staticCardAchievements.Count);
        foreach (var (cid, sa) in staticCardAchievements)
        {
            achSources[cid] = new CardAchievementSource(
                sa.AchievementId,
                sa.Name,
                sa.Description,
                state.TryIsAchievementComplete(sa.AchievementId));
        }
        CardAchievementSources = achSources;
        IsMountAchievementComplete = state.TryIsAchievementComplete(MountCollectionRules.MountAchievementId);
        IsMountQuestComplete = state.IsQuestComplete(MountCollectionRules.MountQuestId);

        LastRefreshUtc = DateTime.UtcNow;
    }

    private void BuildStaticIndices()
    {
        try
        {
            // Quests (display names + full prerequisite graph including OR-joins, QuestLock, Allied Society, Custom Delivery & Duty gates)
            var beastTribeSheet = data.GetExcelSheet<BeastTribe>();
            var satNpcSheet = data.GetExcelSheet<SatisfactionNpc>();
            var classJobSheet = data.GetExcelSheet<ClassJob>();
            var cfcSheetForQuests = data.GetExcelSheet<ContentFinderCondition>();
            var enpcResForSat = data.GetExcelSheet<ENpcResident>();

            var icToDutyName = new Dictionary<uint, string>();
            if (cfcSheetForQuests != null)
            {
                foreach (var cfc in cfcSheetForQuests)
                {
                    if (cfc.Content.RowId != 0 && !icToDutyName.ContainsKey(cfc.Content.RowId))
                    {
                        var nm = cfc.Name.ToString().Trim();
                        if (nm.Length > 0) icToDutyName[cfc.Content.RowId] = nm;
                    }
                }
            }

            var satNpcNames = new Dictionary<uint, string>();
            if (satNpcSheet != null && enpcResForSat != null)
            {
                foreach (var sat in satNpcSheet)
                {
                    if (sat.RowId == 0 || sat.Npc.RowId == 0) continue;
                    var nm = enpcResForSat.GetRowOrDefault(sat.Npc.RowId)?.Singular.ToString().Trim() ?? "";
                    if (nm.Length > 0) satNpcNames[sat.RowId] = nm;
                }
            }

            if (data.GetExcelSheet<Quest>() is { } questSheet)
            {
                foreach (var q in questSheet)
                {
                    var name = q.Name.ToString();
                    if (!string.IsNullOrWhiteSpace(name))
                        questNames[q.RowId] = name;

                    var prereqs = new List<uint>();
                    foreach (var p in q.PreviousQuest)
                    {
                        if (p.RowId != 0) prereqs.Add(p.RowId);
                    }

                    var locks = new List<uint>();
                    foreach (var l in q.QuestLock)
                    {
                        if (l.RowId != 0) locks.Add(l.RowId);
                    }

                    var duties = new List<string>();
                    foreach (var ic in q.InstanceContent)
                    {
                        if (ic.RowId != 0 && icToDutyName.TryGetValue(ic.RowId, out var dName))
                            duties.Add(dName);
                    }

                    var beastName = q.BeastTribe.RowId != 0
                        ? beastTribeSheet?.GetRowOrDefault(q.BeastTribe.RowId)?.Name.ToString().Trim() ?? ""
                        : "";
                    var beastRank = (byte)Math.Min(q.BeastReputationRank.RowId, byte.MaxValue);
                    var satName = q.SatisfactionNpc.RowId != 0
                        ? satNpcNames.GetValueOrDefault(q.SatisfactionNpc.RowId) ?? ""
                        : "";
                    var satLevel = q.SatisfactionLevel;
                    var reqJob = q.ClassJobRequired.RowId != 0
                        ? classJobSheet?.GetRowOrDefault(q.ClassJobRequired.RowId)?.Name.ToString().Trim() ?? ""
                        : "";

                    if (prereqs.Count > 0 || locks.Count > 0 || beastRank > 0 || satLevel > 0 || reqJob.Length > 0 || duties.Count > 0)
                    {
                        questGraph[q.RowId] = new QuestNodeInfo(
                            q.RowId,
                            prereqs.ToArray(),
                            q.PreviousQuestJoin != 2,
                            locks.ToArray(),
                            beastName,
                            beastRank,
                            satName,
                            satLevel,
                            reqJob,
                            duties.ToArray());
                    }
                }
            }

            // Localized TripleTriadRule names -> canonical rule names used by TTC_Siren
            foreach (var r in CanonicalRules)
            {
                if (!string.IsNullOrEmpty(r))
                    localizedRuleToCanonical[r] = r;
            }
            if (data.GetExcelSheet<TripleTriadRule>() is { } ruleSheet)
            {
                foreach (var rule in ruleSheet)
                {
                    if (rule.RowId == 0 || rule.RowId >= CanonicalRules.Length) continue;
                    var canonical = CanonicalRules[rule.RowId];
                    if (string.IsNullOrEmpty(canonical)) continue;
                    var localized = rule.Name.ToString().Trim();
                    if (!string.IsNullOrEmpty(localized))
                        localizedRuleToCanonical[localized] = canonical;
                }
            }

            // Item -> TripleTriadCard mapping (ItemUICategory 86 = Triple Triad Card)
            if (data.GetExcelSheet<Item>() is { } itemSheet)
            {
                foreach (var item in itemSheet)
                {
                    if (item.ItemUICategory.RowId == 86 && item.AdditionalData.RowId > 0)
                        itemIdToCardId[item.RowId] = (int)item.AdditionalData.RowId;
                }
            }

            var cardToItemId = new Dictionary<int, uint>();
            foreach (var kv in itemIdToCardId)
                cardToItemId.TryAdd(kv.Value, kv.Key);

            // Cards
            var cardSheet = data.GetExcelSheet<TripleTriadCard>();
            var cardResSheet = data.GetExcelSheet<TripleTriadCardResident>();
            if (cardSheet != null && cardResSheet != null)
            {
                foreach (var res in cardResSheet)
                {
                    if (res.Top == 0) continue;
                    var nameRow = cardSheet.GetRowOrDefault(res.RowId);
                    var name = nameRow?.Name.ToString() ?? $"Card #{res.RowId}";
                    var cardId = (int)res.RowId;
                    staticCards[cardId] = new StaticCard(
                        cardId,
                        cardToItemId.GetValueOrDefault(cardId),
                        name,
                        (byte)res.TripleTriadCardRarity.RowId,
                        (byte)res.TripleTriadCardType.RowId,
                        res.Top,
                        res.Right,
                        res.Bottom,
                        res.Left,
                        res.SaleValue,
                        res.Order,
                        res.UIPriority,
                        CardNumberHelper.Format(res.Order, res.UIPriority));

                    if (res.AcquisitionType.RowId == 1)
                        staticStarterCardIds.Add(cardId);
                    if (MountCollectionRules.IsMountAchievementCard(res.Order, res.UIPriority))
                        staticMountCardIds.Add(cardId);
                }
            }

            // Achievement-rewarded cards & 1-312 mount achievement / reward quest metadata
            if (data.GetExcelSheet<Achievement>() is { } achSheet)
            {
                foreach (var ach in achSheet)
                {
                    if (ach.RowId == 0) continue;
                    if (ach.RowId == MountCollectionRules.MountAchievementId)
                    {
                        var achName = ach.Name.ToString().Trim();
                        var achDesc = ach.Description.ToString().Trim();
                        if (achName.Length > 0) MountAchievementName = achName;
                        if (achDesc.Length > 0) MountAchievementDescription = achDesc;
                    }
                    if (ach.Item.RowId != 0 && itemIdToCardId.TryGetValue(ach.Item.RowId, out var cid))
                    {
                        staticCardAchievements.TryAdd(cid, new StaticCardAchievement(
                            ach.RowId,
                            ach.Name.ToString().Trim(),
                            ach.Description.ToString().Trim()));
                    }
                }
            }

            if (data.GetExcelSheet<Mount>() is { } mountSheet
                && mountSheet.TryGetRow(MountCollectionRules.MountId, out var mountRow))
            {
                var mountName = mountRow.Singular.ToString().Trim();
                if (mountName.Length > 0) MountRewardName = mountName;
            }

            if (data.GetExcelSheet<Quest>() is { } mountQuestSheet
                && mountQuestSheet.TryGetRow(MountCollectionRules.MountQuestId, out var mountQuest))
            {
                var qName = mountQuest.Name.ToString().Trim();
                if (qName.Length > 0) MountQuestName = qName;

                if (mountQuest.IssuerStart.RowId != 0)
                {
                    MountQuestIssuerEnpcId = mountQuest.IssuerStart.RowId;
                    var npcName = enpcResForSat?.GetRowOrDefault(mountQuest.IssuerStart.RowId)?.Singular.ToString().Trim() ?? "";
                    if (npcName.Length > 0) MountQuestNpcName = npcName;
                }

                if (mountQuest.IssuerLocation.RowId != 0
                    && data.GetExcelSheet<Level>() is { } mountLevelSheet
                    && mountLevelSheet.TryGetRow(mountQuest.IssuerLocation.RowId, out var lvRow)
                    && lvRow.Territory.RowId != 0)
                {
                    MountQuestTerritoryId = lvRow.Territory.RowId;
                    MountQuestMapId = lvRow.Map.RowId;
                    MountQuestPosition = new Vector3(lvRow.X, lvRow.Y, lvRow.Z);
                }
            }

            // ENpc -> TriadRowId
            var triadSheet = data.GetExcelSheet<TriadSheet>();
            var enpcBaseSheet = data.GetExcelSheet<ENpcBase>();
            var enpcResSheet = data.GetExcelSheet<ENpcResident>();
            var territorySheet = data.GetExcelSheet<TerritoryType>();
            var levelSheet = data.GetExcelSheet<Level>();
            MountQuestPlaceName = ResolveTerritoryPlaceName(territorySheet, MountQuestTerritoryId);

            if (triadSheet != null && enpcBaseSheet != null && enpcResSheet != null)
            {
                var validTriadIds = triadSheet.Where(r => r.RowId != 0).Select(r => r.RowId).ToHashSet();
                var triadToEnpc = new Dictionary<uint, (uint EnpcId, string Name)>();
                var enpcToTriad = new Dictionary<uint, uint>();

                foreach (var eb in enpcBaseSheet)
                {
                    foreach (var d in eb.ENpcData)
                    {
                        if (!validTriadIds.Contains(d.RowId)) continue;
                        enpcToTriad[eb.RowId] = d.RowId;
                        if (!triadToEnpc.ContainsKey(d.RowId))
                        {
                            var name = enpcResSheet.GetRowOrDefault(eb.RowId)?.Singular.ToString().Trim() ?? "";
                            if (name.Length > 0)
                                triadToEnpc[d.RowId] = (eb.RowId, name);
                        }
                        break;
                    }
                }

                // Level locations for ENpcs (Type == 8) — keep ALL phase variants (e.g. Doman Enclave 682/739/759)
                var npcPositions = new Dictionary<uint, List<NpcPhaseLocation>>();
                if (levelSheet != null)
                {
                    foreach (var lv in levelSheet)
                    {
                        if (lv.Type != 8) continue;
                        if (!enpcToTriad.TryGetValue(lv.Object.RowId, out var tid)) continue;
                        if (!npcPositions.TryGetValue(tid, out var locs))
                        {
                            locs = [];
                            npcPositions[tid] = locs;
                        }
                        if (!locs.Any(x => x.ENpcDataId == lv.Object.RowId && x.TerritoryTypeId == lv.Territory.RowId))
                        {
                            locs.Add(new NpcPhaseLocation(
                                lv.Object.RowId,
                                lv.Territory.RowId,
                                lv.Map.RowId,
                                lv.X,
                                lv.Y,
                                lv.Z));
                        }
                    }
                }

                foreach (var row in triadSheet)
                {
                    if (row.RowId == 0 || !triadToEnpc.TryGetValue(row.RowId, out var enpcInfo))
                        continue;

                    var deckIds = row.TripleTriadCardFixed.Concat(row.TripleTriadCardVariable)
                        .Select(c => (int)c.RowId)
                        .Where(id => id > 0)
                        .Distinct()
                        .Order()
                        .ToArray();
                    if (deckIds.Length == 0) continue;

                    var rewardCardIds = new List<int>();
                    foreach (var itemRef in row.ItemPossibleReward)
                    {
                        if (itemRef.RowId == 0) continue;
                        if (itemIdToCardId.TryGetValue(itemRef.RowId, out var cid))
                            rewardCardIds.Add(cid);
                    }

                    // Keep NPCs that actually drop cards
                    if (rewardCardIds.Count == 0) continue;

                    var fixedRules = new List<string>();
                    foreach (var ruleRef in row.TripleTriadRule)
                    {
                        if (ruleRef.RowId > 0 && ruleRef.RowId < CanonicalRules.Length)
                            fixedRules.Add(CanonicalRules[ruleRef.RowId]);
                    }

                    var quests = new List<uint>();
                    foreach (var qRef in row.PreviousQuest)
                    {
                        if (qRef.RowId != 0) quests.Add(qRef.RowId);
                    }

                    var hasPos = npcPositions.TryGetValue(row.RowId, out var phaseList) && phaseList.Count > 0;
                    var primaryLoc = hasPos ? phaseList![0] : null;
                    var territoryId = primaryLoc?.TerritoryTypeId ?? 0u;
                    var placeName = ResolveTerritoryPlaceName(territorySheet, territoryId);
                    var (accessKind, routeId) = ClassifyAccess(territoryId, hasPos);

                    staticNpcs.Add(new StaticNpc(
                        row.RowId,
                        primaryLoc?.ENpcDataId ?? enpcInfo.EnpcId,
                        enpcInfo.Name,
                        territoryId,
                        primaryLoc?.MapId ?? 0u,
                        placeName,
                        primaryLoc?.WorldX ?? 0f,
                        primaryLoc?.WorldY ?? 0f,
                        primaryLoc?.WorldZ ?? 0f,
                        hasPos,
                        row.StartTime,
                        row.EndTime,
                        row.UsesRegionalRules,
                        fixedRules.Distinct().ToArray(),
                        deckIds,
                        quests.ToArray(),
                        row.PreviousQuestJoin == 1,
                        row.Fee,
                        rewardCardIds.Distinct().ToArray(),
                        accessKind,
                        routeId,
                        hasPos ? phaseList!.ToArray() : []));
                }
            }

            // Combat drop sources (join JSON supplement with Lumina ContentFinderCondition / TerritoryType / Fate)
            BuildCombatTargets(territorySheet);

            // Shop / Exchange & MGP Pack cards (Lumina SpecialShop + FateShop + Gold Saucer MGP packs)
            var validCardIds = staticCards.Keys.ToHashSet();
            var duelCardIds = staticNpcs.SelectMany(n => n.RewardCardIds).ToHashSet();
            var combatCardIds = staticCombats.SelectMany(c => c.RewardCardIds).ToHashSet();
            staticShopCards = ShopCatalogBuilder.Build(
                data,
                itemIdToCardId,
                validCardIds,
                duelCardIds,
                combatCardIds,
                ClassifyAccess,
                tid => ResolveTerritoryPlaceName(territorySheet, tid));

            staticPackEntries.Clear();
            foreach (var sc in staticShopCards)
            {
                if (sc.Kind != ShopAcquisitionKind.CardPack || sc.PackItemId == 0) continue;
                if (!staticPackEntries.TryGetValue(sc.PackItemId, out var list))
                {
                    list = [];
                    staticPackEntries[sc.PackItemId] = list;
                }
                list.Add((sc.CardId, sc.IsPackExclusive));
            }

            var categoryOrder = new[]
            {
                "金碟 MGP", "MGP 卡包", "大会卡包", "双色宝石", "友好部族", "宇宙探索",
                "同盟徽章", "博兹雅", "重建苍天街", "无人岛", "PvP 狼印", "新月岛", "极神图腾", "其他兑换",
            };
            var presentCats = staticShopCards.Select(s => s.CategoryLabel).ToHashSet(StringComparer.Ordinal);
            ShopCategories = categoryOrder.Where(presentCats.Contains)
                .Concat(presentCats.Where(c => !categoryOrder.Contains(c, StringComparer.Ordinal)).OrderBy(c => c, StringComparer.Ordinal))
                .ToArray();

            log.Info($"SirenAtlas catalog built: {staticCards.Count} cards, {staticNpcs.Count} drop NPCs, {staticCombats.Count} combat targets, {staticShopCards.Count} shop entries.");
        }
        catch (Exception ex)
        {
            log.Error(ex, "Failed to build SirenAtlas static catalog");
        }
    }

    private void BuildCombatTargets(Lumina.Excel.ExcelSheet<TerritoryType>? territorySheet)
    {
        var cfcSheet = data.GetExcelSheet<ContentFinderCondition>();
        var fateSheet = data.GetExcelSheet<Fate>();
        var dawnSheet = data.GetExcelSheet<DawnContent>();
        var dawnTrustByCfc = new Dictionary<uint, bool>();
        if (dawnSheet != null)
        {
            foreach (var dc in dawnSheet)
            {
                if (dc.Content.RowId != 0)
                    dawnTrustByCfc[dc.Content.RowId] = dc.Unknown13;
            }
        }

        // Group duty drops by ContentFinderConditionId so a dungeon dropping 2 cards is 1 target
        var dutyGroups = new Dictionary<uint, (string Kind, CombatAutomationTier Tier, List<int> CardIds, string FallbackName)>();

        foreach (var entry in combatStore.Data.Entries)
        {
            foreach (var src in entry.Sources)
            {
                var tier = CombatSourceStore.ParseTier(src.AutomationTier);
                if (src.ContentFinderConditionId > 0)
                {
                    if (!dutyGroups.TryGetValue(src.ContentFinderConditionId, out var g))
                    {
                        g = (src.Kind, tier, [], src.TextEn);
                        dutyGroups[src.ContentFinderConditionId] = g;
                    }
                    if (!g.CardIds.Contains(entry.CardId))
                        g.CardIds.Add(entry.CardId);
                }
                else if (tier == CombatAutomationTier.FateAuto)
                {
                    var zoneName = ResolveTerritoryPlaceName(territorySheet, src.TerritoryTypeId);
                    var fateNames = src.FateIds
                        .Select(fid => fateSheet?.GetRowOrDefault(fid)?.Name.ToString())
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .ToArray();
                    var displayName = fateNames.Length > 0 ? string.Join(" / ", fateNames) : src.TextEn;
                    staticCombats.Add(new StaticCombatTarget(
                        TargetScheduler.FateKey(entry.CardId),
                        src.Kind,
                        tier,
                        0,
                        0,
                        src.TerritoryTypeId,
                        src.FateIds.ToArray(),
                        displayName,
                        zoneName,
                        0,
                        false,
                        [entry.CardId]));
                }
                else
                {
                    staticCombats.Add(new StaticCombatTarget(
                        $"special:{entry.CardId}:{src.Kind}",
                        src.Kind,
                        tier,
                        0,
                        0,
                        src.TerritoryTypeId,
                        [],
                        src.TextEn,
                        src.Kind,
                        0,
                        false,
                        [entry.CardId]));
                }
            }
        }

        foreach (var (cfcId, g) in dutyGroups.OrderBy(kv => kv.Key))
        {
            var cfc = cfcSheet?.GetRowOrDefault(cfcId);
            var displayName = cfc?.Name.ToString();
            if (string.IsNullOrWhiteSpace(displayName)) displayName = g.FallbackName;
            var territoryId = cfc?.TerritoryType.RowId ?? 0u;
            var instanceContentId = cfc?.Content.RowId ?? 0u;
            var reqLevel = cfc?.ClassJobLevelRequired ?? (byte)0;
            var allowUndersized = cfc?.AllowUndersized ?? false;
            var supportsDutySupport = dawnTrustByCfc.TryGetValue(cfcId, out var supportsTrust);
            var zoneName = ResolveTerritoryPlaceName(territorySheet, territoryId);

            staticCombats.Add(new StaticCombatTarget(
                TargetScheduler.DutyKey(cfcId),
                g.Kind,
                g.Tier,
                cfcId,
                instanceContentId,
                territoryId,
                [],
                displayName,
                zoneName,
                reqLevel,
                allowUndersized,
                g.CardIds.ToArray(),
                supportsDutySupport,
                supportsTrust));
        }
    }

    private (NpcAccessKind Kind, string? RouteId) ClassifyAccess(uint territoryId, bool hasPos)
    {
        if (territoryId == 0) return (NpcAccessKind.MissingLocation, null);
        if (routeStore.IsBattlehall(territoryId)) return (NpcAccessKind.Battlehall, null);
        if (routeStore.IsManualZone(territoryId, out _)) return (NpcAccessKind.ManualZone, null);
        if (routeStore.FindRouteForTerritory(territoryId) is { } route) return (NpcAccessKind.MultiAreaRoute, route.Id);
        return hasPos ? (NpcAccessKind.Direct, null) : (NpcAccessKind.MissingLocation, null);
    }

    private static string ResolveTerritoryPlaceName(Lumina.Excel.ExcelSheet<TerritoryType>? sheet, uint territoryId)
    {
        if (sheet == null || territoryId == 0) return "未知区域";
        var row = sheet.GetRowOrDefault(territoryId);
        var name = row?.PlaceName.ValueNullable?.Name.ToString();
        return string.IsNullOrWhiteSpace(name) ? $"区域 #{territoryId}" : name;
    }

    private sealed record StaticCard(
        int CardId, uint ItemId, string Name, byte Stars, byte CardTypeId,
        byte Top, byte Right, byte Bottom, byte Left, ushort SaleValue,
        ushort Order, byte UiPriority, string CardNumber);

    private sealed record StaticCardAchievement(uint AchievementId, string Name, string Description);

    private sealed record StaticNpc(
        uint TriadRowId, uint ENpcDataId, string Name,
        uint TerritoryTypeId, uint MapId, string PlaceName,
        float WorldX, float WorldY, float WorldZ, bool HasWorldPosition,
        ushort StartTimeRaw, ushort EndTimeRaw, bool UsesRegionalRules,
        string[] FixedRules, int[] DeckCardIds, uint[] RequiredQuestIds,
        bool RequireAllQuests, ushort Fee, int[] RewardCardIds,
        NpcAccessKind AccessKind, string? RouteId, NpcPhaseLocation[] PhaseLocations);

    private sealed record StaticCombatTarget(
        string Key, string Kind, CombatAutomationTier Tier,
        uint ContentFinderConditionId, uint InstanceContentId, uint TerritoryTypeId,
        uint[] FateIds, string DisplayName, string ZoneName,
        byte RequiredLevel, bool AllowUndersized, int[] RewardCardIds,
        bool SupportsDutySupport = false, bool SupportsTrust = false);
}
