namespace SirenAtlas.Core;

public sealed class SchedulerOptions
{
    public CampaignMode Mode { get; set; } = CampaignMode.NpcThenCombat;
    public bool EnableQuestionableUnlock { get; set; } = true;
    public bool PrioritizeQuestionableUnlocks { get; set; } = false;
    public bool IncludeBattlehall { get; set; } = true;
    public bool IncludeMultiAreaRoutes { get; set; } = true;
    public bool PreferUnsyncDuties { get; set; } = true;
    public int DutySupportMinLevel { get; set; } = DutyModeSelector.DefaultSupportMinLevel;
    public bool PreferTrustOverSupport { get; set; } = false;
    public bool IncludeFateDrops { get; set; } = true;
    public bool SkipCardsAvailableFromNpcInCombat { get; set; } = true;
    public int PlayerLevel { get; set; } = 100;
    public IReadOnlySet<int>? TargetCardIds { get; set; }
}

public sealed class FuseTracker
{
    private readonly Dictionary<string, string> skippedReasons = new(StringComparer.OrdinalIgnoreCase);

    public int Version { get; private set; }
    public bool IsSkipped(string key) => skippedReasons.ContainsKey(key);
    public string? GetSkipReason(string key) => skippedReasons.GetValueOrDefault(key);
    public IReadOnlyDictionary<string, string> AllSkipped => skippedReasons;
    public void MarkSkipped(string key, string reason) { skippedReasons[key] = reason; Version++; }
    public void ClearSkip(string key) { if (skippedReasons.Remove(key)) Version++; }
    public void ClearAll() { if (skippedReasons.Count > 0) { skippedReasons.Clear(); Version++; } }
}

public static class TargetScheduler
{
    public static int CountTargetMissingCards(NpcRewardCard[] rewards, IReadOnlySet<int>? targetCardIds)
    {
        var count = 0;
        foreach (var r in rewards)
        {
            if (!r.IsOwned && (targetCardIds == null || targetCardIds.Contains(r.CardId)))
                count++;
        }
        return count;
    }

    public static bool HasTargetMissingCards(NpcRewardCard[] rewards, IReadOnlySet<int>? targetCardIds) =>
        CountTargetMissingCards(rewards, targetCardIds) > 0;

    public static NpcAvailability EvaluateNpc(
        NpcRecord npc,
        int currentEtMinutes,
        SchedulerOptions options,
        FuseTracker fuses,
        uint currentTerritoryId)
    {
        if (!HasTargetMissingCards(npc.Rewards, options.TargetCardIds))
            return NpcAvailability.Completed;

        var key = NpcKey(npc.TriadRowId);
        if (fuses.IsSkipped(key))
            return NpcAvailability.SkippedOrFused;

        if (!npc.IsUnlocked)
            return options.EnableQuestionableUnlock && npc.IsQuestionableUnlockable
                ? NpcAvailability.LockedUnlockable
                : NpcAvailability.LockedManual;

        if (npc.AccessKind == NpcAccessKind.MissingLocation)
            return NpcAvailability.ManualZoneNeeded;

        if (npc.AccessKind == NpcAccessKind.ManualZone && !npc.MatchesTerritory(currentTerritoryId))
            return NpcAvailability.ManualZoneNeeded;

        if (npc.AccessKind == NpcAccessKind.Battlehall && !options.IncludeBattlehall && !npc.MatchesTerritory(currentTerritoryId))
            return NpcAvailability.ManualZoneNeeded;

        if (npc.AccessKind == NpcAccessKind.MultiAreaRoute && !options.IncludeMultiAreaRoutes && !npc.MatchesTerritory(currentTerritoryId))
            return NpcAvailability.ManualZoneNeeded;

        if (npc.HasTimeWindow && !EorzeaTime.IsWindowOpen(npc.StartTimeRaw, npc.EndTimeRaw, currentEtMinutes))
            return NpcAvailability.WaitingTimeWindow;

        return NpcAvailability.Ready;
    }

