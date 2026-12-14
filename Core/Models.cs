using System.Numerics;
using System.Text.Json.Serialization;

namespace SirenAtlas.Core;

public enum CollectionTrack
{
    NpcDuel,
    CombatDuty,
    CombatFate,
    NpcShop,
}

public enum CampaignMode
{
    NpcOnly,
    CombatOnly,
    NpcThenCombat,
}

public enum NpcAccessKind
{
    Direct,
    MultiAreaRoute,
    Battlehall,
    ManualZone,
    MissingLocation,
}

public enum NpcAvailability
{
    Completed,
    Ready,
    WaitingTimeWindow,
    LockedUnlockable,
    LockedManual,
    ManualZoneNeeded,
    SkippedOrFused,
}

public enum CombatAutomationTier
{
    AutoDutyCandidate,
    FateAuto,
    ExplorationZone,
    Manual,
}

public enum DutyRunMode
{
    Auto,
    Unsync,
    Support,
    Trust,
}

public static class CardNumberHelper
{
    public static string Format(ushort order, byte uiPriority)
    {
        if (order == 0) return "";
        return uiPriority > 0 ? $"Ex.{order}" : $"No.{order}";
    }

    public static string FormatDisplay(string? cardNumber, string cardName) =>
        string.IsNullOrEmpty(cardNumber) ? cardName : $"{cardNumber} {cardName}";

    public static bool MatchesCardQuery(string query, string cardName, string? cardNumber)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var q = query.Trim();
        if (cardName.Contains(q, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.IsNullOrEmpty(cardNumber))
            return false;
        if (cardNumber.Contains(q, StringComparison.OrdinalIgnoreCase))
            return true;

        // Also match dot-stripped queries such as "ex9" -> "Ex.9" or "no134" -> "No.134".
        var compactNumber = cardNumber.Replace(".", "", StringComparison.Ordinal);
        var compactQuery = q.Replace(".", "", StringComparison.Ordinal).Replace("#", "", StringComparison.Ordinal);
        return compactQuery.Length > 0 && compactNumber.Contains(compactQuery, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record CardEntry(
    int CardId,
    uint ItemId,
    string Name,
    byte Stars,
    byte CardTypeId,
    byte Top,
    byte Right,
    byte Bottom,
    byte Left,
    ushort SaleValue,
    bool IsOwned,
    bool InInventory,
    ushort Order = 0,
    byte UiPriority = 0,
    string CardNumber = "");

public sealed record NpcRewardCard(int CardId, uint ItemId, string Name, bool IsOwned, bool InInventory, string CardNumber = "");

public sealed record NpcPhaseLocation(
    uint ENpcDataId,
    uint TerritoryTypeId,
    uint MapId,
    float WorldX,
    float WorldY,
    float WorldZ);

public sealed record NpcRecord(
    uint TriadRowId,
    uint ENpcDataId,
    string Name,
    uint TerritoryTypeId,
    uint MapId,
    string PlaceName,
    float WorldX,
    float WorldY,
    float WorldZ,
    bool HasWorldPosition,
    ushort StartTimeRaw,
    ushort EndTimeRaw,
    bool UsesRegionalRules,
    string[] FixedRules,
    int[] DeckCardIds,
    uint[] RequiredQuestIds,
    bool RequireAllQuests,
    ushort Fee,
    NpcRewardCard[] Rewards,
    NpcAccessKind AccessKind,
    string? RouteId,
    bool IsUnlocked,
    bool IsQuestionableUnlockable,
    uint NextUnlockQuestId,
    bool BeatenOnce,
    NpcPhaseLocation[]? PhaseLocations = null,
    string UnlockBlockReason = "")
{
    public int MissingCardCount => Rewards.Count(r => !r.IsOwned);
    public bool HasMissingCards => MissingCardCount > 0;
    public bool HasTimeWindow => StartTimeRaw != EndTimeRaw && (StartTimeRaw != 0 || EndTimeRaw != 0);

    public uint[] GetAllENpcDataIds()
    {
        if (PhaseLocations is not { Length: > 0 })
            return ENpcDataId != 0 ? [ENpcDataId] : [];
        return PhaseLocations
            .Select(p => p.ENpcDataId)
            .Prepend(ENpcDataId)
            .Where(id => id != 0)
            .Distinct()
            .ToArray();
    }

    public bool MatchesTerritory(uint territoryId)
    {
        if (territoryId == 0) return false;
        if (TerritoryTypeId == territoryId) return true;
        return PhaseLocations != null && PhaseLocations.Any(p => p.TerritoryTypeId == territoryId);
    }

    public Vector3 GetWorldPositionForTerritory(uint territoryId)
    {
        if (PhaseLocations != null)
        {
            foreach (var p in PhaseLocations)
            {
                if (p.TerritoryTypeId == territoryId)
                    return new Vector3(p.WorldX, p.WorldY, p.WorldZ);
            }
        }
        return new Vector3(WorldX, WorldY, WorldZ);
    }
}

public sealed class CombatCardSourcesFile
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("generatedUtc")] public string GeneratedUtc { get; set; } = "";
    [JsonPropertyName("totalApiCards")] public int TotalApiCards { get; set; }
    [JsonPropertyName("combatCardCount")] public int CombatCardCount { get; set; }
    [JsonPropertyName("combatSourceCount")] public int CombatSourceCount { get; set; }
    [JsonPropertyName("entries")] public List<CombatCardEntryDto> Entries { get; set; } = [];
}

public sealed class CombatCardEntryDto
{
    [JsonPropertyName("cardId")] public int CardId { get; set; }
    [JsonPropertyName("cardNameEn")] public string CardNameEn { get; set; } = "";
    [JsonPropertyName("patch")] public string Patch { get; set; } = "";
    [JsonPropertyName("sources")] public List<CombatSourceDto> Sources { get; set; } = [];
}

public sealed class CombatSourceDto
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("automationTier")] public string AutomationTier { get; set; } = "";
    [JsonPropertyName("contentFinderConditionId")] public uint ContentFinderConditionId { get; set; }
    [JsonPropertyName("territoryTypeId")] public uint TerritoryTypeId { get; set; }
    [JsonPropertyName("fateIds")] public List<uint> FateIds { get; set; } = [];
    [JsonPropertyName("textEn")] public string TextEn { get; set; } = "";
}

