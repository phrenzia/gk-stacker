using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace GKStacker
{
    /// <summary>
    /// Places where the game forgets about bags:
    /// 1) fishing only offered bait from the main slots;
    /// 2) taking one particular item (a soul, a used lure) out of a bag took another of the same kind if there was one in the main slots;
    /// 3) cancelling a craft gave back the wrong amount when it had used up a whole stack from a bag.
    /// </summary>
    [HarmonyPatch]
    static class Bags
    {
        static readonly AccessTools.FieldRef<FishingGUI, List<Item>> Baits = AccessTools.FieldRefAccess<FishingGUI, List<Item>>("_avaliable_baits");

        /// <summary>The bait list, with what's in your bags after what's in the main slots.</summary>
        [HarmonyPatch(typeof(FishingGUI), "RecalcAvaliableBaits"), HarmonyPostfix]
        static void BaitFromBags(FishingGUI __instance)
        {
            if (!Plugin.CfgBags.Value) return;
            try
            {
                var baits = Baits(__instance);
                if (baits == null) return;
                int before = baits.Count;
                foreach (var bag in MainGame.me.player.data.inventory.Where(IsBag))
                    foreach (var i in bag.inventory)
                    {
                        if (i == null || i.IsEmpty() || i.definition == null || i.definition.type != ItemDefinition.ItemType.Bait) continue;
                        // plain bait is all the same, so one entry will do; lures wear down, so each has its own
                        if (!i.definition.has_durability && baits.Any(b => b.id == i.id)) continue;
                        baits.Add(i);
                    }
                if (baits.Count > before) Plugin.Log.LogInfo("Fishing: " + (baits.Count - before) + " kinds of bait from bags.");
            }
            catch (Exception e) { Plugin.Log.LogWarning("bait: " + e); }
        }

        static bool IsBag(Item i) => i != null && !i.IsEmpty() && i.is_bag && i.inventory != null;

        /// <summary>One single item that doesn't stack: which one it is matters.</summary>
        static bool Particular(Item item, int count) =>
            Plugin.CfgBags.Value && item != null && !item.IsEmpty() && item.definition != null && item.definition.stack_count == 1 && (count == 0 ? item.value : count) == 1;

        /// <summary>The list this very item sits in: the main slots or one of the bags in them.</summary>
        static List<Item> Holder(Item container, Item item)
        {
            if (container?.inventory == null) return null;
            if (container.inventory.Any(x => ReferenceEquals(x, item))) return container.inventory;
            return container.inventory.Where(IsBag).Select(b => b.inventory).FirstOrDefault(l => l.Any(x => ReferenceEquals(x, item)));
        }

        static bool TakeExact(Item container, Item item)
        {
            var list = Holder(container, item);
            if (list == null) return false;
            list.RemoveAt(list.FindIndex(x => ReferenceEquals(x, item)));
            return true;
        }

        [HarmonyPatch(typeof(Item), nameof(Item.RemoveItem), typeof(Item), typeof(int), typeof(Item)), HarmonyPrefix]
        static bool ExactFromPlayer(Item __instance, Item item, int count, ref bool __result)
        {
            if (!Particular(item, count) || !ReferenceEquals(__instance, MainGame.me?.player?.data)) return true;
            if (!TakeExact(__instance, item)) return true;
            __result = true;
            return false;
        }

        [HarmonyPatch(typeof(MultiInventory), nameof(MultiInventory.RemoveItem), typeof(Item), typeof(int), typeof(MultiInventory.DestinationType)), HarmonyPrefix]
        static bool ExactFromAnywhere(MultiInventory __instance, Item item, int count, MultiInventory.DestinationType destination, ref bool __result)
        {
            if (!Particular(item, count) || __instance.all == null) return true;
            // last first, like the game: an item just put on a table is also in that table's own inventory, which comes first
            for (int i = destination == MultiInventory.DestinationType.OnlyFirst ? Math.Min(0, __instance.all.Count - 1) : __instance.all.Count - 1; i >= 0; i--)
            {
                if (!TakeExact(__instance.all[i]?.data, item)) continue;
                __result = true;
                return false;
            }
            return true;
        }

        /// <summary>The soul container only takes the soul away from you, so one picked out of a chest nearby stayed there as well.</summary>
        [HarmonyPatch(typeof(SoulContainerWidget), "OnItemPicked"), HarmonyPrefix]
        static bool SoulFromChest(Item item, WorldGameObject ____wgo, int ____ordinal_number)
        {
            try
            {
                if (!Particular(item, 0) || ____wgo == null || Holder(MainGame.me.player.data, item) != null) return true;
                var from = GlobalCraftControlGUI.is_global_control_active ? ____wgo : MainGame.me.player;
                var held = from.GetMultiInventory(new List<WorldGameObject> { ____wgo }).all
                    .Where(i => i?.data != null && !ReferenceEquals(i.data, ____wgo.data)).FirstOrDefault(i => Holder(i.data, item) != null);
                if (held == null) return true;
                if (____wgo.data.AddItemByIndex(item, ____ordinal_number)) TakeExact(held.data, item);
                GUIElements.me.soul_container_gui.Redraw(____wgo);
                return false;
            }
            catch (Exception e) { Plugin.Log.LogWarning("soul: " + e); return true; }
        }

        /// <summary>When a whole stack came out of a bag, the game noted down the wrong amount as used, and gave that back on cancelling.</summary>
        [HarmonyPatch(typeof(Item), nameof(Item.RemoveItemNoCheck)), HarmonyPrefix]
        static void BeforeTaking(List<Item> out_really_removed_items, out int __state) { __state = out_really_removed_items?.Count ?? 0; }

        [HarmonyPatch(typeof(Item), nameof(Item.RemoveItemNoCheck)), HarmonyPostfix]
        static void NoteRealAmount(Item item, string multiquality_id, List<Item> out_really_removed_items, int __result, int __state)
        {
            var list = out_really_removed_items;
            if (!Plugin.CfgBags.Value || list == null || __result <= 0) return;
            if (string.IsNullOrEmpty(multiquality_id) && item.multiquality_items.Count > 0 && item.definition == null) return; // each quality was noted on its own
            int noted = 0;
            for (int i = __state; i < list.Count; i++) noted += list[i].value;
            if (noted == __result) return;
            list.RemoveRange(__state, list.Count - __state);
            list.Add(new Item(string.IsNullOrEmpty(multiquality_id) ? item.id : multiquality_id, __result));
        }
    }
}
