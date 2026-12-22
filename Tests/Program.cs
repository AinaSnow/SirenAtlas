using SirenAtlas.Core;

var passed = 0;

void Check(string name, bool condition, string detail = "")
{
    if (!condition)
        throw new Exception($"FAIL {name}{(string.IsNullOrEmpty(detail) ? "" : ": " + detail)}");
    Console.WriteLine("PASS " + name);
    passed++;
}

// 1. Eorzea time window math (normal + overnight wraparound)
Check("ET daytime window inside", EorzeaTime.IsWindowOpen(800, 1600, 10 * 60));
Check("ET daytime window outside", !EorzeaTime.IsWindowOpen(800, 1600, 16 * 60));
Check("ET overnight window late night", EorzeaTime.IsWindowOpen(2200, 600, 23 * 60 + 30));
Check("ET overnight window early morning", EorzeaTime.IsWindowOpen(2200, 600, 5 * 60 + 59));
Check("ET overnight window daytime closed", !EorzeaTime.IsWindowOpen(2200, 600, 12 * 60));
Check("ET closing countdown across midnight", EorzeaTime.EtMinutesUntilClose(2200, 600, 23 * 60) == 7 * 60);
Check("ET opening countdown", EorzeaTime.EtMinutesUntilOpen(2200, 600, 12 * 60) == 10 * 60);
Check("ET all-day window", EorzeaTime.IsWindowOpen(0, 0, 777));

// 2. Real bundled Data JSON integrity
var rootDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
var combatStore = CombatSourceStore.LoadFromFile(Path.Combine(rootDir, "Data", "combat_card_sources.json"));
Check("combat_card_sources loaded >= 180 cards", combatStore.Data.Entries.Count >= 180, $"count={combatStore.Data.Entries.Count}");
var badDuty = combatStore.Data.Entries.SelectMany(e => e.Sources).FirstOrDefault(s => s.AutomationTier == "AutoDutyCandidate" && s.ContentFinderConditionId == 0);
Check("all AutoDutyCandidate sources have valid ContentFinderConditionId", badDuty == null);
foreach (var fateCardId in new[] { 85, 124, 188, 189 })
{
    var ok = combatStore.ByCardId.TryGetValue(fateCardId, out var dto)
        && dto.Sources.Any(s => s.Kind == "FateDrop" && s.TerritoryTypeId > 0 && s.FateIds.Count > 0);
    Check($"direct FATE card #{fateCardId} has verified territory and FATE IDs", ok);
}

var routeStore = RouteStore.LoadFromFile(Path.Combine(rootDir, "Data", "special_routes.json"));
Check("special_routes battlehall territory 579", routeStore.IsBattlehall(579));
Check("special_routes finds Fortemps Manor route", routeStore.FindRouteForTerritory(433)?.Id == "fortemps_manor");
Check("special_routes finds Doman Enclave route", routeStore.FindRouteForTerritory(759)?.DirectAetheryteId == 127);
Check("special_routes finds Gangos route", routeStore.FindRouteForTerritory(915)?.Id == "gangos");
Check("special_routes finds Terncliff route", routeStore.FindRouteForTerritory(919)?.Id == "terncliff");
Check("special_routes finds Lower Jeuno route", routeStore.FindRouteForTerritory(1264)?.Id == "jeuno_first_walk");
Check("special_routes finds Rising Stones route", routeStore.FindRouteForTerritory(351)?.Id == "rising_stones");
Check("special_routes finds Yok Huy Altar (#1297) route", routeStore.FindRouteForTerritory(1297)?.Id == "yok_huy_altar");
Check("special_routes Aethernet steps use shard IDs rather than hardcoded language commands",
    routeStore.Data.MultiAreaRoutes.SelectMany(r => r.Steps)
        .Where(s => s.Kind is "Aethernet" or "LifestreamCommand")
        .All(s => s.AethernetShardId != 0 && string.IsNullOrWhiteSpace(s.Command)));
Check("special_routes Gangos interact step supports phase-variant NPC IDs",
    routeStore.FindRouteForTerritory(915)!.Steps.Single(s => s.Kind == "Interact").GetCandidateObjectIds().Count() == 2);
Check("special_routes manual zones have unique territory IDs",
    routeStore.Data.ManualOnlyTerritories.Select(m => m.TerritoryTypeId).Distinct().Count() == routeStore.Data.ManualOnlyTerritories.Count);

// 3. Scheduler priority & safety rules
NpcRecord MakeNpc(
    uint id, string name, uint territory, int missingCardId,
    ushort start = 0, ushort end = 0,
    NpcAccessKind access = NpcAccessKind.Direct,
    bool unlocked = true, bool qUnlockable = false, uint questId = 0) =>
    new(id, id, name, territory, 1, "Zone", 0, 0, 0, true, start, end, false, [], [1, 2, 3, 4, 5],
        questId == 0 ? [] : [questId], false, 50,
        [new NpcRewardCard(missingCardId, (uint)(10000 + missingCardId), $"Card{missingCardId}", false, false)],
        access, null, unlocked, qUnlockable, questId, false);

var fuses = new FuseTracker();
var opts = new SchedulerOptions { Mode = CampaignMode.NpcThenCombat, EnableQuestionableUnlock = true, PlayerLevel = 100 };

var npcCross = MakeNpc(1, "CrossDirect", 200, 10);
var npcClosing = MakeNpc(2, "ClosingSoon", 300, 11, start: 800, end: 1200);
var npcSameZone = MakeNpc(3, "SameZone", 100, 12);
var npcClosed = MakeNpc(4, "ClosedNow", 100, 13, start: 2200, end: 400);
var npcLockedQ = MakeNpc(5, "LockedQuest", 400, 14, unlocked: false, qUnlockable: true, questId: 66001);

var pick1 = TargetScheduler.SelectNext([npcCross, npcClosing, npcSameZone, npcClosed, npcLockedQ], [], 100, 10 * 60, opts, fuses);
Check("scheduler picks same-zone NPC first", pick1?.Npc?.TriadRowId == 3, pick1?.DisplayName ?? "null");

fuses.MarkSkipped(TargetScheduler.NpcKey(3), "fused");
var pick2 = TargetScheduler.SelectNext([npcCross, npcClosing, npcSameZone, npcClosed, npcLockedQ], [], 100, 10 * 60, opts, fuses);
Check("scheduler prioritizes closing-soon ET NPC over regular cross-zone", pick2?.Npc?.TriadRowId == 2, pick2?.DisplayName ?? "null");

