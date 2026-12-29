using System;
using System.Collections.Generic;
using Fusion;
using HarmonyLib;
using OctofoxGames.Core.Input;
using OctofoxGames.Core.Interaction;
using OctofoxGames.Core.Manager;
using OctofoxGames.Core.StateMachine;
using OctofoxGames.Core.Utils.Bezier;
using OctofoxGames.Core.Utils.Extensions;
using OctofoxGames.WildWoods.Actor.Character;
using OctofoxGames.WildWoods.Actor.Character.States.Groups.Alive;
using OctofoxGames.WildWoods.Actor.Character.States.Groups.Alive.Controllable;
using OctofoxGames.WildWoods.Interaction.Collectable;
using OctofoxGames.WildWoods.Interaction.Collectable.Throwing;
using OctofoxGames.WildWoods.Interaction.Collectable.Throwing.ThrowTargetFinder;
using OctofoxGames.WildWoods.Inventory;
using OctofoxGames.WildWoods.Scenes.Game;
using OctofoxGames.WildWoods.Utils.Animation;
using UnityEngine;

namespace WildWoodsSmoothNet
{
    // Client: show our own pickups and throws at once instead of after the round trip to the host.
    // Only the picture is predicted. The host still decides, and what it refuses goes back where it was.
    internal static class Items
    {
        private delegate Vector3 DestinationFunc(Throwable t, Vector3 origin, Vector3 direction, float distance, float radius,
            float height, IBezierCurveMovementConfig config);

        private static readonly Action<Collectable> UpdateParenting = Method<Action<Collectable>>(typeof(Collectable), "UpdateParenting");
        private static readonly Action<Collectable> UpdateLocalPosition = Method<Action<Collectable>>(typeof(Collectable), "UpdateLocalPosition");
        private static readonly Action<Collectable> ResetParenting = Method<Action<Collectable>>(typeof(Collectable), "ResetParenting");
        internal static readonly Action<Collectable, Transform> SetParenting = Method<Action<Collectable, Transform>>(typeof(Collectable), "SetParenting");
        internal static readonly Action<Collectable, Vector3> SetLocalPosition = Method<Action<Collectable, Vector3>>(typeof(Collectable), "SetLocalPosition");
        private static readonly DestinationFunc CalculateDestination = Method<DestinationFunc>(typeof(Throwable), "CalculateDestination");
        private static readonly Func<BezierCurveMovement, Vector3> PositionRender = Method<Func<BezierCurveMovement, Vector3>>(typeof(BezierCurveMovement), "CalculatePositionRender");
        private static readonly Action<BezierCurveMovement> ClearLocalCurve = Method<Action<BezierCurveMovement>>(typeof(BezierCurveMovement), "ClearLocallyPredictedCurve");
        private static readonly Func<BezierCurveMovement, int> NetStart = Getter<Func<BezierCurveMovement, int>>(typeof(BezierCurveMovement), "StartTick");
        private static readonly Func<BezierCurveMovement, int> NetEnd = Getter<Func<BezierCurveMovement, int>>(typeof(BezierCurveMovement), "TargetTick");
        private static readonly Func<BezierCurveMovement, BezierCurve> NetCurve = Getter<Func<BezierCurveMovement, BezierCurve>>(typeof(BezierCurveMovement), "Curve");
        private static readonly Action<ThrowTargetFinder, Throwable> SetThrowable =
            AccessTools.MethodDelegate<Action<ThrowTargetFinder, Throwable>>(AccessTools.PropertySetter(typeof(ThrowTargetFinder), "Throwable"));

