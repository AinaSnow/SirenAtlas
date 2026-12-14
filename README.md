# Siren Atlas · 幻卡全图鉴编排器

Dalamud API 15 / .NET 10 多插件联动幻卡收集编排器，覆盖 **NPC 对战掉落** 与 **副本 / 讨伐 / 团本 / 野外 FATE 战斗掉落** 两条轨道。

## 联动生态

- **核心必需**：[SirenTriad](https://github.com/AinaSnow/SirenTriad)（≥ 0.1.2，负责局内求解与出牌）、`vnavmesh`（寻路）、`Lifestream`（大水晶传送与以太网）
- **外部求解与配牌（必需）**：本机运行的 **[TTC_Siren](https://github.com/AinaSnow/TTC_Siren)** 服务（默认 `http://127.0.0.1:5000`，负责走子求解与 `/api/recommend` 自动配牌写入卡组槽）
- **前置解锁**：`Questionable`（自动执行可自动化前置支线）
- **战斗掉落**：`AutoDuty`（副本循环）+ `RotationSolverReborn` + `BossMod / BossModReborn`
- **对话防冲突**：`YesAlready`（暂停锁）、`TextAdvance`（解锁任务外部加速）

## 使用

1. 安装并加载 [SirenTriad](https://github.com/AinaSnow/SirenTriad)（≥ `0.1.2.0`），并运行外部本机求解服务 **[TTC_Siren](https://github.com/AinaSnow/TTC_Siren)**（默认 `http://127.0.0.1:5000`）。
2. 通过自定义插件源（`https://raw.githubusercontent.com/AinaSnow/FFXIV-Dalamud-Plugins/main/pluginmaster.json`）安装，或在 Dalamud 开发插件设置中添加 `bin/Release/SirenAtlas.dll`（确保同目录保留 `SirenAtlas.json` 与 `Data/`）。
3. 游戏内输入 `/satlas` 打开主界面，`/satlas start` 启动全自动巡航，`/satlas stop` 随时急停并恢复所有外部插件状态。

## 更新副本掉落补充库

运行脚本从公开数据源（FFXIVCollect）重新同步 `Data/combat_card_sources.json`：

```powershell
./Scripts/Sync-CombatCardSources.ps1
```

## 构建与离线验证

```powershell
./build.ps1
```
