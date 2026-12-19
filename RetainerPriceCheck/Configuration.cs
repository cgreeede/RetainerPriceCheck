using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace RetainerPriceCheck;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public PricingOptions Pricing = new();
    public bool IncludeArmoury;
    public int CacheMinutes = 30;

    /// <summary>Keep checking prices while the window is closed.</summary>
    public bool CheckInBackground = true;

    /// <summary>Print a chat message when one of your listings is undercut.</summary>
    public bool NotifyUndercut = true;

    /// <summary>Open the window when the retainer list opens at a summoning bell.</summary>
    public bool OpenAtBell = true;

    /// <summary>Visit every retainer as soon as the retainer list opens.</summary>
    public bool ScanAtBell;

    /// <summary>What "Withdraw" takes from retainers.</summary>
    public Category Withdraw = Category.SellToNpc;

    /// <summary>Bag slots to leave empty when withdrawing.</summary>
    public int KeepFreeSlots;

    /// <summary>List from your bags, or from each retainer's own inventory.</summary>
    public bool ListFromBags = true;

    /// <summary>Largest stack to put in one listing.</summary>
    public int MaxListingQuantity = 99;

    /// <summary>Last known retainer contents, by character and then retainer id.</summary>
    public Dictionary<ulong, Dictionary<ulong, RetainerSnapshot>> Retainers = [];

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}

[Serializable]
public sealed class RetainerSnapshot
{
    public string Name = "";
    public DateTime ScannedUtc;
    public List<StoredItem> Items = [];

    /// <summary>Null until the retainer's sell list has been opened.</summary>
    public List<StoredItem>? Listed;
}

/// <param name="Price">Your asking price per unit; 0 for items that aren't listed.</param>
public sealed record StoredItem(uint ItemId, bool Hq, int Quantity, long Price = 0);