        private static readonly Action<ThrowTargetFinder, ThrowTarget> SetTarget = Method<Action<ThrowTargetFinder, ThrowTarget>>(typeof(ThrowTargetFinder), "SetTarget");
        private static readonly Func<ThrowTargetFinder, TickTimer> GetGrace = Getter<Func<ThrowTargetFinder, TickTimer>>(typeof(ThrowTargetFinder), "GraceTimer");
        private static readonly Action<ThrowTargetFinder, TickTimer> SetGrace =
            AccessTools.MethodDelegate<Action<ThrowTargetFinder, TickTimer>>(AccessTools.PropertySetter(typeof(ThrowTargetFinder), "GraceTimer"));
        private static readonly Func<Interactor, Button, bool, Interactable> TargetOf =
            AccessTools.MethodDelegate<Func<Interactor, Button, bool, Interactable>>(
                AccessTools.DeclaredMethod(typeof(Interactor), "GetTarget", new[] { typeof(Button), typeof(bool) }));

        private static readonly AccessTools.FieldRef<BezierCurveMovement, int> LocalStart = AccessTools.FieldRefAccess<BezierCurveMovement, int>("locallyPredictedStartTick");
        private static readonly AccessTools.FieldRef<BezierCurveMovement, int> LocalEnd = AccessTools.FieldRefAccess<BezierCurveMovement, int>("locallyPredictedTargetTick");
        private static readonly AccessTools.FieldRef<BezierCurveMovement, BezierCurve> LocalCurve = AccessTools.FieldRefAccess<BezierCurveMovement, BezierCurve>("locallyPredictedCurve");
        internal static readonly AccessTools.FieldRef<Collectable, CollectableRarityVisuals> Visuals = AccessTools.FieldRefAccess<Collectable, CollectableRarityVisuals>("rarityVisuals");
        internal static readonly AccessTools.FieldRef<Collectable, Transform> VisualRoot = AccessTools.FieldRefAccess<Collectable, Transform>("visualRoot");
        private static readonly AccessTools.FieldRef<Character, BaseInventory> Inventory = AccessTools.FieldRefAccess<Character, BaseInventory>("inventory");
        private static readonly AccessTools.FieldRef<Character, ThrowTargetFinder> Finder = AccessTools.FieldRefAccess<Character, ThrowTargetFinder>("throwTargetFinder");
        private static readonly AccessTools.FieldRef<Character, Interactor> Hands = AccessTools.FieldRefAccess<Character, Interactor>("interactor");
        private static readonly AccessTools.FieldRef<Character, GameNetworkPlayer> Input = AccessTools.FieldRefAccess<Character, GameNetworkPlayer>("input");
        private static readonly AccessTools.FieldRef<OctofoxGames.WildWoods.Actor.ActorEntity, Animator> Anim = AccessTools.FieldRefAccess<OctofoxGames.WildWoods.Actor.ActorEntity, Animator>("animator");

        private sealed class Pick
        {
            public Collectable Item;
            public NetworkId Id;
            public BaseInventory Inventory;
            public uint PredictionId;
            public float Deadline;
        }

        private enum Phase
        {
            Pending,    // the host has not answered yet
            Confirmed,  // the host threw it too, its curve is shown on our clock
            Cooldown    // caught or picked up, only waiting to drop our curve
        }

        private sealed class Flight
        {
            public Throwable Item;
            public Collectable Collectable;
            public NetworkId Id;
            public BaseInventory From;
            public ThrowTarget Target;
            public Vector3 Start;
            public float Height;
            public float Distance;
            public BezierCurve Curve;
            public int StartTick;
            public int HostStartTick;
            public float Deadline;
            public Phase Phase;
            public bool JustConfirmed;
            public Vector3 LastPosition;
            public Vector3 Offset;
        }

        private static readonly Dictionary<Collectable, Pick> picks = new Dictionary<Collectable, Pick>();
        private static readonly Dictionary<BezierCurveMovement, Flight> flights = new Dictionary<BezierCurveMovement, Flight>();
        private static readonly Dictionary<CollectableRarityVisuals, float> soundPlayed = new Dictionary<CollectableRarityVisuals, float>();
        private static readonly List<Collectable> donePicks = new List<Collectable>();
        private static readonly List<BezierCurveMovement> doneFlights = new List<BezierCurveMovement>();

