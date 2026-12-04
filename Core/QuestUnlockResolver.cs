namespace SirenAtlas.Core;

public sealed record QuestNodeInfo(
    uint QuestId,
    uint[] PreviousQuests,
    bool RequireAllPreviousQuests,
    uint[] QuestLocks,
    string BeastTribeName = "",
    byte BeastReputationRank = 0,
    string SatisfactionNpcName = "",
    byte SatisfactionLevel = 0,
    string RequiredJobName = "",
    string[] RequiredDutyNames = null!);

public sealed record QuestUnlockResolution(
    bool IsUnlocked,
    bool IsQuestionableUnlockable,
    uint NextQuestId,
    string BlockReason);

/// <summary>
/// Pure, deterministic resolver for Triple Triad NPC quest prerequisite DAGs.
/// Handles:
/// - Multi-root AND and OR requirements (e.g. 2-quest unlocks and 3-Grand-Company OR unlocks)
/// - Inner Quest.PreviousQuestJoin == 2 (OR-joins) and Quest.QuestLock mutually-exclusive legacy quests
/// - Deep chains up to depth 64 (Hildibrand 35, Bozja 30, Moogle 25, Eden 17, Pandaemonium 15, Omega 14, BLU 13)
/// - Frontier blocker identification + human-readable lock reason when Questionable cannot currently run the chain
/// </summary>
public static class QuestUnlockResolver
{
    public const int MaxPrerequisiteDepth = 64;

    public static QuestUnlockResolution Resolve(
        uint[] requiredQuests,
        bool requireAll,
        bool beatenOnce,
        IReadOnlyDictionary<uint, QuestNodeInfo> graph,
        Func<uint, bool> isQuestComplete,
        Func<uint, bool>? isQuestionableReadyAndSupported = null,
        Func<uint, bool>? isQuestUnobtainable = null,
        Func<uint, bool>? hasQuestPath = null,
        Func<uint, string>? getLockedReason = null)
    {
        if (beatenOnce || requiredQuests.Length == 0)
            return new QuestUnlockResolution(true, false, 0, "");

        var incompleteRoots = new List<uint>(requiredQuests.Length);
        if (requireAll)
        {
            foreach (var q in requiredQuests)
            {
                if (q != 0 && !isQuestComplete(q))
                    incompleteRoots.Add(q);
            }
            if (incompleteRoots.Count == 0)
                return new QuestUnlockResolution(true, false, 0, "");
        }
        else
        {
            foreach (var q in requiredQuests)
            {
                if (q != 0 && isQuestComplete(q))
                    return new QuestUnlockResolution(true, false, 0, "");
                if (q != 0)
                    incompleteRoots.Add(q);
            }
            if (incompleteRoots.Count == 0)
                return new QuestUnlockResolution(true, false, 0, "");
        }

        // Filter out mutually-exclusive / unobtainable roots when evaluating OR alternatives (e.g. other Grand Companies).
        var candidateRoots = FilterObtainable(incompleteRoots, requireAll, graph, isQuestComplete, isQuestUnobtainable);

        // Pass 1: Search ALL candidate roots for any quest currently ready & supported by Questionable.
        if (isQuestionableReadyAndSupported != null)
        {
            var visited = new HashSet<uint>();
            foreach (var root in candidateRoots)
            {
                var actionable = FindActionableQuest(
                    root, graph, isQuestComplete, isQuestionableReadyAndSupported, isQuestUnobtainable, visited, 0);
                if (actionable != 0)
                    return new QuestUnlockResolution(false, true, actionable, "");
            }
        }

        // Pass 2: Nothing is auto-runnable right now -> locate the true frontier blocker quest
        // (an incomplete quest whose own PreviousQuest requirements are already satisfied).
        var frontierVisited = new HashSet<uint>();
        uint frontierQuest = 0;
        foreach (var root in candidateRoots)
        {
            frontierQuest = FindFrontierBlocker(root, graph, isQuestComplete, isQuestUnobtainable, frontierVisited, 0);
            if (frontierQuest != 0)
                break;
        }
        if (frontierQuest == 0)
            frontierQuest = candidateRoots[0];

        var blockReason = BuildBlockReason(frontierQuest, graph, hasQuestPath, getLockedReason);
        return new QuestUnlockResolution(false, false, frontierQuest, blockReason);
    }

    private static List<uint> FilterObtainable(
        List<uint> quests,
        bool requireAll,
        IReadOnlyDictionary<uint, QuestNodeInfo> graph,
        Func<uint, bool> isQuestComplete,
        Func<uint, bool>? isQuestUnobtainable)
    {
        if (requireAll || quests.Count <= 1)
            return quests;

        var filtered = new List<uint>(quests.Count);
        foreach (var q in quests)
        {
            if (IsLockedOutByQuestLock(q, graph, isQuestComplete))
                continue;
            if (isQuestUnobtainable != null && isQuestUnobtainable(q))
                continue;
            filtered.Add(q);
        }
        return filtered.Count > 0 ? filtered : quests;
    }

