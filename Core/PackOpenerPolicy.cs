namespace SirenAtlas.Core;

public enum PackOpenStopMode
{
    StopWhenPackComplete = 0,
    StopWhenExclusivesComplete = 1,
    OpenAllInBag = 2,
}

public enum PackOpenActionKind
{
    Wait,
    RegisterCard,
    OpenPack,
    Complete,
    StopBlocked,
}

public sealed record BagPackCandidate(
    uint PackItemId,
    string PackName,
    int BagCount,
    PackTooltipSummary Summary);

public sealed record PackOpenDecision(
    PackOpenActionKind Action,
    uint ItemId,
    string Label,
    string Reason);

/// <summary>
/// Pure decision policy for auto-opening Triple Triad card packs from inventory
/// and optionally registering newly dropped cards before evaluating stop criteria.
/// </summary>
public static class PackOpenerPolicy
{
    public const int MaxConsecutiveStalls = 5;

    public static PackOpenDecision Evaluate(
        (uint ItemId, string Name)? unregisteredCardInBag,
        IReadOnlyList<BagPackCandidate> bagPacks,
        uint targetPackItemId,
        PackOpenStopMode stopMode,
        bool autoRegisterNewCards,
        int freeBagSlots,
        int consecutiveStalls)
    {
        if (consecutiveStalls >= MaxConsecutiveStalls)
        {
            return new PackOpenDecision(
                PackOpenActionKind.StopBlocked,
                0,
                "",
                "连续多次未能消耗物品（请停止移动、下坐骑并关闭商店/对话窗口），已自动停止");
        }

        // Always register an unowned card in bag first so completion checks see the updated collection
        // and any single-quantity card stack can free an inventory slot before opening the next pack.
        if (autoRegisterNewCards && unregisteredCardInBag is { ItemId: > 0 } card)
        {
            return new PackOpenDecision(
                PackOpenActionKind.RegisterCard,
                card.ItemId,
                card.Name,
                $"登记新卡：{card.Name}");
        }

        var inBag = bagPacks
            .Where(p => p.BagCount > 0 && (targetPackItemId == 0 || p.PackItemId == targetPackItemId))
            .ToArray();

        if (inBag.Length == 0)
        {
            return new PackOpenDecision(
                PackOpenActionKind.Complete,
                0,
                "",
                targetPackItemId == 0 ? "背包内已无剩余幻卡包" : "背包内已无所选幻卡包");
        }

        BagPackCandidate? chosen = null;
        foreach (var pack in inBag)
        {
            var eligible = stopMode switch
            {
                PackOpenStopMode.StopWhenPackComplete => pack.Summary.MissingCount > 0,
                PackOpenStopMode.StopWhenExclusivesComplete => pack.Summary.ExclusiveMissingCount > 0,
                _ => true,
            };
            if (eligible)
            {
                chosen = pack;
                break;
            }
        }

        if (chosen == null)
        {
            var reason = stopMode == PackOpenStopMode.StopWhenExclusivesComplete
                ? "背包内目标卡包的独占卡已全部收集，已自动停手"
                : "背包内目标卡包已全部集齐，已自动停手";
            return new PackOpenDecision(PackOpenActionKind.Complete, 0, "", reason);
        }

        // Opening a stack of >1 pack can require 1 empty slot if the dropped card is not already stacked in bag.
        if (freeBagSlots < 1 && chosen.BagCount > 1)
        {
            return new PackOpenDecision(
                PackOpenActionKind.StopBlocked,
                0,
                chosen.PackName,
                "背包已满（剩余 0 格），已自动停止开包");
        }

        return new PackOpenDecision(
            PackOpenActionKind.OpenPack,
            chosen.PackItemId,
            chosen.PackName,
            $"开启 {chosen.PackName}（余 {chosen.BagCount}，缺 {chosen.Summary.MissingCount}/{chosen.Summary.TotalCount}）");
    }
}
