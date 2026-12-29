using System;
using System.Collections.Generic;
using System.Linq;
using Fusion;
using HarmonyLib;
using OctofoxGames.Core.CharacterController;
using OctofoxGames.Core.Manager;
using OctofoxGames.Core.StateMachine;
using OctofoxGames.Core.Utils;
using OctofoxGames.WildWoods.Actor;
using OctofoxGames.WildWoods.Actor.Enemy;
using OctofoxGames.WildWoods.Actor.Enemy.Config.Entity;
using OctofoxGames.WildWoods.Actor.Enemy.States.Alive.Controllable;
using OctofoxGames.WildWoods.Actor.Enemy.Utils;
using OctofoxGames.WildWoods.Actor.Movement;
using OctofoxGames.WildWoods.Combat.Targeting;
using OctofoxGames.WildWoods.Managers;
using UnityEngine;
using UnityEngine.AI;
using EnemyActor = OctofoxGames.WildWoods.Actor.Enemy.Enemy;

namespace WildWoodsSmoothNet
{
    // Host: enemies stuck behind an obstacle, often off the screen where the players can't go.
    // The game has its own way out, but it only sees an enemy that hardly moves, and it moves it to a random place nearby
    // without checking that there is a way from there. Here the new place always has a complete path to the target.
    internal static class StuckEnemies
    {
        private const float CheckSeconds = 0.5f;
        private const float StillRadius = 1.5f;
        private const float StillSeconds = 6f;
        private const float NoPathSeconds = 10f;
        private const float RetrySeconds = 5f;
        private const float ReportSeconds = 25f;
        private const float ForgetSeconds = 30f;
        private const float PlayerDistance = 5f;
        private const float StepLength = 4f;
        private const float GoalRange = 6f;

        private static readonly AccessTools.FieldRef<EnemyActor, TargetController> targetOf =
            AccessTools.FieldRefAccess<EnemyActor, TargetController>("targetController");
        private static readonly AccessTools.FieldRef<EnemyActor, NavMeshMovement> pathOf =
            AccessTools.FieldRefAccess<EnemyActor, NavMeshMovement>("navMeshMovement");
        private static readonly AccessTools.FieldRef<ActorEntity, CustomCharacterController> bodyOf =
            AccessTools.FieldRefAccess<ActorEntity, CustomCharacterController>("characterController");
        private static readonly AccessTools.FieldRef<ActorEntity, StateMachine> statesOf =
            AccessTools.FieldRefAccess<ActorEntity, StateMachine>("stateMachine");
        private static readonly Func<EnemyUnstuck, Vector3, bool> isFree =
            AccessTools.MethodDelegate<Func<EnemyUnstuck, Vector3, bool>>(AccessTools.DeclaredMethod(typeof(EnemyUnstuck), "IsCapsuleFree", new[] { typeof(Vector3) }));

        private sealed class Track
        {
            internal Vector3 Place;
            internal float Still, NoPath, Same, Next, Moved;
            internal int Tries;
            internal bool Reported;
        }

        internal static bool Broken;
        private static readonly Dictionary<EnemyActor, Track> tracks = new Dictionary<EnemyActor, Track>();
        private static readonly List<EnemyActor> enemies = new List<EnemyActor>();
        private static readonly Vector3[] corners = new Vector3[64];
        private static NavMeshPath path;
        private static NetworkRunner lastRunner;
        private static float nextCheck;

        internal static void Tick(GlobalEnemyManager manager)
        {
            if (Broken || !Plugin.FreeStuckEnemies.Value || !manager.HasStateAuthority) return;
            try
            {
                float now = manager.Runner.SimulationTime;
                if (manager.Runner != lastRunner)
                {
                    lastRunner = manager.Runner;
                    tracks.Clear();
                    nextCheck = 0f;
                }
                if (now < nextCheck) return;
                nextCheck = now + CheckSeconds;
                foreach (EnemyActor gone in tracks.Keys.Where(e => e == null || !e.IsActive).ToList()) tracks.Remove(gone);
                manager.GetEnemies(enemies);
                foreach (EnemyActor e in enemies)
                {
                    // The search for a way is not free, one enemy at a time
                    if (e != null && Check(e, now)) break;
                }
            }
            catch (Exception e)
            {
                Broken = true;
                Plugin.Log.LogError("Freeing stuck enemies is off: " + e);
            }
        }

