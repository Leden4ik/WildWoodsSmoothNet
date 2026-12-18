using System;
using System.Collections.Generic;
using Fusion;
using HarmonyLib;
using OctofoxGames.Core.Utils.Sensor;
using OctofoxGames.WildWoods.Actor;
using OctofoxGames.WildWoods.Actor.Ability.Abilities.Generic;
using OctofoxGames.WildWoods.Actor.Ability.Abilities.Generic.AbilityModules;
using OctofoxGames.WildWoods.Actor.Character;
using OctofoxGames.WildWoods.Actor.Movement;
using OctofoxGames.WildWoods.Combat;
using OctofoxGames.WildWoods.Scenes.Game;
using OctofoxGames.WildWoods.Systems.Armor;
using OctofoxGames.WildWoods.Systems.Shield;
using UnityEngine;
using EnemyActor = OctofoxGames.WildWoods.Actor.Enemy.Enemy;

namespace WildWoodsSmoothNet
{
    // Host: how far behind a remote player sees everybody else
    internal static class View
    {
        // Ticks between the host's present and what was on the player's screen when this input was made, -1 if unknown
        internal static unsafe int Lag(NetworkRunner runner, PlayerRef player)
        {
            SimulationInput input = runner.Simulation.GetInputForPlayer(player);
            if (input == null || input.Header == null) return -1;
            int from = input.Header->InterpFrom.Raw;
            int lag = runner.Tick.Raw - from;
            return from <= 0 || lag < 0 || lag > runner.Simulation.Config.TickRate ? -1 : lag;
        }

        internal static bool IsRemote(NetworkObject o)
        {
            return o != null && o.IsValid && o.Runner != null && o.Runner.IsServer && !o.HasInputAuthority && o.InputAuthority.IsValid;
        }
    }

    // Host: a remote player's attack is checked against the enemies where that player saw them.
    // Fusion keeps the history for this, but the game's Sensor asks for it with the host's own player,
    // because HasInputAuthority is false on the host for everybody else, so it always got the present.
    internal static class FairHits
    {
        private delegate int CollectFunc(Sensor s, NetworkRunner runner, PlayerRef authority, float size, Vector3? position, Quaternion? rotation);

        private static readonly CollectFunc Collect = AccessTools.MethodDelegate<CollectFunc>(AccessTools.DeclaredMethod(typeof(Sensor), "CollectHits",
            new[] { typeof(NetworkRunner), typeof(PlayerRef), typeof(float), typeof(Vector3?), typeof(Quaternion?) }));
        private static readonly Action<Sensor, int> Filter = AccessTools.MethodDelegate<Action<Sensor, int>>(
            AccessTools.DeclaredMethod(typeof(Sensor), "FilterHits", new[] { typeof(int) }));
        private static readonly Func<Sensor, Vector3, Quaternion, float, float, bool> BoxInArc =
            AccessTools.MethodDelegate<Func<Sensor, Vector3, Quaternion, float, float, bool>>(AccessTools.DeclaredMethod(typeof(Sensor), "IsBoxOverlappingArc",
                new[] { typeof(Vector3), typeof(Quaternion), typeof(float), typeof(float) }));
        private static readonly Func<Sensor, Vector3, float, bool> SphereInArc =
            AccessTools.MethodDelegate<Func<Sensor, Vector3, float, bool>>(AccessTools.DeclaredMethod(typeof(Sensor), "IsSphereOverlappingArc",
                new[] { typeof(Vector3), typeof(float) }));
        private static readonly AccessTools.FieldRef<Sensor, List<ISensorTarget>> Result =
            AccessTools.FieldRefAccess<Sensor, List<ISensorTarget>>("result");
        private static readonly AccessTools.FieldRef<Sensor, HitboxManager> Manager =
            AccessTools.FieldRefAccess<Sensor, HitboxManager>("manager");

        internal static bool Broken;

        // Set while the attack of a remote player is looking for targets
        private static bool scope;
        private static PlayerRef player;
        // Set while a range attack really fires, not just marks its targets
        internal static bool Firing;

        // One sensor check: first the host's present (inner), then the player's view (past)
        private static bool inner;
        private static bool past;
        private static NetworkRunner argRunner;
        private static PlayerRef argAuthority;
        private static float argSize;
        private static Vector3? argPosition;
        private static Quaternion? argRotation;
        private static readonly HashSet<Transform> presentNow = new HashSet<Transform>();
        private static readonly HashSet<Transform> present = new HashSet<Transform>();
        private static readonly HashSet<Transform> seen = new HashSet<Transform>();