        internal static int PicksShown, PicksConfirmed, PicksRefused, ThrowsShown, ThrowsConfirmed, ThrowsRefused;
        internal static float MaxThrowShift;

        private static T Method<T>(Type type, string name) where T : Delegate
        {
            return AccessTools.MethodDelegate<T>(AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.Name, name));
        }

        private static T Getter<T>(Type type, string name) where T : Delegate
        {
            return AccessTools.MethodDelegate<T>(AccessTools.PropertyGetter(type, name) ?? throw new MissingMethodException(type.Name, name));
        }

        internal static bool Alive(NetworkBehaviour b)
        {
            return b != null && b.Object != null && b.Object.IsValid;
        }

        // How long to wait for the host's answer before putting the item back
        internal static float AnswerTime(NetworkRunner runner)
        {
            double rtt = Math.Max(0, Diag.Rtt(runner, runner.LocalPlayer)) / 1000.0;
            return Mathf.Clamp((float)rtt * 2f + 0.25f, 0.4f, 1.5f);
        }

        internal static string TakeLog()
        {
            string s = string.Format("pickups shown at once {0} (confirmed {1}, refused {2}), throws {3} (confirmed {4}, refused {5}, largest shift {6:F2} m)",
                PicksShown, PicksConfirmed, PicksRefused, ThrowsShown, ThrowsConfirmed, ThrowsRefused, MaxThrowShift);
            PicksShown = PicksConfirmed = PicksRefused = ThrowsShown = ThrowsConfirmed = ThrowsRefused = 0;
            MaxThrowShift = 0f;
            if (!StoringBroken) s += Storing.TakeLog();
            if (others.Count > 0)
            {
                s += ", other interactions:";
                foreach (var kv in others) s += " " + kv.Key + " " + kv.Value;
                others.Clear();
            }
            return s;
        }

        // ---- Button ----

        private static readonly Dictionary<string, int> others = new Dictionary<string, int>();
        private static readonly uint[] usedIds = new uint[8];
        private static readonly bool[] usedForHold = new bool[8];
        private static int usedNext;

        // The game has code that lets a client start an interaction at once, but on a client that code is never reached.
        // So the press that took an item also stayed in the queue and threw the item right away, until the host said otherwise.
        // Do what the host does in ControllableCharacterState before the state changes are checked.
        internal static void UseButton(Character actor)
        {
            Command cmd = actor.CommandQueue.CurrentCommand;
            if (!cmd.IsValid || cmd.button != Button.Primary || cmd.predictionId == 0)
            {
                return;
            }
            GameNetworkPlayer input = Input(actor);
            int used = Array.IndexOf(usedIds, cmd.predictionId);
            if (used >= 0)
            {
                // Resimulation brings the same press back
                input.ConsumeCommand(cmd, !usedForHold[used]);
                return;
            }
            Interactor hands = Hands(actor);
            if (!actor.Runner.IsForward || !Alive(hands) || !hands.UsesButton(Button.Primary))
            {
                return;
            }
            Interactable instantTarget = TargetOf(hands, Button.Primary, false);
            Interactable holdTarget = TargetOf(hands, Button.Primary, true);
            Interaction interaction = null;
            bool instant = instantTarget != null && instantTarget.TryGetInteractableInstantInteraction(Button.Primary, hands, out interaction);
            bool hold = holdTarget != null && holdTarget.HasHoldInteraction(Button.Primary, hands);
            bool pressed = (cmd.type & CommandType.Pressed) != 0;
            if (instant && (pressed || (cmd.type == CommandType.Started && !hold)))
            {
                if ((interaction is CollectableInteraction && Picking) || (!StoringBroken && Storing.On && Storing.Handles(interaction)))
                {
                    if (!hands.HandleCommand(cmd)) return;
                }
                else
                {
                    string name = interaction.GetType().Name;
                    others.TryGetValue(name, out int n);
                    others[name] = n + 1;
                }
            }
            else if (!instant && hold && cmd.type == CommandType.Started)
            {
                instant = false;
            }
            else
            {
                return;
            }
            usedIds[usedNext] = cmd.predictionId;
            usedForHold[usedNext] = !instant;
            usedNext = (usedNext + 1) % usedIds.Length;
            input.ConsumeCommand(cmd, instant);
        }

