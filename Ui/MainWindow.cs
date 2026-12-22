using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using SirenAtlas.Automation;
using SirenAtlas.Catalog;
using SirenAtlas.Core;
using SirenAtlas.Ipc;
using SirenAtlas.Runtime;

namespace SirenAtlas.Ui;

public sealed class MainWindow(
    IDalamudPluginInterface pi,
    Configuration config,
    AtlasCatalog catalog,
    GameStateReader state,
    IpcBridge ipc,
    Orchestrator orchestrator,
    PackOpenerController packOpener,
    AtlasLogger logger)
{
    public bool Visible { get; set; }

    private string npcSearch = "";
    private int npcFilter = 1; // 0=全部, 1=缺卡可打, 2=限时等待, 3=未解锁, 4=特殊区域, 5=已完成
    private string mountSearch = "";
    private int mountFilter = 0; // 0=仅看缺卡, 1=可自动刷取, 2=NPC对战, 3=副本/FATE/战斗, 4=商店直兑/卡包, 5=成就奖励, 6=需手动/未解锁, 7=全部312张, 8=已拥有
    private MountCollectionSummary? cachedMountSummary;
    private (DateTime RefreshUtc, int EtMin, uint Territory, int FuseVer, bool EnableQ, bool Battlehall, bool MultiRoute, int SupportLv, bool PreferTrust) cachedMountKey;
    private string combatSearch = "";
    private int combatFilter = 1; // 0=全部, 1=缺卡可自动, 2=FATE, 3=缺卡需手动/无路径, 4=已完成
    private string shopSearch = "";
    private int shopFilter = 0; // 0=缺卡(直兑+独占卡包), 1=当前可立即兑换, 2=仅直接兑换, 3=仅卡包(缺卡), 4=仅卡包(全部), 5=前置未解锁, 6=已拥有, 7=全部
    private int shopCategoryIndex = 0; // 0=全部来源, 1..N=catalog.ShopCategories
    private uint selectedPackItemId = 0; // 0=不限卡包, >0=按具体幻卡包筛选
    private string engineCheckResult = "";
    private Task<string>? engineCheckTask;

    public void Draw()
    {
        if (engineCheckTask is { IsCompleted: true })
        {
            engineCheckResult = engineCheckTask.IsFaulted
                ? engineCheckTask.Exception?.GetBaseException().Message ?? "检查失败"
                : engineCheckTask.Result;
            engineCheckTask = null;
        }

        if (!Visible) return;

        var visible = Visible;
        ImGui.SetNextWindowSize(new Vector2(880, 620), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Siren Atlas · 幻卡全图鉴编排器###SirenAtlasMain", ref visible))
        {
            Visible = visible;
            ImGui.End();
            return;
        }
        Visible = visible;

        try
        {
            DrawTopBar();
            ImGui.Separator();

            if (ImGui.BeginTabBar("SirenAtlasTabs"))
            {
                if (ImGui.BeginTabItem("总览与设置"))
                {
                    DrawOverviewTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem($"1-312 坐骑成就 ({catalog.MountOwnedCardCount}/{catalog.MountTotalCardCount})###Mount312Tab"))
                {
                    DrawMount312Tab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem($"NPC 对战掉落 ({catalog.Npcs.Count(n => n.HasMissingCards)}/{catalog.Npcs.Count})"))
                {
                    DrawNpcTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem($"副本与 FATE 掉落 ({catalog.CombatTargets.Count(c => c.HasMissingCards)}/{catalog.CombatTargets.Count})"))
                {
                    DrawCombatTab();
                    ImGui.EndTabItem();
                }

                var shopPrimary = catalog.ShopCards.Where(s => s.Kind == ShopAcquisitionKind.DirectExchange || s.IsPackExclusive).ToList();
                var shopMissing = shopPrimary.Count(s => !s.IsOwned);
                if (ImGui.BeginTabItem($"NPC 兑换与购买 ({shopMissing}/{shopPrimary.Count})"))
                {
                    DrawShopTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem("插件联动与日志"))
                {
                    DrawDependenciesTab();
                    ImGui.EndTabItem();
                }

                ImGui.EndTabBar();
            }
        }
        finally
        {
            ImGui.End();
        }
    }

    private void DrawTopBar()
    {
        var running = orchestrator.CampaignRunning;
        var etMin = EorzeaTime.GetCurrentMinutesOfDay(DateTime.UtcNow);
        var unlockCount = CountUnlockableNpcs(etMin);

        if (!running)
        {
            if (ImGui.Button("开始全自动巡航"))
            {
                packOpener.Stop("启动主巡航");
                orchestrator.StartCampaign();
            }

            ImGui.SameLine();
            ImGui.BeginDisabled(!ipc.Questionable.IsAvailable || unlockCount == 0);
            if (ImGui.Button($"一键解锁全部前置 ({unlockCount})"))
            {
                packOpener.Stop("启动一键解锁");
                orchestrator.StartUnlockAllQuests();
            }
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(!ipc.Questionable.IsAvailable
                    ? "需要加载 Questionable 插件"
                    : unlockCount == 0
                        ? "当前没有可由 Questionable 自动解锁的缺卡 NPC 前置任务"
                        : "仅连续执行所有未解锁 NPC 的前置支线链，不中途打牌");
        }
        else
        {
            if (ImGui.Button("急停 (/satlas stop)"))
            {
                packOpener.Stop("用户点击急停");
                orchestrator.Stop("用户点击急停");
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("刷新图鉴"))
            orchestrator.RefreshCatalogNow();

        ImGui.SameLine();
        ImGui.Text($"ET {EorzeaTime.FormatEt(etMin)}");

        ImGui.SameLine();
        var ratio = catalog.TotalCardCount > 0 ? (float)catalog.OwnedCardCount / catalog.TotalCardCount : 0f;
        ImGui.ProgressBar(ratio, new Vector2(180, 0), $"全图鉴 {catalog.OwnedCardCount}/{catalog.TotalCardCount} ({ratio:P1})");

        ImGui.SameLine();
        ImGui.Text($"状态：{orchestrator.Phase}");

        ImGui.TextWrapped($"当前：{orchestrator.StatusMessage}");
        if (orchestrator.CurrentTarget is { } cur)
        {
            var scopeTag = orchestrator.MountOnlyScope ? " [1-312 坐骑成就]" : "";
            var metrics = orchestrator.UnlockAllOnly
                ? $"模式：一键前置解锁{scopeTag} | 已完成任务：{orchestrator.QuestsCompletedThisSession} | 已解锁 NPC：{orchestrator.NpcsUnlockedThisSession}"
                : $"当前目标：{cur.DisplayName} [{cur.Track}]{scopeTag} | 本轮对局：{orchestrator.MatchesPlayedThisNpc} | 本次自动登记：{orchestrator.CardsRegisteredThisSession}";
            ImGui.TextDisabled(metrics);
        }
    }

    private int CountUnlockableNpcs(int etMin, IReadOnlySet<int>? targetCardIds = null)
    {
        var opts = config.ToSchedulerOptions(state.PlayerLevel);
        opts.EnableQuestionableUnlock = true;
        opts.TargetCardIds = targetCardIds;
        return catalog.Npcs.Count(n => TargetScheduler.EvaluateNpc(n, etMin, opts, orchestrator.Fuses, state.CurrentTerritoryId) == NpcAvailability.LockedUnlockable);
    }

    private void DrawOverviewTab()
    {
        var npcMissingCards = catalog.Npcs.SelectMany(n => n.Rewards).Where(r => !r.IsOwned).Select(r => r.CardId).Distinct().Count();
        var combatMissingCards = catalog.CombatTargets.SelectMany(c => c.Rewards).Where(r => !r.IsOwned).Select(r => r.CardId).Distinct().Count();
        var dutyReadyCount = catalog.CombatTargets.Count(c =>
            c.HasMissingCards
            && c.Tier == CombatAutomationTier.AutoDutyCandidate
            && c.IsUnlocked
            && c.AutoDutyHasPath
            && DutyModeSelector.Resolve(c, config.DutySupportMinLevel, config.PreferTrustOverSupport).CanAutoRun);
        var etMin = EorzeaTime.GetCurrentMinutesOfDay(DateTime.UtcNow);
        var opts = config.ToSchedulerOptions(state.PlayerLevel);
        var npcReadyCount = catalog.Npcs.Count(n => TargetScheduler.EvaluateNpc(n, etMin, opts, orchestrator.Fuses, state.CurrentTerritoryId) == NpcAvailability.Ready);
        var directMissing = catalog.ShopCards.Count(s => s.Kind == ShopAcquisitionKind.DirectExchange && !s.IsOwned);
        var packExclMissing = catalog.ShopCards.Count(s => s.Kind == ShopAcquisitionKind.CardPack && s.IsPackExclusive && !s.IsOwned);
        var shopReadyNow = catalog.ShopCards.Count(s => ShopCatalogRules.MatchesShopFilter(s, 1));

        var mountMissing = Math.Max(0, catalog.MountTotalCardCount - catalog.MountOwnedCardCount);
        ImGui.Text($"1-312 坐骑成就：{catalog.MountOwnedCardCount}/{catalog.MountTotalCardCount}（还差 {mountMissing} 张 · 奖励坐骑：{catalog.MountRewardName}）");
        ImGui.Text($"NPC 轨道：缺卡 {npcMissingCards} 张，当前可直接挑战 {npcReadyCount} 位 NPC");
        ImGui.Text($"战斗轨道：缺卡 {combatMissingCards} 张，当前 AutoDuty 有路径且已解锁副本 {dutyReadyCount} 个");
        ImGui.Text($"商店兑换：缺卡 {directMissing + packExclMissing} 张（直接兑换 {directMissing} 张，独占卡包 {packExclMissing} 张；当前可立即兑换 {shopReadyNow} 张）");
        ImGui.Text($"角色资源：背包空位 {state.GetFreeInventorySlots()} | MGP {state.GetMgp():N0} | 等级 Lv.{state.PlayerLevel}");

        ImGui.Separator();
        ImGui.Text("调度与联动设置");

        var changed = false;
        var mode = (int)config.CampaignMode;
        if (ImGui.Combo("巡航模式", ref mode, "仅 NPC 对战轨道\0仅副本/FATE 战斗轨道\0混合（先 NPC 后副本）\0"))
        {
            config.CampaignMode = (CampaignMode)mode;
            changed = true;
        }

        var v1 = config.EnableQuestionableUnlock; if (ImGui.Checkbox("联动 Questionable 自动解锁前置支线", ref v1)) { config.EnableQuestionableUnlock = v1; changed = true; }
        if (config.EnableQuestionableUnlock)
        {
            ImGui.SameLine();
            var v1p = config.PrioritizeQuestionableUnlocks;
            if (ImGui.Checkbox("优先清前置解锁（不勾选则先打完所有已解锁 NPC）", ref v1p)) { config.PrioritizeQuestionableUnlocks = v1p; changed = true; }
        }
        var v2 = config.IncludeBattlehall; if (ImGui.Checkbox("包含幻卡对局室 NPC", ref v2)) { config.IncludeBattlehall = v2; changed = true; }
        var v3 = config.IncludeMultiAreaRoutes; if (ImGui.Checkbox("包含室内多段路由（福尔唐府/多玛飞地/石之家/朱诺）", ref v3)) { config.IncludeMultiAreaRoutes = v3; changed = true; }
        var supportLv = config.DutySupportMinLevel;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderInt("剧情辅助器/亲信战友启用等级（其余走解限）", ref supportLv, 50, 100, "Lv.%d 及以上"))
        {
            config.DutySupportMinLevel = supportLv;
            changed = true;
        }
        var prefTrust = config.PreferTrustOverSupport;
        if (ImGui.Checkbox("有亲信战友时优先亲信战友（默认走剧情辅助器，免练亲信等级）", ref prefTrust))
        {
            config.PreferTrustOverSupport = prefTrust;
            changed = true;
        }
        var v5 = config.IncludeFateDrops; if (ImGui.Checkbox("包含野外直掉 FATE 幻卡", ref v5)) { config.IncludeFateDrops = v5; changed = true; }
        var v6 = config.SkipCardsAvailableFromNpcInCombat; if (ImGui.Checkbox("战斗轨道跳过可由 NPC 掉落的重复卡", ref v6)) { config.SkipCardsAvailableFromNpcInCombat = v6; changed = true; }

        ImGui.Separator();
        ImGui.Text("打牌、配牌与防冲突");
        var d1 = config.EnableAutoDeckRecommend; if (ImGui.Checkbox("开战前调用 TTC_Siren (/api/recommend) 自动配牌", ref d1)) { config.EnableAutoDeckRecommend = d1; changed = true; }
        var slot = config.DedicatedDeckSlot;
        if (ImGui.Combo("自动配牌写入卡组槽", ref slot, "卡组 1\0卡组 2\0卡组 3\0卡组 4\0卡组 5（推荐）\0"))
        {
            config.DedicatedDeckSlot = slot;
            changed = true;
        }
        var url = config.ServiceUrlOverride;
        if (ImGui.InputText("TTC_Siren 地址覆盖（留空则继承 SirenTriad）", ref url, 256))
        {
            config.ServiceUrlOverride = url;
            changed = true;
        }
        var d2 = config.AutoRegisterDroppedCards; if (ImGui.Checkbox("局间/出本自动使用背包内新幻卡登记图鉴", ref d2)) { config.AutoRegisterDroppedCards = d2; changed = true; }
        var d3 = config.PauseYesAlreadyDuringAutomation; if (ImGui.Checkbox("交互期间自动暂停 YesAlready 防止误操作", ref d3)) { config.PauseYesAlreadyDuringAutomation = d3; changed = true; }
        var d4 = config.UseTextAdvanceForUnlockQuests; if (ImGui.Checkbox("Questionable 解锁期间启用 TextAdvance 加速", ref d4)) { config.UseTextAdvanceForUnlockQuests = d4; changed = true; }

        ImGui.Separator();
        ImGui.Text("安全熔断保护");
        var maxLoss = config.MaxConsecutiveLosses;
        if (ImGui.SliderInt("单 NPC 连败熔断局数", ref maxLoss, 2, 15)) { config.MaxConsecutiveLosses = maxLoss; changed = true; }
        var maxLoops = config.MaxDutyLoopsPerTarget;
        if (ImGui.SliderInt("单副本 AutoDuty 循环上限", ref maxLoops, 1, 50)) { config.MaxDutyLoopsPerTarget = maxLoops; changed = true; }
        var minBag = config.MinFreeInventorySlots;
        if (ImGui.SliderInt("最低保留背包空位", ref minBag, 1, 20)) { config.MinFreeInventorySlots = minBag; changed = true; }
        var bmPreset = config.BossModCombatPreset;
        if (ImGui.InputText("FATE BossMod 预设名", ref bmPreset, 64)) { config.BossModCombatPreset = bmPreset; changed = true; }

        if (changed)
            pi.SavePluginConfig(config);

        if (orchestrator.Fuses.AllSkipped.Count > 0)
        {
            ImGui.Separator();
            ImGui.Text($"当前熔断/跳过记录 ({orchestrator.Fuses.AllSkipped.Count})");
            ImGui.SameLine();
            if (ImGui.SmallButton("清除临时熔断"))
            {
                orchestrator.Fuses.ClearAll();
                foreach (var k in config.ManualSkipKeys) orchestrator.Fuses.MarkSkipped(k, "用户手动跳过");
            }
            foreach (var (k, reason) in orchestrator.Fuses.AllSkipped.Take(10))
                ImGui.BulletText($"{k}：{reason}");
        }
    }

    private void DrawNpcTab()
    {
        ImGui.SetNextItemWidth(220);
        ImGui.InputText("搜索 NPC / 区域 / 卡名 / 编号##npc", ref npcSearch, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160);
        ImGui.Combo("筛选##npc", ref npcFilter, "全部\0缺卡且当前可打\0限时等待\0前置未解锁\0特殊区域/对局室\0已完成\0");

        var etMin = EorzeaTime.GetCurrentMinutesOfDay(DateTime.UtcNow);
        var unlockableCount = CountUnlockableNpcs(etMin);
        ImGui.SameLine();
        ImGui.BeginDisabled(orchestrator.CampaignRunning || !ipc.Questionable.IsAvailable || unlockableCount == 0);
        if (ImGui.Button($"一键解锁未解锁前置 ({unlockableCount})##npcTab"))
            orchestrator.StartUnlockAllQuests();
        ImGui.EndDisabled();

        var opts = config.ToSchedulerOptions(state.PlayerLevel);

        if (!ImGui.BeginTable("NpcTable", 7, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("NPC", ImGuiTableColumnFlags.WidthFixed, 120);
        ImGui.TableSetupColumn("区域", ImGuiTableColumnFlags.WidthFixed, 130);
        ImGui.TableSetupColumn("ET 时间窗", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("缺卡", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("可达性", ImGuiTableColumnFlags.WidthFixed, 85);
        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 115);
        ImGui.TableHeadersRow();

        foreach (var npc in catalog.Npcs)
        {
            var avail = TargetScheduler.EvaluateNpc(npc, etMin, opts, orchestrator.Fuses, state.CurrentTerritoryId);
            if (!MatchesNpcFilter(npc, avail)) continue;
            if (!string.IsNullOrWhiteSpace(npcSearch)
                && !npc.Name.Contains(npcSearch, StringComparison.OrdinalIgnoreCase)
                && !npc.PlaceName.Contains(npcSearch, StringComparison.OrdinalIgnoreCase)
                && !npc.Rewards.Any(r => CardNumberHelper.MatchesCardQuery(npcSearch, r.Name, r.CardNumber)))
                continue;

            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(npc.Name);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(npc.PlaceName);
            ImGui.TableNextColumn();
            var win = EorzeaTime.FormatRawWindow(npc.StartTimeRaw, npc.EndTimeRaw);
            if (npc.HasTimeWindow && !EorzeaTime.IsWindowOpen(npc.StartTimeRaw, npc.EndTimeRaw, etMin))
            {
                var waitReal = EorzeaTime.EtMinutesToRealMinutes(EorzeaTime.EtMinutesUntilOpen(npc.StartTimeRaw, npc.EndTimeRaw, etMin));
                ImGui.TextDisabled($"{win} ({waitReal:F0}m)");
            }
            else
            {
                ImGui.TextUnformatted(win);
            }

            ImGui.TableNextColumn();
            var missingText = npc.HasMissingCards
                ? string.Join("、", npc.Rewards.Where(r => !r.IsOwned).Select(FormatRewardLabel))
                : "已全收";
            ImGui.TextWrapped(missingText);

            ImGui.TableNextColumn(); ImGui.TextUnformatted(AccessLabel(npc.AccessKind));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(NpcAvailLabel(avail, npc));
            if (avail is NpcAvailability.LockedUnlockable or NpcAvailability.LockedManual && ImGui.IsItemHovered())
            {
                var reqJoin = npc.RequireAllQuests ? "全部完成" : "任一完成";
                var reqSummary = string.Join(" / ", npc.RequiredQuestIds.Select(q => $"#{q} {catalog.GetQuestName(q)}"));
                var tip = $"最终前置 ({reqJoin})：{reqSummary}";
                if (npc.NextUnlockQuestId != 0)
                    tip += $"\n当前下一环：#{npc.NextUnlockQuestId} {catalog.GetQuestName(npc.NextUnlockQuestId)}";
                if (!string.IsNullOrWhiteSpace(npc.UnlockBlockReason))
                    tip += $"\n受阻原因：{npc.UnlockBlockReason}";
                ImGui.SetTooltip(tip);
            }

            ImGui.TableNextColumn();
            var key = TargetScheduler.NpcKey(npc.TriadRowId);
            ImGui.PushID(key);
            if (npc.HasMissingCards)
            {
                if (ImGui.SmallButton("单刷"))
                    orchestrator.StartSingleNpc(npc);
                ImGui.SameLine();
                var isManualSkipped = config.ManualSkipKeys.Contains(key);
                if (ImGui.SmallButton(isManualSkipped ? "恢复" : "跳过"))
                {
                    if (isManualSkipped) { config.ManualSkipKeys.Remove(key); orchestrator.Fuses.ClearSkip(key); }
                    else { config.ManualSkipKeys.Add(key); orchestrator.Fuses.MarkSkipped(key, "用户手动跳过"); }
                    pi.SavePluginConfig(config);
                }
            }
            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void DrawMount312Tab()
    {
        var etMin = EorzeaTime.GetCurrentMinutesOfDay(DateTime.UtcNow);
        var cacheKey = (
            catalog.LastRefreshUtc,
            etMin,
            state.CurrentTerritoryId,
            orchestrator.Fuses.Version,
            config.EnableQuestionableUnlock,
            config.IncludeBattlehall,
            config.IncludeMultiAreaRoutes,
            config.DutySupportMinLevel,
            config.PreferTrustOverSupport);
        if (cachedMountSummary == null || cachedMountKey != cacheKey)
        {
            var opts = config.ToSchedulerOptions(state.PlayerLevel);
            cachedMountSummary = MountCollectionRules.BuildSummary(
                catalog.Cards,
                catalog.Npcs,
                catalog.CombatTargets,
                catalog.ShopCards,
                catalog.CardAchievementSources,
                catalog.StarterCardIds,
                etMin,
                opts,
                orchestrator.Fuses,
                state.CurrentTerritoryId);
            cachedMountKey = cacheKey;
        }
        var summary = cachedMountSummary;

        var ratio = summary.Total > 0 ? (float)summary.Owned / summary.Total : 0f;
        var isComplete = summary.Total > 0 && (summary.Missing == 0 || catalog.IsMountAchievementComplete == true);

        // 1. Progress bar & achievement/mount banner
        if (isComplete)
            ImGui.PushStyleColor(ImGuiCol.PlotHistogram, new Vector4(0.24f, 0.68f, 0.34f, 1f));
        ImGui.ProgressBar(
            ratio,
            new Vector2(-1, 22),
            $"No.1 ～ No.312 坐骑成就：{summary.Owned}/{summary.Total} ({ratio:P1}) · 剩余 {summary.Missing} 张");
        if (isComplete)
            ImGui.PopStyleColor();

        ImGui.TextDisabled($"成就：{catalog.MountAchievementName} (#{MountCollectionRules.MountAchievementId})  |  奖励坐骑：{catalog.MountRewardName}  |  领奖任务：{catalog.MountQuestName}（{catalog.MountQuestNpcName} @ {catalog.MountQuestPlaceName}）");

        // 2. Action bar (focused 1-312 automation / unlock / claim mount)
        var mountUnlockCount = CountUnlockableNpcs(etMin, catalog.MountCardIds);
        if (!orchestrator.CampaignRunning)
        {
            if (isComplete)
            {
                if (catalog.IsMountQuestComplete)
                {
                    ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), $"已完成领奖任务「{catalog.MountQuestName}」，坐骑「{catalog.MountRewardName}」已到手！");
                }
                else
                {
                    ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.20f, 0.58f, 0.28f, 1f));
                    if (ImGui.Button($"前往金碟领坐骑任务（{catalog.MountQuestNpcName}）"))
                    {
                        packOpener.Stop("前往领取坐骑任务");
                        orchestrator.StartNavigateToMountQuestNpc();
                    }
                    ImGui.PopStyleColor();
                    ImGui.SameLine();
                    if (ImGui.Button("标点领奖 NPC##mountQuestFlag"))
                        state.OpenMapFlag(catalog.MountQuestTerritoryId, catalog.MountQuestMapId, catalog.MountQuestPosition);
                    ImGui.SameLine();
                    ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), "已集齐 312 张！请前往金碟接取领奖任务。");
                }
            }
            else
            {
                var canStartMount = summary.AutoFarmMissing > 0 || mountUnlockCount > 0;
                ImGui.BeginDisabled(!canStartMount);
                if (ImGui.Button($"只刷 1-312 缺卡 ({summary.AutoFarmMissing})"))
                {
                    packOpener.Stop("启动 1-312 专项巡航");
                    orchestrator.StartMountCampaign();
                }
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(canStartMount
                        ? "仅调度掉落 No.1～No.312 缺卡的 NPC / 副本 / FATE；单个目标的 1-312 缺卡到手后立即切换，不浪费时间刷 313+ 或 Ex 卡。"
                        : "当前 1-312 范围内没有可直接自动刷取的 NPC、副本或 FATE 目标（剩余卡多为商店兑换、卡包、成就或需手动内容）。");

                ImGui.SameLine();
                ImGui.BeginDisabled(!ipc.Questionable.IsAvailable || mountUnlockCount == 0);
                if (ImGui.Button($"解锁 1-312 前置 ({mountUnlockCount})"))
                {
                    packOpener.Stop("启动 1-312 前置解锁");
                    orchestrator.StartUnlockMountQuests();
                }
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(!ipc.Questionable.IsAvailable
                        ? "需要加载 Questionable 插件"
                        : mountUnlockCount == 0
                            ? "当前没有可由 Questionable 自动解锁的 1-312 缺卡 NPC 前置任务"
                            : "仅连续解锁与 No.1～No.312 缺卡相关的 NPC 前置支线链");

                if (summary.InBagUnregistered > 0)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), $"背包内已有 {summary.InBagUnregistered} 张 1-312 新卡待登记");
                }
            }
        }
        else
        {
            if (ImGui.Button("急停 (/satlas stop)##mountTab"))
            {
                packOpener.Stop("用户点击急停");
                orchestrator.Stop("用户点击急停");
            }
            ImGui.SameLine();
            var modeHint = orchestrator.MountOnlyScope ? "1-312 专项模式" : "全图鉴/单目标模式";
            ImGui.TextColored(new Vector4(0.45f, 0.82f, 1f, 1f), $"[{modeHint}] {orchestrator.StatusMessage}");
        }

        // 3. Clickable missing-category breakdown chips
        DrawMountFilterChip($"总缺卡 {summary.Missing}", 0, new Vector4(0.32f, 0.36f, 0.46f, 0.85f));
        ImGui.SameLine();
        DrawMountFilterChip($"可自动刷 {summary.AutoFarmMissing}", 1, new Vector4(0.18f, 0.48f, 0.26f, 0.85f));
        ImGui.SameLine();
        DrawMountFilterChip($"NPC {summary.NpcMissing}", 2, new Vector4(0.20f, 0.44f, 0.62f, 0.85f));
        ImGui.SameLine();
        DrawMountFilterChip($"自动副本/FATE {summary.CombatAutoMissing}", 3, new Vector4(0.24f, 0.40f, 0.64f, 0.85f));
        ImGui.SameLine();
        DrawMountFilterChip($"商店/卡包 {summary.ShopDirectMissing + summary.PackMissing}", 4, new Vector4(0.58f, 0.42f, 0.14f, 0.85f));
        ImGui.SameLine();
        DrawMountFilterChip($"成就 {summary.AchievementMissing}", 5, new Vector4(0.48f, 0.28f, 0.58f, 0.85f));
        ImGui.SameLine();
        DrawMountFilterChip($"手动/未解锁 {summary.ManualOrLockedMissing}", 6, new Vector4(0.58f, 0.26f, 0.22f, 0.85f));

        ImGui.Separator();

        // 4. Search & filter combo
        ImGui.SetNextItemWidth(240);
        ImGui.InputText("搜索编号 / 卡名 / NPC / 副本 / 成就##mount312", ref mountSearch, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220);
        ImGui.Combo(
            "筛选##mount312",
            ref mountFilter,
            "仅看缺卡\0缺卡 · 可自动刷取 (NPC/副本/FATE)\0缺卡 · NPC 对战\0缺卡 · 副本 / FATE / 战斗\0缺卡 · 商店直兑 / 独占卡包\0缺卡 · 成就奖励\0缺卡 · 需手动 / 前置未解锁\0全部 312 张 (含已拥有)\0已拥有\0");

        var filtered = new List<MountCardProgressItem>(summary.Items.Length);
        foreach (var item in summary.Items)
        {
            if (!MountCollectionRules.MatchesFilter(item, mountFilter)) continue;
            if (!MountCollectionRules.MatchesSearch(item, mountSearch)) continue;
            filtered.Add(item);
        }

        ImGui.SameLine();
        ImGui.TextDisabled($"显示 {filtered.Count}/{summary.Total} 张（不含 Ex.1～Ex.15）");

        // 5. Card table
        if (!ImGui.BeginTable("Mount312Table", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("编号", ImGuiTableColumnFlags.WidthFixed, 58);
        ImGui.TableSetupColumn("卡牌", ImGuiTableColumnFlags.WidthFixed, 195);
        ImGui.TableSetupColumn("获取途径", ImGuiTableColumnFlags.WidthFixed, 118);
        ImGui.TableSetupColumn("具体来源", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 118);
        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 108);
        ImGui.TableHeadersRow();

        foreach (var item in filtered)
        {
            var card = item.Card;
            var primary = item.PrimarySource;

            ImGui.TableNextRow();

            // Col 1: Official No.1..No.312
            ImGui.TableNextColumn();
            if (card.IsOwned) ImGui.TextDisabled(card.CardNumber);
            else ImGui.TextUnformatted(card.CardNumber);

            // Col 2: Card name + star + [包内]
            ImGui.TableNextColumn();
            var nameText = card.InInventory && !card.IsOwned
                ? $"{card.Name} (★{card.Stars}) [包内]"
                : $"{card.Name} (★{card.Stars})";
            if (card.IsOwned)
                ImGui.TextDisabled(nameText);
            else if (card.InInventory)
                ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), nameText);
            else
                ImGui.TextUnformatted(nameText);

            if (ImGui.IsItemHovered())
            {
                var tip = $"{card.CardNumber} {card.Name} (★{card.Stars})\n四向数值：上 {FormatEdge(card.Top)} / 右 {FormatEdge(card.Right)} / 下 {FormatEdge(card.Bottom)} / 左 {FormatEdge(card.Left)}\n内部 ID：#{card.CardId}";
                if (card.InInventory && !card.IsOwned)
                    tip += "\n已在背包中，使用即可登记图鉴";
                ImGui.SetTooltip(tip);
            }

            // Col 3: Source kind + (+N) multi-source indicator
            ImGui.TableNextColumn();
            var kindText = item.AllSources.Length > 1
                ? $"{primary.SourceLabel} (+{item.AllSources.Length - 1})"
                : primary.SourceLabel;
            if (card.IsOwned) ImGui.TextDisabled(kindText);
            else ImGui.TextUnformatted(kindText);
            if (item.AllSources.Length > 1 && ImGui.IsItemHovered())
                ImGui.SetTooltip(FormatAllSourcesTooltip(item));

            // Col 4: Primary source detail
            ImGui.TableNextColumn();
            if (card.IsOwned) ImGui.TextDisabled(primary.Detail);
            else ImGui.TextWrapped(primary.Detail);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(FormatAllSourcesTooltip(item));

            // Col 5: Live status
            ImGui.TableNextColumn();
            DrawMountItemStatus(item, etMin);

            // Col 6: Direct action button
            ImGui.TableNextColumn();
            ImGui.PushID($"m312_{card.CardId}");
            DrawMountItemActions(item);
            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void DrawMountFilterChip(string label, int filterIndex, Vector4 baseColor)
    {
        var selected = mountFilter == filterIndex;
        var col = selected
            ? new Vector4(Math.Min(1f, baseColor.X + 0.16f), Math.Min(1f, baseColor.Y + 0.16f), Math.Min(1f, baseColor.Z + 0.16f), 1f)
            : new Vector4(baseColor.X, baseColor.Y, baseColor.Z, 0.72f);
        ImGui.PushStyleColor(ImGuiCol.Button, col);
        if (ImGui.SmallButton($"{label}##mchip{filterIndex}"))
            mountFilter = selected && filterIndex != 0 ? 0 : filterIndex;
        ImGui.PopStyleColor();
    }

    private void DrawMountItemStatus(MountCardProgressItem item, int etMin)
    {
        var card = item.Card;
        var primary = item.PrimarySource;

        if (card.IsOwned)
        {
            ImGui.TextDisabled("已拥有");
            return;
        }
        if (card.InInventory)
        {
            ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), "包内待登记");
            return;
        }

        switch (primary.Kind)
        {
            case MountCardSourceKind.NpcDuel when primary.Npc is { } npc:
                var availText = primary.NpcAvail switch
                {
                    NpcAvailability.Ready => "可立即单刷",
                    NpcAvailability.LockedUnlockable => "可自动解锁",
                    NpcAvailability.WaitingTimeWindow => $"等待 ET ({EorzeaTime.EtMinutesToRealMinutes(EorzeaTime.EtMinutesUntilOpen(npc.StartTimeRaw, npc.EndTimeRaw, etMin)):F0}m)",
                    NpcAvailability.LockedManual => "前置未解锁",
                    NpcAvailability.ManualZoneNeeded => "需先进入该区",
                    NpcAvailability.SkippedOrFused => "已跳过/熔断",
                    _ => "NPC 对战",
                };
                var npcCol = primary.NpcAvail switch
                {
                    NpcAvailability.Ready => new Vector4(0.35f, 0.9f, 0.45f, 1f),
                    NpcAvailability.LockedUnlockable => new Vector4(0.45f, 0.82f, 1f, 1f),
                    NpcAvailability.WaitingTimeWindow => new Vector4(0.95f, 0.78f, 0.32f, 1f),
                    _ => new Vector4(0.95f, 0.50f, 0.35f, 1f),
                };
                ImGui.TextColored(npcCol, availText);
                if (primary.NpcAvail is NpcAvailability.LockedUnlockable or NpcAvailability.LockedManual && ImGui.IsItemHovered())
                {
                    var reqJoin = npc.RequireAllQuests ? "全部完成" : "任一完成";
                    var reqSummary = string.Join(" / ", npc.RequiredQuestIds.Select(q => $"#{q} {catalog.GetQuestName(q)}"));
                    var tip = $"最终前置 ({reqJoin})：{reqSummary}";
                    if (npc.NextUnlockQuestId != 0)
                        tip += $"\n当前下一环：#{npc.NextUnlockQuestId} {catalog.GetQuestName(npc.NextUnlockQuestId)}";
                    if (!string.IsNullOrWhiteSpace(npc.UnlockBlockReason))
                        tip += $"\n受阻原因：{npc.UnlockBlockReason}";
                    ImGui.SetTooltip(tip);
                }
                break;

            case MountCardSourceKind.CombatDuty when primary.Combat is { } duty:
                if (primary.IsAutoActionable)
                    ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), $"可自动 ({primary.DutyPlan?.DisplayLabel ?? "副本"})");
                else if (!duty.IsUnlocked)
                    ImGui.TextColored(new Vector4(0.95f, 0.48f, 0.35f, 1f), "副本未解锁");
                else if (!duty.AutoDutyHasPath)
                    ImGui.TextColored(new Vector4(0.95f, 0.65f, 0.32f, 1f), "无 AutoDuty 路径");
                else
                    ImGui.TextColored(new Vector4(0.95f, 0.55f, 0.35f, 1f), primary.DutyPlan?.DisplayLabel ?? "需手动");
                if (primary.DutyPlan != null && ImGui.IsItemHovered())
                    ImGui.SetTooltip(primary.DutyPlan.Reason);
                break;

            case MountCardSourceKind.CombatFate:
                if (primary.IsAutoActionable)
                    ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), "FATE 可自动");
                else
                    ImGui.TextColored(new Vector4(0.95f, 0.65f, 0.32f, 1f), "FATE 已跳过");
                break;

            case MountCardSourceKind.CombatManual:
                ImGui.TextColored(new Vector4(0.95f, 0.65f, 0.32f, 1f), "需手动刷取");
                break;

            case MountCardSourceKind.ShopDirect when primary.Shop is { } shop:
                if (shop.RequiredAchievementId != 0 && shop.IsAchievementUnlocked == null)
                    ImGui.TextDisabled("成就同步中");
                else if (!shop.IsUnlocked)
                {
                    ImGui.TextColored(new Vector4(0.95f, 0.48f, 0.35f, 1f), "前置未解锁");
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(FormatShopLockTooltip(shop));
                }
                else if (shop.CanAfford)
                    ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), "可立即兑换");
                else
                {
                    ImGui.TextColored(new Vector4(0.95f, 0.72f, 0.3f, 1f), "货币不足");
                    if (ImGui.IsItemHovered() && shop.Costs.Length > 0)
                    {
                        var lines = shop.Costs.Select(c => $"{c.CurrencyName}：{c.OwnedCount:N0} / {c.CostCount:N0}");
                        ImGui.SetTooltip(string.Join("\n", lines));
                    }
                }
                break;

            case MountCardSourceKind.ShopPack when primary.Shop is { } packShop:
                if (packShop.CanAfford)
                    ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), "可买卡包");
                else
                    ImGui.TextColored(new Vector4(0.95f, 0.72f, 0.3f, 1f), "MGP 不足");
                break;

            case MountCardSourceKind.TournamentPack:
                ImGui.TextColored(new Vector4(0.45f, 0.78f, 1f, 1f), "大赛奖励");
                break;

            case MountCardSourceKind.Achievement when primary.Achievement is { } ach:
                if (ach.IsComplete == null)
                    ImGui.TextDisabled("成就同步中");
                else if (ach.IsComplete == true)
                    ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), "成就已达成");
                else
                    ImGui.TextColored(new Vector4(0.95f, 0.75f, 0.32f, 1f), "成就未达成");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"成就 #{ach.AchievementId}：{ach.Name}\n{ach.Description}" + (ach.IsComplete == true ? "\n已达成，在成就界面或奖励柜台领取卡片即可" : ""));
                break;

            case MountCardSourceKind.StarterDeck:
                ImGui.TextDisabled("初始赠送");
                break;

            default:
                ImGui.TextDisabled("需手动");
                break;
        }
    }

    private void DrawMountItemActions(MountCardProgressItem item)
    {
        if (item.Card.IsOwned)
            return;

        var primary = item.PrimarySource;
        switch (primary.Kind)
        {
            case MountCardSourceKind.NpcDuel when primary.Npc is { } npc:
                ImGui.BeginDisabled(orchestrator.CampaignRunning);
                if (ImGui.SmallButton("单刷"))
                {
                    packOpener.Stop("单刷 1-312 NPC");
                    orchestrator.StartSingleNpc(npc, mountOnlyScope: true);
                }
                ImGui.EndDisabled();
                if (npc.HasWorldPosition && npc.MapId != 0)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("标点"))
                        state.OpenMapFlag(npc.TerritoryTypeId, npc.MapId, new Vector3(npc.WorldX, npc.WorldY, npc.WorldZ));
                }
                break;

            case MountCardSourceKind.CombatDuty or MountCardSourceKind.CombatFate when primary.Combat is { } combat && primary.IsAutoActionable:
                ImGui.BeginDisabled(orchestrator.CampaignRunning);
                if (ImGui.SmallButton("单刷"))
                {
                    packOpener.Stop("单刷 1-312 副本/FATE");
                    orchestrator.StartSingleCombat(combat, mountOnlyScope: true);
                }
                ImGui.EndDisabled();
                break;

            case MountCardSourceKind.ShopDirect or MountCardSourceKind.ShopPack when primary.Shop is { } shop:
                var needsManualEntry = shop.AccessKind == NpcAccessKind.ManualZone && state.CurrentTerritoryId != shop.TerritoryTypeId;
                var canNav = !orchestrator.CampaignRunning && shop.HasWorldPosition && shop.TerritoryTypeId != 0 && !needsManualEntry;
                ImGui.BeginDisabled(!canNav);
                if (ImGui.SmallButton("前往"))
                {
                    packOpener.Stop("前往 1-312 兑换 NPC");
                    orchestrator.StartNavigateToShopNpc(shop);
                }
                ImGui.EndDisabled();
                if (shop.HasWorldPosition && shop.MapId != 0)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("标点"))
                        state.OpenMapFlag(shop.TerritoryTypeId, shop.MapId, new Vector3(shop.WorldX, shop.WorldY, shop.WorldZ));
                }
                break;

            case MountCardSourceKind.Achievement:
                ImGui.TextDisabled("成就领取");
                break;

            default:
                // Fallback: if another secondary source is navigable (e.g. Shop/Pack/NPC), allow quick navigation or flag
                var altShop = item.AllSources.FirstOrDefault(s => s.Shop is { HasWorldPosition: true });
                if (altShop?.Shop is { } s)
                {
                    var altManual = s.AccessKind == NpcAccessKind.ManualZone && state.CurrentTerritoryId != s.TerritoryTypeId;
                    ImGui.BeginDisabled(orchestrator.CampaignRunning || altManual);
                    if (ImGui.SmallButton("前往"))
                        orchestrator.StartNavigateToShopNpc(s);
                    ImGui.EndDisabled();
                    if (s.MapId != 0)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("标点"))
                            state.OpenMapFlag(s.TerritoryTypeId, s.MapId, new Vector3(s.WorldX, s.WorldY, s.WorldZ));
                    }
                }
                break;
        }
    }

    private static string FormatAllSourcesTooltip(MountCardProgressItem item)
    {
        var lines = new List<string>(item.AllSources.Length + 1)
        {
            $"{item.Card.CardNumber} {item.Card.Name}（共 {item.AllSources.Length} 个获取途径）",
        };
        for (var i = 0; i < item.AllSources.Length; i++)
        {
            var s = item.AllSources[i];
            lines.Add($"{i + 1}. [{s.SourceLabel}] {s.Detail}");
        }
        return string.Join("\n", lines);
    }

    private static string FormatEdge(byte value) => value == 10 ? "A" : value.ToString();

    private void DrawCombatTab()
    {
        ImGui.SetNextItemWidth(220);
        ImGui.InputText("搜索副本 / FATE / 卡名 / 编号##combat", ref combatSearch, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180);
        ImGui.Combo("筛选##combat", ref combatFilter, "全部\0缺卡且可自动刷\0野外 FATE 直掉\0缺卡需手动/无路径\0已完成\0");
        ImGui.SameLine();
        ImGui.TextDisabled($"补充库：{catalog.CombatSources.Data.CombatCardCount} 卡 / {catalog.CombatSources.Data.CombatSourceCount} 来源");

        ImGui.TextDisabled($"当前策略：Lv.{config.DutySupportMinLevel}+ 有剧情辅助器/亲信战友的副本走{(config.PreferTrustOverSupport ? "亲信战友(优先)" : "剧情辅助器")}，其余可解限副本走解限");
        ImGui.SameLine();
        var prefTrustQuick = config.PreferTrustOverSupport;
        if (ImGui.Checkbox("优先亲信战友##combatTab", ref prefTrustQuick))
        {
            config.PreferTrustOverSupport = prefTrustQuick;
            pi.SavePluginConfig(config);
        }

        if (!ImGui.BeginTable("CombatTable", 7, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("来源名称", ImGuiTableColumnFlags.WidthFixed, 180);
        ImGui.TableSetupColumn("类型", ImGuiTableColumnFlags.WidthFixed, 75);
        ImGui.TableSetupColumn("等级", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("缺卡", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("执行模式", ImGuiTableColumnFlags.WidthFixed, 105);
        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableHeadersRow();

        foreach (var target in catalog.CombatTargets)
        {
            if (!MatchesCombatFilter(target)) continue;
            if (!string.IsNullOrWhiteSpace(combatSearch)
                && !target.DisplayName.Contains(combatSearch, StringComparison.OrdinalIgnoreCase)
                && !target.ZoneName.Contains(combatSearch, StringComparison.OrdinalIgnoreCase)
                && !target.Rewards.Any(r => CardNumberHelper.MatchesCardQuery(combatSearch, r.Name, r.CardNumber)))
                continue;

            var dutyPlan = target.Tier == CombatAutomationTier.AutoDutyCandidate
                ? DutyModeSelector.Resolve(target, config.DutySupportMinLevel, config.PreferTrustOverSupport)
                : null;
            var canAutoDuty = target.Tier == CombatAutomationTier.AutoDutyCandidate
                && target.IsUnlocked
                && target.AutoDutyHasPath
                && dutyPlan is { CanAutoRun: true };

            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(target.DisplayName);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(target.Kind);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(target.RequiredLevel > 0 ? $"{target.RequiredLevel}" : "-");

            ImGui.TableNextColumn();
            var missing = target.HasMissingCards
                ? string.Join("、", target.Rewards.Where(r => !r.IsOwned).Select(FormatRewardLabel))
                : "已全收";
            ImGui.TextWrapped(missing);

            ImGui.TableNextColumn();
            var pathText = target.Tier == CombatAutomationTier.FateAuto ? "FATE 自动"
                : target.Tier != CombatAutomationTier.AutoDutyCandidate ? "非副本"
                : !target.AutoDutyHasPath ? "无路径"
                : dutyPlan!.DisplayLabel;
            if (dutyPlan is { Mode: DutyRunMode.Support or DutyRunMode.Trust } && target.AutoDutyHasPath)
                ImGui.TextColored(new Vector4(0.45f, 0.82f, 1f, 1f), pathText);
            else if (dutyPlan is { Mode: DutyRunMode.Unsync } && target.AutoDutyHasPath)
                ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), pathText);
            else if (dutyPlan is { CanAutoRun: false } && target.AutoDutyHasPath)
                ImGui.TextColored(new Vector4(0.95f, 0.55f, 0.35f, 1f), pathText);
            else
                ImGui.TextUnformatted(pathText);
            if (dutyPlan != null && ImGui.IsItemHovered())
                ImGui.SetTooltip(dutyPlan.Reason);

            ImGui.TableNextColumn();
            var st = !target.HasMissingCards ? "已完成"
                : orchestrator.Fuses.IsSkipped(target.Key) ? "已跳过"
                : !target.IsUnlocked ? "副本未解锁"
                : (target.Tier == CombatAutomationTier.FateAuto || canAutoDuty) ? "可自动"
                : "需手动";
            ImGui.TextUnformatted(st);

            ImGui.TableNextColumn();
            ImGui.PushID(target.Key);
            if (target.HasMissingCards && (target.Tier == CombatAutomationTier.FateAuto || canAutoDuty))
            {
                if (ImGui.SmallButton("单刷"))
                    orchestrator.StartSingleCombat(target);
                ImGui.SameLine();
            }
            if (target.HasMissingCards)
            {
                var skipped = config.ManualSkipKeys.Contains(target.Key);
                if (ImGui.SmallButton(skipped ? "恢复" : "跳过"))
                {
                    if (skipped) { config.ManualSkipKeys.Remove(target.Key); orchestrator.Fuses.ClearSkip(target.Key); }
                    else { config.ManualSkipKeys.Add(target.Key); orchestrator.Fuses.MarkSkipped(target.Key, "用户手动跳过"); }
                    pi.SavePluginConfig(config);
                }
            }
            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void DrawShopTab()
    {
        DrawPackSummaryBar();
        ImGui.Separator();

        ImGui.SetNextItemWidth(220);
        ImGui.InputText("搜索卡名 / 编号 / NPC / 区域 / 货币##shop", ref shopSearch, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220);
        ImGui.Combo(
            "筛选##shop",
            ref shopFilter,
            "缺卡（直接兑换 + 独占卡包）\0缺卡且当前可立即兑换\0仅直接兑换（全部）\0仅卡包（缺卡，含可替代掉落）\0仅卡包（全部，含已拥有）\0前置未解锁（缺卡）\0已拥有\0全部（直接兑换 + 独占卡包）\0");

        var categories = catalog.ShopCategories;
        if (shopCategoryIndex > categories.Count)
            shopCategoryIndex = 0;

        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        var catComboItems = "全部分类\0" + string.Join('\0', categories) + "\0";
        if (ImGui.Combo("分类##shopCat", ref shopCategoryIndex, catComboItems))
            selectedPackItemId = 0;

        var selectedCategory = shopCategoryIndex > 0 && shopCategoryIndex <= categories.Count
            ? categories[shopCategoryIndex - 1]
            : null;

        var filtered = new List<ShopCardRecord>(catalog.ShopCards.Count);
        foreach (var item in catalog.ShopCards)
        {
            if (selectedPackItemId != 0 && item.PackItemId != selectedPackItemId) continue;
            if (!ShopCatalogRules.MatchesShopFilter(item, shopFilter)) continue;
            if (selectedCategory != null && !string.Equals(item.CategoryLabel, selectedCategory, StringComparison.Ordinal)) continue;
            if (!string.IsNullOrWhiteSpace(shopSearch)
                && !CardNumberHelper.MatchesCardQuery(shopSearch, item.CardName, item.CardNumber)
                && !item.NpcName.Contains(shopSearch, StringComparison.OrdinalIgnoreCase)
                && !item.PlaceName.Contains(shopSearch, StringComparison.OrdinalIgnoreCase)
                && !item.CategoryLabel.Contains(shopSearch, StringComparison.OrdinalIgnoreCase)
                && !item.PackName.Contains(shopSearch, StringComparison.OrdinalIgnoreCase)
                && !item.Costs.Any(c => c.CurrencyName.Contains(shopSearch, StringComparison.OrdinalIgnoreCase)))
                continue;
            filtered.Add(item);
        }

        long missingDirectMgp = 0;
        foreach (var item in catalog.ShopCards)
        {
            if (item.Kind == ShopAcquisitionKind.DirectExchange && !item.IsOwned)
            {
                foreach (var c in item.Costs)
                    if (c.ItemId == ShopCatalogRules.MgpItemId)
                        missingDirectMgp += c.CostCount;
            }
        }
        ImGui.TextDisabled($"当前显示 {filtered.Count} 条 | 剩余金碟 MGP 直兑总计需 {missingDirectMgp:N0} MGP（当前持有 {state.GetMgp():N0}）");

        if (!ImGui.BeginTable("ShopTable", 7, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("卡牌", ImGuiTableColumnFlags.WidthFixed, 215);
        ImGui.TableSetupColumn("来源", ImGuiTableColumnFlags.WidthFixed, 85);
        ImGui.TableSetupColumn("价格 / 卡包", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("兑换 NPC", ImGuiTableColumnFlags.WidthFixed, 135);
        ImGui.TableSetupColumn("区域", ImGuiTableColumnFlags.WidthFixed, 125);
        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableHeadersRow();

        foreach (var item in filtered)
        {
            ImGui.TableNextRow();

            // 1. Card number + name + star + [包内]
            ImGui.TableNextColumn();
            var displayCardName = CardNumberHelper.FormatDisplay(item.CardNumber, item.CardName);
            var cardLabel = item.InInventory && !item.IsOwned
                ? $"{displayCardName} (★{item.Stars}) [包内]"
                : $"{displayCardName} (★{item.Stars})";
            if (item.IsOwned)
                ImGui.TextDisabled(cardLabel);
            else if (item.InInventory)
                ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), cardLabel);
            else
                ImGui.TextUnformatted(cardLabel);
            if (ImGui.IsItemHovered())
            {
                var numInfo = string.IsNullOrEmpty(item.CardNumber) ? $"卡牌 #{item.CardId}" : $"{item.CardNumber}（内部 ID #{item.CardId}）";
                ImGui.SetTooltip($"{numInfo} · {item.Stars}★" + (item.InInventory && !item.IsOwned ? "\n已在背包中，点击使用即可登记图鉴" : ""));
            }

            // 2. Category
            ImGui.TableNextColumn();
            var catText = item.Kind == ShopAcquisitionKind.CardPack && item.IsPackExclusive
                ? $"{item.CategoryLabel}(独占)"
                : item.CategoryLabel;
            ImGui.TextUnformatted(catText);
            if (item.Kind == ShopAcquisitionKind.CardPack && ImGui.IsItemHovered())
                ImGui.SetTooltip(item.IsPackExclusive
                    ? "该卡仅能通过购买对应 MGP 幻卡包随机开出"
                    : "除通过 MGP 幻卡包抽取外，该卡也可通过对战/副本等其他途径获取");

            // 3. Cost / Pack
            ImGui.TableNextColumn();
            var costText = item.Kind == ShopAcquisitionKind.CardPack
                ? (item.Costs.Length > 0
                    ? $"{item.PackName} ({item.Costs[0].CostCount:N0} MGP/包)"
                    : $"{item.PackName}（大赛奖励）")
                : item.Costs.Length == 1
                    ? $"{item.Costs[0].CostCount:N0} {item.Costs[0].CurrencyName}"
                    : item.Costs.Length > 1
                        ? $"{item.Costs.Length} 种材料（悬停查看）"
                        : "特殊获取";
            if (item.IsOwned)
                ImGui.TextDisabled(costText);
            else if (item.Costs.Length == 0)
                ImGui.TextColored(new Vector4(0.45f, 0.78f, 1f, 1f), costText);
            else if (item.CanAfford)
                ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), costText);
            else
                ImGui.TextColored(new Vector4(0.95f, 0.72f, 0.3f, 1f), costText);

            if (ImGui.IsItemHovered() && item.Costs.Length > 0)
            {
                var lines = item.Costs.Select(c => $"{c.CurrencyName}：{c.OwnedCount:N0} / {c.CostCount:N0}" + (c.CanAfford ? " (足够)" : $" (差 {c.CostCount - c.OwnedCount:N0})"));
                ImGui.SetTooltip(string.Join("\n", lines));
            }

            // 4. Vendor NPC
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.NpcName);

            // 5. Zone
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.PlaceName);

            // 6. Status
            ImGui.TableNextColumn();
            if (item.IsOwned)
            {
                ImGui.TextDisabled("已拥有");
            }
            else if (item.RequiredAchievementId != 0 && item.IsAchievementUnlocked == null)
            {
                ImGui.TextDisabled("成就同步中");
            }
            else if (!item.IsUnlocked)
            {
                ImGui.TextColored(new Vector4(0.95f, 0.48f, 0.35f, 1f), "前置未解锁");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(FormatShopLockTooltip(item));
            }
            else if (item.Kind == ShopAcquisitionKind.CardPack && item.Costs.Length == 0)
            {
                ImGui.TextColored(new Vector4(0.45f, 0.78f, 1f, 1f), "大赛奖励");
            }
            else if (item.CanAfford)
            {
                ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), item.Kind == ShopAcquisitionKind.CardPack ? "可买卡包" : "可立即兑换");
            }
            else
            {
                ImGui.TextColored(new Vector4(0.95f, 0.72f, 0.3f, 1f), "货币不足");
            }

            // 7. Actions: 前往 + 标点
            ImGui.TableNextColumn();
            ImGui.PushID(item.Key);
            var needsManualEntry = item.AccessKind == NpcAccessKind.ManualZone && state.CurrentTerritoryId != item.TerritoryTypeId;
            var canNavigate = !orchestrator.CampaignRunning && item.HasWorldPosition && item.TerritoryTypeId != 0 && !needsManualEntry;
            ImGui.BeginDisabled(!canNavigate);
            if (ImGui.SmallButton("前往"))
                orchestrator.StartNavigateToShopNpc(item);
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && !canNavigate)
            {
                ImGui.SetTooltip(orchestrator.CampaignRunning
                    ? "当前正在执行任务，请先急停"
                    : needsManualEntry
                        ? $"该兑换 NPC 位于特殊区域（{item.PlaceName}），需手动进入该地图后再点前往"
                        : "未找到该 NPC 的地图坐标");
            }

            if (item.HasWorldPosition && item.MapId != 0)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("标点"))
                    state.OpenMapFlag(item.TerritoryTypeId, item.MapId, new Vector3(item.WorldX, item.WorldY, item.WorldZ));
            }
            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private void DrawPackSummaryBar()
    {
        var enableTooltip = config.EnablePackTooltip;
        ImGui.Text("幻卡包缺卡汇总：");
        ImGui.SameLine();
        if (ImGui.Checkbox("悬停卡包物品时在游戏提示中标注缺卡", ref enableTooltip))
        {
            config.EnablePackTooltip = enableTooltip;
            pi.SavePluginConfig(config);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("在金碟卡商商店、背包、雇员、陆行鸟鞍囊或聊天链接中悬停任意幻卡包时，自动在物品说明下方标注缺卡与独占状态。");

        var byPack = new Dictionary<uint, List<ShopCardRecord>>();
        foreach (var item in catalog.ShopCards)
        {
            if (item.Kind != ShopAcquisitionKind.CardPack || item.PackItemId == 0) continue;
            if (!byPack.TryGetValue(item.PackItemId, out var list))
            {
                list = [];
                byPack[item.PackItemId] = list;
            }
            list.Add(item);
        }

        for (var i = 0; i < ShopCatalogRules.AllTriadPacks.Length; i++)
        {
            var pack = ShopCatalogRules.AllTriadPacks[i];
            if (i > 0) ImGui.SameLine();

            var entries = byPack.GetValueOrDefault(pack.PackItemId);
            var statuses = entries == null
                ? []
                : entries.Select(e => new PackCardStatus(e.CardId, e.CardName, e.Stars, e.IsOwned, e.InInventory, e.IsPackExclusive, e.CardNumber)).ToArray();
            var summary = PackTooltipFormatter.Summarize(statuses);

            var statusText = summary.MissingCount == 0
                ? "已齐"
                : summary.ExclusiveMissingCount > 0
                    ? $"缺{summary.MissingCount}(独{summary.ExclusiveMissingCount})"
                    : $"缺{summary.MissingCount}";
            var isSelected = selectedPackItemId == pack.PackItemId;
            var label = $"{pack.ShortLabel} {statusText}##packChip{pack.PackItemId}";

            var btnColor = summary.MissingCount == 0
                ? new Vector4(0.18f, 0.45f, 0.24f, isSelected ? 1f : 0.72f)
                : summary.ExclusiveMissingCount > 0
                    ? new Vector4(0.62f, 0.44f, 0.12f, isSelected ? 1f : 0.78f)
                    : new Vector4(0.18f, 0.40f, 0.62f, isSelected ? 1f : 0.75f);

            ImGui.PushStyleColor(ImGuiCol.Button, btnColor);
            if (ImGui.SmallButton(label))
            {
                if (isSelected)
                {
                    selectedPackItemId = 0;
                }
                else
                {
                    selectedPackItemId = pack.PackItemId;
                    shopCategoryIndex = 0;
                    shopFilter = summary.MissingCount > 0 ? 3 : 4;
                }
            }
            ImGui.PopStyleColor();

            if (ImGui.IsItemHovered())
            {
                var fullName = entries is { Count: > 0 } ? entries[0].PackName : pack.FallbackName;
                var bagCount = packOpener.GetBagPackCount(pack.PackItemId);
                var lines = new List<string> { $"{fullName} — {PackTooltipFormatter.BuildHeaderText(summary)}" };
                if (bagCount > 0)
                    lines.Add($"背包当前持有：{bagCount} 包");
                if (summary.ExclusiveMissing.Length > 0)
                    lines.Add("独占：" + string.Join("、", summary.ExclusiveMissing.Select(PackTooltipFormatter.FormatCardLabel)));
                if (summary.AlternativeMissing.Length > 0)
                    lines.Add("可替代：" + string.Join("、", summary.AlternativeMissing.Select(PackTooltipFormatter.FormatCardLabel)));
                lines.Add(isSelected ? "（再次点击取消单包筛选）" : "（点击仅看该卡包内容）");
                ImGui.SetTooltip(string.Join("\n", lines));
            }
        }

        if (selectedPackItemId != 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("显示全部##clearPack"))
                selectedPackItemId = 0;
        }

        // Auto-open card packs toolbar
        var totalBagPacks = packOpener.GetTotalBagPackCount(0);
        var selectedPackDef = selectedPackItemId != 0
            ? ShopCatalogRules.AllTriadPacks.FirstOrDefault(p => p.PackItemId == selectedPackItemId)
            : null;
        var targetBagPacks = selectedPackDef != null ? packOpener.GetBagPackCount(selectedPackDef.PackItemId) : totalBagPacks;

        if (packOpener.Running)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.75f, 0.22f, 0.22f, 1f));
            if (ImGui.Button("停止自动开包"))
                packOpener.Stop("用户点击停止开包");
            ImGui.PopStyleColor();
        }
        else
        {
            var canStart = !orchestrator.CampaignRunning && targetBagPacks > 0;
            var startLabel = selectedPackDef != null
                ? $"自动开{selectedPackDef.ShortLabel} (背包 {targetBagPacks} 包)"
                : $"自动开卡包 (背包 {totalBagPacks} 包)";
            ImGui.BeginDisabled(!canStart);
            if (ImGui.Button(startLabel))
                packOpener.Start(selectedPackDef?.PackItemId ?? 0);
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && !canStart)
            {
                ImGui.SetTooltip(orchestrator.CampaignRunning
                    ? "主巡航运行中，请先停止巡航"
                    : "背包中没有对应的幻卡包（可先在金碟卡商批量购买后再开）");
            }

            if (selectedPackDef != null && totalBagPacks > targetBagPacks)
            {
                ImGui.SameLine();
                ImGui.BeginDisabled(orchestrator.CampaignRunning);
                if (ImGui.SmallButton($"开全部包({totalBagPacks})"))
                    packOpener.Start(0);
                ImGui.EndDisabled();
            }
        }

        ImGui.SameLine();
        var stopMode = (int)config.PackOpenStopMode;
        ImGui.SetNextItemWidth(165);
        if (ImGui.Combo("停手策略##packStop", ref stopMode, "全齐即停（跳过已齐包）\0独占全齐即停\0开完背包全部卡包\0"))
        {
            config.PackOpenStopMode = (PackOpenStopMode)Math.Clamp(stopMode, 0, 2);
            pi.SavePluginConfig(config);
        }

        ImGui.SameLine();
        var autoReg = config.AutoRegisterCardsWhileOpeningPacks;
        if (ImGui.Checkbox("顺手登记新卡", ref autoReg))
        {
            config.AutoRegisterCardsWhileOpeningPacks = autoReg;
            pi.SavePluginConfig(config);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("开出未拥有的幻卡后立即自动登记到图鉴，这样配合「全齐即停」可以在凑齐瞬间停手不浪费剩余卡包。");

        if (packOpener.Running || !string.Equals(packOpener.StatusMessage, "就绪", StringComparison.Ordinal))
        {
            if (packOpener.Running)
                ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), $"开包状态：{packOpener.StatusMessage}");
            else
                ImGui.TextDisabled($"开包状态：{packOpener.StatusMessage}");
        }
    }

    private string FormatShopLockTooltip(ShopCardRecord item)
    {
        var parts = new List<string>();
        if (!item.IsQuestUnlocked && item.RequiredQuestIds.Length > 0)
        {
            var missingQuests = item.RequiredQuestIds
                .Where(q => !state.IsQuestComplete(q))
                .Select(q => $"#{q} {catalog.GetQuestName(q)}");
            parts.Add("需完成任务：" + string.Join(" / ", missingQuests));
        }
        if (!item.IsUnlockLinkUnlocked && item.RequiredUnlockLinkId != 0)
            parts.Add($"需解锁对应区域 FATE 等级或进度 (UnlockLink #{item.RequiredUnlockLinkId})");
        if (item.RequiredAchievementId != 0 && item.IsAchievementUnlocked == false)
            parts.Add($"需达成成就：{item.RequiredAchievementName} (#{item.RequiredAchievementId})");
        return parts.Count > 0 ? string.Join("\n", parts) : "前置条件未满足";
    }

    private void DrawDependenciesTab()
    {
        if (ImGui.BeginTable("DepsTable", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn("插件", ImGuiTableColumnFlags.WidthFixed, 170);
            ImGui.TableSetupColumn("级别", ImGuiTableColumnFlags.WidthFixed, 70);
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 70);
            ImGui.TableSetupColumn("详情", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            foreach (var dep in ipc.GetDependencyStatuses())
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextUnformatted(dep.Name);
                ImGui.TableNextColumn(); ImGui.TextUnformatted(dep.Required ? "核心" : "可选");
                ImGui.TableNextColumn();
                ImGui.TextColored(dep.Loaded ? new Vector4(0.3f, 0.9f, 0.4f, 1f) : new Vector4(0.95f, 0.45f, 0.35f, 1f),
                    dep.Loaded ? "已连接" : "未就绪");
                ImGui.TableNextColumn(); ImGui.TextWrapped(dep.Detail);
            }
            ImGui.EndTable();
        }

        ImGui.Spacing();
        ImGui.BeginDisabled(engineCheckTask != null);
        if (ImGui.Button("检查 TTC_Siren 配牌服务连通性"))
            engineCheckTask = orchestrator.TestRecommendEngineAsync();
        ImGui.EndDisabled();
        if (!string.IsNullOrEmpty(engineCheckResult))
        {
            ImGui.SameLine();
            ImGui.TextWrapped(engineCheckResult);
        }

        ImGui.Separator();
        ImGui.Text("运行日志");
        ImGui.SameLine();
        if (ImGui.SmallButton("复制全部日志"))
            ImGui.SetClipboardText(logger.GetAllText());
        ImGui.SameLine();
        if (ImGui.SmallButton("打开日志目录"))
            logger.OpenLogFolder();
        ImGui.SameLine();
        if (ImGui.SmallButton("清空显示"))
            logger.ClearBuffer();
        ImGui.TextDisabled($"文件日志：{logger.LogFilePath}");

        var lines = logger.SnapshotLines();
        if (ImGui.BeginChild("LogScroll", new Vector2(0, 240), true))
        {
            for (var i = lines.Length - 1; i >= 0; i--)
                ImGui.TextUnformatted(lines[i]);
        }
        ImGui.EndChild();
    }

    private bool MatchesNpcFilter(NpcRecord npc, NpcAvailability avail) => npcFilter switch
    {
        1 => avail == NpcAvailability.Ready,
        2 => avail == NpcAvailability.WaitingTimeWindow,
        3 => avail is NpcAvailability.LockedUnlockable or NpcAvailability.LockedManual,
        4 => npc.HasMissingCards && npc.AccessKind is NpcAccessKind.Battlehall or NpcAccessKind.MultiAreaRoute or NpcAccessKind.ManualZone,
        5 => avail == NpcAvailability.Completed,
        _ => true,
    };

    private bool MatchesCombatFilter(CombatTargetRecord c)
    {
        var canAuto = c.Tier == CombatAutomationTier.FateAuto
            || (c.Tier == CombatAutomationTier.AutoDutyCandidate
                && c.IsUnlocked
                && c.AutoDutyHasPath
                && DutyModeSelector.Resolve(c, config.DutySupportMinLevel, config.PreferTrustOverSupport).CanAutoRun);
        return combatFilter switch
        {
            1 => c.HasMissingCards && canAuto,
            2 => c.Tier == CombatAutomationTier.FateAuto,
            3 => c.HasMissingCards && !canAuto,
            4 => !c.HasMissingCards,
            _ => true,
        };
    }

    private static string FormatRewardLabel(NpcRewardCard r)
    {
        var label = CardNumberHelper.FormatDisplay(r.CardNumber, r.Name);
        return r.InInventory ? $"{label}[包内]" : label;
    }

    private static string AccessLabel(NpcAccessKind kind) => kind switch
    {
        NpcAccessKind.Direct => "直达",
        NpcAccessKind.MultiAreaRoute => "多段路由",
        NpcAccessKind.Battlehall => "对局室",
        NpcAccessKind.ManualZone => "探索/特殊区",
        _ => "无坐标",
    };

    private string NpcAvailLabel(NpcAvailability avail, NpcRecord npc) => avail switch
    {
        NpcAvailability.Completed => "已完成",
        NpcAvailability.Ready => "可立即挑战",
        NpcAvailability.WaitingTimeWindow => "未到 ET 窗口",
        NpcAvailability.LockedUnlockable => $"可自动解锁: {catalog.GetQuestName(npc.NextUnlockQuestId)}",
        NpcAvailability.LockedManual => FormatManualLockLabel(npc),
        NpcAvailability.ManualZoneNeeded => "需先进入该区",
        NpcAvailability.SkippedOrFused => orchestrator.Fuses.GetSkipReason(TargetScheduler.NpcKey(npc.TriadRowId)) ?? "已跳过",
        _ => "",
    };

    private string FormatManualLockLabel(NpcRecord npc)
    {
        if (npc.NextUnlockQuestId == 0) return "未解锁";
        var qName = catalog.GetQuestName(npc.NextUnlockQuestId);
        return string.IsNullOrWhiteSpace(npc.UnlockBlockReason)
            ? $"需手动: {qName}"
            : $"需手动: {qName} [{npc.UnlockBlockReason}]";
    }
}
