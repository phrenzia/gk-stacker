# GK Stacker (Graveyard Keeper mod)

A BepInEx 5 plugin with inventory quality-of-life changes:

- **Stacking**: items that normally take one slot each (gravestones, fences, sculptures, body parts, organs, and so on) stack up to 99.
  Tools, weapons, armour and anything that holds contents (bags, crates, whole bodies, souls, zombie workers) are left alone.
- **Big carried items don't stack**: logs, stone, marble and anything else you carry overhead stay single, because the game moves them one at a time.
- **Graves don't wear**: gravestones, fences and sculptures never lose durability, including ones already on graves.
- **Destroy all**: right-click an item in your inventory and pick **Destroy all (N)** to remove every one of that item, bags included, after one confirmation. Tools are left out, so good ones don't go with the broken ones.
- **Stuck loot**: loot that locks on to you but never goes in your bag is picked up after a moment. Loot you have no room for stays put instead of being pushed around, with an "Inventory full" note.
- **Bags count everywhere**: fishing offers bait and lures from your bags. Picking one particular soul or lure takes that one, and cancelling a craft gives back everything it took from a bag.

Organs keep their quality when you cut them out of a body. Placeholder brains, hearts and intestines dropped by earlier versions (they could not be picked up) are swapped for real ones.

Items already sitting in separate slots are merged into stacks when you open your inventory.
If you remove the mod later, stacks of normally unstackable items stay as they are in your save.

## Settings

`BepInEx\config\gkstacker.stack.cfg`

| Setting | Default | |
|---|---|---|
| Stacking.Enabled | true | Turn stacking on or off |
| Stacking.StackSize | 99 | Stack size for items that didn't stack before (2 to 999) |
| Graves.NoWear | true | Grave parts never wear down (needed for them to stack) |
| Pickup.FixStuckLoot | true | Finish pickups that got stuck, and say when there is no room |
| Bags.UseEverywhere | true | Use bait from bags, and take and give back bagged items correctly |
| DestroyAll.Enabled | true | Show "Destroy all" in the right-click menu |
| DestroyAll.Confirm | true | Ask before destroying |

## Install

1. Install [BepInEx 5](https://github.com/BepInEx/BepInEx/releases) (x64) into the Graveyard Keeper folder and run the game once.
2. Build with `dotnet build -c Release` (set `GameDir` if your game isn't in the default Steam folder). The build copies `GKStacker.dll` into `BepInEx\plugins\GKStacker`.