        // ---- Pickup ----

        internal static bool IsPickPending(Collectable item)
        {
            return picks.Count > 0 && item != null && picks.ContainsKey(item);
        }

        private static int PendingPicks(BaseInventory inv)
        {
            int n = 0;
            foreach (var p in picks.Values)
            {
                // The item can be gone already, its networked fields must not be read then
                if (p.Inventory == inv && Alive(p.Item) && !p.Item.IsCollected) n++;
            }
            return n;
        }

        internal static BaseInventory InventoryOf(Character actor) => Inventory(actor);

        // A pickup or a throw from these hands the host has not answered yet
        internal static bool Unanswered(BaseInventory inv)
        {
            if (PendingPicks(inv) > 0) return true;
            foreach (var f in flights.Values)
            {
                if (f.Phase == Phase.Pending && f.From == inv) return true;
            }
            return false;
        }

        private static int Ahead(BaseInventory inv) => StoringBroken ? 0 : Storing.Change(inv);

        internal static void BeginPick(CollectableInteraction interaction, Interactor interactor, uint predictionId)
        {
            Collectable item = interaction.Collectable;
            if (!Alive(item) || item.IsCollected || picks.ContainsKey(item) || !interactor.TryGetComponent<BaseInventory>(out var inv) || !Alive(inv))
            {
                return;
            }
            int pending = PendingPicks(inv);
            int index = Mathf.Max(0, inv.Items.Count + pending + Ahead(inv));
            if (!inv.CanAdd(item) || index >= inv.InventoryCapacity || (pending > 0 && item.CollectableConfig.isHuge)
                || !inv.TryGetCollectableContainer(index, out var hand))
            {
                return;
            }
            if (item.TryGetComponent<BezierCurveMovement>(out var movement) && flights.TryGetValue(movement, out var flight))
            {
                flight.Phase = Phase.Cooldown;
            }
            picks[item] = new Pick
            {
                Item = item,
                Id = item.Object.Id,
                Inventory = inv,
                PredictionId = predictionId,
                Deadline = Time.unscaledTime + AnswerTime(item.Runner)
            };
            SetParenting(item, hand);
            SetLocalPosition(item, inv.GetVisualLocalPosition(index));
            var visuals = Visuals(item);
            if (visuals != null && inv.PlayCollectSound)
            {
                visuals.PlayCollected();
                soundPlayed[visuals] = Time.unscaledTime + 2f;
            }
            visuals?.StopDrop();
            PicksShown++;
        }

        internal static void RejectPick(CollectableInteraction interaction, uint predictionId)
        {
            Collectable item = interaction.Collectable;
            if (item != null && picks.TryGetValue(item, out var p) && p.PredictionId == predictionId)
            {
                EndPick(p);
                picks.Remove(item);
            }
        }

        private static void EndPick(Pick p)
        {
            if (p.Item.IsCollected && p.Item.CollectedBy == p.Inventory)
            {
                PicksConfirmed++;
                return;
            }
            PicksRefused++;
            var visuals = Visuals(p.Item);
            if (visuals != null) soundPlayed.Remove(visuals);
            UpdateParenting(p.Item);
            UpdateLocalPosition(p.Item);
            if (visuals != null && !p.Item.IsCollected) visuals.PlayDrop();
        }

        // The sound already played with the prediction, skip the one that comes with the host's answer
        internal static bool SkipSound(CollectableRarityVisuals visuals)
        {
            if (soundPlayed.Count == 0 || !soundPlayed.TryGetValue(visuals, out float until))
            {
                return false;
            }
            soundPlayed.Remove(visuals);
            return Time.unscaledTime < until;
        }

        // ---- Throw ----