Check("out-of-window NPC evaluates as WaitingTimeWindow",
    TargetScheduler.EvaluateNpc(npcClosed, 10 * 60, opts, fuses, 100) == NpcAvailability.WaitingTimeWindow);

fuses.MarkSkipped(TargetScheduler.NpcKey(2), "done");
fuses.MarkSkipped(TargetScheduler.NpcKey(1), "done");
var pick3 = TargetScheduler.SelectNext([npcCross, npcClosing, npcSameZone, npcClosed, npcLockedQ], [], 100, 10 * 60, opts, fuses);
Check("scheduler falls back to Questionable-unlockable NPC after ready NPCs", pick3 is { NeedsQuestUnlock: true, Npc.TriadRowId: 5 });

var freshFuses = new FuseTracker();
var pickUnlockOnly = TargetScheduler.SelectNextUnlockOnly([npcCross, npcSameZone, npcLockedQ], 100, 10 * 60, opts, freshFuses);
Check("unlock-only scheduler ignores ready NPCs and picks locked Questionable NPC directly",
    pickUnlockOnly is { NeedsQuestUnlock: true, Npc.TriadRowId: 5 });

// 4. Combat scheduler: unsync priority, AutoDuty path gating, NPC overlap skip, active FATE jump
var dutyManualNoPath = new CombatTargetRecord("cfc:1", "Dungeon", CombatAutomationTier.AutoDutyCandidate, 1, 901, [], "NoPath", "Z", 50, true, true, false,
    [new NpcRewardCard(201, 20201, "C201", false, false)]);
var dutyAtCap = new CombatTargetRecord("cfc:2", "Dungeon", CombatAutomationTier.AutoDutyCandidate, 2, 902, [], "CapDungeon", "Z", 100, false, true, true,
    [new NpcRewardCard(202, 20202, "C202", false, false)]);
var dutyFastUnsync = new CombatTargetRecord("cfc:3", "Dungeon", CombatAutomationTier.AutoDutyCandidate, 3, 903, [], "FastOld", "Z", 60, true, true, true,
    [new NpcRewardCard(203, 20203, "C203", false, false)]);
var dutyOverlapNpc = new CombatTargetRecord("cfc:4", "Dungeon", CombatAutomationTier.AutoDutyCandidate, 4, 904, [], "Overlap", "Z", 50, true, true, true,
    [new NpcRewardCard(10, 10010, "Card10", false, false)]);
var fateTarget = new CombatTargetRecord("fate:85", "FateDrop", CombatAutomationTier.FateAuto, 0, 398, [838], "Special Tarasque Force", "Forelands", 0, false, true, false,
    [new NpcRewardCard(85, 10085, "FatChocobo", false, false)]);

var combatOpts = new SchedulerOptions { Mode = CampaignMode.CombatOnly, PreferUnsyncDuties = true, SkipCardsAvailableFromNpcInCombat = true, PlayerLevel = 100 };
var combatFuses = new FuseTracker();

var cPick1 = TargetScheduler.SelectNext([npcCross], [dutyManualNoPath, dutyAtCap, dutyFastUnsync, dutyOverlapNpc, fateTarget], 100, 10 * 60, combatOpts, combatFuses);
Check("combat scheduler skips NPC-overlap and no-path, prefers fast unsync duty", cPick1?.Combat?.ContentFinderConditionId == 3, cPick1?.DisplayName ?? "null");

var cPick2 = TargetScheduler.SelectNext([npcCross], [dutyManualNoPath, dutyAtCap, dutyFastUnsync, fateTarget], 398, 10 * 60, combatOpts, combatFuses, new HashSet<uint> { 838 });
Check("combat scheduler jumps on live active target FATE", cPick2 is { Track: CollectionTrack.CombatFate, Combat.Key: "fate:85" });

// 5. Deck recommendation cache key normalization
var k1 = DeckRecommendClient.BuildCacheKey(2293762, 120, ["加算", "同数"]);
var k2 = DeckRecommendClient.BuildCacheKey(2293762, 120, ["同数", "加算", "同数"]);
var k3 = DeckRecommendClient.BuildCacheKey(2293762, 121, ["同数", "加算"]);
Check("deck cache key ignores rule ordering and duplicates", k1 == k2);
Check("deck cache key invalidates when owned card count grows", k1 != k3);

// 6. NavPointGuard: reject cross-floor / cliff-drop PointOnFloor snaps & switch to ground under roofs
var mogmillRaw = new System.Numerics.Vector3(286.9f, 14.3f, 640.0f);
var badCliffSnap = new System.Numerics.Vector3(291.8f, -48.8f, 649.0f);
var goodNearSnap = new System.Numerics.Vector3(287.2f, 14.1f, 640.5f);
Check("NavPointGuard rejects 63m downward cliff snap (Mogmill / Idyllshire)",
    NavPointGuard.ChooseSafeDestination(mogmillRaw, null, badCliffSnap) == mogmillRaw);
Check("NavPointGuard accepts valid nearby floor snap",
    NavPointGuard.ChooseSafeDestination(mogmillRaw, goodNearSnap, badCliffSnap) == goodNearSnap);
Check("NavPointGuard triggers ground approach when landed within 12m of NPC",
    NavPointGuard.ShouldSwitchToGroundApproach(isMounted: true, isInFlight: false, isDiving: false, dist3d: 5.2f, deltaY: 1.5f, attemptCount: 1));
Check("NavPointGuard never dismounts midair (InFlight)",
    !NavPointGuard.ShouldSwitchToGroundApproach(isMounted: true, isInFlight: true, isDiving: false, dist3d: 10.1f, deltaY: 3.1f, attemptCount: 1));
Check("NavPointGuard never dismounts underwater (Diving)",
    !NavPointGuard.ShouldSwitchToGroundApproach(isMounted: true, isInFlight: false, isDiving: true, dist3d: 8.0f, deltaY: 1.0f, attemptCount: 2));
Check("NavPointGuard keeps flying when far away",
    !NavPointGuard.ShouldSwitchToGroundApproach(isMounted: true, isInFlight: false, isDiving: false, dist3d: 80f, deltaY: 1.5f, attemptCount: 1));
Check("NavPointGuard retry destination perturbs horizontally after attempt 1",
    NavPointGuard.GetRetryDestination(mogmillRaw, 1) == mogmillRaw && NavPointGuard.GetRetryDestination(mogmillRaw, 2) != mogmillRaw);

