namespace SirenAtlas.Core;

public sealed record TriadPackDefinition(
    uint PackItemId,
    uint FallbackMgpCost,
    string FallbackName,
    string ShortLabel,
    int[] CardIds,
    bool IsTournamentReward = false);

public static class ShopCatalogRules
{
    public const uint GoldSaucerCardTraderShopId = 1769545;
    public const uint GoldSaucerTerritoryId = 144;
    public const uint BattlehallTerritoryId = 579;
    public const uint MgpItemId = 29;

    // The 3 permanent Itinerant Moogle ENpcs (Moogle Treasure Trove event shops).
    // Even between events, their leftover exchange shops have RequiredFestival == 0,
    // so identifying them by ENpcBase RowId keeps filtering 100% language-agnostic.
    public static readonly HashSet<uint> ItinerantMoogleEnpcIds = [1009433, 1009434, 1009435];

    // SpecialShops dispatched purely by server CustomTalk scripts (no FateShop / ENpcData direct link).
    // Values are real Lumina ENpcBase RowIds so names and coordinates remain 100% localized from Lumina.
    public static readonly IReadOnlyDictionary<uint, uint> ScriptDispatchedShopEnpcs = new Dictionary<uint, uint>
    {
        [1769959] = 1027385, // Shadowbringers Bicolor Gemstone Trader - Lakeland
        [1769960] = 1027497, // Shadowbringers Bicolor Gemstone Trader - Kholusia
        [1769962] = 1027665, // Shadowbringers Bicolor Gemstone Trader - Il Mheg
        [1769963] = 1027709, // Shadowbringers Bicolor Gemstone Trader - The Rak'tika Greatwood
        [1769964] = 1027766, // Shadowbringers Bicolor Gemstone Trader - The Tempest
        [1770601] = 1043463, // Island Sanctuary - Horrendous Hoarder (Unnamed Island)
    };

    // The 6 purchasable Gold Saucer MGP Triad Packs (sold by Card Trader SS#1769545).
    // Localized pack names and live MGP prices are read from Lumina Item/SpecialShop when available.
    public static readonly TriadPackDefinition[] MgpTriadPacks =
    [
        new(10128, 520,  "青铜幻卡包", "青铜包", [4, 5, 8, 11, 12, 24, 25, 26, 27, 38, 147, 156, 157, 159, 162]),
        new(10129, 1150, "白银幻卡包", "白银包", [14, 15, 16, 17, 19, 21, 40, 41, 42, 43, 50, 56, 57, 129]),
        new(10130, 2160, "黄金幻卡包", "黄金包", [28, 29, 30, 34, 51, 53, 54, 55, 58, 65, 66, 67, 68, 76, 122]),
        new(13380, 8000, "秘银幻卡包", "秘银包", [39, 52, 70, 72, 73, 108, 109, 113, 123]),
        new(17702, 2160, "帝国幻卡包", "帝国包", [119, 171, 172, 175, 176, 180]),
        new(28652, 3240, "梦幻幻卡包", "梦幻包", [260, 261, 262, 263, 267, 273, 275, 277, 278, 280, 281]),
    ];

    // Tournament reward pack (bi-weekly & open tournaments, not sold for MGP).
    public static readonly TriadPackDefinition PlatinumTriadPack =
        new(10077, 0, "白金幻卡包", "白金包", [51, 55, 57, 59, 60, 63, 69, 71, 77, 80, 138, 153], IsTournamentReward: true);

    public static readonly TriadPackDefinition[] AllTriadPacks =
    [
        .. MgpTriadPacks,
        PlatinumTriadPack,
    ];

    public static bool ShouldExcludeEventShop(uint requiredFestivalId, IReadOnlyCollection<uint> attachedEnpcIds)
    {
        if (requiredFestivalId != 0)
            return true;
        if (attachedEnpcIds.Count > 0 && attachedEnpcIds.All(ItinerantMoogleEnpcIds.Contains))
            return true;
        return false;
    }

    public static string ClassifyCategory(ShopAcquisitionKind kind, uint primaryCostItemId)
    {
        if (kind == ShopAcquisitionKind.CardPack)
            return "MGP 卡包";

        return primaryCostItemId switch
        {
            29 => "金碟 MGP",
            26807 => "双色宝石",
            27 => "同盟徽章",
            25 => "PvP 狼印",
            28063 => "重建苍天街",
            31135 => "博兹雅",
            37549 => "无人岛",
            45690 => "宇宙探索",
            51977 => "新月岛",
            36657 or 37854 or 46178 or 48084 => "友好部族",
            29001 or 32132 or 33480 => "极神图腾",
            _ => "其他兑换",
        };
    }

    public static int RankCandidateNpc(bool hasWorldPosition, uint territoryTypeId, NpcAccessKind accessKind)
    {
        var score = 0;
        if (hasWorldPosition) score += 100;
        if (territoryTypeId != 0 && territoryTypeId != BattlehallTerritoryId) score += 50;
        score += accessKind switch
        {
            NpcAccessKind.Direct => 30,
            NpcAccessKind.MultiAreaRoute => 20,
            NpcAccessKind.ManualZone => 10,
            NpcAccessKind.Battlehall => 5,
            _ => 0,
        };
        if (territoryTypeId == GoldSaucerTerritoryId) score += 10;
        return score;
    }

    public static bool MatchesShopFilter(ShopCardRecord item, int filterIndex) => filterIndex switch
    {
        // 0 = 全部缺卡（直接兑换 + 独占卡包）
        0 => !item.IsOwned && (item.Kind == ShopAcquisitionKind.DirectExchange || item.IsPackExclusive),
        // 1 = 缺卡且当前可立即兑换（已解锁 + 货币足够，含直接兑换与独占卡包）
        1 => !item.IsOwned
            && (item.Kind == ShopAcquisitionKind.DirectExchange || item.IsPackExclusive)
            && item.IsUnlocked
            && item.CanAfford,
        // 2 = 仅直接兑换（全部）
        2 => item.Kind == ShopAcquisitionKind.DirectExchange,
        // 3 = 仅卡包（缺卡，含可替代掉落）
        3 => item.Kind == ShopAcquisitionKind.CardPack && !item.IsOwned,
        // 4 = 仅卡包（全部，含已拥有与可替代掉落）
        4 => item.Kind == ShopAcquisitionKind.CardPack,
        // 5 = 前置未解锁（缺卡）
        5 => !item.IsOwned && !item.IsUnlocked,
        // 6 = 已拥有（直接兑换 + 独占卡包）
        6 => item.IsOwned && (item.Kind == ShopAcquisitionKind.DirectExchange || item.IsPackExclusive),
        // 7 = 全部（含已拥有，直接兑换 + 独占卡包）
        _ => item.Kind == ShopAcquisitionKind.DirectExchange || item.IsPackExclusive,
    };
}