        // The game looks for the item and the target only on the host. A client never knew the item and learned the target
        // a whole ping later, so it drew the flight to a place the host did not throw to.
        // Same steps as ThrowTargetFinder.OnFixedUpdateNetworked, what is written here is rolled back with the host's next state.
        internal static void FindThrowable(Character actor)
        {
            ThrowTargetFinder finder = Finder(actor);
            BaseInventory inv = Inventory(actor);
            if (finder == null || !Alive(finder) || !Alive(inv))
            {
                return;
            }
            if (PendingPicks(inv) > 0)
            {
                // The host will throw the new item, and it is not ours to throw yet
                SetThrowable(finder, null);
                return;
            }
            Throwable found = null;
            ThrowTarget target = null;
            bool done = false;
            if (inv.TryGetAllItems(out var items) && GlobalNetworkBehaviour<GlobalThrowManager>.TryGet(out var manager))
            {
                float extra = actor.GetValue(actor.Config.AdditionalThrowDistanceModifiable);
                float hands = Hands(actor).Priority;
                foreach (Collectable item in items)
                {
                    if (!item.TryGetComponent<Throwable>(out var t) || (flights.TryGetValue(t, out var f) && f.Phase == Phase.Pending)
                        || (!StoringBroken && Storing.IsLeaving(item))) continue;
                    found = t;
                    if (!manager.TryGetTarget(inv.transform, t, finder.Config, out target, finder.HasTarget ? finder.Target.Priority : int.MinValue, extra, actor)) continue;
                    if (target.Priority > hands)
                    {
                        SetTarget(finder, target);
                        done = true;
                        break;
                    }
                    finder.ResetTarget();
                }
            }
            if (!done && found != null && target == null && finder.HasTarget && !GetGrace(finder).IsRunning)
            {
                SetGrace(finder, TickTimer.CreateFromSeconds(finder.Runner, finder.Config.AimGraceDuration));
            }
            SetThrowable(finder, found);
            if (found == null || !found.IsPassable || (finder.HasTarget && GetGrace(finder).Expired(finder.Runner)))
            {
                finder.ResetTarget();
            }
        }

        internal static void BeginThrow(Character actor)
        {
            ThrowTargetFinder finder = Finder(actor);
            Throwable t = finder == null ? null : finder.Throwable;
            if (!Alive(t) || !t.Object.HasInputAuthority || t.Object.HasStateAuthority || !t.TryGetComponent<Collectable>(out var item)
                || !item.IsCollected || (flights.TryGetValue(t, out var old) && old.Phase == Phase.Pending))
            {
                return;
            }
            var f = new Flight
            {
                Item = t,
                Collectable = item,
                Id = t.Object.Id,
                From = item.CollectedBy,
                Start = item.CollectedBy.PositionNetworked + Vector3.up * item.IndexInInventory,
                StartTick = t.Runner.Tick.Raw,
                Deadline = Time.unscaledTime + AnswerTime(t.Runner)
            };
            Transform visual = VisualRoot(item);
            Vector3 hand = visual != null ? visual.position : f.Start;
            float extra = actor.GetValue(actor.Config.AdditionalThrowDistanceModifiable);

            ResetParenting(item);
            if (t.NetworkTransform.InterpolationTarget == null)
            {
                UpdateParenting(item);
                return;
            }

            // Same numbers as Throwable.Throw on the host
            if (finder.HasTarget)
            {
                ThrowConfig cfg = finder.Config.ThrowTargetedConfig;
                f.Target = finder.Target;
                f.Height = cfg.height;
                f.Distance = (cfg.distance + extra) * t.Config.ThrowDistanceTargetedModifier;
                f.Curve = CurveTo(f, f.Target.PositionNetworked);
                float speed = f.Distance / cfg.Duration(actor.ModifierManager);
                t.Setup((f.Start - f.Target.PositionNetworked).magnitude / speed, f.Curve);
            }
            else
            {
                ThrowConfig cfg = finder.Config.ThrowForwardConfig;
                Vector3 dir = Input(actor).LookDirectionRaw;
                if (dir.sqrMagnitude <= 0.0001f) dir = actor.transform.forward;
                dir = dir.normalized;
                float distance = (cfg.distance + extra) * t.Config.ThrowDistanceModifier;
                Vector3 end = CalculateDestination(t, f.Start, dir, distance, 0.15f, cfg.height, t.Config)
                    .ClosestPointOnNavMeshWithFilter(cfg.NavMeshQueryFilter);
                if (Vector3.Distance(f.Start.XOZ(), end.XOZ()) > distance + 0.5f)
                {
                    end = CalculateDestination(t, f.Start, dir, distance * 0.5f, 0.15f, cfg.height, t.Config)
                        .ClosestPointOnNavMeshWithFilter(cfg.NavMeshQueryFilter);
                }
                t.Setup(f.Start, end, cfg.Duration(actor.ModifierManager), cfg.height);
                f.Curve = LocalCurve(t);
            }
            if (LocalStart(t) != f.StartTick)
            {
                // Setup refused, leave the item in the hand as the game does
                UpdateParenting(item);
                UpdateLocalPosition(item);
                return;
            }
            f.Offset = hand - f.Start;
            f.LastPosition = hand;
            flights[t] = f;
            finder.ResetTarget();
            ThrowsShown++;
        }

