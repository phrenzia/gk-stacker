using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace GKStacker
{
    /// <summary>
    /// Loot that locked on to you is only picked up when the physics engine reports a touch. That report can go missing
    /// (bodies at rest are skipped), and the item then trails you for good. This finishes those pickups with the game's own
    /// pickup check. Loot there is no room for stays where it is instead of being pushed around, and you're told why.
    /// </summary>
    [HarmonyPatch]
    static class Pickup
    {
        const float Touch = 48f;     // half a tile: right on top of you
        const float TouchWait = 0.25f, LockWait = 2f;
        const float Lost = 270f;     // the game stops moving a locked-on item beyond this

        class Track { public float Locked, Touching = -1f; }

        static readonly AccessTools.FieldRef<PlayerComponent, DropCollectorComponent> Collector = AccessTools.FieldRefAccess<PlayerComponent, DropCollectorComponent>("_drop_collector");
        static readonly AccessTools.FieldRef<DropResGameObject, WorldGameObject> Target = AccessTools.FieldRefAccess<DropResGameObject, WorldGameObject>("_target_obj");
        static readonly Dictionary<DropResGameObject, Track> Tracks = new Dictionary<DropResGameObject, Track>();
        static readonly HashSet<int> Told = new HashSet<int>();
        static float _next, _nextTell;

        [HarmonyPatch(typeof(DropsList), "Update"), HarmonyPostfix]
        static void Watch(DropsList __instance)
        {
            if (!Plugin.CfgPickup.Value || Time.time < _next && _next - Time.time < 1f) return;
            _next = Time.time + 0.1f;
            try { Run(__instance); }
            catch (Exception e) { Plugin.Log.LogWarning("pickup: " + e); _next = Time.time + 0.9f; }
        }

        static void Run(DropsList list)
        {
            var player = MainGame.me?.player;
            if (!MainGame.game_started || MainGame.paused || player == null || player.is_dead || list.drops.Count == 0) { Tracks.Clear(); return; }
            Vector2 me = player.transform.position;

            for (int i = 0; i < list.drops.Count; i++)
            {
                var d = list.drops[i];
                if (d == null || d.is_collected || d.res?.definition == null || d.res.definition.item_size >= 2) continue;
                float dist = ((Vector2)d.transform.position - me).magnitude;

                if (!d.has_target)
                {
                    Tracks.Remove(d);
                    if (dist < 173f && d.collect_delay <= 0f && player.CanCollectDrop(d) <= 0) NoRoom(d, dist, player);
                    continue;
                }
                if (Target(d) != player) continue;

                if (dist >= Lost)
                {
                    // left behind: let go, so it locks on afresh when you come back
                    d.UnsuccessfullPickup(player);
                    Tracks.Remove(d);
                    continue;
                }
                if (!Tracks.TryGetValue(d, out var t)) Tracks[d] = t = new Track { Locked = Time.time };
                if (dist >= Touch) t.Touching = -1f;
                else if (t.Touching < 0f) t.Touching = Time.time;

                bool onYou = t.Touching >= 0f && Time.time - t.Touching >= TouchWait;
                if (!onYou && Time.time - t.Locked < LockWait) continue;

                string what = d.res.id + " x" + d.res.value;
                var pc = player.GetComponent<PlayerComponent>();
                var collector = pc != null ? Collector(pc) : null;
                if (collector == null) return;
                collector.CheckDrop(d); // the game's own: takes what fits, lets go when nothing does
                Tracks.Remove(d);
                Plugin.Log.LogInfo("Stuck loot " + what + " " + Mathf.RoundToInt(dist) + " px away: " + (d.is_collected ? "picked up." : d.has_target ? "took what fits." : "no room."));
            }
            if (Tracks.Count > 50) Tracks.Clear();
        }

        static void NoRoom(DropResGameObject d, float dist, WorldGameObject player)
        {
            if (!d.col.isTrigger) d.col.isTrigger = true; // not solid: you walk over it instead of shoving it along
            if (dist > 70f || Time.time < _nextTell && _nextTell - Time.time < 6f || !Told.Add(d.GetInstanceID())) return;
            _nextTell = Time.time + 5f;
            if (Told.Count > 1000) Told.Clear();
            Plugin.Log.LogInfo("No room for " + d.res.id + " x" + d.res.value + " (" + player.data.inventory.Count + "/" + player.data.inventory_size + " slots used).");
            EffectBubblesManager.ShowImmediately(player.bubble_pos, "Inventory full");
        }

        /// <summary>A stack over its limit made the game count room as less than nothing, and touching the loot then made it grow.</summary>
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.CanCollectDrop)), HarmonyPostfix]
        static void NeverNegative(ref int __result) { if (__result < 0) __result = 0; }
    }
}
