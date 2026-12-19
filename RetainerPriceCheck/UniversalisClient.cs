using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace RetainerPriceCheck;

public sealed class UniversalisClient : IDisposable
{
    public const int BatchSize = 50;
    public const int MaxSales = 100;
    private const int MaxListings = 40;

    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public UniversalisClient()
        => http.DefaultRequestHeaders.UserAgent.ParseAdd("RetainerPriceCheck/1.0");

    public void Dispose() => http.Dispose();

    /// <summary>Fetches up to <see cref="BatchSize"/> items in one request.</summary>
    public async Task<List<MarketData>> FetchAsync(uint worldId, IReadOnlyList<uint> itemIds, int historyDays, CancellationToken token)
    {
        var url = $"https://universalis.app/api/v2/{worldId}/{string.Join(',', itemIds)}"
            + $"?listings={MaxListings}&entries={MaxSales}&entriesWithin={historyDays * 86400}";

        for (var attempt = 1; ; attempt++)
        {
            using var response = await http.GetAsync(url, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                return Parse(json, itemIds, DateTimeOffset.UtcNow);
            }

            // A single unknown item is a 404; in a batch it is simply left out.
            if (response.StatusCode == HttpStatusCode.NotFound && itemIds.Count == 1)
                return [Empty(itemIds[0], DateTimeOffset.UtcNow)];

            var retry = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            if (!retry || attempt >= 3)
                throw new HttpRequestException($"Universalis returned {(int)response.StatusCode}.");

            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), token).ConfigureAwait(false);
        }
    }

    public static List<MarketData> Parse(string json, IReadOnlyList<uint> requested, DateTimeOffset now)
    {
        // One item returns the item itself; several return { "items": { "<id>": ... } }.
        IEnumerable<ItemDto> items;
        if (requested.Count == 1)
        {
            var item = JsonSerializer.Deserialize<ItemDto>(json);
            items = item is null ? [] : [item];
        }
        else
        {
            items = JsonSerializer.Deserialize<MultiDto>(json)?.Items?.Values.AsEnumerable() ?? [];
        }

        var found = items.Select(i => Convert(i, now)).ToDictionary(m => m.ItemId);
        return requested.Distinct().Select(id => found.GetValueOrDefault(id) ?? Empty(id, now)).ToList();
    }

    private static MarketData Empty(uint id, DateTimeOffset now) => new(id, null, [], [], false, now);

    private static MarketData Convert(ItemDto item, DateTimeOffset now)
    {
        var listings = item.Listings ?? [];
        var sales = item.RecentHistory ?? [];
        return new MarketData(
            item.ItemId,
            item.LastUploadTime > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(item.LastUploadTime) : null,
            // Mannequin sales bundle whole outfits and don't reflect the normal market.
            listings.Where(l => l.OnMannequin != true)
                .Select(l => new Listing(l.PricePerUnit, l.Quantity, l.Hq, l.RetainerName ?? "")).ToList(),
            sales.Where(s => s.OnMannequin != true)
                .Select(s => new Sale(s.PricePerUnit, s.Quantity, s.Hq, DateTimeOffset.FromUnixTimeSeconds(s.Timestamp))).ToList(),
            sales.Count >= MaxSales,
            now);
    }

    private sealed class MultiDto
    {
        [JsonPropertyName("items")] public Dictionary<string, ItemDto>? Items { get; set; }
    }

    private sealed class ItemDto
    {
        [JsonPropertyName("itemID")] public uint ItemId { get; set; }
        [JsonPropertyName("lastUploadTime")] public long LastUploadTime { get; set; }
        [JsonPropertyName("listings")] public List<EntryDto>? Listings { get; set; }
        [JsonPropertyName("recentHistory")] public List<EntryDto>? RecentHistory { get; set; }
    }

    private sealed class EntryDto
    {
        [JsonPropertyName("pricePerUnit")] public long PricePerUnit { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
        [JsonPropertyName("hq")] public bool Hq { get; set; }
        [JsonPropertyName("onMannequin")] public bool? OnMannequin { get; set; }
        [JsonPropertyName("retainerName")] public string? RetainerName { get; set; }
        [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
    }
}
