using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SirenAtlas.Core;

public sealed record DeckRecommendResult(ushort[] CardIds, double Score, string[] Reasons);

public sealed class DeckRecommendClient : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly Dictionary<string, DeckRecommendResult> cache = new(StringComparer.Ordinal);

    private static readonly HashSet<string> TacticalRules = new(StringComparer.Ordinal)
    {
        "同数", "加算", "逆转", "王牌杀手", "同类强化", "同类弱化", "秩序", "混乱",
    };

    public static bool HasAdditionalTacticalRules(IEnumerable<string> fixedRules, IEnumerable<string> liveRules)
    {
        var fixedSet = fixedRules.Where(TacticalRules.Contains).ToHashSet(StringComparer.Ordinal);
        return liveRules.Any(r => TacticalRules.Contains(r) && !fixedSet.Contains(r));
    }

    public static string BuildCacheKey(uint npcTriadId, int ownedCount, IEnumerable<string> rules) =>
        $"{npcTriadId}|{ownedCount}|{string.Join(',', rules.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().Order())}";

    public bool TryGetCached(string key, out DeckRecommendResult result) => cache.TryGetValue(key, out result!);
    public void ClearCache() => cache.Clear();

    public async Task<DeckRecommendResult> RecommendAsync(
        string serviceBaseUrl,
        int[] ownedCardIds,
        int[] npcCardIds,
        string[] rules,
        string cacheKey,
        CancellationToken ct)
    {
        if (cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var url = serviceBaseUrl.TrimEnd('/') + "/api/recommend";
        var payload = new
        {
            ownedIds = ownedCardIds,
            npcIds = npcCardIds,
            rules,
            topN = 1,
        };

        using var response = await http.PostAsJsonAsync(url, payload, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"TTC Siren /api/recommend HTTP {(int)response.StatusCode}: {body}");

        var parsed = JsonSerializer.Deserialize<RecommendResponseDto>(body)
            ?? throw new InvalidOperationException("TTC Siren /api/recommend 返回空响应");

        var best = parsed.Best ?? parsed.Results?.FirstOrDefault()
            ?? throw new InvalidOperationException("TTC Siren 未返回有效推荐卡组");

        if (best.Deck is not { Count: 5 })
            throw new InvalidOperationException($"推荐卡组数量异常：{best.Deck?.Count ?? 0}");

        var ids = best.Deck.Select(c => (ushort)c.Id).ToArray();
        if (ids.Any(id => id == 0))
            throw new InvalidOperationException("推荐卡组包含无效卡牌 ID 0");

        var result = new DeckRecommendResult(ids, best.FinalScore, best.Reasons?.ToArray() ?? []);
        cache[cacheKey] = result;
        return result;
    }

    public void Dispose() => http.Dispose();

    private sealed class RecommendResponseDto
    {
        [JsonPropertyName("best")] public DeckResultDto? Best { get; set; }
        [JsonPropertyName("results")] public List<DeckResultDto>? Results { get; set; }
    }

    private sealed class DeckResultDto
    {
        [JsonPropertyName("deck")] public List<CardDto>? Deck { get; set; }
        [JsonPropertyName("final_score")] public double FinalScore { get; set; }
        [JsonPropertyName("reasons")] public List<string>? Reasons { get; set; }
    }

    private sealed class CardDto
    {
        [JsonPropertyName("id")] public int Id { get; set; }
    }
}