        private static BezierCurve CurveTo(Flight f, Vector3 target)
        {
            // Throwable.CreateBezier
            float flat = Vector3.Distance(f.Start.XOZ(), target.XOZ());
            Vector3 mid = (f.Start.XOZ() + target.XOZ()) / 2f;
            mid.y += f.Height * (f.Distance > Mathf.Epsilon ? flat / f.Distance : 0f);
            return new BezierCurve(f.Start, mid, target);
        }

        internal static bool TryGetPendingCurve(Throwable t, out BezierCurve curve)
        {
            if (flights.Count > 0 && flights.TryGetValue(t, out var f) && f.Phase == Phase.Pending)
            {
                curve = Alive(f.Target) ? CurveTo(f, f.Target.VisualPosition) : f.Curve;
                return true;
            }
            curve = default;
            return false;
        }

        internal static void BeforeRender(BezierCurveMovement m)
        {
            if (flights.Count == 0 || !flights.TryGetValue(m, out var f) || !Alive(m))
            {
                return;
            }
            if (f.Phase == Phase.Pending)
            {
                if (!f.Collectable.IsCollected)
                {
                    f.HostStartTick = NetStart(m);
                    if (f.HostStartTick < f.StartTick - 60)
                    {
                        // Left the hand some other way, not by a throw
                        Forget(f);
                        return;
                    }
                    f.Phase = Phase.Confirmed;
                    f.JustConfirmed = true;
                    ThrowsConfirmed++;
                    FollowHost(m);
                }
                else if (f.Collectable.CollectedBy != f.From || Time.unscaledTime > f.Deadline)
                {
                    ThrowsRefused++;
                    Forget(f);
                    UpdateParenting(f.Collectable);
                    UpdateLocalPosition(f.Collectable);
                }
                return;
            }
            // Thrown again by somebody, or the delayed timeline has passed the landing too: the game can take over
            if (NetStart(m) != f.HostStartTick || m.Runner.InterpolationRenderTime / m.Runner.DeltaTime >= NetEnd(m))
            {
                Forget(f);
                return;
            }
            if (f.Phase == Phase.Confirmed)
            {
                if (f.Collectable.IsCollected) f.Phase = Phase.Cooldown;
                else FollowHost(m);
            }
        }

        private static void FollowHost(BezierCurveMovement m)
        {
            LocalStart(m) = NetStart(m);
            LocalEnd(m) = NetEnd(m);
            LocalCurve(m) = NetCurve(m);
        }

        private static void Forget(Flight f)
        {
            ClearLocalCurve(f.Item);
            flights.Remove(f.Item);
        }

