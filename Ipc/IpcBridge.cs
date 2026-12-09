using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace SirenAtlas.Ipc;

public sealed record DependencyStatus(string Name, bool Required, bool Loaded, string Detail);

public sealed class IpcBridge : IDisposable
{
    private readonly IDalamudPluginInterface pi;
    private readonly IPluginLog log;

    public SirenTriadIpc SirenTriad { get; }
    public VnavmeshIpc Vnavmesh { get; }
    public LifestreamIpc Lifestream { get; }
    public QuestionableIpc Questionable { get; }
    public AutoDutyIpc AutoDuty { get; }
    public RotationSolverIpc RotationSolver { get; }
    public BossModIpc BossMod { get; }
    public DialogCompatIpc DialogCompat { get; }

    public IpcBridge(IDalamudPluginInterface pi, ICommandManager commands, IPluginLog log)
    {
        this.pi = pi;
        this.log = log;
        SirenTriad = new(pi, log);
        Vnavmesh = new(pi, log);
        Lifestream = new(pi, log);
        Questionable = new(pi, log);
        AutoDuty = new(pi, log);
        RotationSolver = new(pi, commands, log);
        BossMod = new(pi, log);
        DialogCompat = new(pi, log);
    }

    public bool IsPluginLoaded(params string[] internalNames) =>
        pi.InstalledPlugins.Any(p => p.IsLoaded && internalNames.Any(n => string.Equals(p.InternalName, n, StringComparison.OrdinalIgnoreCase)));

    public DependencyStatus[] GetDependencyStatuses() =>
    [
        new("SirenTriad", true, SirenTriad.IsAvailable, SirenTriad.IsAvailable ? $"API v{SirenTriad.GetApiVersion()} · {SirenTriad.GetServiceUrl()}" : "未加载或版本过旧（需 ≥ 0.1.2）"),
        new("vnavmesh", true, Vnavmesh.IsAvailable, Vnavmesh.IsAvailable ? (Vnavmesh.IsNavReady() ? "导航网格就绪" : $"构建中 {Vnavmesh.GetBuildProgress():P0}") : "未加载"),
        new("Lifestream", true, Lifestream.IsAvailable, Lifestream.IsAvailable ? (Lifestream.IsBusy() ? "传送中" : "就绪") : "未加载"),
        new("Questionable", false, Questionable.IsAvailable, Questionable.IsAvailable ? (Questionable.IsRunning() ? "执行任务中" : "就绪") : "未加载（跳过自动前置解锁）"),
        new("AutoDuty", false, AutoDuty.IsAvailable, AutoDuty.IsAvailable ? (AutoDuty.IsLooping() ? "副本循环中" : "就绪") : "未加载（跳过副本自动轨道）"),
        new("RotationSolverReborn", false, RotationSolver.IsAvailable, RotationSolver.IsAvailable ? (RotationSolver.IsActive() ? "自动循环开启" : "待命") : "未加载"),
        new("BossMod / BMR", false, BossMod.IsAvailable, BossMod.IsAvailable ? $"当前预设: {BossMod.GetActivePreset() ?? "无"}" : "未加载"),
        new("YesAlready", false, IsPluginLoaded("YesAlready"), DialogCompat.IsYesAlreadyPaused ? "已加防冲突暂停锁" : "正常"),
        new("TextAdvance", false, DialogCompat.IsTextAdvanceLoaded, DialogCompat.IsTextAdvanceOwned ? "已接管外部加速" : "正常"),
    ];

    public void EmergencyStopAll()
    {
        try { SirenTriad.SetAutoPlay(false); } catch { }
        try { Vnavmesh.StopPath(); } catch { }
        try { Lifestream.Abort(); } catch { }
        try { Questionable.Stop(); } catch { }
        try { AutoDuty.Stop(); } catch { }
        try { RotationSolver.RestoreIfOwned(); } catch { }
        try { BossMod.RestoreIfOwned(); } catch { }
        try { DialogCompat.ReleaseAll(); } catch { }
    }

    public void Dispose()
    {
        EmergencyStopAll();
        log.Debug("IpcBridge disposed and external states restored.");
    }
}

