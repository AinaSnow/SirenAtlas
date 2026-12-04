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
    AtlasLogger logger)
{
    public bool Visible { get; set; }

    private string npcSearch = "";
    private int npcFilter = 1; // 0=全部, 1=缺卡可打, 2=限时等待, 3=未解锁, 4=特殊区域, 5=已完成
    private string combatSearch = "";
    private int combatFilter = 1; // 0=全部, 1=缺卡可自动, 2=FATE, 3=缺卡需手动/无路径, 4=已完成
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
                orchestrator.StartCampaign();

            ImGui.SameLine();
            ImGui.BeginDisabled(!ipc.Questionable.IsAvailable || unlockCount == 0);
            if (ImGui.Button($"一键解锁全部前置 ({unlockCount})"))
                orchestrator.StartUnlockAllQuests();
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
                orchestrator.Stop("用户点击急停");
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
            var metrics = orchestrator.UnlockAllOnly
                ? $"模式：一键前置解锁 | 已完成任务：{orchestrator.QuestsCompletedThisSession} | 已解锁 NPC：{orchestrator.NpcsUnlockedThisSession}"
                : $"当前目标：{cur.DisplayName} [{cur.Track}] | 本轮对局：{orchestrator.MatchesPlayedThisNpc} | 本次自动登记：{orchestrator.CardsRegisteredThisSession}";
            ImGui.TextDisabled(metrics);
        }
    }

    private int CountUnlockableNpcs(int etMin)
    {
        var opts = config.ToSchedulerOptions(state.PlayerLevel);
        opts.EnableQuestionableUnlock = true;
        return catalog.Npcs.Count(n => TargetScheduler.EvaluateNpc(n, etMin, opts, orchestrator.Fuses, state.CurrentTerritoryId) == NpcAvailability.LockedUnlockable);
    }

    private void DrawOverviewTab()
    {
        var npcMissingCards = catalog.Npcs.SelectMany(n => n.Rewards).Where(r => !r.IsOwned).Select(r => r.CardId).Distinct().Count();
        var combatMissingCards = catalog.CombatTargets.SelectMany(c => c.Rewards).Where(r => !r.IsOwned).Select(r => r.CardId).Distinct().Count();
        var dutyReadyCount = catalog.CombatTargets.Count(c => c.HasMissingCards && c.Tier == CombatAutomationTier.AutoDutyCandidate && c.IsUnlocked && c.AutoDutyHasPath);
        var etMin = EorzeaTime.GetCurrentMinutesOfDay(DateTime.UtcNow);
        var opts = config.ToSchedulerOptions(state.PlayerLevel);
        var npcReadyCount = catalog.Npcs.Count(n => TargetScheduler.EvaluateNpc(n, etMin, opts, orchestrator.Fuses, state.CurrentTerritoryId) == NpcAvailability.Ready);

        ImGui.Text($"NPC 轨道：缺卡 {npcMissingCards} 张，当前可直接挑战 {npcReadyCount} 位 NPC");
        ImGui.Text($"战斗轨道：缺卡 {combatMissingCards} 张，当前 AutoDuty 有路径且已解锁副本 {dutyReadyCount} 个");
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
        var v4 = config.PreferUnsyncDuties; if (ImGui.Checkbox("副本优先单人解限速刷（等级差 ≥ 10）", ref v4)) { config.PreferUnsyncDuties = v4; changed = true; }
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
        ImGui.InputText("搜索 NPC / 区域 / 卡名##npc", ref npcSearch, 64);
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
                && !npc.Rewards.Any(r => r.Name.Contains(npcSearch, StringComparison.OrdinalIgnoreCase)))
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
                ? string.Join("、", npc.Rewards.Where(r => !r.IsOwned).Select(r => r.InInventory ? $"{r.Name}[包内]" : r.Name))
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

    private void DrawCombatTab()
    {
        ImGui.SetNextItemWidth(220);
        ImGui.InputText("搜索副本 / FATE / 卡名##combat", ref combatSearch, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180);
        ImGui.Combo("筛选##combat", ref combatFilter, "全部\0缺卡且可自动刷\0野外 FATE 直掉\0缺卡需手动/无路径\0已完成\0");
        ImGui.SameLine();
        ImGui.TextDisabled($"补充库：{catalog.CombatSources.Data.CombatCardCount} 卡 / {catalog.CombatSources.Data.CombatSourceCount} 来源");

        if (!ImGui.BeginTable("CombatTable", 7, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("来源名称", ImGuiTableColumnFlags.WidthFixed, 180);
        ImGui.TableSetupColumn("类型", ImGuiTableColumnFlags.WidthFixed, 75);
        ImGui.TableSetupColumn("等级", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("缺卡", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("AutoDuty 路径", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableHeadersRow();

        foreach (var target in catalog.CombatTargets)
        {
            if (!MatchesCombatFilter(target)) continue;
            if (!string.IsNullOrWhiteSpace(combatSearch)
                && !target.DisplayName.Contains(combatSearch, StringComparison.OrdinalIgnoreCase)
                && !target.ZoneName.Contains(combatSearch, StringComparison.OrdinalIgnoreCase)
                && !target.Rewards.Any(r => r.Name.Contains(combatSearch, StringComparison.OrdinalIgnoreCase)))
                continue;

            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(target.DisplayName);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(target.Kind);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(target.RequiredLevel > 0 ? $"{target.RequiredLevel}" : "-");

            ImGui.TableNextColumn();
            var missing = target.HasMissingCards
                ? string.Join("、", target.Rewards.Where(r => !r.IsOwned).Select(r => r.InInventory ? $"{r.Name}[包内]" : r.Name))
                : "已全收";
            ImGui.TextWrapped(missing);

            ImGui.TableNextColumn();
            var pathText = target.Tier == CombatAutomationTier.FateAuto ? "FATE 自动"
                : target.Tier != CombatAutomationTier.AutoDutyCandidate ? "非副本"
                : target.AutoDutyHasPath ? (target.AllowUndersized ? "有路径(可解限)" : "有路径")
                : "无路径";
            ImGui.TextUnformatted(pathText);

            ImGui.TableNextColumn();
            var st = !target.HasMissingCards ? "已完成"
                : orchestrator.Fuses.IsSkipped(target.Key) ? "已跳过"
                : !target.IsUnlocked ? "副本未解锁"
                : (target.Tier == CombatAutomationTier.FateAuto || target.AutoDutyHasPath) ? "可自动"
                : "需手动";
            ImGui.TextUnformatted(st);

            ImGui.TableNextColumn();
            ImGui.PushID(target.Key);
            if (target.HasMissingCards && (target.Tier == CombatAutomationTier.FateAuto || (target.AutoDutyHasPath && target.IsUnlocked)))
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

    private bool MatchesCombatFilter(CombatTargetRecord c) => combatFilter switch
    {
        1 => c.HasMissingCards && c.IsUnlocked && (c.AutoDutyHasPath || c.Tier == CombatAutomationTier.FateAuto),
        2 => c.Tier == CombatAutomationTier.FateAuto,
        3 => c.HasMissingCards && !(c.IsUnlocked && (c.AutoDutyHasPath || c.Tier == CombatAutomationTier.FateAuto)),
        4 => !c.HasMissingCards,
        _ => true,
    };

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
