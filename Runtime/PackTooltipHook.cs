using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using SirenAtlas.Catalog;
using SirenAtlas.Core;

namespace SirenAtlas.Runtime;

/// <summary>
/// Hooks AddonItemDetail PreRequestedUpdate to append live missing-card annotations
/// directly into the native item tooltip description of Triple Triad Card Packs
/// (Gold Saucer Card Trader shop, inventory, saddlebag, retainer, hotbar, and chat links).
/// </summary>
public sealed unsafe class PackTooltipHook : IDisposable
{
    private const ushort ColorCompleteGreen = 42;
    private const ushort ColorExclusiveGold = 559;
    private const ushort ColorAlternativeBlue = 57;

    private sealed record PackDescriptor(
        uint PackItemId,
        string LocalizedName,
        string LocalizedDescPrefix);

    private readonly IAddonLifecycle addonLifecycle;
    private readonly IGameGui gui;
    private readonly Configuration config;
    private readonly AtlasCatalog catalog;
    private readonly GameStateReader state;
    private readonly AtlasLogger logger;

    private readonly Dictionary<uint, PackDescriptor> packsByItemId = [];
    private readonly Dictionary<string, PackDescriptor> packsByName = new(StringComparer.OrdinalIgnoreCase);
    private bool registered;
    private DateTime lastErrorLogUtc = DateTime.MinValue;

    public PackTooltipHook(
        IAddonLifecycle addonLifecycle,
        IGameGui gui,
        IDataManager data,
        Configuration config,
        AtlasCatalog catalog,
        GameStateReader state,
        AtlasLogger logger)
    {
        this.addonLifecycle = addonLifecycle;
        this.gui = gui;
        this.config = config;
        this.catalog = catalog;
        this.state = state;
        this.logger = logger;

        BuildPackDescriptors(data);

        if (packsByItemId.Count > 0)
        {
            addonLifecycle.RegisterListener(AddonEvent.PreRequestedUpdate, "ItemDetail", OnItemDetailPreRequestedUpdate);
            registered = true;
        }
    }

    private void BuildPackDescriptors(IDataManager data)
    {
        var itemSheet = data.GetExcelSheet<Item>();
        if (itemSheet == null) return;

        foreach (var pack in ShopCatalogRules.AllTriadPacks)
        {
            var row = itemSheet.GetRowOrDefault(pack.PackItemId);
            if (row == null) continue;

            var name = row.Value.Name.ToString().Trim();
            var descPrefix = PackTooltipFormatter.ExtractDescriptionPrefix(row.Value.Description.ToString());
            if (name.Length == 0 || descPrefix.Length == 0) continue;

            var desc = new PackDescriptor(pack.PackItemId, name, descPrefix);
            packsByItemId[pack.PackItemId] = desc;
            packsByName[name] = desc;
        }
    }