// 6b. Canopy / indoor overhead detection, open-sky outdoor landing validation, wall-bump oscillation & roof-trap
var tentNpc = new System.Numerics.Vector3(100f, 10f, 200f);
var tentGround = new System.Numerics.Vector3(100.2f, 10.0f, 200.1f);
var tentCanopyRoof = new System.Numerics.Vector3(100.1f, 13.5f, 200.0f);
var shiftedOutdoorFloor = new System.Numerics.Vector3(103.5f, 10.0f, 200.0f);
Check("NavPointGuard detects indoor NPC when openFloorAtNpc is null",
    NavPointGuard.IsCoveredByRoofOrCanopy(tentNpc, null, tentCanopyRoof));
Check("NavPointGuard detects canopy when sky probe lands on roof (+3.5m)",
    NavPointGuard.IsCoveredByRoofOrCanopy(tentNpc, tentGround, tentCanopyRoof));
Check("NavPointGuard detects overhang when floor probe shifts > 2.2m horizontally",
    NavPointGuard.IsCoveredByRoofOrCanopy(tentNpc, shiftedOutdoorFloor, shiftedOutdoorFloor));
Check("NavPointGuard clears open-sky NPC with matching ground and sky floor probes",
    !NavPointGuard.IsCoveredByRoofOrCanopy(tentNpc, tentGround, tentGround));

var validOutdoor = new System.Numerics.Vector3(114f, 10.6f, 200f);
var roofCandidate = new System.Numerics.Vector3(114f, 14.0f, 200f);
var cliffCandidate = new System.Numerics.Vector3(114f, 4.0f, 200f);
Check("NavPointGuard accepts same-floor open-sky landing candidate",
    NavPointGuard.IsValidOpenSkyLandingPoint(tentNpc, validOutdoor, validOutdoor));
Check("NavPointGuard rejects landing candidate on roof (+4m)",
    !NavPointGuard.IsValidOpenSkyLandingPoint(tentNpc, roofCandidate, roofCandidate));
Check("NavPointGuard rejects landing candidate down cliff (-6m)",
    !NavPointGuard.IsValidOpenSkyLandingPoint(tentNpc, cliffCandidate, cliffCandidate));
Check("NavPointGuard rejects landing candidate with canopy overhead on sky check",
    !NavPointGuard.IsValidOpenSkyLandingPoint(tentNpc, validOutdoor, roofCandidate));

var wallAnchor = new System.Numerics.Vector3(50f, 10f, 50f);
Check("NavPointGuard catches wall-bump oscillation (10s window, 1.6m jitter)",
    NavPointGuard.IsWallBumpOscillating(new System.Numerics.Vector3(51.6f, 10f, 50f), wallAnchor, TimeSpan.FromSeconds(10)));
Check("NavPointGuard ignores genuine movement (>= 3m net progress)",
    !NavPointGuard.IsWallBumpOscillating(new System.Numerics.Vector3(54.2f, 10f, 50f), wallAnchor, TimeSpan.FromSeconds(12)));
Check("NavPointGuard waits full 10s before declaring wall oscillation",
    !NavPointGuard.IsWallBumpOscillating(new System.Numerics.Vector3(50.5f, 10f, 50f), wallAnchor, TimeSpan.FromSeconds(6)));

Check("NavPointGuard detects canopy roof trap when landed >2m above NPC within 18m",
    NavPointGuard.IsTrappedOnCanopyRoof(isInFlight: false, isDiving: false, dist3d: 4.5f, deltaY: 3.5f));
Check("NavPointGuard does not flag canopy roof trap while still airborne",
    !NavPointGuard.IsTrappedOnCanopyRoof(isInFlight: true, isDiving: false, dist3d: 4.5f, deltaY: 3.5f));
Check("NavPointGuard compass sector math matches 8-way rays and circular distance",
    NavPointGuard.GetCompassSector(tentNpc, new System.Numerics.Vector3(110f, 10f, 200f)) == 0
    && NavPointGuard.GetCompassSector(tentNpc, new System.Numerics.Vector3(100f, 10f, 210f)) == 2
    && NavPointGuard.GetCompassSector(tentNpc, new System.Numerics.Vector3(90f, 10f, 200f)) == 4
    && NavPointGuard.SectorAngularDistance(0, 7) == 1
    && NavPointGuard.SectorAngularDistance(0, 4) == 4);

// 7. Multi-phase NPC (Kiuka in Doman Enclave: 682 / 739 / 759) & tactical regional rule filter
var kiuka = new NpcRecord(
    2293833, 1021294, "キウカ", 682, 0, "ドマ町人地", 29.25f, 0f, -33.07f, true, 0, 0, true,
    ["同类强化"], [1, 2, 3, 4, 5], [], false, 30, [new NpcRewardCard(200, 1, "Test", false, false)],
    NpcAccessKind.MultiAreaRoute, "doman_enclave", true, false, 0, false,
    [
        new NpcPhaseLocation(1021294, 682, 0, 29.25f, 0f, -33.07f),
        new NpcPhaseLocation(1024361, 739, 0, 31.99f, 0f, -34.64f),
        new NpcPhaseLocation(1024797, 759, 0, 20.68f, -0.02f, -42.40f),
    ]);
Check("multi-phase NPC matches rebuilt Doman Enclave territory 759", kiuka.MatchesTerritory(759));
Check("multi-phase NPC resolves phase-3 coordinates for territory 759",
    Math.Abs(kiuka.GetWorldPositionForTerritory(759).X - 20.68f) < 0.01f);
Check("multi-phase NPC exposes all phase ENpcDataIds including 1024797",
    kiuka.GetAllENpcDataIds().Contains(1024797u) && kiuka.GetAllENpcDataIds().Length == 3);
Check("regional rule filter ignores non-tactical Three Open",
    !DeckRecommendClient.HasAdditionalTacticalRules(["加算", "交换"], ["加算", "交换", "三明牌"]));
Check("regional rule filter triggers on additional Reverse or Order",
    DeckRecommendClient.HasAdditionalTacticalRules(["加算", "王牌杀手"], ["加算", "王牌杀手", "秩序", "同数"]));

// 8. QuestUnlockResolver: deep chains (>12), multi-root AND/OR, inner OR-joins + QuestLock, frontier blocker & lock reason
var deepGraph = new Dictionary<uint, QuestNodeInfo>();
for (uint i = 1; i <= 35; i++)
    deepGraph[80000 + i] = new QuestNodeInfo(80000 + i, [80000 + i - 1], true, []);
var deepRes = QuestUnlockResolver.Resolve(
    [80035], requireAll: true, beatenOnce: false, deepGraph,
    isQuestComplete: _ => false,
    isQuestionableReadyAndSupported: q => q == 80000);