        private static bool Check(EnemyActor e, float now)
        {
            if (!e.IsActive || e.IsDead || e.BehaviourFlag == EnemyBehaviourFlag.Boss || e.EnemyType == EnemyType.Boss || !e.Config.CanMove || pathOf(e) == null)
            {
                tracks.Remove(e);
                return false;
            }
            Vector3 position = e.transform.position;
            if (!tracks.TryGetValue(e, out Track t))
            {
                tracks[e] = t = new Track { Place = position, Still = now, NoPath = now, Same = now, Moved = now };
            }
            if (Flat(position - t.Place).sqrMagnitude > StillRadius * StillRadius)
            {
                t.Place = position;
                t.Still = t.Same = now;
                t.Reported = false;
            }
            if (t.Tries > 0 && now - t.Moved > ForgetSeconds) t.Tries = 0;

            StateNode state = statesOf(e);
            while (state != null && state.CurrentState != null) state = state.CurrentState;
            bool away = OffScreen(position);
            if (away && !t.Reported && now - t.Same > ReportSeconds)
            {
                t.Reported = true;
                Plugin.Log.LogInfo($"{Name(e)} stands off the screen for {now - t.Same:0} s, state {state?.GetType().Name}, path {pathOf(e).PathStatus}, target alive {targetOf(e).IsTargetAlive}");
            }

            // Only an enemy that is walking to its target and can't get there. Mice and bosses have their own kinds of walking
            Type kind = state == null ? null : state.GetType();
            bool walking = (kind == typeof(MoveEnemyState) || kind?.Name == "ChaseMoveEnemyState") && !((MoveEnemyState)state).IsInAttackRange && targetOf(e).IsTargetAlive;
            if (!walking)
            {
                t.Still = t.NoPath = now;
                return false;
            }
            bool hasPath = pathOf(e).HasUsablePath && pathOf(e).PathStatus == NavMeshPathStatus.PathComplete;
            if (hasPath) t.NoPath = now;
            // A crowd waiting for its turn around a player stands still too, but it is on the screen and has a path
            bool stuck = now - t.Still > StillSeconds && (away || !hasPath) || now - t.NoPath > NoPathSeconds;
            if (!stuck || now < t.Next) return false;
            t.Next = now + RetrySeconds;
            // The game finds no path to anything that stands off the walkable ground itself, the wagon for one. That is not being stuck
            if (!hasPath && WayFromHere(e))
            {
                hasPath = true;
                t.NoPath = now;
                if (!away || now - t.Still <= StillSeconds) return true;
            }
            string why = (away ? "off the screen, " : "") + (hasPath ? "can't move" : "no path");
            if (Free(e, t.Tries, out float distance))
            {
                Plugin.Log.LogInfo($"{Name(e)} was stuck ({why}), moved by {distance:0.0} m");
                t.Tries++;
                t.Moved = t.Still = t.NoPath = now;
            }
            else
            {
                Plugin.Log.LogInfo($"{Name(e)} is stuck ({why}), found no place with a way to the target");
            }
            return true;
        }

        // To the nearest place with a complete path to the target, farther with every try
        internal static bool Free(EnemyActor e, int tries, out float distance)
        {
            distance = 0f;
            if (!targetOf(e).TryGetTargetPosition(out Vector3 target)) return false;
            NavMeshQueryFilter filter = e.Config.NavMeshQueryFilter;
            if (!NavMesh.SamplePosition(target, out NavMeshHit goal, GoalRange, filter)) return false;
            var free = e.GetComponentInChildren<EnemyUnstuck>(true);
            Vector3 from = e.transform.position;

            // There is a way, but something holds the enemy: a few steps along it
            if (WayFromHere(e))
            {
                int count = path.GetCornersNonAlloc(corners);
                for (int step = tries + 1; step <= tries + 4; step++)
                {
                    if (!Along(count, step * StepLength, out Vector3 point)) break;
                    if (NavMesh.SamplePosition(point, out NavMeshHit hit, 1f, filter) && Fits(free, hit.position)) return Put(e, hit.position, out distance);
                }
            }
            for (int ring = tries; ring < tries + 5; ring++)
            {
                float radius = 3f + ring * 3f;
                float turn = UnityEngine.Random.value * 360f;
                for (int i = 0; i < 10; i++)
                {
                    Vector3 point = from + Quaternion.Euler(0f, turn + i * 36f, 0f) * Vector3.forward * radius;
                    if (!NavMesh.SamplePosition(point, out NavMeshHit hit, 2f, filter) || !Fits(free, hit.position)) continue;
                    if (HasWay(hit.position, goal.position, filter)) return Put(e, hit.position, out distance);
                }
            }
            return false;
        }