        internal static void Begin(Character owner)
        {
            End(false);
            if (Broken || !Plugin.FairHits.Value || owner == null || !View.IsRemote(owner.Object)) return;
            PlayerRef p = owner.Object.InputAuthority;
            if (View.Lag(owner.Runner, p) <= 0) return;
            player = p;
            scope = true;
        }

        internal static void End(bool attack)
        {
            if (scope && attack)
            {
                RemoteStats st = Diag.FindStats(player);
                if (st != null && (seen.Count > 0 || present.Count > 0))
                {
                    st.Swings++;
                    if (present.Count == 0) st.SwingsGained++;
                }
            }
            scope = inner = past = false;
            argRunner = null;
            present.Clear();
            presentNow.Clear();
            seen.Clear();
        }

        internal static void BeforeCollect(Sensor s, NetworkRunner runner, ref PlayerRef authority, float size, Vector3? position, Quaternion? rotation)
        {
            if (!scope || inner) return;
            past = false;
            argRunner = runner;
            argAuthority = authority;
            argSize = size;
            argPosition = position;
            argRotation = rotation;
            CheckPresent(s);
            presentNow.Clear();
            AddEnemies(s, presentNow);
            present.UnionWith(presentNow);
            past = true;
            authority = player;
        }

        internal static void AfterFilter(Sensor s)
        {
            if (!scope || inner || !past) return;
            past = false;
            int found = AddEnemies(s, seen);
            if (found == 0 && presentNow.Count > 0)
            {
                // Never worse than without the mod: what the host sees in front of the player still counts
                CheckPresent(s);
            }
        }

        private static void CheckPresent(Sensor s)
        {
            inner = true;
            try { Filter(s, Collect(s, argRunner, argAuthority, argSize, argPosition, argRotation)); }
            finally { inner = false; }
        }

        private static int AddEnemies(Sensor s, HashSet<Transform> to)
        {
            int n = 0;
            foreach (ISensorTarget t in Result(s))
            {
                if (t == null || t.IsDestructible) continue;
                Transform root = t.Root;
                if (root == null || !root.TryGetComponent<EnemyActor>(out _)) continue;
                to.Add(root);
                n++;
            }
            return n;
        }

        // The game checks the angle of an arc attack with the present pose even for hits from the past
        internal static bool PastArc(Sensor s, LagCompensatedHit hit, ref bool inside)
        {
            if (!scope || inner || !past || hit.Type != HitType.Hitbox || s.Shape != SensorShape.Arc || hit.Hitbox == null) return false;
            HitboxManager m = Manager(s);
            if (m == null) return false;
            m.PositionRotation(hit.Hitbox, player, out Vector3 position, out Quaternion rotation, true);
            switch (hit.Hitbox.Type)
            {
                case HitboxTypes.Box:
                    inside = BoxInArc(s, position, rotation, hit.Hitbox.BoxExtents.x, hit.Hitbox.BoxExtents.z);
                    return true;
                case HitboxTypes.Sphere:
                    inside = SphereInArc(s, new Vector3(position.x, 0f, position.z), hit.Hitbox.SphereRadius);
                    return true;
                default:
                    return false;
            }
        }

        internal static void Guard(string where, Exception e)
        {
            Broken = true;
            End(false);
            Plugin.Log.LogError("Fair hits are off (" + where + "): " + e);
        }
    }

    // Host: a remote player sees an attack later than it happens here. Damage waits until the moment
    // the player saw it, and a dodge made by then cancels it. Nothing is cancelled without a dodge.
    internal static class FairDodge
    {
        private struct Held
        {
            public Character Character;
            public ActorDamageable Damage;
            public Knockback Knock;
            public DamageData Data;
            public NetworkRunner Runner;
            public int Due;
        }

        private static readonly AccessTools.FieldRef<ActorDamageable, IActorIncomingDamageableModifierProcessor[]> Processors =
            AccessTools.FieldRefAccess<ActorDamageable, IActorIncomingDamageableModifierProcessor[]>("damageableProcessors");
        private static readonly AccessTools.FieldRef<Knockback, IHasKnockbackCondition[]> Conditions =
            AccessTools.FieldRefAccess<Knockback, IHasKnockbackCondition[]>("knockbackConditions");
        private static readonly AccessTools.FieldRef<ActorEntity, ActorDamageable> Damageable =
            AccessTools.FieldRefAccess<ActorEntity, ActorDamageable>("damageable");
        private static readonly AccessTools.FieldRef<ActorEntity, Shield> ActorShield =
            AccessTools.FieldRefAccess<ActorEntity, Shield>("shield");