        internal static void AfterRender(BezierCurveMovement m)
        {
            if (flights.Count == 0 || !flights.TryGetValue(m, out var f) || f.Phase == Phase.Cooldown || !Alive(m))
            {
                return;
            }
            Transform target = f.Item.NetworkTransform.InterpolationTarget;
            if (target == null)
            {
                return;
            }
            Vector3 pos = PositionRender(m);
            if (f.JustConfirmed)
            {
                f.JustConfirmed = false;
                // Even when the host threw elsewhere the item bends to its path, a jump looks worse
                f.Offset = f.LastPosition - pos;
                float shift = f.Offset.magnitude;
                if (shift > MaxThrowShift) MaxThrowShift = shift;
                if (shift > 20f) f.Offset = Vector3.zero;
            }
            f.Offset *= Mathf.Exp(-12f * Time.deltaTime);
            f.LastPosition = pos + f.Offset;
            target.position = f.LastPosition;
        }

        // ---- Shared ----

        // What the hands look like now: 1 carrying, 0 empty, -1 nothing predicted, leave it to the game
        internal static int CarryOverride(Character actor)
        {
            if (picks.Count == 0 && flights.Count == 0 && StoringBroken)
            {
                return -1;
            }
            BaseInventory inv = Inventory(actor);
            if (!Alive(inv))
            {
                return -1;
            }
            int change = PendingPicks(inv) + Ahead(inv);
            foreach (var f in flights.Values)
            {
                if (f.Phase == Phase.Pending && f.From == inv) change--;
            }
            return change == 0 ? -1 : inv.Items.Count + change > 0 ? 1 : 0;
        }

        internal static void SetCarry(Character actor, bool carry)
        {
            Anim(actor).SetBool(PlayerAnimatorParameter.Carry, carry);
        }

        internal static void Update()
        {
            if (picks.Count > 0)
            {
                donePicks.Clear();
                foreach (var kv in picks)
                {
                    Pick p = kv.Value;
                    if (!Alive(p.Item) || p.Item.Object.Id != p.Id)
                    {
                        donePicks.Add(kv.Key);
                    }
                    else if (p.Item.IsCollected || Time.unscaledTime > p.Deadline)
                    {
                        EndPick(p);
                        donePicks.Add(kv.Key);
                    }
                }
                foreach (var d in donePicks) picks.Remove(d);
            }
            if (flights.Count > 0)
            {
                doneFlights.Clear();
                foreach (var kv in flights)
                {
                    if (!Alive(kv.Value.Item) || kv.Value.Item.Object.Id != kv.Value.Id) doneFlights.Add(kv.Key);
                }
                foreach (var d in doneFlights) flights.Remove(d);
            }
            if (picks.Count == 0 && flights.Count == 0 && soundPlayed.Count > 32) soundPlayed.Clear();
        }

        // A prediction must never break the game's own code. One failure drops what is in progress, repeated ones switch the part off.
        internal static void Guard(string where, Exception e)
        {
            failures++;
            Broken = failures >= 5;
            Plugin.Log.LogError("Items, " + where + (Broken ? ", switched off: " : ", started over: ") + e);
            foreach (var p in picks.Values) PutBack(p.Item);
            foreach (var f in flights.Values)
            {
                try { ClearLocalCurve(f.Item); }
                catch { }
                PutBack(f.Collectable);
            }
            picks.Clear();
            flights.Clear();
            if (Broken && !StoringBroken) Storing.Clear();
        }

        internal static void PutBack(Collectable item)
        {
            try
            {
                if (!Alive(item)) return;
                UpdateParenting(item);
                UpdateLocalPosition(item);
            }
            catch
            {
            }
        }

        private static int failures;

        internal static bool Broken;

        // Put, take and drop, see Storing
        internal static bool StoringBroken;

        internal static bool Picking => !Broken && Plugin.PredictPickup.Value;