public sealed class SirenTriadIpc(IDalamudPluginInterface pi, IPluginLog log)
{
    public bool IsAvailable => IsLoaded() && GetApiVersion() >= 1;
    private bool IsLoaded() => pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == "SirenTriad");

    public int GetApiVersion() => TryFunc<int>("SirenTriad.ApiVersion", 0);
    public bool IsInMatch() => IsLoaded() && TryFunc<bool>("SirenTriad.IsInMatch", false);
    public bool IsAutoPlay() => IsLoaded() && TryFunc<bool>("SirenTriad.IsAutoPlay", false);
    public bool NeedsAck() => IsLoaded() && TryFunc<bool>("SirenTriad.NeedsAck", false);
    public string GetStatus() => IsLoaded() ? TryFunc("SirenTriad.GetStatus", "") : "SirenTriad 未加载";
    public string GetServiceUrl() => IsLoaded() ? TryFunc("SirenTriad.GetServiceUrl", "http://127.0.0.1:5000") : "http://127.0.0.1:5000";

    public void SetAutoPlay(bool enabled)
    {
        if (!IsLoaded()) return;
        try { pi.GetIpcSubscriber<bool, object?>("SirenTriad.SetAutoPlay").InvokeAction(enabled); }
        catch (Exception ex) { log.Verbose(ex, "SirenTriad.SetAutoPlay failed"); }
    }

    public void Reset()
    {
        if (!IsLoaded()) return;
        try { pi.GetIpcSubscriber<object?>("SirenTriad.Reset").InvokeAction(); }
        catch (Exception ex) { log.Verbose(ex, "SirenTriad.Reset failed"); }
    }

    private T TryFunc<T>(string name, T fallback)
    {
        try { return pi.GetIpcSubscriber<T>(name).InvokeFunc(); }
        catch { return fallback; }
    }
}