    private static bool IsLockedOutByQuestLock(
        uint questId,
        IReadOnlyDictionary<uint, QuestNodeInfo> graph,
        Func<uint, bool> isQuestComplete)
    {
        if (!graph.TryGetValue(questId, out var node) || node.QuestLocks.Length == 0)
            return false;
        foreach (var lockQ in node.QuestLocks)
        {
            if (lockQ != 0 && isQuestComplete(lockQ))
                return true;
        }
        return false;
    }

    private static bool ArePreviousQuestsSatisfied(
        QuestNodeInfo node,
        Func<uint, bool> isQuestComplete)
    {
        if (node.PreviousQuests.Length == 0) return true;
        if (node.RequireAllPreviousQuests)
        {
            foreach (var p in node.PreviousQuests)
                if (p != 0 && !isQuestComplete(p)) return false;
            return true;
        }
        else
        {
            foreach (var p in node.PreviousQuests)
                if (p != 0 && isQuestComplete(p)) return true;
            return false;
        }
    }

    private static uint FindActionableQuest(
        uint questId,
        IReadOnlyDictionary<uint, QuestNodeInfo> graph,
        Func<uint, bool> isQuestComplete,
        Func<uint, bool> isReady,
        Func<uint, bool>? isUnobtainable,
        HashSet<uint> visited,
        int depth)
    {
        if (questId == 0 || depth > MaxPrerequisiteDepth || !visited.Add(questId))
            return 0;
        if (isQuestComplete(questId))
            return 0;
        if (IsLockedOutByQuestLock(questId, graph, isQuestComplete))
            return 0;
        if (isUnobtainable != null && isUnobtainable(questId))
            return 0;
        if (isReady(questId))
            return questId;

        if (!graph.TryGetValue(questId, out var node) || node.PreviousQuests.Length == 0)
            return 0;

        // CRITICAL: For OR-join quests (PreviousQuestJoin == 2), if ANY prerequisite is already complete,
        // this quest's quest prerequisites are satisfied — NEVER walk into sibling mutually-exclusive branches!
        if (!node.RequireAllPreviousQuests && ArePreviousQuestsSatisfied(node, isQuestComplete))
            return 0;

        foreach (var p in node.PreviousQuests)
        {
            if (p == 0 || isQuestComplete(p)) continue;
            var found = FindActionableQuest(p, graph, isQuestComplete, isReady, isUnobtainable, visited, depth + 1);
            if (found != 0)
                return found;
        }

        return 0;
    }

    private static uint FindFrontierBlocker(
        uint questId,
        IReadOnlyDictionary<uint, QuestNodeInfo> graph,
        Func<uint, bool> isQuestComplete,
        Func<uint, bool>? isUnobtainable,
        HashSet<uint> visited,
        int depth)
    {
        if (questId == 0 || depth > MaxPrerequisiteDepth || !visited.Add(questId))
            return 0;
        if (isQuestComplete(questId))
            return 0;
        if (IsLockedOutByQuestLock(questId, graph, isQuestComplete))
            return 0;
        if (isUnobtainable != null && isUnobtainable(questId))
            return 0;

        if (!graph.TryGetValue(questId, out var node) || ArePreviousQuestsSatisfied(node, isQuestComplete))
            return questId;

        var incompletePrereqs = new List<uint>(node.PreviousQuests.Length);
        foreach (var p in node.PreviousQuests)
            if (p != 0 && !isQuestComplete(p))
                incompletePrereqs.Add(p);

        var candidates = FilterObtainable(incompletePrereqs, node.RequireAllPreviousQuests, graph, isQuestComplete, isUnobtainable);
        foreach (var p in candidates)
        {
            var deeper = FindFrontierBlocker(p, graph, isQuestComplete, isUnobtainable, visited, depth + 1);
            if (deeper != 0)
                return deeper;
        }

        return questId;
    }

    private static string BuildBlockReason(
        uint questId,
        IReadOnlyDictionary<uint, QuestNodeInfo> graph,
        Func<uint, bool>? hasQuestPath,
        Func<uint, string>? getLockedReason)
    {
        var tags = new List<string>(3);

        if (graph.TryGetValue(questId, out var node))
        {
            if (node.SatisfactionLevel > 0)
            {
                tags.Add(string.IsNullOrWhiteSpace(node.SatisfactionNpcName)
                    ? $"お得意様 信頼度 Lv.{node.SatisfactionLevel}"
                    : $"老主顾 {node.SatisfactionNpcName} Lv.{node.SatisfactionLevel}");
            }
            if (node.BeastReputationRank > 0)
            {
                tags.Add(string.IsNullOrWhiteSpace(node.BeastTribeName)
                    ? $"友好度 R{node.BeastReputationRank}"
                    : $"友好度 R{node.BeastReputationRank}");
            }
            if (!string.IsNullOrWhiteSpace(node.RequiredJobName))
                tags.Add($"需职业 {node.RequiredJobName}");
            if (node.RequiredDutyNames is { Length: > 0 })
                tags.Add($"需副本 {node.RequiredDutyNames[0]}");
        }

        if (hasQuestPath != null && !hasQuestPath(questId))
        {
            tags.Add("Questionable 无路径");
        }
        else if (getLockedReason != null)
        {
            var qReason = getLockedReason(questId)?.Trim();
            if (!string.IsNullOrEmpty(qReason) && tags.Count == 0)
                tags.Add(qReason);
        }

        return string.Join(" / ", tags);
    }
}
