using System.Numerics;

namespace SirenAtlas.Core;

public static class NavPointGuard
{
    public const float MaxDownwardSnapY = 1.8f;
    public const float MaxUpwardSnapY = 3.0f;
    public const float MaxHorizontalDriftXz = 2.5f;

    public static bool IsTrustedSnap(Vector3 rawPos, Vector3 snappedPos)
    {
        var dy = snappedPos.Y - rawPos.Y;
        if (dy < -MaxDownwardSnapY || dy > MaxUpwardSnapY)
            return false;

        var dxz = Vector2.Distance(new Vector2(rawPos.X, rawPos.Z), new Vector2(snappedPos.X, snappedPos.Z));
        return dxz <= MaxHorizontalDriftXz;
    }

    public static Vector3 ChooseSafeDestination(Vector3 rawPos, Vector3? nearestPoint, Vector3? pointOnFloor)
    {
        if (nearestPoint is { } np && IsTrustedSnap(rawPos, np))
            return np;
        if (pointOnFloor is { } pf && IsTrustedSnap(rawPos, pf))
            return pf;
        return rawPos;
    }

    public static bool ShouldSwitchToGroundApproach(
        bool isMounted,
        bool isInFlight,
        bool isDiving,
        float dist3d,
        float deltaY,
        int attemptCount)
    {
        // FFXIV rejects dismount while airborne or diving; never interrupt flight midair.
        if (!isMounted || isInFlight || isDiving) return false;
        if (dist3d <= 12f && MathF.Abs(deltaY) <= 2.5f) return true;
        if (dist3d <= 18f && attemptCount >= 2 && MathF.Abs(deltaY) <= 4.0f) return true;
        return false;
    }

    public static Vector3 GetRetryDestination(Vector3 baseDest, int attemptIndex)
    {
        if (attemptIndex <= 1) return baseDest;
        // Deterministic radial offsets around the NPC when direct coordinates sit inside a desk/pillar/railing.
        var ring = attemptIndex <= 5 ? 2.2f : 3.6f;
        var angle = ((attemptIndex - 2) % 4) * (MathF.PI * 0.5f);
        return new Vector3(
            baseDest.X + MathF.Cos(angle) * ring,
            baseDest.Y,
            baseDest.Z + MathF.Sin(angle) * ring);
    }

    /// <summary>
    /// Detects whether an NPC is indoors or underneath a canopy/tent/roof by comparing a floor probe at
    /// NPC elevation against a probe dropped from 12m overhead.
    /// </summary>
    public static bool IsCoveredByRoofOrCanopy(Vector3 npcPos, Vector3? openFloorAtNpc, Vector3? openFloorFromSky)
    {
        // Floor directly at the NPC is marked unlandable (covered by roof/interior).
        if (openFloorAtNpc is null)
            return true;

        // Probing near the NPC snapped onto a roof/canopy >= 1.8m higher than the NPC.
        if (openFloorAtNpc.Value.Y > npcPos.Y + 1.8f)
            return true;

        // Probing near the NPC shifted > 2.2m horizontally to escape an overhang.
        var horizAtNpc = Vector2.Distance(
            new Vector2(openFloorAtNpc.Value.X, openFloorAtNpc.Value.Z),
            new Vector2(npcPos.X, npcPos.Z));
        if (horizAtNpc > 2.2f)
            return true;

        // Dropping from +12m overhead hits a roof/canopy higher than the NPC's floor.
        if (openFloorFromSky is { } sky && sky.Y > npcPos.Y + 1.8f)
            return true;

        return false;
    }

    /// <summary>
    /// Validates a candidate outdoor landing point outside a building or canopy:
    /// must be on the same ground elevation as the NPC (never on a roof or down a cliff)
    /// and must have clear open sky directly above it.
    /// </summary>
    public static bool IsValidOpenSkyLandingPoint(Vector3 npcPos, Vector3? groundSample, Vector3? skySample)
    {
        if (groundSample is not { } g) return false;
        if (MathF.Abs(g.Y - npcPos.Y) > 2.8f) return false;
        if (skySample is not { } s) return false;
        if (MathF.Abs(s.Y - g.Y) > 1.2f) return false;
        return true;
    }

    /// <summary>
    /// Detects wall-bumping / oscillation where the player slides back and forth along a wall
    /// (triggering > 1m local jitter) without making net displacement over a 10-second window.
    /// </summary>
    public static bool IsWallBumpOscillating(Vector3 currentPos, Vector3 windowAnchorPos, TimeSpan windowElapsed) =>
        windowElapsed >= TimeSpan.FromSeconds(10) && Vector3.Distance(currentPos, windowAnchorPos) < 3.0f;

    /// <summary>
    /// Detects being trapped on top of a tent/canopy roof directly above the NPC.
    /// </summary>
    public static bool IsTrappedOnCanopyRoof(bool isInFlight, bool isDiving, float dist3d, float deltaY) =>
        !isInFlight && !isDiving && dist3d <= 18f && deltaY > 2.0f;

    /// <summary>
    /// Maps the horizontal direction from origin to pos into one of 8 compass sectors (0..7, 45 deg each),
    /// matching FindOpenSkyLandingPoint's sector angles.
    /// </summary>
    public static int GetCompassSector(Vector3 origin, Vector3 pos)
    {
        var angle = MathF.Atan2(pos.Z - origin.Z, pos.X - origin.X);
        if (angle < 0) angle += MathF.Tau;
        return ((int)MathF.Round(angle / (MathF.PI * 0.25f))) % 8;
    }

    /// <summary>
    /// Minimal circular step distance between two compass sectors (0..4).
    /// </summary>
    public static int SectorAngularDistance(int a, int b)
    {
        var diff = Math.Abs(((a % 8) + 8) % 8 - ((b % 8) + 8) % 8);
        return Math.Min(diff, 8 - diff);
    }
}
