using System;
using System.Collections.Generic;
using System.Linq;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

public sealed record Sale(long Price, int Quantity, bool Hq, DateTimeOffset Time);

public sealed record Listing(long Price, int Quantity, bool Hq, string RetainerName);

public sealed record MarketData(
    uint ItemId,
    DateTimeOffset? LastUpload,
    IReadOnlyList<Listing> Listings,
    IReadOnlyList<Sale> Sales,
    bool SalesTruncated,
    DateTimeOffset FetchedAt);

[Serializable]
public sealed class PricingOptions
{
    /// <summary>How many days of sales to look at.</summary>
    public int HistoryDays = 14;

    /// <summary>A sale this many days old counts half as much as one from right now.</summary>
    public float HalfLifeDays = 4;

    /// <summary>Gil to go below the listing you are competing with.</summary>
    public int Undercut = 1;

    /// <summary>Never suggest less than this percentage of the typical sale price.</summary>
    public int MinPercent = 75;

    /// <summary>Never suggest more than this percentage of the typical sale price.</summary>
    public int MaxPercent = 120;

    /// <summary>If cheaper stock needs longer than this to sell out, advise waiting.</summary>
    public int MaxWaitDays = 3;
}

public enum Advice { NoData, Sell, Wait, Vendor }

public enum Confidence { None, Low, Medium, High }

public sealed record Suggestion(
    Advice Advice,
    Confidence Confidence,
    long Price,
    long Typical,
    long Lowest,
    int SaleCount,
    double UnitsPerDay,
    double? DaysToSell,
    string Reason);

/// <summary>Groups of items to withdraw from retainers.</summary>
[Flags]
public enum Category
{
    None = 0,
    SellToNpc = 1,
    Sell = 2,
    Hold = 4,
    NoPrice = 8,
    NotMarketable = 16,
}

/// <summary>The advice shown in the item list, as groups that can be ticked for selling to an NPC.</summary>
[Flags]
public enum AdviceGroup
{
    None = 0,
    SellToNpc = 1,
    SellFewSales = 2,
    Sell = 4,
    Hold = 8,
    NoData = 16,
}

public static class AdviceGroups
{
    /// <summary>Returns None while prices haven't been checked, so unchecked items are never included.</summary>
    public static AdviceGroup Of(Suggestion? s) => s switch
    {
        null => AdviceGroup.None,
        { Advice: Advice.Vendor } => AdviceGroup.SellToNpc,
        { Advice: Advice.Wait } => AdviceGroup.Hold,
        { Advice: Advice.Sell, Confidence: >= Confidence.Medium } => AdviceGroup.Sell,
        { Advice: Advice.Sell } => AdviceGroup.SellFewSales,
        _ => AdviceGroup.NoData,
    };

    /// <summary>True if the market would likely pay much more, so the item deserves a look first.</summary>
    public static bool LooksTooGood(long npcTotal, long marketTotal)
        => marketTotal - npcTotal >= 10_000 && marketTotal > npcTotal * 2;
}

public static class Categories
{
    public static Category Of(Suggestion? suggestion) => suggestion?.Advice switch
    {
        Advice.Vendor => Category.SellToNpc,
        Advice.Sell => Category.Sell,
        Advice.Wait => Category.Hold,
        _ => Category.NoPrice,
    };
}

public static class Pricing
{
    /// <summary>Highest usual seller tax. Some cities charge less.</summary>
    public const double SellerTax = 0.05;

    public static long AfterTax(long amount) => (long)Math.Floor(amount * (1 - SellerTax));

    /// <summary>Good enough to list without a closer look: steady sales and market data from the last two days.</summary>
    public static bool IsReliable(Suggestion s, MarketData market, DateTimeOffset now)
        => s.Advice == Advice.Sell && s.Confidence >= Confidence.Medium
            && market.LastUpload is { } upload && now - upload <= TimeSpan.FromDays(2);

    /// <summary>
    /// The price to move a listing to, or null to leave it. Raising needs a gap of more than 5%, so
    /// small differences don't cause constant changes.
    /// </summary>
    public static long? NewPrice(long myPrice, Suggestion s, bool allowRaise)
    {
        if (s.Advice != Advice.Sell || myPrice <= 0 || s.Price <= 0)
            return null;
        if (s.Price < myPrice)
            return s.Price;
        return allowRaise && myPrice < s.Price * 0.95 ? s.Price : null;
    }

    /// <summary>
    /// True if someone is cheaper than your listing and lowering it makes sense. Stays false when
    /// the cheaper stock isn't worth chasing.
    /// </summary>
    public static bool IsUndercut(long myPrice, Suggestion s)
        => s.Advice == Advice.Sell && s.Lowest > 0 && s.Lowest < myPrice && s.Price < myPrice;