        // Leaves the way in "path"
        private static bool WayFromHere(EnemyActor e)
        {
            NavMeshQueryFilter filter = e.Config.NavMeshQueryFilter;
            return targetOf(e).TryGetTargetPosition(out Vector3 target)
                && NavMesh.SamplePosition(target, out NavMeshHit goal, GoalRange, filter)
                && NavMesh.SamplePosition(e.transform.position, out NavMeshHit own, Mathf.Max(e.NavMeshAgentRadius * 2f, 0.5f), filter)
                && HasWay(own.position, goal.position, filter);
        }

        private static bool HasWay(Vector3 from, Vector3 to, NavMeshQueryFilter filter)
        {
            if (path == null) path = new NavMeshPath();
            return NavMesh.CalculatePath(from, to, filter, path) && path.status == NavMeshPathStatus.PathComplete;
        }

        private static bool Along(int count, float length, out Vector3 point)
        {
            point = default;
            for (int i = 1; i < count; i++)
            {
                float part = Vector3.Distance(corners[i - 1], corners[i]);
                if (part >= length)
                {
                    point = Vector3.Lerp(corners[i - 1], corners[i], length / part);
                    return true;
                }
                length -= part;
            }
            return false;
        }

        // Not inside something and not on top of a player
        private static bool Fits(EnemyUnstuck free, Vector3 point)
        {
            if (GlobalNetworkBehaviour<GlobalCharacterManager>.TryGet(out var characters))
            {
                foreach (var c in characters.GetCharactersAliveNonAlloc())
                {
                    if (Flat(c.transform.position - point).sqrMagnitude < PlayerDistance * PlayerDistance) return false;
                }
            }
            return free == null || isFree(free, point);
        }

        private static bool Put(EnemyActor e, Vector3 point, out float distance)
        {
            distance = Vector3.Distance(e.transform.position, point);
            bodyOf(e).Teleport(point);
            pathOf(e).RequestImmediatePathRefresh();
            return true;
        }

        private static bool OffScreen(Vector3 position)
        {
            if (!ComponentSingleton<GlobalGameCamera>.IsValid) return false;
            Camera camera = ComponentSingleton<GlobalGameCamera>.Instance.Camera;
            if (camera == null) return false;
            Vector3 p = camera.WorldToViewportPoint(position);
            return p.z <= 0f || p.x < 0f || p.x > 1f || p.y < 0f || p.y > 1f;
        }

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

        private static string Name(EnemyActor e) => e.name.Replace("(Clone)", "");
    }

    [HarmonyPatch(typeof(GlobalEnemyManager), "FixedUpdateNetwork")]
    internal static class EnemyTickPatch
    {
        private static void Postfix(GlobalEnemyManager __instance) => StuckEnemies.Tick(__instance);
    }

    // The game's own way out: first look for a place with a way, the random one only if there is none
    [HarmonyPatch(typeof(EnemyUnstuck), "TryUnstuckTeleport")]
    internal static class EnemyUnstuckPatch
    {
        private static bool Prefix(EnemyActor ___enemy)
        {
            if (StuckEnemies.Broken || !Plugin.FreeStuckEnemies.Value) return true;
            try
            {
                return !StuckEnemies.Free(___enemy, 0, out _);
            }
            catch (Exception e)
            {
                StuckEnemies.Broken = true;
                Plugin.Log.LogError("Freeing stuck enemies is off: " + e);
                return true;
            }
        }
    }
}
