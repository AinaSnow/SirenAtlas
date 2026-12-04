using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using SirenAtlas.Runtime;

namespace SirenAtlas.Automation;

public enum MatchOutcome
{
    Unknown,
    Win,
    Loss,
    Draw,
}

public sealed unsafe class AddonHelper(IGameGui gui, IObjectTable objects, AtlasLogger logger)
{
    private const uint SelectListNodeId = 3;

    // Language-independent icon IDs used on Triple Triad NPC SelectIconString entries.
    private static readonly uint[] TriadEntryIconIds = [60091u, 61721u, 61723u];

    private static readonly string[] TriadMenuKeywords =
    [
        "幻卡",
        "九宫幻卡",
        "Triple Triad",
        "Triple-Triad",
        "Triple Triade",
        "triad",
        "トリプル",
        "カード対戦",
        "Kartenspiel",
    ];

    private static readonly string[] CancelKeywords =
    [
        "取消",
        "离开",
        "退出",
        "算了",
        "没事",
        "Cancel",
        "Nothing",
        "Leave",
        "Quit",
        "やめる",
        "キャンセル",
        "何でもない",
        "戻る",
        "Abbrechen",
        "Annuler",
    ];

    public bool IsAddonVisible(string name)
    {
        var addon = GetVisibleAddon(name);
        return addon != null && addon->IsReady;
    }

    public bool IsTriadBoardVisible => IsAddonVisible("TripleTriad");
    public bool IsTriadRequestVisible => IsAddonVisible("TripleTriadRequest");
    public bool IsTriadDeckSelectVisible => IsAddonVisible("TripleTriadSelDeck");
    public bool IsTriadResultVisible => IsAddonVisible("TripleTriadResult");
    public bool IsTalkVisible => IsAddonVisible("Talk");
    public bool IsSelectStringVisible => IsAddonVisible("SelectString") || IsAddonVisible("SelectIconString");
    public bool IsSelectYesnoVisible => IsAddonVisible("SelectYesno");
    public bool IsJournalAcceptVisible => IsAddonVisible("JournalAccept");