public sealed class VnavmeshIpc(IDalamudPluginInterface pi, IPluginLog log)
{
    public bool IsAvailable => pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == "vnavmesh");

    public bool IsNavReady() => IsAvailable && TryFunc("vnavmesh.Nav.IsReady", false);
    public float GetBuildProgress() => IsAvailable ? TryFunc("vnavmesh.Nav.BuildProgress", -1f) : -1f;
    public bool IsPathRunning() => IsAvailable && TryFunc("vnavmesh.Path.IsRunning", false);
    public bool IsPathfindInProgress() => IsAvailable && (TryFunc("vnavmesh.SimpleMove.PathfindInProgress", false) || TryFunc("vnavmesh.Nav.PathfindInProgress", false));
    public bool IsMoving() => IsPathRunning() || IsPathfindInProgress();

    public void EnsureMeshLoading()
    {
        if (!IsAvailable || IsNavReady()) return;
        var p = GetBuildProgress();
        if (p is >= 0f and < 1f) return;
        try { pi.GetIpcSubscriber<bool>("vnavmesh.Nav.Reload").InvokeFunc(); } catch { }
    }

    public Vector3? PointOnFloor(Vector3 pos, bool allowUnlandable = false, float halfExtentXz = 3f)
    {
        if (!IsAvailable || !IsNavReady()) return null;
        try { return pi.GetIpcSubscriber<Vector3, bool, float, Vector3?>("vnavmesh.Query.Mesh.PointOnFloor").InvokeFunc(pos, allowUnlandable, halfExtentXz); }
        catch { return null; }
    }

    public Vector3? NearestPoint(Vector3 pos, float halfExtentXz = 3f, float halfExtentY = 2f)
    {
        if (!IsAvailable || !IsNavReady()) return null;
        try { return pi.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPoint").InvokeFunc(pos, halfExtentXz, halfExtentY); }
        catch { return null; }
    }

    public Vector3 ResolveSafeDestination(Vector3 rawPos, bool allowUnlandable = false, float halfExtentXz = 3.5f)
    {
        if (!IsAvailable || !IsNavReady()) return rawPos;
        var nearest = NearestPoint(rawPos, halfExtentXz, 2.0f);
        var floor = PointOnFloor(rawPos, allowUnlandable, halfExtentXz);
        return SirenAtlas.Core.NavPointGuard.ChooseSafeDestination(rawPos, nearest, floor);
    }

    /// <summary>
    /// Returns true if the target point appears to be indoors or beneath a canopy/tent roof.
    /// </summary>
    public bool IsPointUnderRoofOrCanopy(Vector3 npcPos)
    {
        if (!IsAvailable || !IsNavReady()) return false;
        var atNpc = PointOnFloor(new Vector3(npcPos.X, npcPos.Y + 0.8f, npcPos.Z), allowUnlandable: false, halfExtentXz: 1.5f);
        var fromSky = PointOnFloor(new Vector3(npcPos.X, npcPos.Y + 12.0f, npcPos.Z), allowUnlandable: false, halfExtentXz: 1.5f);
        return SirenAtlas.Core.NavPointGuard.IsCoveredByRoofOrCanopy(npcPos, atNpc, fromSky);
    }

    /// <summary>
    /// Scans radial rings around an indoor/canopy NPC to find an open-sky, landable ground point
    /// at the same floor elevation (never on a roof, never down a cliff).
    /// Supports blacklisting compass sectors (0..7) if a previous side's entrance was blocked by a wall/fence.
    /// </summary>
    public Vector3? FindOpenSkyLandingPoint(
        Vector3 npcPos,
        Vector3 playerPos,
        HashSet<int>? blockedSectors,
        out int chosenSector)
    {
        chosenSector = -1;
        if (!IsAvailable || !IsNavReady()) return null;

        ReadOnlySpan<float> radii = [10f, 16f, 24f];
        Vector3? best = null;
        var bestScore = float.MaxValue;
        var bestSector = -1;

        for (var sector = 0; sector < 8; sector++)
        {
            if (blockedSectors != null && blockedSectors.Contains(sector))
                continue;

            var angle = sector * (MathF.PI * 0.25f);
            var dirX = MathF.Cos(angle);
            var dirZ = MathF.Sin(angle);

            foreach (var r in radii)
            {
                var probe = new Vector3(npcPos.X + dirX * r, npcPos.Y + 1.5f, npcPos.Z + dirZ * r);
                var ground = PointOnFloor(probe, allowUnlandable: false, halfExtentXz: 2.0f);
                if (ground is not { } g) continue;

                var sky = PointOnFloor(new Vector3(g.X, g.Y + 14.0f, g.Z), allowUnlandable: false, halfExtentXz: 1.5f);
                if (!SirenAtlas.Core.NavPointGuard.IsValidOpenSkyLandingPoint(npcPos, g, sky))
                    continue;

                // Prefer landing spots close to the NPC and biased toward the player's approach side.
                // When rotating away from blocked wall sectors, penalize 45-deg neighbors so we jump
                // cleanly to a perpendicular or opposite wall of the building to find the real doorway.
                var distToNpc = Vector3.Distance(g, npcPos);
                var distToPlayer = Vector3.Distance(g, playerPos);
                var blockedPenalty = 0f;
                if (blockedSectors is { Count: > 0 })
                {
                    var minStep = blockedSectors.Min(b => SirenAtlas.Core.NavPointGuard.SectorAngularDistance(sector, b));
                    if (minStep <= 1) blockedPenalty = 24f;
                }
                var score = distToNpc * 1.4f + distToPlayer * 0.25f + blockedPenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = g;
                    bestSector = sector;
                }
                break; // found closest valid open-sky ground point along this sector ray
            }
        }

        chosenSector = bestSector;
        return best;
    }

    public bool PathfindAndMoveCloseTo(Vector3 dest, bool fly, float range)
    {
        if (!IsAvailable || !IsNavReady() || IsPathfindInProgress()) return false;
        try { return pi.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo").InvokeFunc(dest, fly, range); }
        catch (Exception ex) { log.Verbose(ex, "vnavmesh.PathfindAndMoveCloseTo failed"); return false; }
    }

    public bool PathfindAndMoveTo(Vector3 dest, bool fly)
    {
        if (!IsAvailable || !IsNavReady() || IsPathfindInProgress()) return false;
        try { return pi.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo").InvokeFunc(dest, fly); }
        catch (Exception ex) { log.Verbose(ex, "vnavmesh.PathfindAndMoveTo failed"); return false; }
    }

    public void StopPath()
    {
        if (!IsAvailable) return;
        try { pi.GetIpcSubscriber<object?>("vnavmesh.Path.Stop").InvokeAction(); } catch { }
    }

    private T TryFunc<T>(string name, T fallback)
    {
        try { return pi.GetIpcSubscriber<T>(name).InvokeFunc(); }
        catch { return fallback; }
    }
}

public sealed class LifestreamIpc(IDalamudPluginInterface pi, IPluginLog log)
{
    public bool IsAvailable => pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == "Lifestream");

    public bool IsBusy() => IsAvailable && TryFunc("Lifestream.IsBusy", false);

    public bool Teleport(uint aetheryteId, byte subIndex = 0)
    {
        if (!IsAvailable || aetheryteId == 0) return false;
        try { return pi.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport").InvokeFunc(aetheryteId, subIndex); }
        catch (Exception ex) { log.Verbose(ex, "Lifestream.Teleport failed"); return false; }
    }

    public bool ExecuteCommand(string command)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(command) || IsBusy()) return false;
        try
        {
            pi.GetIpcSubscriber<string, object?>("Lifestream.ExecuteCommand").InvokeAction(command.Trim());
            return true;
        }
        catch (Exception ex) { log.Verbose(ex, "Lifestream.ExecuteCommand failed"); return false; }
    }

    public void Abort()
    {
        if (!IsAvailable) return;
        try { pi.GetIpcSubscriber<object?>("Lifestream.Abort").InvokeAction(); } catch { }
    }

    private T TryFunc<T>(string name, T fallback)
    {
        try { return pi.GetIpcSubscriber<T>(name).InvokeFunc(); }
        catch { return fallback; }
    }
}