        internal static bool Broken;

        private static bool replaying;
        private static readonly List<Held> held = new List<Held>();
        private static readonly List<Held> ready = new List<Held>();

        // True: the hit is put off, the game must not handle it now
        internal static bool Hold(ActorDamageable damage, Knockback knock, DamageData data)
        {
            if (Broken || replaying || !Plugin.FairDodge.Value || data.isTrueDamage || data.countAsDamageFromCharacters || data.attacker == null) return false;
            Component target = damage != null ? (Component)damage : knock;
            if (!target.TryGetComponent<Character>(out var ch) || !View.IsRemote(ch.Object) || !ch.IsAlive) return false;
            if (data.attacker == ch.transform) return false;
            NetworkRunner runner = ch.Runner;
            int lag = View.Lag(runner, ch.Object.InputAuthority);
            int limit = Mathf.RoundToInt(Mathf.Clamp(Plugin.DodgeMaxSeconds.Value, 0f, 0.3f) * runner.Simulation.Config.TickRate);
            int wait = Mathf.Min(lag, limit);
            if (wait <= 0) return false;

            // Protected right now: let the game use that protection, later it can be gone
            ActorDamageable own = damage != null ? damage : Damageable(ch);
            if (own == null || !CanHit(own, data)) return false;
            Shield shield = ActorShield(ch);
            if (shield != null && shield.Value > 0f) return false;
            if (knock != null)
            {
                foreach (IHasKnockbackCondition c in Conditions(knock))
                {
                    if (!c.IsKnockbackable(data)) return false;
                }
            }

            held.Add(new Held { Character = ch, Damage = damage, Knock = knock, Data = data, Runner = runner, Due = runner.Tick.Raw + wait });
            if (damage != null)
            {
                RemoteStats st = Diag.FindStats(ch.Object.InputAuthority);
                if (st != null) st.HitsHeld++;
            }
            return true;
        }

        private static bool CanHit(ActorDamageable d, DamageData data)
        {
            foreach (var p in Processors(d))
            {
                if (!p.CanHit(data)) return false;
            }
            return true;
        }

        // Every tick of a remote player on the host
        internal static void Tick(GameNetworkPlayer gp)
        {
            if (held.Count == 0) return;
            Character ch = gp.Character;
            ready.Clear();
            for (int i = 0; i < held.Count; i++)
            {
                Held h = held[i];
                if (h.Character == null || h.Character.Object == null || !h.Character.Object.IsValid || h.Character.Runner != h.Runner
                    || h.Runner == null || h.Runner.IsShutdown)
                {
                    held.RemoveAt(i--);
                    continue;
                }
                if (h.Character != ch) continue;
                if (!ch.IsAlive)
                {
                    held.RemoveAt(i--);
                    continue;
                }
                ActorDamageable own = h.Damage != null ? h.Damage : Damageable(ch);
                if (!CanHit(own, h.Data))
                {
                    held.RemoveAt(i--);
                    if (h.Damage != null)
                    {
                        RemoteStats st = Diag.FindStats(ch.Object.InputAuthority);
                        if (st != null) st.HitsDodged++;
                    }
                    continue;
                }
                // The state machine may run after us in a tick, so the last tick is looked at on the next one
                if (h.Runner.Tick.Raw > h.Due)
                {
                    held.RemoveAt(i--);
                    ready.Add(h);
                }
            }
            if (ready.Count == 0) return;
            replaying = true;
            try
            {
                foreach (Held h in ready)
                {
                    if (h.Knock != null) h.Knock.OnHit(h.Data);
                    else h.Damage.OnHit(h.Data);
                }
            }
            finally
            {
                replaying = false;
                ready.Clear();
            }
        }

        internal static void Guard(string where, Exception e)
        {
            Broken = true;
            replaying = false;
            held.Clear();
            Plugin.Log.LogError("Fair dodges are off (" + where + "): " + e);
        }
    }

    [HarmonyPatch(typeof(GenericAbilitySimpleMeleeCombatBehaviourModule), "Execute", typeof(Character), typeof(GenericAbilityNetworkContext))]
    internal static class MeleeScopePatch
    {
        private static void Prefix(Character owner)
        {
            try { FairHits.Begin(owner); }
            catch (Exception e) { FairHits.Guard("melee", e); }
        }