    public static ScheduledTarget? SelectNext(
        IReadOnlyList<NpcRecord> npcs,
        IReadOnlyList<CombatTargetRecord> combats,
        uint currentTerritoryId,
        int currentEtMinutes,
        SchedulerOptions options,
        FuseTracker fuses,
        IReadOnlySet<uint>? activeFateIdsInWorld = null)
    {
        ScheduledTarget? npcPick = null;
        ScheduledTarget? combatPick = null;

        if (options.Mode is CampaignMode.NpcOnly or CampaignMode.NpcThenCombat)
            npcPick = SelectNextNpc(npcs, currentTerritoryId, currentEtMinutes, options, fuses);

        if (npcPick != null && options.Mode == CampaignMode.NpcThenCombat)
            return npcPick;

        if (options.Mode is CampaignMode.CombatOnly or CampaignMode.NpcThenCombat)
        {
            var npcDropCardIds = options.SkipCardsAvailableFromNpcInCombat
                ? npcs.Where(n => HasTargetMissingCards(n.Rewards, options.TargetCardIds)
                                  && (n.IsUnlocked || (options.EnableQuestionableUnlock && n.IsQuestionableUnlockable)))
                      .SelectMany(n => n.Rewards
                          .Where(r => !r.IsOwned && (options.TargetCardIds == null || options.TargetCardIds.Contains(r.CardId)))
                          .Select(r => r.CardId))
                      .ToHashSet()
                : [];
            combatPick = SelectNextCombat(combats, currentTerritoryId, options, fuses, npcDropCardIds, activeFateIdsInWorld);
        }

        return npcPick ?? combatPick;
    }

    public static ScheduledTarget? SelectNextNpc(
        IReadOnlyList<NpcRecord> npcs,
        uint currentTerritoryId,
        int currentEtMinutes,
        SchedulerOptions options,
        FuseTracker fuses)
    {
        var ready = new List<(NpcRecord Npc, int Priority, int Secondary)>();
        var unlockable = new List<NpcRecord>();

        foreach (var npc in npcs)
        {
            var status = EvaluateNpc(npc, currentEtMinutes, options, fuses, currentTerritoryId);
            if (status == NpcAvailability.Ready)
            {
                var sameZone = npc.MatchesTerritory(currentTerritoryId);
                var closeInEt = npc.HasTimeWindow ? EorzeaTime.EtMinutesUntilClose(npc.StartTimeRaw, npc.EndTimeRaw, currentEtMinutes) : int.MaxValue;
                var closingSoon = npc.HasTimeWindow && closeInEt <= 360; // <= 6 ET hours (~17.5 real min)

                var bucket = sameZone ? 0
                    : closingSoon ? 1
                    : npc.AccessKind == NpcAccessKind.Direct ? 2
                    : npc.AccessKind == NpcAccessKind.MultiAreaRoute ? 3
                    : npc.AccessKind == NpcAccessKind.Battlehall ? 4
                    : 5;

                var missingForScope = CountTargetMissingCards(npc.Rewards, options.TargetCardIds);
                var secondary = closingSoon ? closeInEt : -missingForScope;
                ready.Add((npc, bucket, secondary));
            }
            else if (status == NpcAvailability.LockedUnlockable)
            {
                unlockable.Add(npc);
            }
        }

        if (options.PrioritizeQuestionableUnlocks && unlockable.Count > 0)
        {
            var next = unlockable.OrderByDescending(n => CountTargetMissingCards(n.Rewards, options.TargetCardIds)).ThenBy(n => n.TriadRowId).First();
            return new ScheduledTarget(
                CollectionTrack.NpcDuel,
                NpcKey(next.TriadRowId),
                next.Name,
                next.TerritoryTypeId,
                Npc: next,
                NeedsQuestUnlock: true,
                Reason: $"优先通过 Questionable 解锁前置任务 #{next.NextUnlockQuestId}");
        }

        if (ready.Count > 0)
        {
            var best = ready
                .OrderBy(x => x.Priority)
                .ThenBy(x => x.Secondary)
                .ThenBy(x => x.Npc.TerritoryTypeId)
                .ThenBy(x => x.Npc.TriadRowId)
                .First().Npc;

            var bestMissing = CountTargetMissingCards(best.Rewards, options.TargetCardIds);
            var reason = best.MatchesTerritory(currentTerritoryId) ? "同地图优先"
                : best.HasTimeWindow ? $"限时开放 (剩余 {EorzeaTime.EtMinutesToRealMinutes(EorzeaTime.EtMinutesUntilClose(best.StartTimeRaw, best.EndTimeRaw, currentEtMinutes)):F0}m)"
                : best.AccessKind == NpcAccessKind.Battlehall ? "幻卡对局室集中清理"
                : $"缺 {bestMissing} 张卡";

            return new ScheduledTarget(CollectionTrack.NpcDuel, NpcKey(best.TriadRowId), best.Name, best.TerritoryTypeId, Npc: best, Reason: reason);
        }

        if (unlockable.Count > 0)
        {
            var next = unlockable.OrderByDescending(n => CountTargetMissingCards(n.Rewards, options.TargetCardIds)).ThenBy(n => n.TriadRowId).First();
            return new ScheduledTarget(
                CollectionTrack.NpcDuel,
                NpcKey(next.TriadRowId),
                next.Name,
                next.TerritoryTypeId,
                Npc: next,
                NeedsQuestUnlock: true,
                Reason: $"通过 Questionable 解锁前置任务 #{next.NextUnlockQuestId}");
        }

        return null;
    }