Check("QuestUnlockResolver traverses depth-35 chain (Hildibrand / Moogle / Bozja) instead of cutting off at 12",
    !deepRes.IsUnlocked && deepRes.IsQuestionableUnlockable && deepRes.NextQuestId == 80000);

var multiAndGraph = new Dictionary<uint, QuestNodeInfo>
{
    [90001] = new(90001, [90010], true, []),
    [90002] = new(90002, [90020], true, []),
};
var multiAndRes = QuestUnlockResolver.Resolve(
    [90001, 90002], requireAll: true, beatenOnce: false, multiAndGraph,
    isQuestComplete: _ => false,
    isQuestionableReadyAndSupported: q => q == 90020);
Check("QuestUnlockResolver checks 2nd AND root when 1st root chain is blocked",
    multiAndRes.IsQuestionableUnlockable && multiAndRes.NextQuestId == 90020);

var gcOrRes = QuestUnlockResolver.Resolve(
    [66219, 66220, 66221], requireAll: false, beatenOnce: false, new Dictionary<uint, QuestNodeInfo>(),
    isQuestComplete: _ => false,
    isQuestionableReadyAndSupported: q => q == 66221,
    isQuestUnobtainable: q => q is 66219 or 66220);
Check("QuestUnlockResolver skips unobtainable OR branches (Grand Company) and picks obtainable quest",
    gcOrRes.IsQuestionableUnlockable && gcOrRes.NextQuestId == 66221);

var innerOrGraph = new Dictionary<uint, QuestNodeInfo>
{
    [66558] = new(66558, [66552, 67089], RequireAllPreviousQuests: false, []),
    [66552] = new(66552, [], true, [67089]),
    [67089] = new(67089, [], true, []),
};
var innerOrSatisfied = QuestUnlockResolver.Resolve(
    [66558], requireAll: true, beatenOnce: false, innerOrGraph,
    isQuestComplete: q => q == 67089,
    isQuestionableReadyAndSupported: q => q == 66552);
Check("QuestUnlockResolver does NOT recurse into sibling OR-branch (66552) once 67089 already satisfies 66558",
    !innerOrSatisfied.IsQuestionableUnlockable && innerOrSatisfied.NextQuestId == 66558);

var hohGraph = new Dictionary<uint, QuestNodeInfo>
{
    [68668] = new(68668, [68667], true, []),
    [68667] = new(68667, [], true, []),
};
var hohRes = QuestUnlockResolver.Resolve(
    [68668], requireAll: true, beatenOnce: false, hohGraph,
    isQuestComplete: _ => false,
    isQuestionableReadyAndSupported: _ => false,
    hasQuestPath: q => q == 68668);
Check("QuestUnlockResolver reports true frontier blocker (#68667) with missing path reason instead of chain end (#68668)",
    !hohRes.IsQuestionableUnlockable && hohRes.NextQuestId == 68667 && hohRes.BlockReason.Contains("无路径"));

var satGraph = new Dictionary<uint, QuestNodeInfo>
{
    [70997] = new(70997, [70996], true, [], SatisfactionNpcName: "チーソジャ", SatisfactionLevel: 5),
};
var satRes = QuestUnlockResolver.Resolve(
    [70997], requireAll: true, beatenOnce: false, satGraph,
    isQuestComplete: q => q == 70996,
    isQuestionableReadyAndSupported: _ => false,
    hasQuestPath: _ => true,
    getLockedReason: _ => "Prerequisites not met");
Check("QuestUnlockResolver labels Custom Delivery rank gate on frontier quest (#70997)",
    satRes.NextQuestId == 70997 && satRes.BlockReason.Contains("Lv.5"));

var tribeGraph = new Dictionary<uint, QuestNodeInfo>
{
    [67863] = new(67863, [67862], true, [], BeastTribeName: "モーグリ族", BeastReputationRank: 7),
    [67862] = new(67862, [67861], true, [], BeastTribeName: "モーグリ族", BeastReputationRank: 6),
};
var tribeRes = QuestUnlockResolver.Resolve(
    [67863], requireAll: true, beatenOnce: false, tribeGraph,
    isQuestComplete: q => q == 67861,
    isQuestionableReadyAndSupported: _ => false,
    hasQuestPath: _ => true,
    getLockedReason: _ => "Society rep");
Check("QuestUnlockResolver points Allied Society blocker to current Rank-6 quest (#67862) rather than final Rank-7 (#67863)",
    tribeRes.NextQuestId == 67862 && tribeRes.BlockReason.Contains("R6"));

// 11. Shop / Exchange & MGP Pack catalog rules
Check("ShopCatalogRules excludes festival shops and Itinerant Moogle shops",
    ShopCatalogRules.ShouldExcludeEventShop(161, [1010479])
    && ShopCatalogRules.ShouldExcludeEventShop(0, [1009433, 1009434, 1009435])
    && !ShopCatalogRules.ShouldExcludeEventShop(0, [1010479]));
Check("ShopCatalogRules classifies currencies into expected categories",
    ShopCatalogRules.ClassifyCategory(ShopAcquisitionKind.DirectExchange, 29) == "金碟 MGP"
    && ShopCatalogRules.ClassifyCategory(ShopAcquisitionKind.DirectExchange, 26807) == "双色宝石"
    && ShopCatalogRules.ClassifyCategory(ShopAcquisitionKind.DirectExchange, 45690) == "宇宙探索"
    && ShopCatalogRules.ClassifyCategory(ShopAcquisitionKind.DirectExchange, 48084) == "友好部族"
    && ShopCatalogRules.ClassifyCategory(ShopAcquisitionKind.CardPack, 29) == "MGP 卡包");
Check("ShopCatalogRules prefers Gold Saucer direct vendor over Battlehall and missing-location duplicates",
    ShopCatalogRules.RankCandidateNpc(true, 144, NpcAccessKind.Direct) > ShopCatalogRules.RankCandidateNpc(true, 579, NpcAccessKind.Battlehall)
    && ShopCatalogRules.RankCandidateNpc(true, 156, NpcAccessKind.Direct) > ShopCatalogRules.RankCandidateNpc(false, 0, NpcAccessKind.MissingLocation));

