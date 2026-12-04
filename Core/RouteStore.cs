using System.Text.Json;

namespace SirenAtlas.Core;

public sealed class RouteStore
{
    public SpecialRoutesFile Data { get; }
    private readonly Dictionary<uint, MultiAreaRouteDef> byArrivalTerritory = [];
    private readonly Dictionary<string, MultiAreaRouteDef> byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> manualTerritories = [];

    private RouteStore(SpecialRoutesFile data)
    {
        Data = data;
        foreach (var manual in data.ManualOnlyTerritories)
            manualTerritories[manual.TerritoryTypeId] = manual.Label;
        foreach (var route in data.MultiAreaRoutes)
        {
            if (!string.IsNullOrWhiteSpace(route.Id))
                byId[route.Id] = route;
            foreach (var tid in route.ArrivalTerritoryIds)
                byArrivalTerritory[tid] = route;
        }
    }

    public static RouteStore LoadFromFile(string path)
    {
        if (!File.Exists(path))
            return new RouteStore(new SpecialRoutesFile());
        var json = File.ReadAllText(path);
        var parsed = JsonSerializer.Deserialize<SpecialRoutesFile>(json) ?? new SpecialRoutesFile();
        return new RouteStore(parsed);
    }

    public bool IsBattlehall(uint territoryId) => territoryId != 0 && territoryId == Data.BattlehallTerritoryId;
    public bool IsManualZone(uint territoryId, out string label) => manualTerritories.TryGetValue(territoryId, out label!);
    public MultiAreaRouteDef? FindRouteForTerritory(uint territoryId) => byArrivalTerritory.GetValueOrDefault(territoryId);
    public MultiAreaRouteDef? FindRouteById(string? id) => string.IsNullOrWhiteSpace(id) ? null : byId.GetValueOrDefault(id);
}