    /// <param name="vendorPrice">What an NPC pays per unit, or 0 if it can't be sold to one.</param>
    public static Suggestion Suggest(
        MarketData market, bool hq, int quantity, long vendorPrice,
        IReadOnlySet<string> myRetainers, PricingOptions options, DateTimeOffset now)
    {
        var sales = market.Sales
            .Where(s => s.Hq == hq && s.Price > 0 && s.Quantity > 0 && now - s.Time <= TimeSpan.FromDays(options.HistoryDays))
            .ToList();

        // A cheaper HQ listing also competes with an NQ item, but not the other way round.
        var rivals = market.Listings
            .Where(l => l.Price > 0 && (l.Hq == hq || !hq) && !myRetainers.Contains(l.RetainerName))
            .OrderBy(l => l.Price)
            .ToList();

        var lowest = rivals.Count > 0 ? rivals[0].Price : 0;
        var confidence = Rate(sales.Count, market.LastUpload, now);

        if (sales.Count == 0)
        {
            if (lowest == 0)
                return new(vendorPrice > 0 ? Advice.Vendor : Advice.NoData, Confidence.None, 0, 0, 0, 0, 0, null,
                    vendorPrice > 0
                        ? $"No recent sales or listings. An NPC pays {vendorPrice:N0} each."
                        : "No recent sales or listings to judge from.");

            var guess = Math.Max(1, lowest - options.Undercut);
            return Finish(guess, 0, null, 0, Confidence.Low, Advice.Sell,
                $"No sales in {options.HistoryDays} days, so this only follows the lowest listing.");
        }

        var typical = WeightedMedian(sales, options.HalfLifeDays, now);
        var perDay = UnitsPerDay(market, sales, options.HistoryDays, now);
        var floor = Math.Max(1, (long)Math.Ceiling(typical * options.MinPercent / 100.0));
        var ceiling = Math.Max(floor, (long)Math.Floor(typical * options.MaxPercent / 100.0));

        var cheapUnits = rivals.Where(l => l.Price < floor).Sum(l => (long)l.Quantity);
        var rival = rivals.FirstOrDefault(l => l.Price >= floor);

        var price = rival is null ? ceiling : Math.Clamp(rival.Price - options.Undercut, floor, ceiling);

        string reason;
        if (rival is null)
            reason = cheapUnits == 0
                ? $"No competition, so priced at {options.MaxPercent}% of the typical sale."
                : $"Nothing listed near the typical sale, so priced at {options.MaxPercent}% of it.";
        else if (rival.Price - options.Undercut > ceiling)
            reason = $"Competing listings are far above what buyers pay, so capped at {options.MaxPercent}% of the typical sale.";
        else
            reason = $"Just under the {rival.Price:N0} listing, which is in line with recent sales.";

        var advice = Advice.Sell;
        if (cheapUnits > 0)
        {
            var clearDays = cheapUnits / perDay;
            if (clearDays > options.MaxWaitDays)
            {
                advice = Advice.Wait;
                reason = $"{cheapUnits:N0} units are listed below {floor:N0}, about {clearDays:0.#} days of sales. Hold if you can; {price:N0} is the price once they clear.";
            }
            else
            {
                reason += $" Ignored {cheapUnits:N0} cheaper units that should sell out in about {clearDays:0.#} days.";
            }
        }

        var ahead = rivals.Where(l => l.Price <= price).Sum(l => (long)l.Quantity);
        return Finish(price, typical, (ahead + Math.Max(1, quantity)) / perDay, perDay, confidence, advice, reason);

        Suggestion Finish(long p, long typ, double? days, double rate, Confidence conf, Advice adv, string why)
        {
            if (vendorPrice > 0 && AfterTax(p) <= vendorPrice)
            {
                adv = Advice.Vendor;
                why = $"An NPC pays {vendorPrice:N0} each, at least as much as {p:N0} after tax.";
            }

            return new(adv, conf, p, typ, lowest, sales.Count, rate, days, why);
        }
    }

    /// <summary>
    /// Median sale price where recent and larger sales count for more. A median means a few
    /// absurd sales (gil transfers, misclicks) don't move the result.
    /// </summary>
    public static long WeightedMedian(IEnumerable<Sale> sales, double halfLifeDays, DateTimeOffset now)
    {
        var weighted = sales
            .Select(s => (s.Price, Weight: Math.Sqrt(s.Quantity)
                * Math.Pow(0.5, Math.Max(0, (now - s.Time).TotalDays) / Math.Max(0.1, halfLifeDays))))
            .OrderBy(x => x.Price)
            .ToList();

        var half = weighted.Sum(x => x.Weight) / 2;
        double running = 0;
        foreach (var (price, weight) in weighted)
        {
            running += weight;
            if (running >= half)
                return price;
        }

        return weighted[^1].Price;
    }

    private static double UnitsPerDay(MarketData market, List<Sale> sales, int historyDays, DateTimeOffset now)
    {
        double span = historyDays;

        // Very busy items fill the request before reaching back the full period.
        if (market.SalesTruncated)
            span = Math.Min(span, (now - market.Sales.Min(s => s.Time)).TotalDays);

        return sales.Sum(s => (double)s.Quantity) / Math.Max(span, 0.25);
    }

    private static Confidence Rate(int saleCount, DateTimeOffset? lastUpload, DateTimeOffset now)
    {
        var level = saleCount >= 10 ? 3 : saleCount >= 4 ? 2 : saleCount >= 1 ? 1 : 0;
        if (level > 1 && (lastUpload is null || now - lastUpload > TimeSpan.FromDays(2)))
            level--;
        return (Confidence)level;
    }
}
