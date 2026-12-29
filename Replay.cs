using System;
using System.Collections.Generic;
using System.Linq;
using Fusion;
using HarmonyLib;
using OctofoxGames.Core.StateMachine;
using OctofoxGames.Core.Utils.Bezier;
using OctofoxGames.WildWoods.Actor;
using OctofoxGames.WildWoods.Actor.Ability.AbilityResources;
using OctofoxGames.WildWoods.Actor.Character;
using OctofoxGames.WildWoods.Actor.Character.States.Groups.Alive.Controllable;
using OctofoxGames.WildWoods.Actor.Movement;
using OctofoxGames.WildWoods.Objects.Shrine.BuffBehaviour;
using UnityEngine;
using EnemyActor = OctofoxGames.WildWoods.Actor.Enemy.Enemy;

namespace WildWoodsSmoothNet
{
    // Client, own character. With every state from the host Fusion goes back to it and plays the ticks since then again.
    // The game keeps a part of the jump and of the ability cooldowns in ordinary fields, which do not go back. So until the host
    // confirms a jump, the replay finds "already jumping, still on cooldown", never enters the jump, and the character
    // runs along the curve instead of flying: it catches on obstacles and enemies and is pulled back later.
    // Here these fields go back together with everything else. Nothing is needed from the host.
    internal static class Replay
    {
        private const int None = int.MinValue;

        private static readonly AccessTools.FieldRef<BezierCurveMovement, int> localStart =
            AccessTools.FieldRefAccess<BezierCurveMovement, int>("locallyPredictedStartTick");
        private static readonly AccessTools.FieldRef<BezierCurveMovement, int> localTarget =
            AccessTools.FieldRefAccess<BezierCurveMovement, int>("locallyPredictedTargetTick");
        private static readonly AccessTools.FieldRef<BezierCurveMovement, BezierCurve> localCurve =
            AccessTools.FieldRefAccess<BezierCurveMovement, BezierCurve>("locallyPredictedCurve");
        private static readonly Func<BezierCurveMovement, int> hostStart = Getter<BezierCurveMovement, int>("NetworkedStartTick");
        private static readonly Func<BezierCurveMovement, int> hostTarget = Getter<BezierCurveMovement, int>("NetworkedTargetTick");
        private static readonly Func<BezierCurveMovement, BezierCurve> hostCurve = Getter<BezierCurveMovement, BezierCurve>("NetworkedCurve");

        private static readonly AccessTools.FieldRef<JumpingCharacterState, TickTimer> jumpCooldown =
            AccessTools.FieldRefAccess<JumpingCharacterState, TickTimer>("predictedCooldownTimer");
        private static readonly AccessTools.FieldRef<JumpingCharacterState, TickTimer> jumpSafe =
            AccessTools.FieldRefAccess<JumpingCharacterState, TickTimer>("predictedIgnoreDamageTimer");
        private static readonly Func<JumpingCharacterState, TickTimer> hostJumpCooldown = Getter<JumpingCharacterState, TickTimer>("CooldownTimer");
        private static readonly Func<JumpingCharacterState, TickTimer> hostJumpSafe = Getter<JumpingCharacterState, TickTimer>("IgnoreDamageTimer");

        private static readonly AccessTools.FieldRef<LandingCharacterState, float> landingSpeed =
            AccessTools.FieldRefAccess<LandingCharacterState, float>("predictedSpeed");
        private static readonly Func<LandingCharacterState, float> hostLandingSpeed = Getter<LandingCharacterState, float>("Speed");

        private static readonly AccessTools.FieldRef<CooldownAbilityResource, bool> onCooldown =
            AccessTools.FieldRefAccess<CooldownAbilityResource, bool>("predictedOnCooldown");
        private static readonly Func<CooldownAbilityResource, TickTimer> hostCooldown = Getter<CooldownAbilityResource, TickTimer>("Cooldown");

        private static readonly AccessTools.FieldRef<ActorEntity, StateMachine> statesOf =
            AccessTools.FieldRefAccess<ActorEntity, StateMachine>("stateMachine");

        internal static bool Broken;
        // The tick in which our own ability went on cooldown
        private static readonly Dictionary<CooldownAbilityResource, int> usedAt = new Dictionary<CooldownAbilityResource, int>();

        private static int jumpsReplayed, jumpsRefused, abilitiesReplayed;

        private static Func<T, TValue> Getter<T, TValue>(string property)
        {
            return AccessTools.MethodDelegate<Func<T, TValue>>(AccessTools.DeclaredPropertyGetter(typeof(T), property));
        }

        internal static bool On => !Broken && Plugin.FixReplay.Value;

        internal static bool Mine(NetworkBehaviour b)
        {
            return b.Object != null && b.Object.IsValid && b.Runner != null && b.Runner.IsClient
                && b.Object.HasInputAuthority && !b.Object.HasStateAuthority;
        }

        internal static void Guard(Exception e)
        {
            if (Broken) return;
            Broken = true;
            Plugin.Log.LogError("Replay of jumps and abilities is off: " + e);
        }

        // The first tick after going back: the network fields hold the state the host has sent, everything else is from the future.
        // Several parts of the character may ask in the same tick, the answer is the same each time.
        private static bool JustWentBack(NetworkBehaviour b)
        {
            return Mine(b) && b.Runner.IsResimulation && b.Runner.IsFirstTick;
        }

        internal static void RestoreCurve(BezierCurveMovement jump)
        {
            if (!JustWentBack(jump)) return;
            int start = localStart(jump), state = jump.Runner.Tick.Raw - 1;
            if (hostTarget(jump) > state && hostStart(jump) <= state)
            {
                if (start != None && start <= state && start != hostStart(jump)) jumpsRefused++;
                localStart(jump) = hostStart(jump);
                localTarget(jump) = hostTarget(jump);
                localCurve(jump) = hostCurve(jump);
                return;
            }
            if (start == None) return;
            if (start > state) jumpsReplayed++;
            else if (localTarget(jump) > state) jumpsRefused++;
            localStart(jump) = localTarget(jump) = None;
            localCurve(jump) = default;
        }

