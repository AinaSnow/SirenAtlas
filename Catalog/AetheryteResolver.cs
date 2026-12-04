using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace SirenAtlas.Catalog;

public sealed record TravelPlan(
    uint TeleportAetheryteId,
    uint TeleportTerritoryId,
    string TeleportName,
    uint AethernetShardId,
    string AethernetShardName,
    Vector3? AethernetShardPos = null)
{
    public bool HasTeleport => TeleportAetheryteId != 0;
    public bool HasAethernet => AethernetShardId != 0 && !string.IsNullOrWhiteSpace(AethernetShardName);
    public bool IsValid => HasTeleport || HasAethernet;
}

public sealed class AetheryteResolver(IDataManager data, GameStateReader state)
{
    private Dictionary<uint, Vector2>? markerPosByAetheryteId;
    private Dictionary<(uint TerritoryId, uint PlaceNameId), Vector2>? shardPosByTerritoryAndPlace;

    public TravelPlan PlanTravel(uint targetTerritoryId, Vector3 destinationWorld)
    {
        if (targetTerritoryId == 0)
            return new TravelPlan(0, 0, "", 0, "");

        var unlocked = state.GetUnlockedAetheryteIds();
        var sheet = data.GetExcelSheet<Aetheryte>();
        var levelSheet = data.GetExcelSheet<Level>();
        if (sheet == null)
            return new TravelPlan(0, 0, "", 0, "");

        EnsureMarkerIndex();
        var tRow = data.GetExcelSheet<TerritoryType>()?.GetRowOrDefault(targetTerritoryId);
        var canMountInTarget = tRow?.Mount ?? true;

        // 1. Direct unlocked main aetheryte inside the target territory
        var directId = FindClosestMainAetheryteInTerritory(sheet, levelSheet, unlocked, targetTerritoryId, destinationWorld);
        if (directId != 0)
        {
            // In mount-forbidden cities (e.g. Solution Nine, Old Sharlayan, Ul'dah, Limsa, Tuliyollal),
            // check if a same-territory City Aethernet Shard saves >= 60m (or crosses disconnected plazas).
            if (!canMountInTarget && destinationWorld != Vector3.Zero)
            {
                var mainDist = TryGetAetherytePos2d(sheet, levelSheet, directId, out var mainPos)
                    ? Vector2.Distance(mainPos, new Vector2(destinationWorld.X, destinationWorld.Z))
                    : float.MaxValue;

                if (TryFindClosestCityShard(sheet, levelSheet, targetTerritoryId, destinationWorld, out var shardId, out var shardName, out var shardPos, out var shardDist)
                    && shardDist + 60f < mainDist)
                {
                    return new TravelPlan(
                        directId,
                        targetTerritoryId,
                        GetAetheryteName(directId),
                        shardId,
                        shardName,
                        new Vector3(shardPos.X, destinationWorld.Y, shardPos.Y));
                }
            }

            return new TravelPlan(
                directId,
                targetTerritoryId,
                GetAetheryteName(directId),
                0,
                "");
        }

        // 2. City sub-zone or linked zone (e.g. Limsa Upper Decks 128, Old Gridania 133,
        //    Steps of Thal 131, The Pillars 419, Dravanian Hinterlands 399) via Aethernet shard + Hub main aetheryte
        uint bestShardId = 0;
        byte bestGroup = 0;
        string bestShardName = "";
        Vector2 bestShardPos = Vector2.Zero;
        var hasBestShardPos = false;
        var bestDistSq = float.MaxValue;

        foreach (var row in sheet)
        {
            if (row.IsAetheryte || row.AethernetGroup == 0 || row.Territory.RowId != targetTerritoryId)
                continue;

            var shardName = row.AethernetName.ValueNullable?.Name.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(shardName))
                continue;

            var hubId = FindHubAetheryteForGroup(sheet, row.AethernetGroup);
            if (hubId == 0 || (unlocked.Count > 0 && !unlocked.Contains(hubId)))
                continue;

            var hasPos = TryGetShardPos2d(row, levelSheet, out var pos2d);
            var distSq = hasPos
                ? Vector2.DistanceSquared(pos2d, new Vector2(destinationWorld.X, destinationWorld.Z))
                : float.MaxValue - 1f;

            if (bestShardId == 0 || distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestShardId = row.RowId;
                bestGroup = row.AethernetGroup;
                bestShardName = shardName;
                bestShardPos = pos2d;
                hasBestShardPos = hasPos;
            }
        }

        if (bestShardId != 0)
        {
            var hubId = FindHubAetheryteForGroup(sheet, bestGroup);
            var hubTid = GetAetheryteTerritoryId(hubId);
            Vector3? shardPos3 = hasBestShardPos ? new Vector3(bestShardPos.X, destinationWorld.Y, bestShardPos.Y) : null;
            return new TravelPlan(hubId, hubTid, GetAetheryteName(hubId), bestShardId, bestShardName, shardPos3);
        }