public sealed class QuestionableIpc(IDalamudPluginInterface pi, IPluginLog log)
{
    private readonly HashSet<uint> unsupportedCache = [];
    private bool? hasQuestPathChannel;
    private bool? hasWaitingChannel;
    private bool? hasStopReasonChannel;
    private bool? lockedReasonIsTuple;

    public bool IsAvailable => pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == "Questionable");
    public bool IsRunning() => IsAvailable && TryFunc("Questionable.IsRunning", false);

    public string? GetCurrentQuestId() =>
        IsAvailable ? TryFunc<string?>("Questionable.GetCurrentQuestId", null) : null;

    public bool IsCurrentQuest(uint luminaQuestRowId)
    {
        if (luminaQuestRowId == 0) return false;
        var cur = GetCurrentQuestId();
        return !string.IsNullOrEmpty(cur) && string.Equals(cur.Trim(), FormatQuestId(luminaQuestRowId), StringComparison.Ordinal);
    }

    public bool IsWaitingOnPlayer()
    {
        if (!IsAvailable || hasWaitingChannel == false) return false;
        try
        {
            var res = pi.GetIpcSubscriber<bool>("Questionable.IsWaitingOnPlayer").InvokeFunc();
            hasWaitingChannel = true;
            return res;
        }
        catch
        {
            hasWaitingChannel = false;
            return false;
        }
    }

    public string GetStopReason()
    {
        if (!IsAvailable || hasStopReasonChannel == false) return "";
        try
        {
            var res = pi.GetIpcSubscriber<string?>("Questionable.GetStopReason").InvokeFunc() ?? "";
            hasStopReasonChannel = true;
            return res;
        }
        catch
        {
            hasStopReasonChannel = false;
            return "";
        }
    }

    public bool IsQuestUnobtainable(uint luminaQuestRowId)
    {
        if (!IsAvailable || luminaQuestRowId == 0) return false;
        return TryBool("Questionable.IsQuestUnobtainable", FormatQuestId(luminaQuestRowId));
    }

    /// <summary>
    /// Queries Questionable.IsQuestLockedReason.
    /// In Questionable 15.x+, the IPC signature is Func&lt;string, (bool IsLocked, string Reason)&gt;,
    /// and returning (true, "") means Questionable has NO quest path registered for that quest ID.
    /// </summary>
    public (bool IsLocked, string Reason) GetQuestLockedStatus(uint luminaQuestRowId)
    {
        if (!IsAvailable || luminaQuestRowId == 0) return (true, "");
        var id = FormatQuestId(luminaQuestRowId);

        if (lockedReasonIsTuple != false)
        {
            try
            {
                var res = pi.GetIpcSubscriber<string, (bool, string)>("Questionable.IsQuestLockedReason").InvokeFunc(id);
                lockedReasonIsTuple = true;
                return (res.Item1, res.Item2 ?? "");
            }
            catch
            {
                lockedReasonIsTuple = false;
            }
        }

        try
        {
            var reason = pi.GetIpcSubscriber<string, string?>("Questionable.IsQuestLockedReason").InvokeFunc(id) ?? "";
            return (TryBool("Questionable.IsQuestLocked", id), reason);
        }
        catch
        {
            return (TryBool("Questionable.IsQuestLocked", id), "");
        }
    }

    public bool HasQuestPath(uint luminaQuestRowId)
    {
        if (!IsAvailable || luminaQuestRowId == 0 || unsupportedCache.Contains(luminaQuestRowId)) return false;
        var id = FormatQuestId(luminaQuestRowId);

        if (hasQuestPathChannel != false)
        {
            try
            {
                var res = pi.GetIpcSubscriber<string, bool>("Questionable.HasQuestPath").InvokeFunc(id);
                hasQuestPathChannel = true;
                return res;
            }
            catch
            {
                hasQuestPathChannel = false;
            }
        }

        // Questionable 15.x: IsQuestLockedReason returns (true, "") exclusively when _questRegistry.TryGetQuest fails
        // (no path registered), whereas any real lock adds at least one non-empty reason string.
        var (isLocked, reason) = GetQuestLockedStatus(luminaQuestRowId);
        if (lockedReasonIsTuple == true)
            return !(isLocked && string.IsNullOrEmpty(reason));

        var ready = TryBool("Questionable.IsReadyToAcceptQuest", id);
        return !(isLocked && ready);
    }

    public bool IsQuestReadyAndSupported(uint luminaQuestRowId)
    {
        if (!IsAvailable || luminaQuestRowId == 0 || unsupportedCache.Contains(luminaQuestRowId)) return false;
        var id = FormatQuestId(luminaQuestRowId);
        if (TryBool("Questionable.IsQuestUnobtainable", id)) return false;
        if (!HasQuestPath(luminaQuestRowId)) return false;
        var accepted = TryBool("Questionable.IsQuestAccepted", id);
        var ready = TryBool("Questionable.IsReadyToAcceptQuest", id);
        return accepted || ready;
    }

    public string GetLockedReason(uint luminaQuestRowId) => GetQuestLockedStatus(luminaQuestRowId).Reason;

    public bool StartQuest(uint luminaQuestRowId)
    {
        if (!IsAvailable || luminaQuestRowId == 0) return false;
        var id = FormatQuestId(luminaQuestRowId);
        try
        {
            if (pi.GetIpcSubscriber<string, bool>("Questionable.StartSingleQuest").InvokeFunc(id))
                return true;
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "Questionable.StartSingleQuest failed for {QuestId}", luminaQuestRowId);
        }

        try
        {
            if (pi.GetIpcSubscriber<string, bool>("Questionable.StartQuest").InvokeFunc(id))
                return true;
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "Questionable.StartQuest failed for {QuestId}", luminaQuestRowId);
        }

        unsupportedCache.Add(luminaQuestRowId);
        return false;
    }

    public bool StartSingleQuest(uint luminaQuestRowId) => StartQuest(luminaQuestRowId);

    public void Stop()
    {
        if (!IsAvailable) return;
        try { pi.GetIpcSubscriber<object?>("Questionable.Stop").InvokeAction(); } catch { }
    }

    public void ClearUnsupportedCache()
    {
        unsupportedCache.Clear();
        hasQuestPathChannel = null;
        hasWaitingChannel = null;
        hasStopReasonChannel = null;
        lockedReasonIsTuple = null;
    }

    private static string FormatQuestId(uint rowId) => ((ushort)(rowId & 0xFFFF)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private bool TryBool(string channel, string arg)
    {
        try { return pi.GetIpcSubscriber<string, bool>(channel).InvokeFunc(arg); }
        catch { return false; }
    }

    private T TryFunc<T>(string channel, T fallback)
    {
        try { return pi.GetIpcSubscriber<T>(channel).InvokeFunc(); }
        catch { return fallback; }
    }
}