        private static void Finalizer()
        {
            FairHits.End(true);
        }
    }

    [HarmonyPatch(typeof(GenericAbilityHitscanCombatBehaviourModule), "Execute", typeof(Character), typeof(GenericAbilityNetworkContext))]
    internal static class RangeFirePatch
    {
        private static void Prefix()
        {
            FairHits.Firing = true;
        }

        private static void Finalizer()
        {
            FairHits.Firing = false;
        }
    }

    // Also runs every tick to highlight the target, so the mark and the shot agree
    [HarmonyPatch(typeof(GenericAbilityHitscanCombatBehaviourModule), "FindValidTargets")]
    internal static class RangeScopePatch
    {
        private static void Prefix(Character owner)
        {
            try { FairHits.Begin(owner); }
            catch (Exception e) { FairHits.Guard("range", e); }
        }

        private static void Finalizer()
        {
            FairHits.End(FairHits.Firing);
        }
    }

    [HarmonyPatch(typeof(Sensor), "CollectHits")]
    internal static class SensorCollectPatch
    {
        private static void Prefix(Sensor __instance, NetworkRunner runner, ref PlayerRef authority, float sizeMultiplier, Vector3? position, Quaternion? rotation)
        {
            try { FairHits.BeforeCollect(__instance, runner, ref authority, sizeMultiplier, position, rotation); }
            catch (Exception e) { FairHits.Guard("collect", e); }
        }
    }

    [HarmonyPatch(typeof(Sensor), "FilterHits")]
    internal static class SensorFilterPatch
    {
        private static void Postfix(Sensor __instance)
        {
            try { FairHits.AfterFilter(__instance); }
            catch (Exception e) { FairHits.Guard("filter", e); }
        }
    }

    [HarmonyPatch(typeof(Sensor), "IsInsideArc")]
    internal static class SensorArcPatch
    {
        private static bool Prefix(Sensor __instance, LagCompensatedHit hit, ref bool __result)
        {
            try { return !FairHits.PastArc(__instance, hit, ref __result); }
            catch (Exception e) { FairHits.Guard("arc", e); return true; }
        }
    }

    // The game keeps 10 ticks of history, about 0.17 s. That is short for a relayed connection
    [HarmonyPatch(typeof(HitboxManager), "Init", new Type[0])]
    internal static class HitHistoryPatch
    {
        private const int Ticks = 20;

        private static void Prefix(HitboxManager __instance)
        {
            NetworkRunner runner = __instance.Runner;
            if (runner == null || !runner.IsServer || !Plugin.FairHits.Value) return;
            LagCompensationSettings s = runner.Config.LagCompensation;
            if (s == null || s.HitboxBufferSize >= Ticks) return;
            Plugin.Log.LogInfo("Hit history: " + s.HitboxBufferSize + " -> " + Ticks + " ticks");
            s.HitboxBufferSize = Ticks;
        }
    }

    [HarmonyPatch(typeof(ActorDamageable), nameof(ActorDamageable.OnHit))]
    internal static class DamageHoldPatch
    {
        private static bool Prefix(ActorDamageable __instance, DamageData data)
        {
            if (!(__instance is CharacterDamageable)) return true;
            try { return !FairDodge.Hold(__instance, null, data); }
            catch (Exception e) { FairDodge.Guard("damage", e); return true; }
        }
    }

    [HarmonyPatch(typeof(Knockback), nameof(Knockback.OnHit))]
    internal static class KnockbackHoldPatch
    {
        private static bool Prefix(Knockback __instance, DamageData data)
        {
            if (!data.impactData.IsKnockbackValid) return true;
            try { return !FairDodge.Hold(null, __instance, data); }
            catch (Exception e) { FairDodge.Guard("knockback", e); return true; }
        }
    }

    [HarmonyPatch(typeof(GameNetworkPlayer), nameof(GameNetworkPlayer.OnFixedUpdateNetwork))]
    internal static class DodgeTickPatch
    {
        private static void Postfix(GameNetworkPlayer __instance)
        {
            if (!Game.IsRemoteOnHost(__instance) || !__instance.Runner.IsForward) return;
            try
            {
                int lag = View.Lag(__instance.Runner, __instance.Object.InputAuthority);
                if (lag >= 0)
                {
                    RemoteStats st = Diag.Remote(__instance);
                    st.LagSum += lag;
                    st.LagCount++;
                }
                FairDodge.Tick(__instance);
            }
            catch (Exception e) { FairDodge.Guard("tick", e); }
        }
    }
}