ShopCardRecord MakeShop(int id, bool owned, ShopAcquisitionKind kind, bool packExcl, uint cost, int have, bool unlocked = true) => new(
    Key: $"{kind}:{id}", CardId: id, CardItemId: (uint)id, CardName: $"Card{id}", Stars: 3, IsOwned: owned, InInventory: false,
    Kind: kind, CategoryLabel: kind == ShopAcquisitionKind.CardPack ? "MGP 卡包" : "金碟 MGP", ShopId: 1769545,
    PackName: kind == ShopAcquisitionKind.CardPack ? "梦幻卡包" : "", IsPackExclusive: packExcl,
    Costs: [new ShopCostItem(29, "MGP", cost, have)], ENpcDataId: 1010479, NpcName: "Trader",
    TerritoryTypeId: 144, MapId: 196, PlaceName: "Gold Saucer", WorldX: 0, WorldY: 0, WorldZ: 0, HasWorldPosition: true,
    AccessKind: NpcAccessKind.Direct, RouteId: null, RequiredQuestIds: [], RequiredUnlockLinkId: 0,
    RequiredAchievementId: 0, RequiredAchievementName: "", IsQuestUnlocked: unlocked, IsUnlockLinkUnlocked: true, IsAchievementUnlocked: true);

var directReady = MakeShop(74, owned: false, ShopAcquisitionKind.DirectExchange, false, 1000000, 1200000, unlocked: true);
var directPoor = MakeShop(63, owned: false, ShopAcquisitionKind.DirectExchange, false, 400000, 100000, unlocked: true);
var directLocked = MakeShop(432, owned: false, ShopAcquisitionKind.DirectExchange, false, 300, 500, unlocked: false);
var directOwned = MakeShop(13, owned: true, ShopAcquisitionKind.DirectExchange, false, 600, 1000, unlocked: true);
var packExcl = MakeShop(280, owned: false, ShopAcquisitionKind.CardPack, true, 3240, 10000);
var packDup = MakeShop(261, owned: false, ShopAcquisitionKind.CardPack, false, 3240, 10000);

Check("Default shop filter shows missing direct + pack-exclusive and hides non-exclusive pack duplicates & owned",
    ShopCatalogRules.MatchesShopFilter(directReady, 0)
    && ShopCatalogRules.MatchesShopFilter(directPoor, 0)
    && ShopCatalogRules.MatchesShopFilter(packExcl, 0)
    && !ShopCatalogRules.MatchesShopFilter(packDup, 0)
    && !ShopCatalogRules.MatchesShopFilter(directOwned, 0));
Check("Affordable shop filter requires unlocked AND enough currency",
    ShopCatalogRules.MatchesShopFilter(directReady, 1)
    && ShopCatalogRules.MatchesShopFilter(packExcl, 1)
    && !ShopCatalogRules.MatchesShopFilter(directPoor, 1)
    && !ShopCatalogRules.MatchesShopFilter(directLocked, 1));
var packOwned = MakeShop(262, owned: true, ShopAcquisitionKind.CardPack, false, 3240, 10000);
Check("Missing pack filter (3) shows missing exclusive + non-exclusive pack cards and hides owned & direct",
    ShopCatalogRules.MatchesShopFilter(packExcl, 3)
    && ShopCatalogRules.MatchesShopFilter(packDup, 3)
    && !ShopCatalogRules.MatchesShopFilter(packOwned, 3)
    && !ShopCatalogRules.MatchesShopFilter(directReady, 3));
Check("All pack filter (4) includes owned and missing pack cards",
    ShopCatalogRules.MatchesShopFilter(packExcl, 4)
    && ShopCatalogRules.MatchesShopFilter(packDup, 4)
    && ShopCatalogRules.MatchesShopFilter(packOwned, 4)
    && !ShopCatalogRules.MatchesShopFilter(directReady, 4));
Check("Locked shop filter (5) captures quest/achievement-gated missing cards",
    ShopCatalogRules.MatchesShopFilter(directLocked, 5)
    && !ShopCatalogRules.MatchesShopFilter(directReady, 5));
Check("ShopCatalogRules covers 6 MGP Triad Packs plus Platinum pack (7 total) with unique card IDs per pack",
    ShopCatalogRules.MgpTriadPacks.Length == 6
    && ShopCatalogRules.AllTriadPacks.Length == 7
    && ShopCatalogRules.PlatinumTriadPack.PackItemId == 10077
    && ShopCatalogRules.PlatinumTriadPack.CardIds.Length == 12
    && ShopCatalogRules.AllTriadPacks.All(p => p.CardIds.Length > 0 && p.CardIds.Length == p.CardIds.Distinct().Count()));

// 12. Card Pack ItemDetail tooltip annotation logic
Check("PackTooltipFormatter normalizes NQ, collectible, HQ, and rejects invalid hovered IDs",
    PackTooltipFormatter.NormalizeHoveredItemId(10128) == 10128
    && PackTooltipFormatter.NormalizeHoveredItemId(510128) == 10128
    && PackTooltipFormatter.NormalizeHoveredItemId(1010128) == 10128
    && PackTooltipFormatter.NormalizeHoveredItemId(0) == 0
    && PackTooltipFormatter.NormalizeHoveredItemId(2000001) == 0);

var descPrefix = PackTooltipFormatter.ExtractDescriptionPrefix("「トリプルトライアド」で使用するカードがランダムで封入されているパック。\n[グレード3]");
var tooltipSlots = new string?[20];
tooltipSlots[0] = "トライアドパック・ゴールド";
tooltipSlots[13] = "「トリプルトライアド」で使用するカードがランダムで封入されているパック。\n[グレード3]";
Check("PackTooltipFormatter locates default index 13 when title and description match",
    PackTooltipFormatter.FindDescriptionIndex(tooltipSlots, "トライアドパック・ゴールド", descPrefix) == 13);

var shiftedSlots = new string?[20];
shiftedSlots[0] = "トライアドパック・ゴールド";
shiftedSlots[14] = tooltipSlots[13];
Check("PackTooltipFormatter falls back to scanning when Description shifts from index 13 to 14",
    PackTooltipFormatter.FindDescriptionIndex(shiftedSlots, "トライアドパック・ゴールド", descPrefix) == 14);

shiftedSlots[0] = "ポーション";
Check("PackTooltipFormatter refuses to annotate when title slot mismatches pack name",
    PackTooltipFormatter.FindDescriptionIndex(shiftedSlots, "トライアドパック・ゴールド", descPrefix) == -1);
Check("PackTooltipFormatter detects already-annotated descriptions idempotently",
    PackTooltipFormatter.AlreadyAnnotated("orig\n\n【SirenAtlas】缺 1/15 张")
    && !PackTooltipFormatter.AlreadyAnnotated(tooltipSlots[13]));