public sealed class AutoDutyIpc(IDalamudPluginInterface pi, IPluginLog log)
{
    public bool IsAvailable => pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == "AutoDuty");

    public bool ContentHasPath(uint territoryTypeId)
    {
        if (!IsAvailable || territoryTypeId == 0) return false;
        try { return pi.GetIpcSubscriber<uint, bool>("AutoDuty.ContentHasPath").InvokeFunc(territoryTypeId); }
        catch { return false; }
    }

    public bool IsLooping() => IsAvailable && TryFunc("AutoDuty.IsLooping", false);
    public bool IsStopped() => !IsAvailable || TryFunc("AutoDuty.IsStopped", true);

    public string? GetConfig(string name)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(name)) return null;
        try { return pi.GetIpcSubscriber<string, string?>("AutoDuty.GetConfig").InvokeFunc(name); }
        catch { return null; }
    }

    public bool SetConfig(string name, string value)
    {
        if (!IsAvailable) return false;
        try
        {
            // AutoDuty V2 (0.0.0.403+) registers IPCProvider.SetConfig(string, object).
            pi.GetIpcSubscriber<string, object, object?>("AutoDuty.SetConfig").InvokeAction(name, value);
            return true;
        }
        catch
        {
            try
            {
                pi.GetIpcSubscriber<string, string, object?>("AutoDuty.SetConfig").InvokeAction(name, value);
                return true;
            }
            catch (Exception ex)
            {
                log.Warning(ex, "AutoDuty.SetConfig({Name}={Value}) failed", name, value);
                return false;
            }
        }
    }

    public (bool Ok, string VerifiedDetail) ApplyDutyMode(string dutyModeEnum, bool unsynced)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(dutyModeEnum))
            return (false, "AutoDuty 未就绪或模式无效");

        var unsyncText = unsynced ? "True" : "False";
        var isV2 = !string.IsNullOrEmpty(GetConfig("Meta.DutyModeEnum"));
        var modeKey = isV2 ? "Meta.DutyModeEnum" : "DutyModeEnum";
        var unsyncKey = isV2 ? "Meta.Unsynced" : "Unsynced";
        var autoExitKey = isV2 ? "DutyConfig.AutoExitDuty" : "AutoExitDuty";

        var okMode = SetConfig(modeKey, dutyModeEnum);
        var okUnsync = SetConfig(unsyncKey, unsyncText);
        SetConfig(autoExitKey, "True");
        var readMode = GetConfig(modeKey) ?? dutyModeEnum;
        var readUnsync = GetConfig(unsyncKey) ?? unsyncText;
        return (okMode && okUnsync, $"{modeKey}={readMode}, {unsyncKey}={readUnsync}");
    }

    public bool Run(uint territoryTypeId, int loops = 1, bool bareMode = false)
    {
        if (!IsAvailable || territoryTypeId == 0) return false;
        try
        {
            pi.GetIpcSubscriber<uint, int, bool, object?>("AutoDuty.Run").InvokeAction(territoryTypeId, loops, bareMode);
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "AutoDuty.Run({Territory}, {Loops}) failed", territoryTypeId, loops);
            return false;
        }
    }

    public void Stop()
    {
        if (!IsAvailable) return;
        try { pi.GetIpcSubscriber<object?>("AutoDuty.Stop").InvokeAction(); } catch { }
    }

    private T TryFunc<T>(string channel, T fallback)
    {
        try { return pi.GetIpcSubscriber<T>(channel).InvokeFunc(); }
        catch { return fallback; }
    }
}