    public bool TryCloseJournalAccept()
    {
        var addon = GetVisibleAddon("JournalAccept");
        if (addon == null) return true;
        try
        {
            addon->Close(true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public IGameObject? FindObjectByDataId(uint dataId)
    {
        if (dataId == 0) return null;
        foreach (var obj in objects)
        {
            if (obj.BaseId == dataId && obj.IsTargetable)
                return obj;
        }
        return null;
    }

    public IGameObject? FindFirstObjectByDataIds(IEnumerable<uint> dataIds)
    {
        var set = dataIds.Where(id => id != 0).ToHashSet();
        if (set.Count == 0) return null;
        foreach (var obj in objects)
        {
            if (set.Contains(obj.BaseId) && obj.IsTargetable)
                return obj;
        }
        return null;
    }

    public bool TryInteractWithObject(uint dataId) => TryInteractWithGameObject(FindObjectByDataId(dataId));

    public bool TryInteractWithAnyObject(IEnumerable<uint> dataIds) => TryInteractWithGameObject(FindFirstObjectByDataIds(dataIds));

    private bool TryInteractWithGameObject(IGameObject? obj)
    {
        if (obj == null) return false;
        try
        {
            var ts = TargetSystem.Instance();
            if (ts == null) return false;
            var nativeObj = (GameObject*)obj.Address;
            if (nativeObj == null) return false;
            ts->Target = nativeObj;
            ts->InteractWithObject(nativeObj, false);
            return true;
        }
        catch (Exception ex)
        {
            logger.Warn("Addon", $"交互对象 {obj.Name} (BaseId={obj.BaseId}) 失败: {ex.Message}");
            return false;
        }
    }

    public bool TryAdvanceTalk()
    {
        var addon = GetVisibleAddon("Talk");
        if (addon == null || !addon->IsReady) return false;
        try { return addon->FireCallbackInt(0); }
        catch { return false; }
    }

    public bool TryConfirmSelectYesno(bool yes = true)
    {
        var addon = GetVisibleAddon("SelectYesno");
        if (addon == null || !addon->IsReady) return false;
        try { return addon->FireCallbackInt(yes ? 0 : 1); }
        catch { return false; }
    }

    public bool TrySelectTriadMenuEntry(out bool hadMenuWithoutTriadOption, out string menuSummary)
    {
        hadMenuWithoutTriadOption = false;
        menuSummary = "";

        if (TrySelectTriadFromAddon("SelectIconString", isIconMenu: true, out var foundIcon, out var iconSummary))
        {
            menuSummary = iconSummary;
            return true;
        }

        if (TrySelectTriadFromAddon("SelectString", isIconMenu: false, out var foundStr, out var strSummary))
        {
            menuSummary = strSummary;
            return true;
        }

        hadMenuWithoutTriadOption = foundIcon || foundStr;
        menuSummary = foundIcon ? iconSummary : strSummary;
        return false;
    }

    public bool TrySelectRouteMenuEntry(out string selectedSummary)
    {
        selectedSummary = "";
        var isIcon = true;
        var addon = GetVisibleAddon("SelectIconString");
        if (addon == null)
        {
            isIcon = false;
            addon = GetVisibleAddon("SelectString");
        }
        if (addon == null || !addon->IsReady) return false;

        var entries = ReadMenuEntries(addon, isIcon);
        for (var i = 0; i < entries.Count; i++)
        {
            if (CancelKeywords.Any(k => entries[i].Text.Contains(k, StringComparison.OrdinalIgnoreCase)))
                continue;
            selectedSummary = $"[{i}] \"{entries[i].Text}\" (icon={entries[i].IconId})";
            return FireSingleInt(addon, i);
        }
        return false;
    }

    public bool TryAcceptTriadRequest()
    {
        var addon = GetVisibleAddon("TripleTriadRequest");
        if (addon == null || !addon->IsReady) return false;
        try { return addon->FireCallbackInt(0); }
        catch { return false; }
    }

    public bool TryDismissTriadRequest()
    {
        var addon = GetVisibleAddon("TripleTriadRequest");
        if (addon == null) return true;
        try { return addon->FireCallbackInt(1); }
        catch { return false; }
    }

    public string[] ReadTriadRequestRuleTexts()
    {
        var addon = GetVisibleAddon("TripleTriadRequest");
        if (addon == null || !addon->IsReady || addon->RootNode == null)
            return [];

        var texts = new List<string>(8);
        var visited = 0;
        CollectVisibleTextNodes(addon->RootNode, texts, 0, ref visited);
        return texts.ToArray();
    }

    private static void CollectVisibleTextNodes(AtkResNode* node, List<string> output, int depth, ref int visited)
    {
        if (node == null || depth > 6 || visited > 256) return;
        for (var cur = node; cur != null && visited <= 256; cur = cur->PrevSiblingNode)
        {
            visited++;
            if (!cur->IsVisible()) continue;

            if (cur->Type == NodeType.Text)
            {
                var textNode = (AtkTextNode*)cur;
                var ptr = textNode->NodeText.StringPtr.Value;
                if (ptr != null)
                {
                    var text = Marshal.PtrToStringUTF8((nint)ptr)?.Trim();
                    if (!string.IsNullOrEmpty(text))
                        output.Add(text);
                }
            }
            else if ((int)cur->Type >= 1000)
            {
                var comp = ((AtkComponentNode*)cur)->Component;
                if (comp != null && comp->UldManager.RootNode != null)
                    CollectVisibleTextNodes(comp->UldManager.RootNode, output, depth + 1, ref visited);
            }

            if (cur->ChildNode != null)
                CollectVisibleTextNodes(cur->ChildNode, output, depth + 1, ref visited);
        }
    }

    public bool TrySelectDeckSlot(int deckIndex)
    {
        var addon = GetVisibleAddon("TripleTriadSelDeck");
        if (addon == null || !addon->IsReady || deckIndex is < 0 or > 4) return false;
        try
        {
            var val = stackalloc AtkValue[1];
            val[0] = new AtkValue { Type = AtkValueType.Int, Int = deckIndex };
            if (addon->FireCallback(1, val, true))
                return true;
            return addon->FireCallbackInt(deckIndex);
        }
        catch (Exception ex)
        {
            logger.Warn("Addon", $"选择卡组槽 {deckIndex + 1} 失败: {ex.Message}");
            return false;
        }
    }

    public MatchOutcome ReadTriadResultOutcome()
    {
        var addon = GetVisibleAddon("TripleTriadResult");
        if (addon == null || !addon->IsReady || addon->RootNode == null)
            return MatchOutcome.Unknown;

        var rootChildren = GetImmediateChildren(addon->RootNode);
        // Native TripleTriadResult layout: child[9] (when 10 children) is the 3-banner result container:
        // [0] = Draw, [1] = Lose, [2] = Win (traversed via ChildNode -> PrevSiblingNode).
        if (rootChildren.Length == 10)
        {
            var outcome = ReadOutcomeFromBannerContainer((AtkResNode*)rootChildren[9]);
            if (outcome != MatchOutcome.Unknown) return outcome;
        }

        foreach (var childPtr in rootChildren)
        {
            var outcome = ReadOutcomeFromBannerContainer((AtkResNode*)childPtr);
            if (outcome != MatchOutcome.Unknown) return outcome;
        }

        return MatchOutcome.Unknown;
    }

    private static MatchOutcome ReadOutcomeFromBannerContainer(AtkResNode* container)
    {
        if (container == null) return MatchOutcome.Unknown;
        var flags = GetImmediateChildren(container);
        if (flags.Length != 3) return MatchOutcome.Unknown;

        var isDraw = ((AtkResNode*)flags[0])->IsVisible();
        var isLose = ((AtkResNode*)flags[1])->IsVisible();
        var isWin = ((AtkResNode*)flags[2])->IsVisible();

        if (isWin && !isLose && !isDraw) return MatchOutcome.Win;
        if (isLose && !isWin && !isDraw) return MatchOutcome.Loss;
        if (isDraw && !isWin && !isLose) return MatchOutcome.Draw;
        return MatchOutcome.Unknown;
    }

    private static nint[] GetImmediateChildren(AtkResNode* parent)
    {
        if (parent == null || parent->ChildNode == null) return [];
        var list = new List<nint>();
        for (var child = parent->ChildNode; child != null && list.Count < 64; child = child->PrevSiblingNode)
            list.Add((nint)child);
        return list.ToArray();
    }

    public bool TryFireResultRematch()
    {
        var addon = GetVisibleAddon("TripleTriadResult");
        if (addon == null || !addon->IsReady) return false;
        try { return addon->FireCallbackInt(0); }
        catch { return false; }
    }

    public bool TryFireResultQuit()
    {
        var addon = GetVisibleAddon("TripleTriadResult");
        if (addon == null || !addon->IsReady) return false;
        try { return addon->FireCallbackInt(1); }
        catch { return false; }
    }

    public bool TryQueueDutyFinderContent(uint cfcId)
    {
        if (cfcId == 0) return false;
        try
        {
            var agent = AgentContentsFinder.Instance();
            if (agent == null) return false;
            agent->OpenRegularDuty(cfcId);
            return true;
        }
        catch (Exception ex)
        {
            logger.Warn("Addon", $"打开任务搜索器 CFC={cfcId} 失败: {ex.Message}");
            return false;
        }
    }

    public bool TryConfirmDutyCommence()
    {
        var addon = GetVisibleAddon("ContentsFinderConfirm");
        if (addon == null || !addon->IsReady) return false;
        try { return addon->FireCallbackInt(8); }
        catch { return false; }
    }

    private bool TrySelectTriadFromAddon(string addonName, bool isIconMenu, out bool menuWasOpen, out string summary)
    {
        menuWasOpen = false;
        summary = "";
        var addon = GetVisibleAddon(addonName);
        if (addon == null || !addon->IsReady) return false;
        menuWasOpen = true;

        var entries = ReadMenuEntries(addon, isIconMenu);
        summary = $"{addonName}({entries.Count}): " + string.Join(" | ", entries.Select((e, i) => $"[{i}]icon={e.IconId}\"{e.Text}\""));

        // 1. Highest confidence: language-independent Triple Triad icon ID on SelectIconString
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].IconId != 0 && Array.IndexOf(TriadEntryIconIds, entries[i].IconId) >= 0)
                return FireSingleInt(addon, i);
        }

        // 2. Multilingual text match (CN / JP / EN / DE / FR)
        for (var i = 0; i < entries.Count; i++)
        {
            if (TriadMenuKeywords.Any(k => entries[i].Text.Contains(k, StringComparison.OrdinalIgnoreCase)))
                return FireSingleInt(addon, i);
        }

        // 3. Classic 2-option yes/no confirmation menu from a pure Triple Triad NPC (e.g. "Yes / No" or "はい / いいえ")
        if (!isIconMenu && entries.Count == 2
            && CancelKeywords.Any(k => entries[1].Text.Contains(k, StringComparison.OrdinalIgnoreCase))
            && !CancelKeywords.Any(k => entries[0].Text.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return FireSingleInt(addon, 0);
        }

        return false;
    }

    private static List<(uint IconId, string Text)> ReadMenuEntries(AtkUnitBase* addon, bool isIconMenu)
    {
        var list = new List<(uint IconId, string Text)>();
        var compList = addon->GetComponentListById(SelectListNodeId);
        var listCount = compList != null ? compList->GetItemCount() : 0;

        PopupMenu* popup = isIconMenu
            ? &((AddonSelectIconString*)addon)->PopupMenu.PopupMenu
            : &((AddonSelectString*)addon)->PopupMenu.PopupMenu;

        var popupCount = popup != null && popup->EntryCount <= 32 ? popup->EntryCount : 0;
        var count = Math.Max(listCount, popupCount);
        count = Math.Min(count, 32);

        for (var i = 0; i < count; i++)
        {
            uint iconId = 0;
            if (compList != null && i < listCount && compList->ItemRendererList != null)
                iconId = compList->ItemRendererList[i].IconId;

            var text = "";
            if (popup != null && i < popupCount && popup->EntryNames != null)
            {
                var ptr = popup->EntryNames[i].Value;
                if (ptr != null) text = Marshal.PtrToStringUTF8((nint)ptr) ?? "";
            }
            list.Add((iconId, text));
        }

        return list;
    }

    private static bool FireSingleInt(AtkUnitBase* addon, int value)
    {
        var v = stackalloc AtkValue[1];
        v[0] = new AtkValue { Type = AtkValueType.Int, Int = value };
        return addon->FireCallback(1, v, true);
    }

    private AtkUnitBase* GetVisibleAddon(string name)
    {
        var ptr = gui.GetAddonByName(name);
        if (ptr.IsNull) return null;
        var addon = (AtkUnitBase*)ptr.Address;
        return addon != null && addon->IsVisible ? addon : null;
    }
}
