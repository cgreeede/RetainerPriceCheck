# Retainer Price Check

A read-only Dalamud plugin (API 15). It lists what you can sell from your bags and retainers, looks it up on
Universalis for your home world, and suggests a price. It never moves items or sets prices.

## Install

1. In game, type `/xlsettings` and open **Experimental**.
2. Under **Custom Plugin Repositories**, paste this link, press **+**, then save:

       https://raw.githubusercontent.com/cgreeede/RetainerPriceCheck/main/repo.json

3. Type `/xlplugins`, search for **Retainer Price Check**, and install it.

## Use

1. At a summoning bell, open each retainer's inventory (**Entrust or withdraw items**) for a couple of seconds.
   Open their sell list too if you want to check what they already have listed.
2. Type `/rprice`. Click a row to copy its price. Hover over it for the reasoning, recent sales and listings.

The game only loads a retainer's items while that retainer is open, so the plugin remembers the last visit.

## How the price is chosen

1. **Typical sale:** the median sale over the last 14 days, HQ and NQ separately. Newer and larger sales count
   for more, and a few absurd sales don't move it.
2. **Competition:** it undercuts the cheapest listing that is at least 75% of the typical sale, by 1 gil.
   Your own scanned retainers are ignored.
3. **Limits:** never below 75% or above 120% of the typical sale.
4. **Advice:** "Hold for now" if cheaper stock would take over 3 days to sell. "Sell to NPC" if an NPC pays as much
   as you'd get after 5% tax.

All of these can be changed under Settings.

## Build it yourself

Needs the .NET 10 SDK and XIVLauncher with Dalamud installed and run at least once.

    cd RetainerPriceCheck
    dotnet build -c Release

After a major game patch, change the SDK version on the first line of `RetainerPriceCheck.csproj` and rebuild.

## Release an update

1. Raise `<Version>` in the csproj and build.
2. Replace `plugins/RetainerPriceCheck.zip` with the new DLL and its JSON manifest.
3. Set the same version in `AssemblyVersion` in `repo.json`, and push.
