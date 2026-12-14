namespace SirenAtlas.Core;

public sealed record PackCardStatus(
    int CardId,
    string Name,
    byte Stars,
    bool IsOwned,
    bool InInventory,
    bool IsExclusive,
    string CardNumber = "");

public sealed record PackTooltipSummary(
    int TotalCount,
    int OwnedCount,
    int MissingCount,
    int ExclusiveMissingCount,
    PackCardStatus[] ExclusiveMissing,
    PackCardStatus[] AlternativeMissing);

/// <summary>
/// Pure, deterministic logic for Triple Triad card pack item tooltips (AddonItemDetail).
/// Kept free of Dalamud/FFXIVClientStructs references so all matching, idempotency,
/// and formatting edge cases are directly verifiable offline.
/// </summary>
public static class PackTooltipFormatter
{
    public const string Marker = "【SirenAtlas】";
    public const int DefaultDescriptionIndex = 13;

    /// <summary>
    /// Normalizes Dalamud's IGameGui.HoveredItem into a base Lumina Item RowId.
    /// Strips Collectible (+500,000) and HQ (+1,000,000) offsets; ignores non-item/invalid IDs.
    /// </summary>
    public static uint NormalizeHoveredItemId(ulong rawHoveredItem)
    {
        if (rawHoveredItem == 0 || rawHoveredItem >= 2_000_000)
            return 0;
        return (uint)(rawHoveredItem % 500_000);
    }

    /// <summary>
    /// Extracts a short stable prefix from the localized Lumina Item.Description
    /// so we can dynamically locate the Description slot in ItemDetail's StringArrayData
    /// even if a future patch shifts its array index.
    /// </summary>
    public static string ExtractDescriptionPrefix(string? localizedDescription)
    {
        if (string.IsNullOrWhiteSpace(localizedDescription))
            return "";
        var firstLine = localizedDescription
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .FirstOrDefault(s => s.Length > 0) ?? "";
        return firstLine.Length <= 16 ? firstLine : firstLine[..16];
    }

    /// <summary>
    /// Verifies that slot 0 matches the expected pack name and locates the StringArrayData
    /// index containing the item's Description text (checking index 13 first, then scanning).
    /// Returns -1 if title does not match or description slot cannot be verified.
    /// </summary>
    public static int FindDescriptionIndex(
        IReadOnlyList<string?> slots,
        string expectedName,
        string expectedDescPrefix)
    {
        if (slots.Count == 0 || string.IsNullOrWhiteSpace(expectedName) || string.IsNullOrWhiteSpace(expectedDescPrefix))
            return -1;

        var title = slots[0]?.Trim() ?? "";
        if (title.Length == 0 || !title.Contains(expectedName, StringComparison.OrdinalIgnoreCase))
            return -1;

        if (DefaultDescriptionIndex < slots.Count
            && slots[DefaultDescriptionIndex] is { Length: > 0 } defText
            && defText.Contains(expectedDescPrefix, StringComparison.Ordinal))
        {
            return DefaultDescriptionIndex;
        }

        var maxScan = Math.Min(slots.Count, 64);
        for (var i = 1; i < maxScan; i++)
        {
            if (slots[i] is { Length: > 0 } text && text.Contains(expectedDescPrefix, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    public static bool AlreadyAnnotated(string? descriptionText) =>
        !string.IsNullOrEmpty(descriptionText)
        && descriptionText.Contains(Marker, StringComparison.Ordinal);

    public static PackTooltipSummary Summarize(IReadOnlyList<PackCardStatus> cards)
    {
        var total = cards.Count;
        var owned = 0;
        var exclusiveMissing = new List<PackCardStatus>();
        var alternativeMissing = new List<PackCardStatus>();

        foreach (var card in cards)
        {
            if (card.IsOwned)
            {
                owned++;
            }
            else if (card.IsExclusive)
            {
                exclusiveMissing.Add(card);
            }
            else
            {
                alternativeMissing.Add(card);
            }
        }

        exclusiveMissing.Sort(CompareMissing);
        alternativeMissing.Sort(CompareMissing);

        return new PackTooltipSummary(
            TotalCount: total,
            OwnedCount: owned,
            MissingCount: total - owned,
            ExclusiveMissingCount: exclusiveMissing.Count,
            ExclusiveMissing: exclusiveMissing.ToArray(),
            AlternativeMissing: alternativeMissing.ToArray());
    }

    public static string BuildHeaderText(PackTooltipSummary summary)
    {
        if (summary.MissingCount <= 0)
            return $"{Marker}该卡包已全齐 ({summary.OwnedCount}/{summary.TotalCount})";

        return summary.ExclusiveMissingCount > 0
            ? $"{Marker}缺 {summary.MissingCount}/{summary.TotalCount} 张（独占缺 {summary.ExclusiveMissingCount}）："
            : $"{Marker}缺 {summary.MissingCount}/{summary.TotalCount} 张（无独占缺卡）：";
    }

    public static string FormatCardLabel(PackCardStatus card)
    {
        var label = CardNumberHelper.FormatDisplay(card.CardNumber, card.Name);
        return card.InInventory
            ? $"{label}(★{card.Stars})[包内]"
            : $"{label}(★{card.Stars})";
    }

    private static int CompareMissing(PackCardStatus a, PackCardStatus b)
    {
        var starCmp = b.Stars.CompareTo(a.Stars);
        return starCmp != 0 ? starCmp : a.CardId.CompareTo(b.CardId);
    }
}
