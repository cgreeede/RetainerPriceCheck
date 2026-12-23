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

    /// <summary>Which advice to include on the "Sell to NPC" tab.</summary>
    public AdviceGroup NpcGroups = AdviceGroup.SellToNpc;

    public bool NpcFromRetainers = true;
    public bool NpcFromBags;

    /// <summary>Smallest total (price times quantity) worth having on the market.</summary>
    public int MinListingTotal = 1000;

    /// <summary>When updating prices, take listings worth less than the minimum off the market.</summary>
    public bool RemoveSmallListings = true;

    /// <summary>When updating prices, take listings marked "Sell to NPC" off and sell them to an NPC.</summary>
    public bool VendorListed = true;

    /// <summary>At a summoning bell, do that by itself for listings marked "Sell to NPC".</summary>
    public bool AutoVendorListed;

    /// <summary>When updating prices, also raise ones that are too low.</summary>
    public bool RaisePrices;

    /// <summary>Retainers to empty when condensing.</summary>
    public HashSet<ulong> Emptying = [];

    /// <summary>Last known retainer contents, by character and then retainer id.</summary>
    public Dictionary<ulong, Dictionary<ulong, RetainerSnapshot>> Retainers = [];

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}

[Serializable]
public sealed class RetainerSnapshot
{
    public string Name = "";
    public DateTime ScannedUtc;
    public const int Capacity = 175;

    public List<StoredItem> Items = [];

    /// <summary>Item slots in use, including items that can't be sold. -1 until scanned by a version that counts them.</summary>
    public int UsedSlots = -1;

    public uint Gil;

    /// <summary>Pieces of gear the retainer is wearing.</summary>
    public int Wearing;

    /// <summary>Null until the retainer's sell list has been opened.</summary>
    public List<StoredItem>? Listed;
}

/// <param name="Price">Your asking price per unit; 0 for items that aren't listed.</param>
public sealed record StoredItem(uint ItemId, bool Hq, int Quantity, long Price = 0);