        internal static void Restore(Character c)
        {
            if (!JustWentBack(c)) return;
            Jump jump = Game.CharJump(c);
            if (jump != null) RestoreCurve(jump);
            StateMachine states = statesOf(c);
            if (states == null) return;
            if (states.TryFindState<JumpingCharacterState>(out var jumping))
            {
                jumpCooldown(jumping) = hostJumpCooldown(jumping);
                jumpSafe(jumping) = hostJumpSafe(jumping);
            }
            if (states.TryFindState<LandingCharacterState>(out var landing)) landingSpeed(landing) = hostLandingSpeed(landing);
        }

        internal static void Used(CooldownAbilityResource r)
        {
            if (Mine(r) && r.Runner.IsForward) usedAt[r] = r.Runner.Tick.Raw;
        }

        // Up to the tick of use the ability was still ready, so the replay has to be able to use it again
        internal static bool WasReady(CooldownAbilityResource r)
        {
            if (!Mine(r) || !r.Runner.IsResimulation || !onCooldown(r)) return false;
            if (!usedAt.TryGetValue(r, out int tick) || r.Runner.Tick.Raw > tick) return false;
            if (!hostCooldown(r).ExpiredOrNotRunning(r.Runner)) return false;
            if (r.Runner.Tick.Raw == tick) abilitiesReplayed++;
            return true;
        }

        internal static string TakeLog()
        {
            string s = Broken ? "replay off" : $"replayed: jumps {jumpsReplayed}, abilities {abilitiesReplayed}, jumps the host did not make {jumpsRefused}";
            jumpsReplayed = jumpsRefused = abilitiesReplayed = 0;
            foreach (var gone in usedAt.Keys.Where(r => r == null).ToList()) usedAt.Remove(gone);
            return s;
        }

        internal static string StateName(Character c)
        {
            StateNode state = statesOf(c);
            while (state != null && state.CurrentState != null) state = state.CurrentState;
            return state == null ? "none" : state.GetType().Name.Replace("CharacterState", "");
        }
    }

    // What the character was doing when the host moved it to another place
    internal static class Mistakes
    {
        private sealed class Kind
        {
            internal int Count;
            internal float Largest;
        }

        private const float EnemyRange = 1.5f;
        private static readonly Dictionary<string, Kind> kinds = new Dictionary<string, Kind>();
        private static readonly Collider[] around = new Collider[64];
        private static int total, nearEnemy;

        internal static void Add(Character c, Vector3 position, float distance)
        {
            if (c == null || Replay.Broken) return;
            try
            {
                string name = Replay.StateName(c);
                if (!kinds.TryGetValue(name, out Kind k)) kinds[name] = k = new Kind();
                k.Count++;
                if (distance > k.Largest) k.Largest = distance;
                total++;
                int n = Physics.OverlapSphereNonAlloc(position, EnemyRange, around);
                for (int i = 0; i < n; i++)
                {
                    if (around[i].GetComponentInParent<EnemyActor>() == null) continue;
                    nearEnemy++;
                    break;
                }
            }
            catch (Exception e) { Replay.Guard(e); }
        }

        internal static string TakeLog()
        {
            string s = $"prediction mistakes {total}";
            if (total > 0)
                s += $" (next to an enemy {nearEnemy}; " + string.Join(", ", kinds.OrderByDescending(k => k.Value.Count).Select(k => $"{k.Key} {k.Value.Count} up to {k.Value.Largest:F2} m")) + ")";
            kinds.Clear();
            total = nearEnemy = 0;
            return s;
        }
    }

    // The jump moves before the character's states are updated, so it has to go back on its own
    [HarmonyPatch(typeof(BezierCurveMovement), "FixedUpdateNetwork")]
    internal static class ReplayCurvePatch
    {
        private static void Prefix(BezierCurveMovement __instance)
        {
            if (!Replay.On || !(__instance is Jump)) return;
            try { Replay.RestoreCurve(__instance); }
            catch (Exception e) { Replay.Guard(e); }
        }
    }

    [HarmonyPatch(typeof(Character), "FixedUpdateNetwork")]
    internal static class ReplayCharacterPatch
    {
        private static void Prefix(Character __instance)
        {
            if (!Replay.On) return;
            try { Replay.Restore(__instance); }
            catch (Exception e) { Replay.Guard(e); }
        }
    }

    [HarmonyPatch(typeof(CooldownAbilityResource), "UseResource")]
    internal static class ReplayUsePatch
    {
        private static void Postfix(CooldownAbilityResource __instance)
        {
            if (!Replay.On) return;
            try { Replay.Used(__instance); }
            catch (Exception e) { Replay.Guard(e); }
        }
    }

    [HarmonyPatch(typeof(CooldownAbilityResource), "CanActivate")]
    internal static class ReplayReadyPatch
    {
        private static void Postfix(CooldownAbilityResource __instance, ref bool __result)
        {
            if (__result || !Replay.On) return;
            try { if (Replay.WasReady(__instance)) __result = true; }
            catch (Exception e) { Replay.Guard(e); }
        }
    }

    // The jump is entered again in every replay now, its effect must not be
    [HarmonyPatch(typeof(BearTier2Behaviour), "Activate")]
    internal static class ReplayBearPatch
    {
        private static bool Prefix(BearTier2Behaviour __instance)
        {
            return !Replay.On || __instance.Runner == null || !__instance.Runner.IsResimulation;
        }
    }
}
