using Dalamud.Configuration;
using SirenAtlas.Core;

namespace SirenAtlas;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // Campaign & Scheduling
    public CampaignMode CampaignMode { get; set; } = CampaignMode.NpcThenCombat;
    public bool EnableQuestionableUnlock { get; set; } = true;
    public bool PrioritizeQuestionableUnlocks { get; set; } = false;
    public bool IncludeBattlehall { get; set; } = true;
    public bool IncludeMultiAreaRoutes { get; set; } = true;
    public bool PreferUnsyncDuties { get; set; } = true;
    public int DutySupportMinLevel { get; set; } = DutyModeSelector.DefaultSupportMinLevel;
    public bool PreferTrustOverSupport { get; set; } = false;
    public bool IncludeFateDrops { get; set; } = true;
    public bool SkipCardsAvailableFromNpcInCombat { get; set; } = true;

    // Triad Deck & Duel
    public bool EnableAutoDeckRecommend { get; set; } = true;
    public int DedicatedDeckSlot { get; set; } = 4; // 0-based => Slot 5
    public string DedicatedDeckName { get; set; } = "SirenAtlas Auto";
    public string ServiceUrlOverride { get; set; } = ""; // Empty => inherit from SirenTriad IPC
    public bool AutoRegisterDroppedCards { get; set; } = true;
    public bool EnablePackTooltip { get; set; } = true;
    public PackOpenStopMode PackOpenStopMode { get; set; } = PackOpenStopMode.StopWhenPackComplete;
    public bool AutoRegisterCardsWhileOpeningPacks { get; set; } = true;
    public bool PauseYesAlreadyDuringAutomation { get; set; } = true;
    public bool UseTextAdvanceForUnlockQuests { get; set; } = true;

    // Combat / Duty / FATE
    public string BossModCombatPreset { get; set; } = "VBM AI";
    public bool EnableRsrInFates { get; set; } = true;
    public bool EnableBossModInFates { get; set; } = true;
    public int MaxDutyLoopsPerTarget { get; set; } = 20;

    // Safety Fuses
    public int MaxConsecutiveLosses { get; set; } = 5;
    public int MaxGamesWithoutDropBeforeFuse { get; set; } = 60;
    public int MinFreeInventorySlots { get; set; } = 5;
    public int MinMgpThreshold { get; set; } = 500;
    public int NavigationTimeoutSeconds { get; set; } = 120;
    public int UnlockQuestTimeoutMinutes { get; set; } = 20;

    // User Manual Skips (persisted keys like npc:2293762, cfc:1011, fate:85)
    public HashSet<string> ManualSkipKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public SchedulerOptions ToSchedulerOptions(int playerLevel) => new()
    {
        Mode = CampaignMode,
        EnableQuestionableUnlock = EnableQuestionableUnlock,
        PrioritizeQuestionableUnlocks = PrioritizeQuestionableUnlocks,
        IncludeBattlehall = IncludeBattlehall,
        IncludeMultiAreaRoutes = IncludeMultiAreaRoutes,
        PreferUnsyncDuties = PreferUnsyncDuties,
        DutySupportMinLevel = DutySupportMinLevel,
        PreferTrustOverSupport = PreferTrustOverSupport,
        IncludeFateDrops = IncludeFateDrops,
        SkipCardsAvailableFromNpcInCombat = SkipCardsAvailableFromNpcInCombat,
        PlayerLevel = playerLevel,
    };
}
