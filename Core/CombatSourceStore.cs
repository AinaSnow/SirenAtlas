using System.Text.Json;

namespace SirenAtlas.Core;

public sealed class CombatSourceStore
{
    public CombatCardSourcesFile Data { get; }
    public Dictionary<int, CombatCardEntryDto> ByCardId { get; }

    private CombatSourceStore(CombatCardSourcesFile data)
    {
        Data = data;
        ByCardId = data.Entries.ToDictionary(e => e.CardId);
    }

    public static CombatSourceStore LoadFromFile(string path)
    {
        if (!File.Exists(path))
            return new CombatSourceStore(new CombatCardSourcesFile());
        var json = File.ReadAllText(path);
        var parsed = JsonSerializer.Deserialize<CombatCardSourcesFile>(json) ?? new CombatCardSourcesFile();
        return new CombatSourceStore(parsed);
    }

    public static CombatAutomationTier ParseTier(string raw) => raw switch
    {
        "AutoDutyCandidate" => CombatAutomationTier.AutoDutyCandidate,
        "FateAuto" => CombatAutomationTier.FateAuto,
        "ExplorationZone" => CombatAutomationTier.ExplorationZone,
        _ => CombatAutomationTier.Manual,
    };
}