public sealed record CombatTargetRecord(
    string Key,
    string Kind,
    CombatAutomationTier Tier,
    uint ContentFinderConditionId,
    uint TerritoryTypeId,
    uint[] FateIds,
    string DisplayName,
    string ZoneName,
    byte RequiredLevel,
    bool AllowUndersized,
    bool IsUnlocked,
    bool AutoDutyHasPath,
    NpcRewardCard[] Rewards,
    bool SupportsDutySupport = false,
    bool SupportsTrust = false)
{
    public int MissingCardCount => Rewards.Count(r => !r.IsOwned);
    public bool HasMissingCards => MissingCardCount > 0;
}

public sealed class SpecialRoutesFile
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("battlehallTerritoryId")] public uint BattlehallTerritoryId { get; set; } = 579;
    [JsonPropertyName("battlehallCfcId")] public uint BattlehallCfcId { get; set; } = 195;
    [JsonPropertyName("manualOnlyTerritories")] public List<ManualTerritoryEntry> ManualOnlyTerritories { get; set; } = [];
    [JsonPropertyName("multiAreaRoutes")] public List<MultiAreaRouteDef> MultiAreaRoutes { get; set; } = [];
}

public sealed class ManualTerritoryEntry
{
    [JsonPropertyName("territoryTypeId")] public uint TerritoryTypeId { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
}

public sealed class MultiAreaRouteDef
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("directAetheryteId")] public uint DirectAetheryteId { get; set; }
    [JsonPropertyName("arrivalTerritoryIds")] public List<uint> ArrivalTerritoryIds { get; set; } = [];
    [JsonPropertyName("steps")] public List<RouteStepDef> Steps { get; set; } = [];
}

public sealed class RouteStepDef
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("aetheryteId")] public uint AetheryteId { get; set; }
    [JsonPropertyName("aethernetShardId")] public uint AethernetShardId { get; set; }
    [JsonPropertyName("territoryTypeId")] public uint TerritoryTypeId { get; set; }
    [JsonPropertyName("command")] public string? Command { get; set; }
    [JsonPropertyName("fallbackAethernetShardId")] public uint FallbackAethernetShardId { get; set; }
    [JsonPropertyName("x")] public float X { get; set; }
    [JsonPropertyName("y")] public float Y { get; set; }
    [JsonPropertyName("z")] public float Z { get; set; }
    [JsonPropertyName("isMapCoords")] public bool IsMapCoords { get; set; }
    [JsonPropertyName("fly")] public bool Fly { get; set; }
    [JsonPropertyName("range")] public float Range { get; set; } = 5f;
    [JsonPropertyName("objectDataId")] public uint ObjectDataId { get; set; }
    [JsonPropertyName("objectDataIds")] public List<uint> ObjectDataIds { get; set; } = [];
    [JsonPropertyName("dismount")] public bool Dismount { get; set; }
    [JsonPropertyName("optional")] public bool Optional { get; set; }
    [JsonPropertyName("expectedTerritoryIds")] public List<uint> ExpectedTerritoryIds { get; set; } = [];

    public IEnumerable<uint> GetCandidateObjectIds()
    {
        if (ObjectDataId != 0) yield return ObjectDataId;
        foreach (var id in ObjectDataIds)
            if (id != 0 && id != ObjectDataId)
                yield return id;
    }
}

public enum ShopAcquisitionKind
{
    DirectExchange,
    CardPack,
}

public sealed record ShopCostItem(
    uint ItemId,
    string CurrencyName,
    uint CostCount,
    int OwnedCount)
{
    public bool CanAfford => OwnedCount >= CostCount;
}

public sealed record ShopCardRecord(
    string Key,
    int CardId,
    uint CardItemId,
    string CardName,
    byte Stars,
    bool IsOwned,
    bool InInventory,
    ShopAcquisitionKind Kind,
    string CategoryLabel,
    uint ShopId,
    string PackName,
    bool IsPackExclusive,
    ShopCostItem[] Costs,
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
    bool IsQuestUnlocked,
    bool IsUnlockLinkUnlocked,
    bool? IsAchievementUnlocked,
    uint PackItemId = 0,
    string CardNumber = "")
{
    public bool IsUnlocked => IsQuestUnlocked && IsUnlockLinkUnlocked && (IsAchievementUnlocked ?? true);
    public bool CanAfford => Costs.Length > 0 && Costs.All(c => c.CanAfford);
    public string CostSummary => string.Join(" + ", Costs.Select(c => $"{c.CostCount:N0} {c.CurrencyName}"));
}

public sealed record ScheduledTarget(
    CollectionTrack Track,
    string TargetKey,
    string DisplayName,
    uint TerritoryTypeId,
    NpcRecord? Npc = null,
    CombatTargetRecord? Combat = null,
    bool NeedsQuestUnlock = false,
    string Reason = "");