        // 3. Fallback: TerritoryType.Aetheryte linked aetheryte
        var linkedId = tRow?.Aetheryte.RowId ?? 0;
        if (linkedId != 0 && (unlocked.Count == 0 || unlocked.Contains(linkedId)))
        {
            var linkedTid = GetAetheryteTerritoryId(linkedId);
            return new TravelPlan(linkedId, linkedTid, GetAetheryteName(linkedId), 0, "");
        }

        return new TravelPlan(0, 0, "", 0, "");
    }

    public TravelPlan? FindCloserCityShardPlan(uint territoryId, Vector3 currentPos, Vector3 destinationWorld, float minSavingsMeters = 60f)
    {
        if (territoryId == 0 || destinationWorld == Vector3.Zero) return null;
        var tRow = data.GetExcelSheet<TerritoryType>()?.GetRowOrDefault(territoryId);
        if (tRow == null || tRow.Value.Mount) return null;

        var sheet = data.GetExcelSheet<Aetheryte>();
        var levelSheet = data.GetExcelSheet<Level>();
        if (sheet == null) return null;

        EnsureMarkerIndex();
        var currentDist = Vector2.Distance(new Vector2(currentPos.X, currentPos.Z), new Vector2(destinationWorld.X, destinationWorld.Z));
        if (TryFindClosestCityShard(sheet, levelSheet, territoryId, destinationWorld, out var shardId, out var shardName, out var shardPos, out var shardDist)
            && shardDist + minSavingsMeters < currentDist)
        {
            return new TravelPlan(0, territoryId, "", shardId, shardName, new Vector3(shardPos.X, destinationWorld.Y, shardPos.Y));
        }

        return null;
    }

    public uint FindClosestUnlockedAetheryte(uint territoryId, Vector3 destinationWorld)
    {
        var plan = PlanTravel(territoryId, destinationWorld);
        return plan.TeleportAetheryteId;
    }

    public bool IsAetheryteUnlocked(uint aetheryteId) =>
        aetheryteId != 0 && state.GetUnlockedAetheryteIds().Contains(aetheryteId);

    public TravelPlan BuildDirectTeleportPlan(uint aetheryteId)
    {
        if (aetheryteId == 0)
            return new TravelPlan(0, 0, "", 0, "");
        var tid = GetAetheryteTerritoryId(aetheryteId);
        return new TravelPlan(aetheryteId, tid, GetAetheryteName(aetheryteId), 0, "");
    }

    public uint GetAetheryteTerritoryId(uint aetheryteId)
    {
        if (aetheryteId == 0) return 0;
        return data.GetExcelSheet<Aetheryte>()?.GetRowOrDefault(aetheryteId)?.Territory.RowId ?? 0;
    }

    public string GetAetheryteName(uint aetheryteId)
    {
        if (aetheryteId == 0) return "";
        var row = data.GetExcelSheet<Aetheryte>()?.GetRowOrDefault(aetheryteId);
        if (row == null) return $"#{aetheryteId}";
        var name = row.Value.IsAetheryte
            ? row.Value.PlaceName.ValueNullable?.Name.ToString()
            : row.Value.AethernetName.ValueNullable?.Name.ToString();
        return string.IsNullOrWhiteSpace(name) ? $"#{aetheryteId}" : name;
    }

    public string GetAethernetShardName(uint shardId)
    {
        if (shardId == 0) return "";
        var row = data.GetExcelSheet<Aetheryte>()?.GetRowOrDefault(shardId);
        var name = row?.AethernetName.ValueNullable?.Name.ToString();
        return string.IsNullOrWhiteSpace(name) ? "" : name.Trim();
    }

    public Vector3? MapCoordsToWorld(uint territoryId, float mapX, float mapY, float fallbackY = 0f)
    {
        var territory = data.GetExcelSheet<TerritoryType>()?.GetRowOrDefault(territoryId);
        var map = territory?.Map.ValueNullable;
        if (map == null || map.Value.SizeFactor == 0) return null;

        var scale = map.Value.SizeFactor / 100f;
        var worldX = ((mapX - 1f) * (scale / 41f) - 0.5f) * 2048f / scale - map.Value.OffsetX;
        var worldZ = ((mapY - 1f) * (scale / 41f) - 0.5f) * 2048f / scale - map.Value.OffsetY;
        return new Vector3(worldX, fallbackY, worldZ);
    }

    private uint FindClosestMainAetheryteInTerritory(
        Lumina.Excel.ExcelSheet<Aetheryte> sheet,
        Lumina.Excel.ExcelSheet<Level>? levelSheet,
        HashSet<uint> unlocked,
        uint territoryId,
        Vector3 destinationWorld)
    {
        uint bestId = 0;
        var bestDistSq = float.MaxValue;
        uint fallback = 0;
        var dest2 = new Vector2(destinationWorld.X, destinationWorld.Z);

        foreach (var row in sheet)
        {
            if (!row.IsAetheryte || row.Territory.RowId != territoryId) continue;
            if (unlocked.Count > 0 && !unlocked.Contains(row.RowId)) continue;
            if (fallback == 0) fallback = row.RowId;

            if (TryGetAetherytePos2d(sheet, levelSheet, row.RowId, out var pos2))
            {
                var distSq = Vector2.DistanceSquared(pos2, dest2);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestId = row.RowId;
                }
            }
        }

        return bestId != 0 ? bestId : fallback;
    }

    private bool TryFindClosestCityShard(
        Lumina.Excel.ExcelSheet<Aetheryte> sheet,
        Lumina.Excel.ExcelSheet<Level>? levelSheet,
        uint territoryId,
        Vector3 destinationWorld,
        out uint bestShardId,
        out string bestShardName,
        out Vector2 bestShardPos,
        out float bestDist)
    {
        bestShardId = 0;
        bestShardName = "";
        bestShardPos = Vector2.Zero;
        bestDist = float.MaxValue;
        var dest2 = new Vector2(destinationWorld.X, destinationWorld.Z);

        foreach (var row in sheet)
        {
            if (row.IsAetheryte || row.AethernetGroup == 0 || row.Territory.RowId != territoryId)
                continue;

            var shardName = row.AethernetName.ValueNullable?.Name.ToString()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(shardName))
                continue;

            if (!TryGetShardPos2d(row, levelSheet, out var pos2))
                continue;

            var dist = Vector2.Distance(pos2, dest2);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestShardId = row.RowId;
                bestShardName = shardName;
                bestShardPos = pos2;
            }
        }

        return bestShardId != 0;
    }

    private bool TryGetAetherytePos2d(
        Lumina.Excel.ExcelSheet<Aetheryte> sheet,
        Lumina.Excel.ExcelSheet<Level>? levelSheet,
        uint aetheryteId,
        out Vector2 pos2)
    {
        if (sheet.GetRowOrDefault(aetheryteId) is { } row && TryGetAetheryteWorldPos(row, levelSheet, out var pos3))
        {
            pos2 = new Vector2(pos3.X, pos3.Z);
            return true;
        }
        if (markerPosByAetheryteId != null && markerPosByAetheryteId.TryGetValue(aetheryteId, out pos2))
            return true;
        pos2 = Vector2.Zero;
        return false;
    }

    private bool TryGetShardPos2d(Aetheryte row, Lumina.Excel.ExcelSheet<Level>? levelSheet, out Vector2 pos2)
    {
        if (TryGetAetheryteWorldPos(row, levelSheet, out var pos3))
        {
            pos2 = new Vector2(pos3.X, pos3.Z);
            return true;
        }
        if (shardPosByTerritoryAndPlace != null
            && row.AethernetName.RowId != 0
            && shardPosByTerritoryAndPlace.TryGetValue((row.Territory.RowId, row.AethernetName.RowId), out pos2))
        {
            return true;
        }
        pos2 = Vector2.Zero;
        return false;
    }

    private void EnsureMarkerIndex()
    {
        if (markerPosByAetheryteId != null) return;

        markerPosByAetheryteId = [];
        shardPosByTerritoryAndPlace = [];

        var mapSheet = data.GetExcelSheet<Map>();
        var markerSheet = data.GetSubrowExcelSheet<MapMarker>();
        if (mapSheet == null || markerSheet == null) return;

        foreach (var map in mapSheet)
        {
            if (map.MapMarkerRange == 0 || map.SizeFactor == 0 || map.TerritoryType.RowId == 0)
                continue;
            if (!markerSheet.TryGetRow(map.MapMarkerRange, out var subrows))
                continue;

            var scale = map.SizeFactor / 100f;
            var tid = map.TerritoryType.RowId;
            foreach (var mk in subrows)
            {
                if (mk.DataType is not (3 or 4) || mk.DataKey.RowId == 0)
                    continue;
                var wx = (mk.X - 1024f) / scale - map.OffsetX;
                var wz = (mk.Y - 1024f) / scale - map.OffsetY;
                var pos2 = new Vector2(wx, wz);

                if (mk.DataType == 3)
                    markerPosByAetheryteId.TryAdd(mk.DataKey.RowId, pos2);
                else if (mk.DataType == 4)
                    shardPosByTerritoryAndPlace.TryAdd((tid, mk.DataKey.RowId), pos2);
            }
        }
    }

    private static uint FindHubAetheryteForGroup(Lumina.Excel.ExcelSheet<Aetheryte> sheet, byte aethernetGroup)
    {
        if (aethernetGroup == 0) return 0;
        foreach (var row in sheet)
        {
            if (row.IsAetheryte && row.AethernetGroup == aethernetGroup)
                return row.RowId;
        }
        return 0;
    }

    private static bool TryGetAetheryteWorldPos(Aetheryte row, Lumina.Excel.ExcelSheet<Level>? levelSheet, out Vector3 pos)
    {
        foreach (var lvRef in row.Level)
        {
            if (lvRef.RowId == 0) continue;
            if (lvRef.ValueNullable is { } lv)
            {
                pos = new Vector3(lv.X, lv.Y, lv.Z);
                return true;
            }
            if (levelSheet?.GetRowOrDefault(lvRef.RowId) is { } lv2)
            {
                pos = new Vector3(lv2.X, lv2.Y, lv2.Z);
                return true;
            }
        }
        pos = Vector3.Zero;
        return false;
    }
}
