using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace GKStacker
{
    /// <summary>
    /// 1) Items that normally take one slot each (gravestones, body parts, ...) stack.
    /// 2) Right-clicking an item in the inventory adds "Destroy all (N)", which removes every one of that item at once.
    /// </summary>
    [BepInPlugin("gkstacker.stack", "GK Stacker", "0.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        public static ManualLogSource Log;
        public static ConfigEntry<int> CfgStack;
        public static ConfigEntry<bool> CfgStacking, CfgDestroyAll, CfgConfirm, CfgNoWear;

        bool _applied, _invWasOpen;
        float _nextMerge;
        public static readonly HashSet<string> Patched = new HashSet<string>();

        void Awake()
        {
            Log = Logger;
            CfgStacking = Config.Bind("Stacking", "Enabled", true, "Let items that normally take one slot each stack.");
            CfgStack = Config.Bind("Stacking", "StackSize", 99, new ConfigDescription("Stack size for items that didn't stack before.", new AcceptableValueRange<int>(2, 999)));
            CfgNoWear = Config.Bind("Graves", "NoWear", true, "Gravestones, fences and sculptures never wear down (and so they can stack).");
            CfgDestroyAll = Config.Bind("DestroyAll", "Enabled", true, "Add \"Destroy all\" to the inventory's right-click menu.");
            CfgConfirm = Config.Bind("DestroyAll", "Confirm", true, "Ask before destroying everything.");
            new Harmony("gkstacker.stack").PatchAll();
            Log.LogInfo("GK Stacker 0.1.0 loaded.");
        }

        void Update()
        {
            if (!CfgStacking.Value) return;
            var gb = GameBalance.me;
            if (!_applied && gb != null && gb.items_data != null && gb.items_data.Count > 0)
            {
                _applied = true;
                foreach (var d in gb.items_data)
                    if (Stackable(d)) { d.stack_count = CfgStack.Value; Patched.Add(d.id); }
                Log.LogInfo("GK Stacker: " + Patched.Count + " items now stack to " + CfgStack.Value + ".");
            }

            // items picked up before the mod (or before a stack existed) sit in separate slots: merge them when the inventory opens
            // merge the moment any window opens (the inventory lives in the character window), and every few seconds while playing
            bool open = !BaseGUI.all_guis_closed;
            bool due = Time.unscaledTime >= _nextMerge;
            if (_applied && MainGame.game_started && MainGame.me?.player != null && ((open && !_invWasOpen) || (!open && due)))
            {
                _nextMerge = Time.unscaledTime + 2f;
                try
                {
                    int freed = Merge(MainGame.me.player.data);
                    if (freed > 0)
                    {
                        Log.LogInfo("GK Stacker: merged " + freed + " slots.");
                        foreach (var gui in Resources.FindObjectsOfTypeAll<InventoryGUI>())
                            if (gui != null && gui.is_shown) AccessTools.Method(typeof(InventoryGUI), "Redraw")?.Invoke(gui, null);
                    }
                }
                catch (Exception e) { Log.LogWarning("merge: " + e.Message); }
            }
            _invWasOpen = open;
        }

        /// <summary>Only items with no per-item state: tools, weapons and armour keep their own durability,
        /// and bags, crates, whole bodies, souls and zombie workers keep their contents.</summary>
        static bool Stackable(ItemDefinition d)
        {
            if (d == null || d.stack_count != 1 || d.not_used || string.IsNullOrEmpty(d.id)) return false;
            int t = (int)d.type;
            if (IsGrave(d)) return CfgNoWear.Value;   // grave parts stack once they no longer wear down
            if (d.has_durability || d.is_bag || d.is_crate) return false;
            if (t < 0 || t >= 10000) return false;
            if (t >= 1 && t <= 13) return false;               // tools, weapons, torch, hand, armour
            if (t == 20 || t == 60 || t == 61) return false;    // sermons, rats, rat buffs
            if (t == 200 || t == 280 || t == 300) return false; // whole bodies, souls, zombie workers
            return true;
        }
        public static bool IsGrave(ItemDefinition d) { int t = (int)d.type; return t >= 101 && t <= 103; }

        /// <summary>Folds separate slots of the same item into full stacks, in the inventory and in bags. Returns slots freed.</summary>
        static int Merge(Item container)
        {
            if (container?.inventory == null) return 0;
            int freed = 0;
            foreach (var bag in container.inventory.Where(i => i != null && i.is_bag).ToList()) freed += Merge(bag);
            if (CfgNoWear.Value)
                foreach (var i in container.inventory)
                    if (i?.definition != null && IsGrave(i.definition) && i.durability < 1f) i.durability = 1f; // worn pieces in the bag are as good as new
            var groups = container.inventory
                .Where(i => i != null && !i.IsEmpty() && Patched.Contains(i.id) && (i.inventory == null || i.inventory.Count == 0))
                .GroupBy(i => i.id).Where(g => g.Count() > 1).ToList();
            foreach (var g in groups)
            {
                int cap = Math.Max(1, g.First().definition.stack_count);
                var slots = g.ToList();
                int total = slots.Sum(i => i.value);
                foreach (var s in slots)
                {
                    int take = Math.Min(cap, total);
                    s.value = take;
                    total -= take;
                }
                freed += container.inventory.RemoveAll(x => x != null && x.value <= 0 && slots.Any(s => ReferenceEquals(s, x)));
            }
            return freed;
        }
    }

    /// <summary>Grave parts never wear down: skip the game's wear tick for them and keep them at full.
    /// This also restores graves that were already placed, the next time the game ticks them.</summary>
    [HarmonyPatch(typeof(Item), nameof(Item.UpdateDurability))]
    static class GraveNoWear
    {
        static bool Prefix(Item __instance)
        {
            var d = __instance?.definition;
            if (!Plugin.CfgNoWear.Value || d == null || !Plugin.IsGrave(d)) return true;
            if (__instance.durability < 1f) __instance.durability = 1f;
            return false;
        }
    }
    /// <summary>Adds "Destroy all (N)" to the inventory's right-click menu.</summary>
    [HarmonyPatch]
    static class DestroyAll
    {
        public const string Marker = "gkstacker:";

        [HarmonyPatch(typeof(ContextMenuBubbleGUI), nameof(ContextMenuBubbleGUI.Show), typeof(BubbleWidgetDataOptions), typeof(Vector2), typeof(GJCommons.VoidDelegate)), HarmonyPrefix]
        static void AddOption(BubbleWidgetDataOptions options_data)
        {
            try
            {
                if (!Plugin.CfgDestroyAll.Value || options_data == null) return;
                if (!options_data.options.Any(o => o.name == "destroy")) return; // only the inventory's item menu has "destroy"
                var inv = GUIElements.me?.inventory;
                var item = inv?.selected_item;
                if (item == null || item.IsEmpty() || item.definition == null || item.definition.player_cant_throw_out) return;
                var data = MainGame.me.player.data;
                int total = data.GetTotalCount(item.id, true);
                if (total <= 0) return;
                string id = item.id, name = item.definition.GetItemName();
                int at = options_data.options.FindIndex(o => o.name == "destroy") + 1;
                options_data.options.Insert(at, new BubbleWidgetDataOptions.OptionData(Marker + "Destroy all (" + total + ")", () => Ask(id, name)));
            }
            catch (Exception e) { Plugin.Log.LogWarning("Destroy all menu: " + e.Message); }
        }

        static void Ask(string id, string name)
        {
            int total = MainGame.me.player.data.GetTotalCount(id, true);
            if (total <= 0) return;
            if (!Plugin.CfgConfirm.Value) { Destroy(id); return; }
            GUIElements.me.dialog.OpenYesNo("Destroy all " + total + " " + name + "?\nThis can't be undone.", () => Destroy(id));
        }

        static void Destroy(string id)
        {
            try
            {
                var data = MainGame.me.player.data;
                int total = data.GetTotalCount(id, true);
                if (total > 0) data.RemoveItem(id, total);
                // items that don't stack sit in separate slots: sweep up anything left
                for (int guard = 0; guard < 500 && data.GetTotalCount(id, true) > 0; guard++)
                    if (!data.RemoveItem(id, 1)) break;
                var inv = GUIElements.me.inventory;
                AccessTools.Method(typeof(InventoryGUI), "Redraw")?.Invoke(inv, null);
                Plugin.Log.LogInfo("Destroyed all " + id + " (" + total + ").");
            }
            catch (Exception e) { Plugin.Log.LogWarning("Destroy all: " + e.Message); }
        }

        /// <summary>Our option's label is plain text, not a translation key.</summary>
        [HarmonyPatch(typeof(BubbleWidgetOptionsItem), nameof(BubbleWidgetOptionsItem.Draw)), HarmonyPostfix]
        static void Label(BubbleWidgetOptionsItem __instance, string name)
        {
            if (name == null || !name.StartsWith(Marker)) return;
            var label = Traverse.Create(__instance).Field("label").GetValue<UILabel>();
            if (label != null) label.text = name.Substring(Marker.Length);
        }
    }
}
