# Retainer Price Check

A Dalamud plugin (API 15). It lists what you can sell from your bags and retainers, looks it up on
Universalis for your home world, and suggests a price. At a
summoning bell it can also take items out of your retainers, and list items you pick on the market board. It can
also update the prices of items you already have listed, and sell items you pick to an NPC. It never discards anything.

## Install

1. In game, type `/xlsettings` and open **Experimental**.
2. Under **Custom Plugin Repositories**, paste this link, press **+**, then save:

       https://raw.githubusercontent.com/cgreeede/RetainerPriceCheck/main/repo.json

3. Type `/xlplugins`, search for **Retainer Price Check**, and install it.

## Use

1. Use a summoning bell. When the retainer list opens, press **Scan all retainers** and leave the menus alone until
   it finishes. It opens each retainer's sell list, reads it, and moves on.
2. Type `/rprice` any time. Click a row to copy its price. Hover over it for the reasoning, recent sales and listings.

The game only loads a retainer's items while that retainer is open, so the plugin remembers the last scan.
Opening a retainer's inventory or sell list yourself updates it too.

Don't run the scan while another plugin, such as AutoRetainer, is working through your retainers.

## Withdraw items from retainers

1. Scan your retainers first, so there are prices to sort by.
2. Under **Actions > Withdraw**, tick what you want: sell to NPC, sell on the market, hold, no price found, or items that
   can't go on the market.
3. With the retainer list open at a bell, press **Withdraw from all retainers**.

It takes the most valuable matching stacks first on each retainer, and stops when your bags are full. Items already
listed on the market and crystals are left alone.

## List items for sale

1. Scan your retainers first.
2. Under **Actions > List for sale**, choose whether to list from your bags or from each retainer's own items.
3. Tick the items you want. Only items with steady sales and recent market data are shown unless you turn on
   **Show uncertain prices**.
4. With the retainer list open at a bell, press **List ticked items**, check the total, and confirm.

It lists at exactly the prices shown, most valuable first, up to 20 listings per retainer. When listing from each
retainer's own items and one's sell list fills up, the rest of their ticked items are carried in your bags to
retainers with free slots and listed there. The tab also shows each item's advice, Sell or Hold. Listings worth less than
1,000 gil in total (price times quantity) are skipped; change that under Settings. It reads the price back
before confirming and checks the listing afterwards, and stops at the first mismatch.

## Sell items to an NPC

1. Scan your retainers first.
2. Under **Actions > Sell to NPC**, tick which advice to include, such as **Sell to NPC** and **Sell (few sales)**, and
   whether to sell from your retainers, your bags, or both.
3. Check the list and untick anything you want to keep. Items the market would pay much more for start unticked.
4. With the retainer list open at a bell, press **Sell ticked items to NPC** and confirm.

Once a retainer leaves, what they sold can't be bought back. If the game asks to confirm a particular sale, that item
is skipped.

## Update prices of listed items

1. Scan your retainers so the plugin knows your current listings.
2. **Actions > Update prices** shows each price that should change, old and new. Untick any you want to leave.
   Cuts of more than half start unticked. Raising prices is off unless you turn it on.
3. With the retainer list open at a bell, press **Update ticked prices** and confirm.

Listings worth less than 1,000 gil in total, or that would drop under it, are taken off the market and go back
to that retainer's inventory. Turn that off with **Take listings under 1,000 gil off the market**.

It checks that the right listing opened, reads the new price back before confirming, and checks the result. It stops
at the first mismatch. Items marked "Hold for now" are left alone. Listings marked "Sell to NPC" are taken off the market and that
retainer sells them to an NPC; other stacks of the same item in that retainer's inventory are sold too. Turn that off
with **Sell listings marked "Sell to NPC" to an NPC**.

To have this happen by itself, turn on **At a summoning bell, sell listings marked "Sell to NPC" to an NPC by
itself** under Settings. It runs when the retainer list opens, only on market data from the last two hours, and
reports what it did in chat.

## Empty retainers you might stop paying for

1. Scan your retainers.
2. Under **Actions > Condense**, tick the retainers to empty. The tab shows whether everything fits on the others.
3. With the retainer list open at a bell, press **Move everything over**. It carries items over in your bags, in as
   many trips as needed, and leaves what you were already carrying alone.
4. Take market listings, crystals, gil and worn gear off by hand. The tab lists what is left on each retainer.

Don't sort your bags while it runs. It tells its items from yours by slot. Withdrawn gear that lands in the armoury
chest is carried over too. Items that join a stack you were already carrying stay with you, and it tells you how many.

## Discard worthless items

Under **Actions > Discard**: items in your bags and armoury chest that can't go on the market and that an NPC won't
buy. Nothing starts ticked. Each discard goes through the game's own question, and it stops if that question names a
different item. Discarded items are gone for good.

The game won't discard while you're at a summoning bell, in combat, mounted or in a duty, so step away first.

## Automatic checks

- Prices are checked again every 30 minutes while you play, even with the window closed.
- You get a chat message when one of your listings is undercut and lowering it makes sense.
- The window opens by itself at a summoning bell.
- Optional, off by default: start the retainer scan as soon as you use a bell.

Each of these can be turned off under Settings. Undercut alerts use the sell list from your last visit, so an item
that has since sold can still trigger one.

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
