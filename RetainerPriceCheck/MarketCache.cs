using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RetainerPriceCheck;

/// <summary>Fetches market data in the background and remembers it for a while.</summary>
public sealed class MarketCache(Configuration config) : IDisposable
{
    private readonly UniversalisClient client = new();
    private readonly CancellationTokenSource stop = new();
    private ConcurrentDictionary<uint, MarketData> data = new();
    private uint world;
    private DateTime retryAfter;
    private int busy;

    public bool Busy => busy != 0;
    public int Done { get; private set; }
    public int Total { get; private set; }
    public string? Error { get; private set; }

    public MarketData? Get(uint itemId) => data.GetValueOrDefault(itemId);

    public void Dispose()
    {
        stop.Cancel();
        client.Dispose();
    }

    /// <summary>Starts a fetch for anything missing or out of date. Does nothing if one is running.</summary>
    public void Refresh(uint worldId, IEnumerable<uint> itemIds, bool force)
    {
        if (worldId == 0 || Busy || (!force && DateTime.UtcNow < retryAfter))
            return;

        if (world != worldId)
        {
            world = worldId;
            data = new();
        }

        var oldest = DateTimeOffset.UtcNow.AddMinutes(-config.CacheMinutes);
        var wanted = itemIds.Distinct().Where(id => force || Get(id) is not { } m || m.FetchedAt < oldest).ToList();
        if (wanted.Count == 0)
            return;

        busy = 1;
        Done = 0;
        Total = wanted.Count;
        Error = null;

        // Captured so a world change can't mix two worlds' prices.
        var target = data;
        var days = config.Pricing.HistoryDays;
        Task.Run(() => RunAsync(worldId, wanted, days, target));
    }

    private async Task RunAsync(uint worldId, List<uint> ids, int days, ConcurrentDictionary<uint, MarketData> target)
    {
        try
        {
            foreach (var batch in ids.Chunk(UniversalisClient.BatchSize))
            {
                foreach (var item in await client.FetchAsync(worldId, batch, days, stop.Token).ConfigureAwait(false))
                    target[item.ItemId] = item;
                Done += batch.Length;
                await Task.Delay(200, stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            // The plugin is unloading.
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Universalis lookup failed");
            Error = "Couldn't reach Universalis. Trying again in a few minutes.";
            retryAfter = DateTime.UtcNow.AddMinutes(3);
        }
        finally
        {
            Interlocked.Exchange(ref busy, 0);
        }
    }
}