var packStatuses = new PackCardStatus[]
{
    new(51, "アルテマウェポン", 4, IsOwned: true, InInventory: false, IsExclusive: false),
    new(68, "ウォーリア・オブ・ライト", 5, IsOwned: false, InInventory: true, IsExclusive: true),
    new(76, "ジタン・トライバル", 5, IsOwned: false, InInventory: false, IsExclusive: true),
    new(55, "シヴァ", 4, IsOwned: false, InInventory: false, IsExclusive: false),
};
var packSummary = PackTooltipFormatter.Summarize(packStatuses);
Check("PackTooltipFormatter summarizes exclusive vs alternative missing cards sorted by star and tags in-bag cards",
    packSummary.TotalCount == 4
    && packSummary.OwnedCount == 1
    && packSummary.MissingCount == 3
    && packSummary.ExclusiveMissingCount == 2
    && packSummary.AlternativeMissing.Length == 1
    && PackTooltipFormatter.BuildHeaderText(packSummary) == "【SirenAtlas】缺 3/4 张（独占缺 2）："
    && PackTooltipFormatter.FormatCardLabel(packSummary.ExclusiveMissing[0]) == "ウォーリア・オブ・ライト(★5)[包内]"
    && PackTooltipFormatter.FormatCardLabel(packSummary.ExclusiveMissing[1]) == "ジタン・トライバル(★5)");

var completeSummary = PackTooltipFormatter.Summarize([packStatuses[0]]);
Check("PackTooltipFormatter formats completed pack cleanly",
    completeSummary.MissingCount == 0
    && PackTooltipFormatter.BuildHeaderText(completeSummary) == "【SirenAtlas】该卡包已全齐 (1/1)");

// 13. Auto Pack Opener policy checks
var onlyAltSummary = PackTooltipFormatter.Summarize([packStatuses[0], packStatuses[3]]); // 1 missing, 0 exclusive
var bagPacks = new BagPackCandidate[]
{
    new(10128, "青铜幻卡包", 5, completeSummary),
    new(10129, "白银幻卡包", 3, onlyAltSummary),
    new(10130, "黄金幻卡包", 10, packSummary),
};
var regFirst = PackOpenerPolicy.Evaluate((9999u, "ジタン"), bagPacks, 0, PackOpenStopMode.StopWhenPackComplete, autoRegisterNewCards: true, freeBagSlots: 0, consecutiveStalls: 0);
Check("PackOpenerPolicy registers unowned in-bag card BEFORE opening next pack even at 0 free slots",
    regFirst.Action == PackOpenActionKind.RegisterCard && regFirst.ItemId == 9999);

var skipComplete = PackOpenerPolicy.Evaluate(null, bagPacks, 0, PackOpenStopMode.StopWhenPackComplete, true, freeBagSlots: 5, consecutiveStalls: 0);
Check("PackOpenerPolicy StopWhenPackComplete skips completed Bronze pack and opens incomplete Silver pack",
    skipComplete.Action == PackOpenActionKind.OpenPack && skipComplete.ItemId == 10129);

var exclOnly = PackOpenerPolicy.Evaluate(null, bagPacks, 0, PackOpenStopMode.StopWhenExclusivesComplete, true, freeBagSlots: 5, consecutiveStalls: 0);
Check("PackOpenerPolicy StopWhenExclusivesComplete skips Bronze & Silver (no exclusive missing) and opens Gold",
    exclOnly.Action == PackOpenActionKind.OpenPack && exclOnly.ItemId == 10130);

var openAll = PackOpenerPolicy.Evaluate(null, bagPacks, 0, PackOpenStopMode.OpenAllInBag, true, freeBagSlots: 5, consecutiveStalls: 0);
Check("PackOpenerPolicy OpenAllInBag opens completed Bronze pack first",
    openAll.Action == PackOpenActionKind.OpenPack && openAll.ItemId == 10128);

var singleTargetDone = PackOpenerPolicy.Evaluate(null, bagPacks, 10128, PackOpenStopMode.StopWhenPackComplete, true, freeBagSlots: 5, consecutiveStalls: 0);
Check("PackOpenerPolicy targeting already-complete Bronze pack completes immediately without wasting packs",
    singleTargetDone.Action == PackOpenActionKind.Complete);

var fullBagMulti = PackOpenerPolicy.Evaluate(null, bagPacks, 10130, PackOpenStopMode.StopWhenPackComplete, true, freeBagSlots: 0, consecutiveStalls: 0);
Check("PackOpenerPolicy stops cleanly when bag has 0 free slots and pack stack > 1",
    fullBagMulti.Action == PackOpenActionKind.StopBlocked && fullBagMulti.Reason.Contains("背包已满"));

var fullBagLastOne = PackOpenerPolicy.Evaluate(null, [new(10130, "黄金幻卡包", 1, packSummary)], 10130, PackOpenStopMode.StopWhenPackComplete, true, freeBagSlots: 0, consecutiveStalls: 0);
Check("PackOpenerPolicy allows opening final single pack even with 0 free slots",
    fullBagLastOne.Action == PackOpenActionKind.OpenPack && fullBagLastOne.ItemId == 10130);

var stalled = PackOpenerPolicy.Evaluate(null, bagPacks, 0, PackOpenStopMode.OpenAllInBag, true, freeBagSlots: 10, consecutiveStalls: PackOpenerPolicy.MaxConsecutiveStalls);
Check("PackOpenerPolicy triggers stall fuse after consecutive failed consumes",
    stalled.Action == PackOpenActionKind.StopBlocked);

// 14. DutyModeSelector: Lv.80+ Support/Trust vs Unsync for all others
CombatTargetRecord MakeDuty(string kind, byte lv, bool unsync, bool support, bool trust) => new(
    $"duty:{kind}:{lv}", kind, CombatAutomationTier.AutoDutyCandidate, 1, 100, [], $"{kind}{lv}", "Zone",
    lv, unsync, IsUnlocked: true, AutoDutyHasPath: true, [new NpcRewardCard(1, 1, "C", false, false)],
    SupportsDutySupport: support, SupportsTrust: trust);

var lv80Dungeon = MakeDuty("Dungeon", 80, unsync: true, support: true, trust: true);
var p80Default = DutyModeSelector.Resolve(lv80Dungeon, supportMinLevel: 80, preferTrustOverSupport: false);
Check("Lv.80+ dungeon with Support/Trust defaults to Duty Support (Unsynced=false)",
    p80Default.CanAutoRun && p80Default.Mode == DutyRunMode.Support && p80Default.AutoDutyModeEnum == "Support" && !p80Default.Unsynced);