public sealed class RotationSolverIpc(IDalamudPluginInterface pi, ICommandManager commands, IPluginLog log)
{
    private bool engagedByUs;

    public bool IsAvailable => pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == "RotationSolver");
    public bool IsActive() => IsAvailable && TryFunc("RotationSolverReborn.AutorotationActive", false);

    public bool EngageAuto()
    {
        if (!IsAvailable) return false;
        try
        {
            // Use RSR's native command handler to avoid cross-assembly enum type mismatch on StateCommandType.
            if (commands.ProcessCommand("/rotation Auto"))
            {
                engagedByUs = true;
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "RotationSolver /rotation Auto failed");
            return false;
        }
    }

    public void RestoreIfOwned()
    {
        if (!engagedByUs) return;
        engagedByUs = false;
        if (!IsAvailable) return;
        try { commands.ProcessCommand("/rotation Off"); }
        catch { }
    }

    private T TryFunc<T>(string channel, T fallback)
    {
        try { return pi.GetIpcSubscriber<T>(channel).InvokeFunc(); }
        catch { return fallback; }
    }
}

public sealed class BossModIpc(IDalamudPluginInterface pi, IPluginLog log)
{
    private string? savedPreset;
    private bool engagedByUs;

    public bool IsAvailable => pi.InstalledPlugins.Any(p => p.IsLoaded && (p.InternalName == "BossMod" || p.InternalName == "BossModReborn"));

