namespace SirenAtlas.Core;

public sealed record DutyExecutionPlan(
    bool CanAutoRun,
    DutyRunMode Mode,
    string AutoDutyModeEnum,
    bool Unsynced,
    string DisplayLabel,
    string Reason);

/// <summary>
/// Resolves how AutoDuty should enter a combat duty:
/// - Variant dungeons use Variant mode.
/// - Duties at or above <paramref name="supportMinLevel"/> (default Lv.80) that support
///   Duty Support / Trust use Support (or Trust when preferred &amp; supported).
/// - All other duties (below Lv.80, or Lv.80+ without Duty Support/Trust) use Unsynced
///   when AllowUndersized is true; otherwise they are marked manual-only so AutoDuty
///   never queues into live multiplayer Duty Finder unintentionally.
/// </summary>
public static class DutyModeSelector
{
    public const int DefaultSupportMinLevel = 80;

    public static DutyExecutionPlan Resolve(
        CombatTargetRecord duty,
        int supportMinLevel = DefaultSupportMinLevel,
        bool preferTrustOverSupport = false)
    {
        if (duty.Tier != CombatAutomationTier.AutoDutyCandidate)
        {
            return new DutyExecutionPlan(
                false,
                DutyRunMode.Auto,
                "",
                false,
                "非副本",
                "非 AutoDuty 副本目标");
        }

        if (string.Equals(duty.Kind, "Variant", StringComparison.OrdinalIgnoreCase))
        {
            return new DutyExecutionPlan(
                true,
                DutyRunMode.Auto,
                "Variant",
                false,
                "多变迷宫",
                $"多变迷宫模式 (Lv.{duty.RequiredLevel})");
        }

        var hasNpcAlly = duty.SupportsDutySupport || duty.SupportsTrust;
        if (duty.RequiredLevel >= supportMinLevel && hasNpcAlly)
        {
            if (preferTrustOverSupport && duty.SupportsTrust)
            {
                return new DutyExecutionPlan(
                    true,
                    DutyRunMode.Trust,
                    "Trust",
                    false,
                    "亲信战友",
                    $"亲信战友模式 (Lv.{duty.RequiredLevel})");
            }

            if (duty.SupportsDutySupport)
            {
                return new DutyExecutionPlan(
                    true,
                    DutyRunMode.Support,
                    "Support",
                    false,
                    "剧情辅助器",
                    $"剧情辅助器模式 (Lv.{duty.RequiredLevel})");
            }

            return new DutyExecutionPlan(
                true,
                DutyRunMode.Trust,
                "Trust",
                false,
                "亲信战友",
                $"亲信战友模式 (Lv.{duty.RequiredLevel})");
        }

        if (duty.AllowUndersized)
        {
            var adMode = duty.Kind switch
            {
                "Trial" => "Trial",
                "Raid" => "Raid",
                _ => "Regular",
            };
            return new DutyExecutionPlan(
                true,
                DutyRunMode.Unsync,
                adMode,
                true,
                "解限",
                $"单人解限模式 ({adMode}, Lv.{duty.RequiredLevel})");
        }

        return new DutyExecutionPlan(
            false,
            DutyRunMode.Auto,
            "",
            false,
            "不可单刷",
            $"Lv.{duty.RequiredLevel} 副本不可解限且无剧情辅助器/亲信战友，需手动组队");
    }
}
