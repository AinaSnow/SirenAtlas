using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using SirenAtlas.Core;

namespace SirenAtlas.Catalog;

public sealed record StaticShopCost(uint ItemId, string CurrencyName, uint CostCount);

public sealed record StaticShopCard(
    string Key,
    int CardId,
    ShopAcquisitionKind Kind,
    string CategoryLabel,
    uint ShopId,
    string PackName,
    bool IsPackExclusive,
    StaticShopCost[] Costs,
    uint ENpcDataId,
    string NpcName,
    uint TerritoryTypeId,
    uint MapId,
    string PlaceName,
    float WorldX,
    float WorldY,
    float WorldZ,
    bool HasWorldPosition,
    NpcAccessKind AccessKind,
    string? RouteId,
    uint[] RequiredQuestIds,
    uint RequiredUnlockLinkId,
    uint RequiredAchievementId,
    string RequiredAchievementName,
    uint PackItemId = 0);

internal static class ShopCatalogBuilder
{
    public static List<StaticShopCard> Build(
        IDataManager data,
        IReadOnlyDictionary<uint, int> itemIdToCardId,
        IReadOnlySet<int> validCardIds,
        IReadOnlySet<int> duelCardIds,
        IReadOnlySet<int> combatCardIds,
        Func<uint, bool, (NpcAccessKind Kind, string? RouteId)> classifyAccess,
        Func<uint, string> resolvePlaceName)
    {
        var result = new List<StaticShopCard>();

        var itemSheet = data.GetExcelSheet<Item>();
        var specialShopSheet = data.GetExcelSheet<SpecialShop>();
        var enpcBaseSheet = data.GetExcelSheet<ENpcBase>();
        var enpcResSheet = data.GetExcelSheet<ENpcResident>();
        var levelSheet = data.GetExcelSheet<Level>();
        if (itemSheet == null || specialShopSheet == null || enpcBaseSheet == null || enpcResSheet == null)
            return result;

        var fateShopSheet = data.GetExcelSheet<FateShop>();
        var preHandlerSheet = data.GetExcelSheet<PreHandler>();
        var topicSelectSheet = data.GetExcelSheet<TopicSelect>();
        var inclusionShopSheet = data.GetExcelSheet<InclusionShop>();
        var inclusionSeriesSheet = data.GetSubrowExcelSheet<InclusionShopSeries>();
        var customTalkSheet = data.GetExcelSheet<CustomTalk>();
        var customTalkNestSheet = data.GetSubrowExcelSheet<CustomTalkNestHandlers>();
        var achSheet = data.GetExcelSheet<Achievement>();

        // 1. Reverse map: SpecialShop RowId -> ENpcBase RowIds
        var shopToEnpcs = new Dictionary<uint, HashSet<uint>>();
        void LinkShop(uint shopId, uint enpcId)
        {
            if (shopId == 0 || enpcId == 0) return;
            if (!shopToEnpcs.TryGetValue(shopId, out var set))
            {
                set = [];
                shopToEnpcs[shopId] = set;
            }
            set.Add(enpcId);
        }

        foreach (var (shopId, enpcId) in ShopCatalogRules.ScriptDispatchedShopEnpcs)
            LinkShop(shopId, enpcId);

        if (fateShopSheet != null)
        {
            foreach (var fs in fateShopSheet)
            {
                if (fs.RowId == 0) continue;
                foreach (var ssRef in fs.SpecialShop)
                {
                    if (ssRef.RowId != 0)
                        LinkShop(ssRef.RowId, fs.RowId);
                }
            }
        }

        var handlerCache = new Dictionary<uint, HashSet<uint>>();
        HashSet<uint> ExpandHandler(uint rootId)
        {
            if (handlerCache.TryGetValue(rootId, out var cached))
                return cached;

            var found = new HashSet<uint>();
            var seen = new HashSet<uint>();
            var stack = new Stack<uint>();
            stack.Push(rootId);

            while (stack.Count > 0)
            {
                var id = stack.Pop();
                if (id == 0 || !seen.Add(id)) continue;
                found.Add(id);

                if (preHandlerSheet != null && preHandlerSheet.TryGetRow(id, out var ph) && ph.Target.RowId != 0)
                    stack.Push(ph.Target.RowId);

                if (topicSelectSheet != null && topicSelectSheet.TryGetRow(id, out var ts))
                {
                    foreach (var s in ts.Shop)
                        if (s.RowId != 0) stack.Push(s.RowId);
                }

                if (inclusionShopSheet != null && inclusionShopSheet.TryGetRow(id, out var inc))
                {
                    foreach (var catRef in inc.Category)
                    {
                        if (catRef.RowId == 0) continue;
                        var cat = catRef.ValueNullable;
                        if (cat is { InclusionShopSeries.RowId: > 0 }
                            && inclusionSeriesSheet != null
                            && inclusionSeriesSheet.TryGetRow(cat.Value.InclusionShopSeries.RowId, out var serCol))
                        {
                            foreach (var ser in serCol)
                                if (ser.SpecialShop.RowId != 0) stack.Push(ser.SpecialShop.RowId);
                        }
                    }
                }

                if (customTalkSheet != null && customTalkSheet.TryGetRow(id, out var ct))
                {
                    if (ct.SpecialLinks.RowId != 0)
                    {
                        stack.Push(ct.SpecialLinks.RowId);
                        if (customTalkNestSheet != null && customTalkNestSheet.TryGetRow(ct.SpecialLinks.RowId, out var nests))
                        {
                            foreach (var n in nests)
                                if (n.NestHandler.RowId != 0) stack.Push(n.NestHandler.RowId);
                        }
                    }
                    foreach (var sc in ct.Script)
                        if (sc.ScriptArg != 0) stack.Push(sc.ScriptArg);
                }

                if (fateShopSheet != null && fateShopSheet.TryGetRow(id, out var fs))
                {
                    foreach (var ssRef in fs.SpecialShop)
                        if (ssRef.RowId != 0) stack.Push(ssRef.RowId);
                }
            }

            handlerCache[rootId] = found;
            return found;
        }

        foreach (var eb in enpcBaseSheet)
        {
            foreach (var d in eb.ENpcData)
            {
                if (d.RowId == 0) continue;
                foreach (var targetId in ExpandHandler(d.RowId))
                    LinkShop(targetId, eb.RowId);
            }
        }

        // 2. Collect all ENpc world positions from Level (Type == 8)
        var enpcLocations = new Dictionary<uint, List<NpcPhaseLocation>>();
        if (levelSheet != null)
        {
            foreach (var lv in levelSheet)
            {
                if (lv.Type != 8 || lv.Object.RowId == 0) continue;
                if (!enpcLocations.TryGetValue(lv.Object.RowId, out var locs))
                {
                    locs = [];
                    enpcLocations[lv.Object.RowId] = locs;
                }
                if (!locs.Any(x => x.TerritoryTypeId == lv.Territory.RowId))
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

        (uint EnpcId, string Name, NpcPhaseLocation? Loc, NpcAccessKind Access, string? RouteId, int Rank) ResolveBestNpc(uint shopId)
        {
            if (!shopToEnpcs.TryGetValue(shopId, out var enpcs) || enpcs.Count == 0)
                return (0, "未知 NPC", null, NpcAccessKind.MissingLocation, null, -1);

            uint bestId = 0;
            string bestName = "未知 NPC";
            NpcPhaseLocation? bestLoc = null;
            var bestAccess = NpcAccessKind.MissingLocation;
            string? bestRoute = null;
            var bestRank = int.MinValue;

            foreach (var eid in enpcs.OrderBy(x => x))
            {
                var name = enpcResSheet.GetRowOrDefault(eid)?.Singular.ToString().Trim() ?? "";
                if (string.IsNullOrWhiteSpace(name)) name = $"NPC #{eid}";

                if (enpcLocations.TryGetValue(eid, out var locs) && locs.Count > 0)
                {
                    foreach (var loc in locs)
                    {
                        var (access, routeId) = classifyAccess(loc.TerritoryTypeId, true);
                        var rank = ShopCatalogRules.RankCandidateNpc(true, loc.TerritoryTypeId, access);
                        if (rank > bestRank)
                        {
                            bestRank = rank;
                            bestId = eid;
                            bestName = name;
                            bestLoc = loc;
                            bestAccess = access;
                            bestRoute = routeId;
                        }
                    }
                }
                else
                {
                    var rank = ShopCatalogRules.RankCandidateNpc(false, 0, NpcAccessKind.MissingLocation);
                    if (rank > bestRank)
                    {
                        bestRank = rank;
                        bestId = eid;
                        bestName = name;
                        bestLoc = null;
                        bestAccess = NpcAccessKind.MissingLocation;
                        bestRoute = null;
                    }
                }
            }

            return (bestId, bestName, bestLoc, bestAccess, bestRoute, bestRank);
        }

        // 3. Extract all permanent Direct Exchange cards from SpecialShop (deduplicated by CardId)
        var directByCard = new Dictionary<int, (StaticShopCard Card, int Rank)>();
        var packCostsFromShop = new Dictionary<uint, uint>();

        foreach (var ss in specialShopSheet)
        {
            if (ss.RowId == 0) continue;
            var attached = shopToEnpcs.GetValueOrDefault(ss.RowId);
            if (ShopCatalogRules.ShouldExcludeEventShop(ss.RequiredFestival.RowId, attached ?? []))
                continue;

            var npcResolved = ResolveBestNpc(ss.RowId);
            var placeName = npcResolved.Loc != null ? resolvePlaceName(npcResolved.Loc.TerritoryTypeId) : "未知区域";

            foreach (var entry in ss.Item)
            {
                var costs = new List<StaticShopCost>();
                foreach (var c in entry.ItemCosts)
                {
                    if (c.ItemCost.RowId == 0 || c.CurrencyCost == 0) continue;
                    var cname = FormatCurrencyName(itemSheet, c.ItemCost.RowId);
                    costs.Add(new StaticShopCost(c.ItemCost.RowId, cname, c.CurrencyCost));
                }
                if (costs.Count == 0) continue;

                foreach (var recv in entry.ReceiveItems)
                {
                    var recvItemId = recv.Item.RowId;
                    if (recvItemId == 0) continue;

                    // Capture live MGP cost for the 6 Gold Saucer Triad Packs
                    if (ss.RowId == ShopCatalogRules.GoldSaucerCardTraderShopId
                        && costs[0].ItemId == ShopCatalogRules.MgpItemId)
                    {
                        packCostsFromShop.TryAdd(recvItemId, costs[0].CostCount);
                    }

                    if (!itemIdToCardId.TryGetValue(recvItemId, out var cid) || !validCardIds.Contains(cid))
                        continue;

                    var quests = new List<uint>();
                    uint unlockLink = 0;
                    if (entry.Quest.RowId >= 65536) quests.Add(entry.Quest.RowId);
                    else if (entry.Quest.RowId > 0) unlockLink = entry.Quest.RowId;
                    if (ss.Quest.RowId >= 65536 && !quests.Contains(ss.Quest.RowId)) quests.Add(ss.Quest.RowId);

                    var achId = entry.AchievementUnlock.RowId;
                    var achName = achId != 0 ? achSheet?.GetRowOrDefault(achId)?.Name.ToString().Trim() ?? $"成就 #{achId}" : "";

                    var category = ShopCatalogRules.ClassifyCategory(ShopAcquisitionKind.DirectExchange, costs[0].ItemId);
                    var record = new StaticShopCard(
                        Key: $"shop:{cid}:{ss.RowId}",
                        CardId: cid,
                        Kind: ShopAcquisitionKind.DirectExchange,
                        CategoryLabel: category,
                        ShopId: ss.RowId,
                        PackName: "",
                        IsPackExclusive: false,
                        Costs: costs.ToArray(),
                        ENpcDataId: npcResolved.EnpcId,
                        NpcName: npcResolved.Name,
                        TerritoryTypeId: npcResolved.Loc?.TerritoryTypeId ?? 0u,
                        MapId: npcResolved.Loc?.MapId ?? 0u,
                        PlaceName: placeName,
                        WorldX: npcResolved.Loc?.WorldX ?? 0f,
                        WorldY: npcResolved.Loc?.WorldY ?? 0f,
                        WorldZ: npcResolved.Loc?.WorldZ ?? 0f,
                        HasWorldPosition: npcResolved.Loc != null,
                        AccessKind: npcResolved.Access,
                        RouteId: npcResolved.RouteId,
                        RequiredQuestIds: quests.ToArray(),
                        RequiredUnlockLinkId: unlockLink,
                        RequiredAchievementId: achId,
                        RequiredAchievementName: achName);

                    if (!directByCard.TryGetValue(cid, out var existing) || npcResolved.Rank > existing.Rank)
                        directByCard[cid] = (record, npcResolved.Rank);
                }
            }
        }

        foreach (var item in directByCard.Values.OrderBy(v => v.Card.CategoryLabel, StringComparer.Ordinal).ThenBy(v => v.Card.Costs[0].CostCount).ThenBy(v => v.Card.CardId))
            result.Add(item.Card);

        // 4. Add Gold Saucer MGP Triad Pack + Platinum Tournament Pack entries
        var directCardIds = directByCard.Keys.ToHashSet();
        var traderNpc = ResolveBestNpc(ShopCatalogRules.GoldSaucerCardTraderShopId);
        var traderPlace = traderNpc.Loc != null ? resolvePlaceName(traderNpc.Loc.TerritoryTypeId) : "金碟游乐场";
        var mgpName = FormatCurrencyName(itemSheet, ShopCatalogRules.MgpItemId);

        foreach (var pack in ShopCatalogRules.AllTriadPacks)
        {
            var packName = itemSheet.GetRowOrDefault(pack.PackItemId)?.Name.ToString().Trim();
            if (string.IsNullOrWhiteSpace(packName)) packName = pack.FallbackName;
            var packCost = pack.IsTournamentReward
                ? 0u
                : (packCostsFromShop.TryGetValue(pack.PackItemId, out var liveCost) ? liveCost : pack.FallbackMgpCost);
            var packCosts = pack.IsTournamentReward
                ? Array.Empty<StaticShopCost>()
                : new[] { new StaticShopCost(ShopCatalogRules.MgpItemId, mgpName, packCost) };

            foreach (var cid in pack.CardIds)
            {
                if (!validCardIds.Contains(cid)) continue;
                var isExclusive = !duelCardIds.Contains(cid) && !combatCardIds.Contains(cid) && !directCardIds.Contains(cid);
                result.Add(new StaticShopCard(
                    Key: $"pack:{cid}:{pack.PackItemId}",
                    CardId: cid,
                    Kind: ShopAcquisitionKind.CardPack,
                    CategoryLabel: pack.IsTournamentReward ? "大会卡包" : "MGP 卡包",
                    ShopId: pack.IsTournamentReward ? 0u : ShopCatalogRules.GoldSaucerCardTraderShopId,
                    PackName: packName,
                    IsPackExclusive: isExclusive,
                    Costs: packCosts,
                    ENpcDataId: pack.IsTournamentReward ? 0u : traderNpc.EnpcId,
                    NpcName: pack.IsTournamentReward ? "幻卡大赛 / 公开赛" : traderNpc.Name,
                    TerritoryTypeId: traderNpc.Loc?.TerritoryTypeId ?? 0u,
                    MapId: traderNpc.Loc?.MapId ?? 0u,
                    PlaceName: traderPlace,
                    WorldX: traderNpc.Loc?.WorldX ?? 0f,
                    WorldY: traderNpc.Loc?.WorldY ?? 0f,
                    WorldZ: traderNpc.Loc?.WorldZ ?? 0f,
                    HasWorldPosition: traderNpc.Loc != null,
                    AccessKind: traderNpc.Access,
                    RouteId: traderNpc.RouteId,
                    RequiredQuestIds: [],
                    RequiredUnlockLinkId: 0,
                    RequiredAchievementId: 0,
                    RequiredAchievementName: "",
                    PackItemId: pack.PackItemId));
            }
        }

        return result;
    }

    private static string FormatCurrencyName(Lumina.Excel.ExcelSheet<Item> itemSheet, uint itemId)
    {
        if (itemId == ShopCatalogRules.MgpItemId)
            return "MGP";
        var name = itemSheet.GetRowOrDefault(itemId)?.Name.ToString().Trim();
        return string.IsNullOrWhiteSpace(name) ? $"道具 #{itemId}" : name;
    }
}