    private void OnItemDetailPreRequestedUpdate(AddonEvent type, AddonArgs args)
    {
        if (!config.EnablePackTooltip || !state.IsPlayerAvailable)
            return;

        try
        {
            // Fast path: for 99.99% of hovered items, exit in O(1) without touching native UI arrays.
            var rawHovered = gui.HoveredItem;
            PackDescriptor? candidate = null;
            if (rawHovered != 0)
            {
                var baseId = PackTooltipFormatter.NormalizeHoveredItemId(rawHovered);
                if (!packsByItemId.TryGetValue(baseId, out candidate))
                    return;
            }

            var stage = AtkStage.Instance();
            var sa = stage != null ? stage->GetStringArrayData(StringArrayType.ItemDetail) : null;
            if (sa == null || sa->StringArray == null || sa->Size <= 0)
                return;

            var span = sa->Span;
            var titleText = ReadPlainText(span, 0);
            if (string.IsNullOrWhiteSpace(titleText))
                return;

            if (candidate == null)
            {
                // Fallback when HoveredItem == 0 (e.g., chat item link or reward preview): match exact localized pack name.
                var trimmedTitle = titleText.Trim();
                if (!packsByName.TryGetValue(trimmedTitle, out candidate))
                {
                    foreach (var kv in packsByName)
                    {
                        if (trimmedTitle.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                        {
                            candidate = kv.Value;
                            break;
                        }
                    }
                    if (candidate == null) return;
                }
            }

            var scanLen = Math.Min(span.Length, 64);
            var slotTexts = new string?[scanLen];
            slotTexts[0] = titleText;
            if (PackTooltipFormatter.DefaultDescriptionIndex < scanLen)
                slotTexts[PackTooltipFormatter.DefaultDescriptionIndex] = ReadPlainText(span, PackTooltipFormatter.DefaultDescriptionIndex);

            var descIdx = PackTooltipFormatter.FindDescriptionIndex(slotTexts, candidate.LocalizedName, candidate.LocalizedDescPrefix);
            if (descIdx < 0)
            {
                for (var i = 1; i < scanLen; i++)
                {
                    if (i == PackTooltipFormatter.DefaultDescriptionIndex) continue;
                    slotTexts[i] = ReadPlainText(span, i);
                }
                descIdx = PackTooltipFormatter.FindDescriptionIndex(slotTexts, candidate.LocalizedName, candidate.LocalizedDescPrefix);
            }

            if (descIdx < 0 || descIdx >= span.Length)
                return;

            var descPlain = slotTexts[descIdx];
            if (PackTooltipFormatter.AlreadyAnnotated(descPlain))
                return;

            var rawDesc = span[descIdx].AsSpan();
            if (rawDesc.IsEmpty)
                return;

            var invItems = state.ReadInventoryItemIds();
            var cardStatuses = catalog.BuildLivePackCardStatuses(candidate.PackItemId, invItems);
            if (cardStatuses.Length == 0)
                return;

            var summary = PackTooltipFormatter.Summarize(cardStatuses);
            var suffixBytes = BuildSuffixSeString(summary).Encode();
            var combined = new byte[rawDesc.Length + suffixBytes.Length + 1];
            rawDesc.CopyTo(combined);
            suffixBytes.CopyTo(combined, rawDesc.Length);
            combined[^1] = 0;

            sa->SetValue(descIdx, combined, readBeforeWrite: false, managed: true, suppressUpdates: true);
        }
        catch (Exception ex)
        {
            var now = DateTime.UtcNow;
            if (now - lastErrorLogUtc >= TimeSpan.FromSeconds(10))
            {
                lastErrorLogUtc = now;
                logger.Warn("Tooltip", $"幻卡包悬浮提示标注失败：{ex.Message}");
            }
        }
    }

    private static string? ReadPlainText(ReadOnlySpan<InteropGenerator.Runtime.CStringPointer> span, int index)
    {
        if (index < 0 || index >= span.Length) return null;
        var ptr = span[index];
        if (!ptr.HasValue) return null;
        var raw = ptr.AsSpan();
        if (raw.IsEmpty) return "";
        return SeString.Parse(raw).TextValue;
    }

    private static SeString BuildSuffixSeString(PackTooltipSummary summary)
    {
        var b = new SeStringBuilder();
        b.Add(new NewLinePayload());
        b.Add(new NewLinePayload());

        if (summary.MissingCount <= 0)
        {
            b.AddUiForeground(PackTooltipFormatter.BuildHeaderText(summary), ColorCompleteGreen);
            return b.Build();
        }

        b.AddUiForeground(PackTooltipFormatter.BuildHeaderText(summary), ColorExclusiveGold);

        if (summary.ExclusiveMissing.Length > 0)
        {
            b.Add(new NewLinePayload());
            b.AddUiForeground("独占：", ColorExclusiveGold);
            AppendCardList(b, summary.ExclusiveMissing, ColorExclusiveGold);
        }

        if (summary.AlternativeMissing.Length > 0)
        {
            b.Add(new NewLinePayload());
            b.AddUiForeground("可替代：", ColorAlternativeBlue);
            AppendCardList(b, summary.AlternativeMissing, ColorAlternativeBlue);
        }

        return b.Build();
    }

    private static void AppendCardList(SeStringBuilder b, PackCardStatus[] cards, ushort baseColor)
    {
        for (var i = 0; i < cards.Length; i++)
        {
            if (i > 0)
                b.AddUiForeground("、", baseColor);

            var c = cards[i];
            var displayName = CardNumberHelper.FormatDisplay(c.CardNumber, c.Name);
            b.AddUiForeground($"{displayName}(★{c.Stars})", baseColor);
            if (c.InInventory)
                b.AddUiForeground("[包内]", ColorCompleteGreen);
        }
    }

    public void Dispose()
    {
        if (registered)
        {
            registered = false;
            addonLifecycle.UnregisterListener(AddonEvent.PreRequestedUpdate, "ItemDetail", OnItemDetailPreRequestedUpdate);
        }
    }
}