var p80Trust = DutyModeSelector.Resolve(lv80Dungeon, supportMinLevel: 80, preferTrustOverSupport: true);
Check("Lv.80+ dungeon uses Trust when PreferTrustOverSupport is enabled",
    p80Trust.CanAutoRun && p80Trust.Mode == DutyRunMode.Trust && p80Trust.AutoDutyModeEnum == "Trust" && !p80Trust.Unsynced);

var lv89TrialSupport = MakeDuty("Trial", 89, unsync: true, support: true, trust: false);
var p89Trial = DutyModeSelector.Resolve(lv89TrialSupport, supportMinLevel: 80, preferTrustOverSupport: true);
Check("Lv.89 Support-only trial (Hydaelyn) falls back to Support even when Trust is preferred",
    p89Trial.CanAutoRun && p89Trial.Mode == DutyRunMode.Support && p89Trial.AutoDutyModeEnum == "Support" && !p89Trial.Unsynced);

var lv79Dungeon = MakeDuty("Dungeon", 79, unsync: true, support: true, trust: true);
var p79Dungeon = DutyModeSelector.Resolve(lv79Dungeon, supportMinLevel: 80, preferTrustOverSupport: true);
Check("Below-Lv.80 dungeon (Lv.79 Mt. Gulg) runs Unsynced (Regular) despite having Support/Trust",
    p79Dungeon.CanAutoRun && p79Dungeon.Mode == DutyRunMode.Unsync && p79Dungeon.AutoDutyModeEnum == "Regular" && p79Dungeon.Unsynced);

var lv80TrialNoSupport = MakeDuty("Trial", 80, unsync: true, support: false, trust: false);
var p80Trial = DutyModeSelector.Resolve(lv80TrialNoSupport, supportMinLevel: 80, preferTrustOverSupport: false);
Check("Lv.80 trial without Support/Trust runs Unsynced with Trial mode",
    p80Trial.CanAutoRun && p80Trial.Mode == DutyRunMode.Unsync && p80Trial.AutoDutyModeEnum == "Trial" && p80Trial.Unsynced);

var lv90RaidNoSupport = MakeDuty("Raid", 90, unsync: true, support: false, trust: false);
var p90Raid = DutyModeSelector.Resolve(lv90RaidNoSupport, supportMinLevel: 80, preferTrustOverSupport: false);
Check("Lv.90 raid without Support/Trust runs Unsynced with Raid mode",
    p90Raid.CanAutoRun && p90Raid.Mode == DutyRunMode.Unsync && p90Raid.AutoDutyModeEnum == "Raid" && p90Raid.Unsynced);

var lv100RaidNoSolo = MakeDuty("Raid", 100, unsync: false, support: false, trust: false);
var p100Raid = DutyModeSelector.Resolve(lv100RaidNoSolo, supportMinLevel: 80, preferTrustOverSupport: false);
Check("Lv.100 raid with neither Support/Trust nor Unsync is blocked from auto-queueing live DF",
    !p100Raid.CanAutoRun);

var lv90Variant = MakeDuty("Variant", 90, unsync: true, support: false, trust: false);
var pVariant = DutyModeSelector.Resolve(lv90Variant, supportMinLevel: 80, preferTrustOverSupport: false);
Check("Variant dungeon resolves to AutoDuty Variant mode",
    pVariant.CanAutoRun && pVariant.AutoDutyModeEnum == "Variant" && !pVariant.Unsynced);

// 15. Card number formatting (in-game No.X / Ex.X) & search matching
Check("CardNumberHelper formats regular No.X and EX Ex.X numbers accurately",
    CardNumberHelper.Format(1, 0) == "No.1"
    && CardNumberHelper.Format(437, 0) == "No.437"
    && CardNumberHelper.Format(1, 5) == "Ex.1"
    && CardNumberHelper.Format(15, 5) == "Ex.15"
    && CardNumberHelper.Format(0, 0) == "");
Check("CardNumberHelper matches name, No.X, Ex.X, compact ex9/no134, and bare numeric queries",
    CardNumberHelper.MatchesCardQuery("No.134", "ワウッケオン", "No.134")
    && CardNumberHelper.MatchesCardQuery("no134", "ワウッケオン", "No.134")
    && CardNumberHelper.MatchesCardQuery("134", "ワウッケオン", "No.134")
    && CardNumberHelper.MatchesCardQuery("Ex.9", "ジタン・トライバル", "Ex.9")
    && CardNumberHelper.MatchesCardQuery("ex9", "ジタン・トライバル", "Ex.9")
    && CardNumberHelper.MatchesCardQuery("ジタン", "ジタン・トライバル", "Ex.9")
    && !CardNumberHelper.MatchesCardQuery("Ex.10", "ジタン・トライバル", "Ex.9"));
Check("PackTooltipFormatter includes card number prefix when present",
    PackTooltipFormatter.FormatCardLabel(new(76, "ジタン・トライバル", 5, false, false, true, "Ex.9")) == "Ex.9 ジタン・トライバル(★5)"
    && PackTooltipFormatter.FormatCardLabel(new(68, "ウォーリア・オブ・ライト", 5, false, true, true, "Ex.1")) == "Ex.1 ウォーリア・オブ・ライト(★5)[包内]");

// 16. 1-312 mount achievement collection rules & TargetCardIds scheduler scoping
Check("MountCollectionRules includes No.1..No.312 and excludes No.313+ and Ex.X",
    MountCollectionRules.IsMountAchievementCard(1, 0)
    && MountCollectionRules.IsMountAchievementCard(312, 0)
    && !MountCollectionRules.IsMountAchievementCard(313, 0)
    && !MountCollectionRules.IsMountAchievementCard(1, 5)
    && !MountCollectionRules.IsMountAchievementCard(0, 0));

