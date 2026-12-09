using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using static FFXIVClientStructs.FFXIV.Client.UI.Misc.GoldSaucerModule;

namespace SirenAtlas.Catalog;

public sealed unsafe class GameStateReader(IDataManager data, IGameGui gui, IClientState clientState, IObjectTable objects, ICondition condition, IPluginLog log)
{
    private static readonly InventoryType[] BagContainers =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    public bool IsLoggedIn => clientState.IsLoggedIn;
    public bool IsPlayerAvailable => clientState.IsLoggedIn && objects.LocalPlayer != null;
    public uint CurrentTerritoryId => clientState.TerritoryType;
    public Vector3 PlayerPosition => objects.LocalPlayer?.Position ?? Vector3.Zero;
    public int PlayerLevel => objects.LocalPlayer?.Level ?? 100;

    public bool IsTransitioningOrBusy =>
        !IsPlayerAvailable
        || condition[ConditionFlag.BetweenAreas]
        || condition[ConditionFlag.BetweenAreas51]
        || condition[ConditionFlag.OccupiedInCutSceneEvent]
        || condition[ConditionFlag.WatchingCutscene]
        || condition[ConditionFlag.WatchingCutscene78]
        || condition[ConditionFlag.Casting];

    public bool IsInCombat => condition[ConditionFlag.InCombat];
    public bool IsMounted => condition[ConditionFlag.Mounted] || condition[ConditionFlag.RidingPillion];
    public bool IsInFlight => condition[ConditionFlag.InFlight];
    public bool IsDiving => condition[ConditionFlag.Diving];
    public bool IsMountTransitioning => condition[ConditionFlag.MountOrOrnamentTransition];
    public bool IsBoundByDuty => condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95];
    public bool IsPlayingTripleTriad => condition[ConditionFlag.PlayingMiniGame];
    public bool IsOccupiedByNpcOrEvent =>
        condition[ConditionFlag.OccupiedInEvent]
        || condition[ConditionFlag.OccupiedInQuestEvent]
        || condition[ConditionFlag.Occupied30]
        || condition[ConditionFlag.Occupied33]
        || condition[ConditionFlag.Occupied39];

    public bool CanMountInCurrentTerritory()
    {
        var row = data.GetExcelSheet<TerritoryType>()?.GetRowOrDefault(CurrentTerritoryId);
        return row != null && row.Value.Mount;
    }

    public bool CanFlyInCurrentTerritory()
    {
        if (!CanMountInCurrentTerritory()) return false;
        try
        {
            var uiState = UIState.Instance();
            return uiState != null && uiState->PlayerState.CanFly;
        }
        catch
        {
            return false;
        }
    }

    public bool IsCardOwned(int cardId)
    {
        if (cardId is <= 0 or > ushort.MaxValue || !IsPlayerAvailable) return false;
        try
        {
            var uiState = UIState.Instance();
            return uiState != null && uiState->IsTripleTriadCardUnlocked((ushort)cardId);
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "IsCardOwned failed for {CardId}", cardId);
            return false;
        }
    }

    public bool IsNpcBeaten(uint triadRowId)
    {
        if (triadRowId < 0x230002 || !IsPlayerAvailable) return false;
        try
        {
            var uiState = UIState.Instance();
            return uiState != null && uiState->IsTripleTriadNpcBeaten(triadRowId);
        }
        catch
        {
            return false;
        }
    }

    public bool IsQuestComplete(uint questRowId)
    {
        if (questRowId == 0) return true;
        if (!IsPlayerAvailable) return false;
        try
        {
            // QuestManager.IsQuestComplete(uint) masks (ushort)(questId & 0xFFFF) internally.
            // Never pass a masked shortId to UIState.IsUnlockLinkUnlockedOrQuestCompleted, because
            // values < 65536 are evaluated as unrelated UnlockLink bit indices and cause false positives.
            return QuestManager.IsQuestComplete(questRowId);
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "IsQuestComplete failed for {QuestId}", questRowId);
            return false;
        }
    }

    public bool IsInstanceUnlocked(uint instanceContentId)
    {
        if (instanceContentId == 0) return true;
        if (!IsPlayerAvailable) return false;
        try
        {
            return UIState.IsInstanceContentUnlocked(instanceContentId);
        }
        catch
        {
            return false;
        }
    }

    public bool IsUnlockLinkUnlocked(uint unlockLinkId)
    {
        if (unlockLinkId == 0) return true;
        if (!IsPlayerAvailable) return false;
        try
        {
            var uiState = UIState.Instance();
            return uiState != null && uiState->IsUnlockLinkUnlocked(unlockLinkId);
        }
        catch
        {
            return false;
        }
    }

    public bool? TryIsAchievementComplete(uint achievementId)
    {
        if (achievementId == 0) return true;
        if (!IsPlayerAvailable) return null;
        try
        {
            var ach = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement.Instance();
            if (ach == null) return null;
            if (!ach->IsLoaded())
            {
                if (ach->State == FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement.AchievementState.Invalid)
                    ach->RequestCompletedAchievements();
                return null;
            }
            return ach->IsComplete((int)achievementId);
        }
        catch
        {
            return null;
        }
    }

    public HashSet<uint> ReadInventoryItemIds()
    {
        var result = new HashSet<uint>();
        if (!IsPlayerAvailable) return result;
        try
        {
            var inv = InventoryManager.Instance();
            if (inv == null) return result;
            foreach (var type in BagContainers)
            {
                var container = inv->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded) continue;
                for (var i = 0; i < container->Size; i++)
                {
                    var slot = container->GetInventorySlot(i);
                    if (slot != null && slot->ItemId != 0 && slot->Quantity > 0)
                        result.Add(slot->ItemId);
                }
            }
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "ReadInventoryItemIds failed");
        }
        return result;
    }

    public int GetFreeInventorySlots()
    {
        if (!IsPlayerAvailable) return 0;
        try
        {
            var inv = InventoryManager.Instance();
            return inv == null ? 0 : (int)inv->GetEmptySlotsInBag();
        }
        catch
        {
            return 0;
        }
    }

    public int GetItemCount(uint itemId)
    {
        if (itemId == 0 || !IsPlayerAvailable) return 0;
        try
        {
            var inv = InventoryManager.Instance();
            return inv == null ? 0 : inv->GetInventoryItemCount(itemId);
        }
        catch
        {
            return 0;
        }
    }

    public int GetMgp() => GetItemCount(29); // Item 29 = MGP

    public bool OpenMapFlag(uint territoryId, uint mapId, Vector3 worldPos)
    {
        if (territoryId == 0 || mapId == 0) return false;
        try
        {
            return gui.OpenMapWithMapLink(territoryId, mapId, worldPos);
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "OpenMapFlag failed for T{Territory} M{Map}", territoryId, mapId);
            return false;
        }
    }

    public HashSet<uint> GetUnlockedAetheryteIds()
    {
        var result = new HashSet<uint>();
        if (!IsPlayerAvailable) return result;
        try
        {
            var telepo = Telepo.Instance();
            if (telepo == null) return result;
            telepo->UpdateAetheryteList();
            foreach (var info in telepo->TeleportList)
            {
                if (info.AetheryteId != 0)
                    result.Add(info.AetheryteId);
            }
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "GetUnlockedAetheryteIds failed");
        }
        return result;
    }

    public bool TryUseInventoryItem(uint itemId)
    {
        if (itemId == 0 || !IsPlayerAvailable || IsTransitioningOrBusy || IsInCombat || IsPlayingTripleTriad)
            return false;
        try
        {
            var agent = AgentInventoryContext.Instance();
            if (agent == null) return false;
            agent->UseItem(itemId);
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "UseItem failed for item {ItemId}", itemId);
            return false;
        }
    }

    public bool TryWriteProfileDeck(int deckIndex, ushort[] cardIds, string? deckName = null)
    {
        if (deckIndex is < 0 or > 4 || cardIds.Length != 5 || cardIds.Any(c => c == 0))
            return false;
        try
        {
            var uiModule = (UIModule*)gui.GetUIModule().Address;
            var gsModule = uiModule != null ? uiModule->GetGoldSaucerModule() : null;
            if (gsModule == null) return false;

            var deckPtr = gsModule->GetDeck(deckIndex);
            if (deckPtr == null) return false;

            for (var i = 0; i < 5; i++)
                deckPtr->Cards[i] = cardIds[i];

            if (!string.IsNullOrWhiteSpace(deckName))
            {
                Span<byte> buf = stackalloc byte[48];
                buf.Clear();
                var encoded = Encoding.UTF8.GetBytes(deckName.Trim());
                encoded.AsSpan(0, Math.Min(encoded.Length, 47)).CopyTo(buf);
                for (var i = 0; i < 48; i++)
                    deckPtr->Name[i] = buf[i];
            }
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "TryWriteProfileDeck failed for slot {Slot}", deckIndex);
            return false;
        }
    }

    public ushort[]? TryReadProfileDeck(int deckIndex)
    {
        if (deckIndex is < 0 or > 4) return null;
        try
        {
            var uiModule = (UIModule*)gui.GetUIModule().Address;
            var gsModule = uiModule != null ? uiModule->GetGoldSaucerModule() : null;
            var deckPtr = gsModule != null ? gsModule->GetDeck(deckIndex) : null;
            if (deckPtr == null) return null;
            var cards = new ushort[5];
            for (var i = 0; i < 5; i++) cards[i] = deckPtr->Cards[i];
            return cards;
        }
        catch
        {
            return null;
        }
    }

    public bool TryDismount()
    {
        if (!IsMounted) return true;
        try
        {
            var am = ActionManager.Instance();
            return am != null && am->UseAction(ActionType.GeneralAction, 23); // GeneralAction 23 = Dismount
        }
        catch
        {
            return false;
        }
    }

    public bool TryMountUp(out string reason)
    {
        reason = "";
        if (IsMounted) { reason = "已骑乘"; return true; }
        if (!CanMountInCurrentTerritory()) { reason = "当前区域禁止坐骑"; return false; }
        if (IsInCombat || IsTransitioningOrBusy || IsMountTransitioning) { reason = "当前忙碌或读条中"; return false; }
        try
        {
            var am = ActionManager.Instance();
            if (am == null) { reason = "ActionManager 不可用"; return false; }

            if (am->GetActionStatus(ActionType.GeneralAction, 9) == 0 && am->UseAction(ActionType.GeneralAction, 9))
            {
                reason = "已调用随机坐骑";
                return true;
            }

            // Fallback: Company Chocobo (Mount #1) when Mount Roulette is unavailable or locked.
            var uiState = UIState.Instance();
            if (uiState != null && uiState->PlayerState.IsMountUnlocked(1)
                && am->GetActionStatus(ActionType.Mount, 1) == 0
                && am->UseAction(ActionType.Mount, 1))
            {
                reason = "已调用专属陆行鸟";
                return true;
            }

            var status = am->GetActionStatus(ActionType.GeneralAction, 9);
            reason = $"无法召唤坐骑 (ActionStatus={status})";
            return false;
        }
        catch (Exception ex)
        {
            reason = $"召唤坐骑异常: {ex.Message}";
            return false;
        }
    }
}