    public string? GetActivePreset()
    {
        if (!IsAvailable) return null;
        try { return pi.GetIpcSubscriber<string?>("BossMod.Presets.GetActive").InvokeFunc(); }
        catch { return null; }
    }

    public bool EngagePreset(string presetName)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(presetName)) return false;
        if (engagedByUs) return true;
        try
        {
            savedPreset = GetActivePreset();
            var ok = pi.GetIpcSubscriber<string, bool>("BossMod.Presets.SetActive").InvokeFunc(presetName);
            if (ok) engagedByUs = true;
            return ok;
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "BossMod.Presets.SetActive({Preset}) failed", presetName);
            return false;
        }
    }

    public void RestoreIfOwned()
    {
        if (!engagedByUs) return;
        engagedByUs = false;
        if (!IsAvailable) { savedPreset = null; return; }
        try
        {
            if (!string.IsNullOrEmpty(savedPreset))
                pi.GetIpcSubscriber<string, bool>("BossMod.Presets.SetActive").InvokeFunc(savedPreset);
            else
                pi.GetIpcSubscriber<bool>("BossMod.Presets.ClearActive").InvokeFunc();
        }
        catch { }
        savedPreset = null;
    }
}

public sealed class DialogCompatIpc(IDalamudPluginInterface pi, IPluginLog log)
{
    private const string RequesterName = "SirenAtlas";
    private const string YesAlreadyStopKey = "YesAlready.StopRequests";
    private const string TextAdvanceStopKey = "TextAdvance.StopRequests";

    public bool IsYesAlreadyPaused { get; private set; }
    public bool IsTextAdvanceOwned { get; private set; }
    public bool IsTextAdvanceLoaded => pi.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName == "TextAdvance");

    public void SetYesAlreadyPaused(bool pause)
    {
        if (pause == IsYesAlreadyPaused) return;
        try
        {
            if (pi.TryGetData<HashSet<string>>(YesAlreadyStopKey, out var requests) && requests != null)
            {
                if (pause) requests.Add(RequesterName);
                else requests.Remove(RequesterName);
                IsYesAlreadyPaused = pause;
            }
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "YesAlready stop lock toggle failed");
        }
    }

    public void SetTextAdvanceExternal(bool enable)
    {
        // Questionable configures TextAdvance directly when executing quests.
        // Here we make sure SirenAtlas never holds a TextAdvance.StopRequests lock during questing.
        try
        {
            if (pi.TryGetData<HashSet<string>>(TextAdvanceStopKey, out var stopReqs) && stopReqs != null)
                stopReqs.Remove(RequesterName);
        }
        catch
        {
        }
        IsTextAdvanceOwned = enable && IsTextAdvanceLoaded;
    }

    public void ReleaseAll()
    {
        SetYesAlreadyPaused(false);
        SetTextAdvanceExternal(false);
    }
}