var mCardStarter = new CardEntry(1, 10001, "Dodo", 1, 0, 4, 2, 3, 4, 100, IsOwned: true, InInventory: false, Order: 1, UiPriority: 0, CardNumber: "No.1");
var mCardNpc = new CardEntry(10, 10010, "NpcCard", 2, 0, 5, 5, 5, 5, 200, IsOwned: false, InInventory: false, Order: 10, UiPriority: 0, CardNumber: "No.10");
var mCardDuty = new CardEntry(20, 10020, "DutyCard", 3, 0, 6, 6, 6, 6, 300, IsOwned: false, InInventory: false, Order: 20, UiPriority: 0, CardNumber: "No.20");
var mCardAch = new CardEntry(95, 10095, "Haurchefant", 4, 0, 7, 8, 8, 2, 800, IsOwned: false, InInventory: false, Order: 82, UiPriority: 0, CardNumber: "No.82");
var mCardPack = new CardEntry(171, 10171, "Vanguard", 2, 0, 5, 5, 5, 5, 200, IsOwned: false, InInventory: true, Order: 158, UiPriority: 0, CardNumber: "No.158");
var mCard313 = new CardEntry(330, 10330, "PostEndwalkerCard", 4, 0, 8, 8, 8, 8, 800, IsOwned: false, InInventory: false, Order: 313, UiPriority: 0, CardNumber: "No.313");
var mCardEx = new CardEntry(68, 10068, "WarriorOfLight", 5, 0, 9, 9, 9, 9, 1500, IsOwned: false, InInventory: false, Order: 1, UiPriority: 5, CardNumber: "Ex.1");

var mNpcBoth = new NpcRecord(
    2293900, 1000100, "MixedNpc", 144, 196, "Gold Saucer", 0, 0, 0, true, 0, 0, false, [], [1, 2, 3, 4, 5],
    [], false, 30,
    [new NpcRewardCard(10, 10010, "NpcCard", false, false, "No.10"), new NpcRewardCard(330, 10330, "PostEndwalkerCard", false, false, "No.313")],
    NpcAccessKind.Direct, null, true, false, 0, false);
var mNpcOnly313 = MakeNpc(2293901, "Only313Npc", 144, 330);
var mDuty20 = new CombatTargetRecord("cfc:20", "Dungeon", CombatAutomationTier.AutoDutyCandidate, 20, 200, [], "Sastasha", "Zone",
    50, AllowUndersized: true, IsUnlocked: true, AutoDutyHasPath: true, [new NpcRewardCard(20, 10020, "DutyCard", false, false, "No.20")]);
var mDutyOnly313 = new CombatTargetRecord("cfc:313", "Dungeon", CombatAutomationTier.AutoDutyCandidate, 313, 313, [], "DawntrailDungeon", "Zone",
    100, AllowUndersized: false, IsUnlocked: true, AutoDutyHasPath: true, [new NpcRewardCard(330, 10330, "PostEndwalkerCard", false, false, "No.313")], SupportsDutySupport: true);
var mPackShop = new ShopCardRecord(
    "pack:17702:171", 171, 10171, "Vanguard", 2, IsOwned: false, InInventory: true,
    ShopAcquisitionKind.CardPack, "MGP 卡包", 1769545, "帝国幻卡包", IsPackExclusive: true,
    [new ShopCostItem(29, "MGP", 2160, 50000)], 1010479, "Card Trader", 144, 196, "Gold Saucer",
    0, 0, 0, true, NpcAccessKind.Direct, null, [], 0, 0, "", true, true, true, 17702, "No.158");
var mAchSources = new Dictionary<int, CardAchievementSource>
{
    [95] = new(1373, "Triple Team III", "Defeat 41 unique NPCs", false),
};

var mountFuses = new FuseTracker();
var mountOpts = new SchedulerOptions { Mode = CampaignMode.NpcThenCombat, EnableQuestionableUnlock = true, PlayerLevel = 100 };
var mountSummary = MountCollectionRules.BuildSummary(
    [mCardEx, mCard313, mCardPack, mCardAch, mCardDuty, mCardNpc, mCardStarter],
    [mNpcBoth, mNpcOnly313],
    [mDuty20, mDutyOnly313],
    [mPackShop],
    mAchSources,
    new HashSet<int> { 1 },
    10 * 60,
    mountOpts,
    mountFuses,
    144);

Check("MountCollectionRules filters strictly to 1-312 and sorts by Order",
    mountSummary.Total == 5
    && mountSummary.Owned == 1
    && mountSummary.Missing == 4
    && mountSummary.InBagUnregistered == 1
    && mountSummary.Items.Select(i => (int)i.Card.Order).SequenceEqual([1, 10, 20, 82, 158]));
Check("MountCollectionRules categorizes auto-farm, pack, and achievement breakdown accurately",
    mountSummary.AutoFarmMissing == 2
    && mountSummary.NpcMissing == 1
    && mountSummary.CombatAutoMissing == 1
    && mountSummary.PackMissing == 1
    && mountSummary.AchievementMissing == 1);
Check("MountCollectionRules search matches card number, NPC name, and achievement name",
    MountCollectionRules.MatchesSearch(mountSummary.Items[3], "No.82")
    && MountCollectionRules.MatchesSearch(mountSummary.Items[3], "Triple Team")
    && MountCollectionRules.MatchesSearch(mountSummary.Items[1], "MixedNpc")
    && !MountCollectionRules.MatchesSearch(mountSummary.Items[1], "Triple Team"));

var scopedCardIds = new HashSet<int> { 1, 10, 20, 95, 171 };
var scopedOpts = new SchedulerOptions
{
    Mode = CampaignMode.NpcThenCombat,
    EnableQuestionableUnlock = true,
    PlayerLevel = 100,
    TargetCardIds = scopedCardIds,
};
Check("TargetScheduler marks NPC with only non-1-312 cards as Completed in 1-312 scope",
    TargetScheduler.EvaluateNpc(mNpcOnly313, 10 * 60, scopedOpts, mountFuses, 144) == NpcAvailability.Completed);
var scopedPick1 = TargetScheduler.SelectNext([mNpcOnly313, mNpcBoth], [mDutyOnly313, mDuty20], 144, 10 * 60, scopedOpts, mountFuses);
Check("TargetScheduler selects NPC with missing 1-312 card under 1-312 scope",
    scopedPick1?.Npc?.TriadRowId == 2293900);
mountFuses.MarkSkipped(TargetScheduler.NpcKey(2293900), "done");
var scopedPick2 = TargetScheduler.SelectNext([mNpcOnly313, mNpcBoth], [mDutyOnly313, mDuty20], 144, 10 * 60, scopedOpts, mountFuses);
Check("TargetScheduler selects 1-312 duty and skips 313+ duty under 1-312 scope",
    scopedPick2?.Combat?.ContentFinderConditionId == 20);
mountFuses.MarkSkipped("cfc:20", "done");
var scopedPick3 = TargetScheduler.SelectNext([mNpcOnly313, mNpcBoth], [mDutyOnly313, mDuty20], 144, 10 * 60, scopedOpts, mountFuses);
Check("TargetScheduler returns null when only 313+ targets remain in 1-312 scope",
    scopedPick3 == null);

Console.WriteLine($"{passed} offline checks passed.");
