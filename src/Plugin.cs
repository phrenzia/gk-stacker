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
        public static ConfigEntry<bool> CfgStacking, CfgDestroyAll, CfgConfirm, CfgNoWear, CfgPickup, CfgBags;

        bool _applied, _invWasOpen;
        float _nextMerge;
        public static readonly HashSet<string> Patched = new HashSet<string>();

        void Awake()
        {
            Log = Logger;
            CfgStacking = Config.Bind("Stacking", "Enabled", true, "Let items that normally take one slot each stack.");
            CfgStack = Config.Bind("Stacking", "StackSize", 99, new ConfigDescription("Stack size for items that didn't stack before.", new AcceptableValueRange<int>(2, 999)));
            CfgNoWear = Config.Bind("Graves", "NoWear", true, "Gravestones, fences and sculptures never wear down (and so they can stack).");
            CfgPickup = Config.Bind("Pickup", "FixStuckLoot", true, "Pick up loot that follows you without going in your bag, and say so when there is no room for it.");
            CfgBags = Config.Bind("Bags", "UseEverywhere", true, "Fishing offers bait from your bags too, and items used from bags are taken and given back correctly.");
            CfgDestroyAll = Config.Bind("DestroyAll", "Enabled", true, "Add \"Destroy all\" to the inventory's right-click menu.");
            CfgConfirm = Config.Bind("DestroyAll", "Confirm", true, "Ask before destroying everything.");
            new Harmony("gkstacker.stack").PatchAll();
            Log.LogInfo("GK Stacker 0.1.0 loaded.");
        }

        void Update()
        {
            RepairBrokenDrops();
            RepairGraves();
            if (!CfgStacking.Value) return;
            var gb = GameBalance.me;
            if (!_applied && gb != null && gb.items_data != null && gb.items_data.Count > 0)
            {
                _applied = true;
                foreach (var d in gb.items_data)
                    if (Stackable(d)) { d.stack_count = CfgStack.Value; Patched.Add(d.id); }
                Log.LogInfo("GK Stacker: " + Patched.Count + " items now stack to " + CfgStack.Value + ".");
            }
            RepairStockpiles();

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
            if (d.is_big) return false; // logs, stone, marble: carried overhead one at a time, the game hands over the whole entry
            int t = (int)d.type;
            if (IsGrave(d)) return CfgNoWear.Value;   // grave parts stack once they no longer wear down
            if (d.has_durability || d.is_bag || d.is_crate) return false;
            if (t < 0 || t >= 10000) return false;
            if (t >= 1 && t <= 13) return false;               // tools, weapons, torch, hand, armour
            if (t == 20 || t == 60 || t == 61) return false;    // sermons, rats, rat buffs
            if (t == 200 || t == 271 || t == 280 || t == 300) return false; // whole bodies, souls (in a body or out), zombie workers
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

        // ---------------- stockpiles ----------------

        bool _bigDone;

        /// <summary>Earlier versions let logs and stone stack, so taking one from a stockpile handed over the whole stack and putting
        /// it back multiplied it. Split those stacks into single pieces again, up to what the stockpile can hold.</summary>
        void RepairStockpiles()
        {
            if (!MainGame.game_started || MainGame.me?.player == null) { _bigDone = false; return; }
            if (_bigDone || !_applied) return;
            _bigDone = true;
            try
            {
                var held = MainGame.me.player_char?.GetOverheadItem();
                if (held != null && IsBig(held) && held.value > 1) { Log.LogInfo("Carried " + held.id + " held " + held.value + ", now 1."); held.value = 1; }

                foreach (var w in WorldMap.objs.ToList())
                {
                    if (w == null || w.obj_def == null || w.is_player || w.data?.inventory == null) continue;
                    var inv = w.data.inventory;
                    if (!inv.Any(i => i != null && IsBig(i) && i.value > 1)) continue;
                    int limit = StockpileLimit(w), had = 0, kept = 0;
                    var fixedUp = new List<Item>();
                    foreach (var i in inv)
                    {
                        if (i == null || !IsBig(i)) { fixedUp.Add(i); continue; }
                        had += i.value;
                        for (int n = 0; n < i.value && kept < limit; n++, kept++) fixedUp.Add(new Item(i) { value = 1 });
                    }
                    inv.Clear();
                    inv.AddRange(fixedUp);
                    w.Redraw(true);
                    Log.LogInfo(w.obj_id + " " + Where(w) + ": had " + had + " big items in stacks, now " + kept + " single ones.");
                }
            }
            catch (Exception e) { Log.LogWarning("stockpiles: " + e); }
        }

        static bool IsBig(Item i) => i.definition != null && i.definition.is_big;

        /// <summary>How many the game itself lets a stockpile hold; anything else keeps all it has.</summary>
        static int StockpileLimit(WorldGameObject w)
        {
            bool stockpile = w.obj_id.StartsWith("mf_stones_1") || w.obj_id.StartsWith("mf_timber_1") || w.obj_id.StartsWith("mf_ore_1");
            if (!stockpile) return int.MaxValue;
            return Math.Max(1, w.obj_def.can_insert_items_limit > 0 ? w.obj_def.can_insert_items_limit : w.data.inventory_size);
        }

        // ---------------- graves ----------------

        bool _gravesDone;
        float _gravesAt;

        /// <summary>Once per load: put right every grave that earlier versions left in a muddle, and log how each one scores.</summary>
        void RepairGraves()
        {
            if (!MainGame.game_started || MainGame.me?.player == null) { _gravesDone = false; _gravesAt = 0f; return; }
            if (_gravesDone) return;
            if (_gravesAt == 0f) { _gravesAt = Time.unscaledTime + 5f; return; }
            if (Time.unscaledTime < _gravesAt) return;
            _gravesDone = true;
            try
            {
                int graves = 0, repaired = 0;
                foreach (var w in WorldMap.objs.ToList())
                {
                    if (!IsGraveObject(w)) continue;
                    repaired += FixGrave(w);
                    var body = w.GetBodyFromInventory();
                    var parts = w.data.inventory.Where(x => x?.definition != null && IsGrave(x.definition)).ToList();
                    if (body == null && parts.Count == 0) continue;
                    graves++;
                    int red = 0, white = 0, usable = 0;
                    body?.GetBodySkulls(out red, out white, out usable);
                    Log.LogInfo("Grave " + Where(w) + ": scores " + w.quality + "; body " + (body == null ? "none" : red + " red, " + usable + "/" + white + " white")
                        + string.Concat(parts.Select(i => ", " + i.id + " = " + i.GetItemQuality())));
                }
                Log.LogInfo("Checked " + graves + " graves, repaired " + repaired + " parts.");
            }
            catch (Exception e) { Log.LogWarning("graves: " + e); }
        }

        static bool IsGraveObject(WorldGameObject w) =>
            w != null && w.obj_def != null && w.obj_def.quality_type == ObjectDefinition.QualityType.Grave && w.data?.inventory != null;

        static string Where(WorldGameObject w) => "(" + Mathf.RoundToInt(w.transform.position.x) + ", " + Mathf.RoundToInt(w.transform.position.y) + ")";

        /// <summary>Story graves elsewhere (such as Bella's) come with unbuilt parts that belong there, so only the player's own yard is cleared.</summary>
        static bool InChurchyard(WorldGameObject w) => w.GetMyWorldZone()?.id == "graveyard";


        /// <summary>Parts placed from a stack by earlier versions could hold a wrong count: with none they scored nothing, and with
        /// several, removing one left the rest behind, so the slot stayed taken. Returns how many parts were put right.</summary>
        public static int FixGrave(WorldGameObject w)
        {
            if (!IsGraveObject(w)) return 0;
            int n = 0;
            bool working = w.components?.craft != null && w.components.craft.is_crafting; // a part being placed or removed right now
            foreach (var i in w.data.inventory.Where(x => x?.definition != null && IsGrave(x.definition)).ToList())
            {
                // the game marks a part as built when it's finished and clears that the moment its removal starts,
                // so an unbuilt part nobody is working on was already handed back to the player
                if (!working && w.GetParam(i.id) < 1f && InChurchyard(w))
                {
                    w.data.inventory.RemoveAll(x => ReferenceEquals(x, i));
                    Log.LogInfo("Grave " + Where(w) + ": cleared a leftover " + i.id + ".");
                    n++;
                }
                else if (i.value != 1)
                {
                    Log.LogInfo("Grave " + Where(w) + ": " + i.id + " held " + i.value + ", now 1.");
                    i.value = 1;
                    n++;
                }
            }
            if (n > 0) w.Redraw(true);
            return n;
        }

        // ---------------- repair ----------------

        static readonly string[] LostOrgans = { "brain", "heart", "intestine" };
        float _nextRepair;

        /// <summary>Earlier versions made the autopsy drop "brain", "heart" and "intestine" placeholders the game has no item for,
        /// so they couldn't be picked up. Swap any on the ground for a real organ (one red, one white skull).</summary>
        void RepairBrokenDrops()
        {
            if (!MainGame.game_started || MainGame.me?.player == null) { _nextRepair = 0f; return; }
            if (_nextRepair == 0f) { _nextRepair = Time.unscaledTime + 5f; return; }
            if (Time.unscaledTime < _nextRepair) return;
            _nextRepair = Time.unscaledTime + 10f;
            try
            {
                foreach (var d in DropsList.me.drops.Where(x => x != null && !x.is_collected && x.res?.id != null).ToList())
                {
                    string good = RealId(d.res.id);
                    if (good == null) continue;
                    var pos = d.transform.position;
                    string bad = d.res.id;
                    int n = Math.Max(1, d.res.value);
                    if (DropResGameObject.Drop(pos, new Item(good, n), MainGame.me.world_root, Direction.IgnoreDirection, 1f, -1, true, true) == null) continue;
                    WorldMap.OnDropItemRemoved(d.res);
                    d.DestroyLinkedHint();
                    d.is_collected = true; // the game's drop list destroys it on its next update
                    Log.LogInfo("Repaired a dropped " + bad + " -> " + good + ".");
                }
            }
            catch (Exception e) { Log.LogWarning("repair: " + e.Message); }
        }

        /// <summary>The real item a broken id stands for, or null when the id is fine (or unknown).</summary>
        static string RealId(string id)
        {
            if (!LostOrgans.Contains(id)) return null;
            string good = id + ":" + id + "_1_1";
            if (GameBalance.me.GetDataOrNull<ItemDefinition>(id) != null) return null;
            return GameBalance.me.GetDataOrNull<ItemDefinition>(good) != null ? good : null;
        }
    }

    /// <summary>The game only remembers which organ is being cut out when that item doesn't stack; otherwise it drops a
    /// placeholder that isn't a real item. Tell it the organ doesn't stack while the extraction starts.</summary>
    [HarmonyPatch(typeof(CraftComponent), "CraftReally")]
    static class KeepExtractedOrgan
    {
        static void Prefix(CraftDefinition craft, ref Item try_use_particular_item, out ItemDefinition __state)
        {
            __state = null;
            var d = try_use_particular_item?.definition;
            if (d == null || craft == null || !craft.IsBodyPartExtractionCraft() || !Plugin.Patched.Contains(d.id)) return;
            if (try_use_particular_item.value > 1) try_use_particular_item = new Item(try_use_particular_item) { value = 1 }; // one cut, one organ
            d.stack_count = 1;
            __state = d;
        }

        static void Finalizer(ItemDefinition __state)
        {
            if (__state != null) __state.stack_count = Plugin.CfgStack.Value;
        }
    }

    /// <summary>The game puts the very item you picked into the grave or body. With stacks that would be the whole stack, shared with
    /// the inventory: the grave part's worth then changed with the stack, and inserting one organ used up all of them. Hand over a single piece.</summary>
    [HarmonyPatch(typeof(CraftComponent), "CraftReally")]
    static class PlaceOnePiece
    {
        static void Prefix(CraftDefinition craft, ref Item try_use_particular_item)
        {
            var d = try_use_particular_item?.definition;
            if (d == null || craft == null || !Plugin.Patched.Contains(d.id)) return;
            if (craft.transfer_needs_to_wgo || craft.IsBodyPartInsertionCraft())
                try_use_particular_item = new Item(try_use_particular_item) { value = 1 };
        }
    }

    /// <summary>Put a grave right before its window reads what's in it.</summary>
    [HarmonyPatch(typeof(GraveGUI), nameof(GraveGUI.Open), typeof(WorldGameObject))]
    static class FixOnOpen
    {
        static void Prefix(WorldGameObject grave_wgo)
        {
            try { Plugin.FixGrave(grave_wgo); }
            catch (Exception e) { Plugin.Log.LogWarning("grave: " + e.Message); }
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
        static Item _clicked;

        /// <summary>The item the menu is for. The panel's selected item is a different one when the click was on the tool belt.</summary>
        [HarmonyPatch(typeof(InventoryGUI), "OnItemPressedItem"), HarmonyPrefix, HarmonyPriority(Priority.First)]
        static void Remember(Item item) { _clicked = item; }

        /// <summary>Tools go one at a time: "all" would take good ones along with broken ones.</summary>
        static bool IsTool(ItemDefinition d) => d.equipment_type != ItemDefinition.EquipmentType.None
            || d.id.StartsWith("chisel:", StringComparison.Ordinal) || d.id.StartsWith("pen:", StringComparison.Ordinal);

        [HarmonyPatch(typeof(ContextMenuBubbleGUI), nameof(ContextMenuBubbleGUI.Show), typeof(BubbleWidgetDataOptions), typeof(Vector2), typeof(GJCommons.VoidDelegate)), HarmonyPrefix]
        static void AddOption(BubbleWidgetDataOptions options_data)
        {
            try
            {
                if (!Plugin.CfgDestroyAll.Value || options_data == null) return;
                if (!options_data.options.Any(o => o.name == "destroy")) return; // only the inventory's item menu has "destroy"
                var item = _clicked;
                if (item == null || item.IsEmpty() || item.definition == null || item.definition.player_cant_throw_out || IsTool(item.definition)) return;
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