        internal static bool Throwing => !Broken && Plugin.PredictThrow.Value;
    }

    // Runs before the state changes of the same tick, as on the host
    [HarmonyPatch(typeof(StateNode), "FixedUpdatePredictedStateMachine")]
    internal static class UseButtonPatch
    {
        private static void Prefix(StateNode __instance)
        {
            if (!(__instance is ControllableCharacterState state) || !(Items.Picking || Items.Throwing)) return;
            try { Items.UseButton(state.Actor); }
            catch (Exception e) { Items.Guard("button", e); }
        }
    }

    [HarmonyPatch(typeof(Interaction), "PredictStatus")]
    internal static class PickPredictPatch
    {
        private static void Postfix(Interaction __instance, Interactor interactor, InteractionStatus status, uint predictionId)
        {
            if (status != InteractionStatus.ImmediatelyComplete || !Items.Picking || !(__instance is CollectableInteraction c)) return;
            try { Items.BeginPick(c, interactor, predictionId); }
            catch (Exception e) { Items.Guard("pickup", e); }
        }
    }

    [HarmonyPatch(typeof(Interaction), "RejectPrediction")]
    internal static class PickRejectPatch
    {
        private static void Postfix(Interaction __instance, uint predictionId)
        {
            if (Items.Broken || !(__instance is CollectableInteraction c)) return;
            try { Items.RejectPick(c, predictionId); }
            catch (Exception e) { Items.Guard("pickup refusal", e); }
        }
    }

    // An item already shown in the hand must not be offered again while the host is answering
    [HarmonyPatch(typeof(CollectableInteraction), "CanInteract")]
    internal static class PickTargetPatch
    {
        private static void Postfix(CollectableInteraction __instance, ref bool __result)
        {
            if (__result && Items.IsPickPending(__instance.Collectable)) __result = false;
        }
    }

    [HarmonyPatch(typeof(CollectableRarityVisuals), "PlayCollected")]
    internal static class PickSoundPatch
    {
        private static bool Prefix(CollectableRarityVisuals __instance)
        {
            return !Items.SkipSound(__instance);
        }
    }

    [HarmonyPatch(typeof(ControllableCharacterState), "OnFixedUpdatePredicted")]
    internal static class ThrowFinderPatch
    {
        private static void Postfix(ControllableCharacterState __instance)
        {
            if (!Items.Throwing) return;
            try { Items.FindThrowable(__instance.Actor); }
            catch (Exception e) { Items.Guard("throwable search", e); }
        }
    }

    [HarmonyPatch(typeof(ThrowCharacterState), "OnEnterPredicted")]
    internal static class ThrowPredictPatch
    {
        private static void Postfix(ThrowCharacterState __instance)
        {
            if (!Items.Throwing || !__instance.Runner.IsForward) return;
            try { Items.BeginThrow(__instance.Actor); }
            catch (Exception e) { Items.Guard("throw", e); }
        }
    }

    [HarmonyPatch(typeof(Throwable), "GetRenderCurve")]
    internal static class ThrowCurvePatch
    {
        private static void Postfix(Throwable __instance, ref BezierCurve __result)
        {
            if (Items.TryGetPendingCurve(__instance, out var curve)) __result = curve;
        }
    }

    [HarmonyPatch(typeof(BezierCurveMovement), "Render")]
    internal static class ThrowRenderPatch
    {
        private static void Prefix(BezierCurveMovement __instance)
        {
            try { Items.BeforeRender(__instance); }
            catch (Exception e) { Items.Guard("flight", e); }
        }

        private static void Postfix(BezierCurveMovement __instance)
        {
            try { Items.AfterRender(__instance); }
            catch (Exception e) { Items.Guard("flight picture", e); }
        }
    }

    [HarmonyPatch(typeof(MovementCharacterState), "UpdateCarryAnimatorParameter")]
    internal static class CarryPatch
    {
        private static void Postfix(MovementCharacterState __instance)
        {
            int carry = Items.CarryOverride(__instance.Actor);
            if (carry >= 0) Items.SetCarry(__instance.Actor, carry == 1);
        }
    }
}