    public static ScheduledTarget? SelectNextUnlockOnly(
        IReadOnlyList<NpcRecord> npcs,
        uint currentTerritoryId,
        int currentEtMinutes,
        SchedulerOptions options,
        FuseTracker fuses)
    {
        var unlockOptions = new SchedulerOptions
        {
            Mode = CampaignMode.NpcOnly,
            EnableQuestionableUnlock = true,
            PrioritizeQuestionableUnlocks = true,
            IncludeBattlehall = options.IncludeBattlehall,
            IncludeMultiAreaRoutes = options.IncludeMultiAreaRoutes,
            PlayerLevel = options.PlayerLevel,
            TargetCardIds = options.TargetCardIds,
        };

        var unlockable = npcs
            .Where(n => EvaluateNpc(n, currentEtMinutes, unlockOptions, fuses, currentTerritoryId) == NpcAvailability.LockedUnlockable)
            .OrderByDescending(n => CountTargetMissingCards(n.Rewards, options.TargetCardIds))
            .ThenBy(n => n.TriadRowId)
            .FirstOrDefault();

        if (unlockable == null)
            return null;

        return new ScheduledTarget(
            CollectionTrack.NpcDuel,
            NpcKey(unlockable.TriadRowId),
            unlockable.Name,
            unlockable.TerritoryTypeId,
            Npc: unlockable,
            NeedsQuestUnlock: true,
            Reason: $"一键前置解锁：任务 #{unlockable.NextUnlockQuestId}");
    }

    public static ScheduledTarget? SelectNextCombat(
        IReadOnlyList<CombatTargetRecord> combats,
        uint currentTerritoryId,
        SchedulerOptions options,
        FuseTracker fuses,
        IReadOnlySet<int> skipCardIds,
        IReadOnlySet<uint>? activeFateIdsInWorld)
    {
        var candidates = new List<(CombatTargetRecord Target, int Bucket, int Secondary, CollectionTrack Track, string Reason)>();

        foreach (var target in combats)
        {
            if (!HasTargetMissingCards(target.Rewards, options.TargetCardIds) || fuses.IsSkipped(target.Key))
                continue;

            var remainingDistinct = target.Rewards.Count(r =>
                !r.IsOwned
                && (options.TargetCardIds == null || options.TargetCardIds.Contains(r.CardId))
                && !skipCardIds.Contains(r.CardId));
            if (remainingDistinct == 0)
                continue;

            if (target.Tier == CombatAutomationTier.FateAuto)
            {
                if (!options.IncludeFateDrops || target.FateIds.Length == 0)
                    continue;
                var isActiveHere = activeFateIdsInWorld != null && target.FateIds.Any(activeFateIdsInWorld.Contains);
                var bucket = isActiveHere ? 0 : 4;
                var reason = isActiveHere ? "目标 FATE 已刷新" : "前往目标地图蹲守 FATE";
                candidates.Add((target, bucket, -remainingDistinct, CollectionTrack.CombatFate, reason));
                continue;
            }

            if (target.Tier == CombatAutomationTier.AutoDutyCandidate && target.IsUnlocked && target.AutoDutyHasPath)
            {
                var plan = DutyModeSelector.Resolve(target, options.DutySupportMinLevel, options.PreferTrustOverSupport);
                if (!plan.CanAutoRun)
                    continue;

                var bucket = plan.Mode == DutyRunMode.Unsync ? 1
                    : plan.Mode is DutyRunMode.Support or DutyRunMode.Trust ? 2
                    : 3;
                candidates.Add((target, bucket, target.RequiredLevel, CollectionTrack.CombatDuty, plan.Reason));
            }
        }

        if (candidates.Count == 0)
            return null;

        var best = candidates
            .OrderBy(c => c.Bucket)
            .ThenBy(c => c.Secondary)
            .ThenBy(c => c.Target.ContentFinderConditionId)
            .First();

        return new ScheduledTarget(best.Track, best.Target.Key, best.Target.DisplayName, best.Target.TerritoryTypeId, Combat: best.Target, Reason: best.Reason);
    }

    public static string NpcKey(uint triadRowId) => $"npc:{triadRowId}";
    public static string DutyKey(uint cfcId) => $"cfc:{cfcId}";
    public static string FateKey(int cardId) => $"fate:{cardId}";
}
