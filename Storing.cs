using System;
using System.Collections.Generic;
using Fusion;
using HarmonyLib;
using OctofoxGames.Core.Interaction;
using OctofoxGames.Core.Manager;
using OctofoxGames.Core.StateMachine;
using OctofoxGames.Core.Utils;
using OctofoxGames.Core.Utils.Extensions;
using OctofoxGames.Core.Utils.Fusion;
using OctofoxGames.WildWoods.Actor.Character;
using OctofoxGames.WildWoods.Actor.Character.States.Groups.Alive.Controllable;
using OctofoxGames.WildWoods.Interaction.Collectable;
using OctofoxGames.WildWoods.Interaction.Collectable.Throwing;
using OctofoxGames.WildWoods.Interaction.Storage;
using OctofoxGames.WildWoods.Inventory;
using OctofoxGames.WildWoods.Managers.GlobalBuffManager;
using UnityEngine;

namespace WildWoodsSmoothNet
{
    // Client: show at once an item put into a storage, taken from it or dropped on the ground.
    // As with pickups only the picture is ahead, the host decides.
    internal static class Storing
    {
        private static readonly Func<PutIntoStorageInteraction, IStorage> PutStorage = Getter<Func<PutIntoStorageInteraction, IStorage>>(typeof(PutIntoStorageInteraction), "Storage");
        private static readonly Func<TakeFromStorageInteraction, IStorage> TakeStorage = Getter<Func<TakeFromStorageInteraction, IStorage>>(typeof(TakeFromStorageInteraction), "Storage");
        private static readonly AccessTools.FieldRef<GlobalStorage, StorageConfig> GlobalConfig = AccessTools.FieldRefAccess<GlobalStorage, StorageConfig>("config");
        private static readonly AccessTools.FieldRef<GlobalStorage, PredictedVisualState<int>> GlobalAmount = AccessTools.FieldRefAccess<GlobalStorage, PredictedVisualState<int>>("visualState");
        private static readonly AccessTools.FieldRef<LocalStorage, PredictedVisualState<int>> LocalAmount = AccessTools.FieldRefAccess<LocalStorage, PredictedVisualState<int>>("visualState");
        private static readonly AccessTools.FieldRef<CollectableRarityVisuals, RarityVisualSet[]> Sets = AccessTools.FieldRefAccess<CollectableRarityVisuals, RarityVisualSet[]>("rarityVisuals");
        private static readonly AccessTools.FieldRef<Collectable, CollectableConfig> PrefabConfig = AccessTools.FieldRefAccess<Collectable, CollectableConfig>("collectableConfig");
        private static readonly AccessTools.FieldRef<JumpingCharacterState, GlobalBuffConfig> KeepSmall = AccessTools.FieldRefAccess<JumpingCharacterState, GlobalBuffConfig>("squirrelBuffT3");

        // An item that has left the hands on our screen, but not yet on the host
        private sealed class Leaving
        {
            public Collectable Item;
            public NetworkId Id;
            public BaseInventory From;
            public IStorage Storage;        // null: dropped on the ground
            public bool AmountShown;
            public uint PredictionId;
            public float Deadline;
            public Transform Ground;
        }

        // An item that is in the hands on our screen, while the host has not even made it yet
        private sealed class Coming
        {
            public BaseInventory To;
            public IStorage Storage;
            public bool AmountShown;
            public uint PredictionId;
            public float Deadline;
            public GameObject Ghost;
            public readonly HashSet<NetworkId> Had = new HashSet<NetworkId>();
        }

        // Dropped on the host too. The delayed picture of the item is still in the hands for a moment, hold it on the ground
        private sealed class Settling
        {
            public Collectable Item;
            public NetworkId Id;
            public Vector3 Position;
            public float Since;
        }

        private const float SettleTime = 0.35f;

        private static readonly Dictionary<Collectable, Leaving> leaving = new Dictionary<Collectable, Leaving>();
        private static readonly List<Settling> settling = new List<Settling>();
        private static readonly List<Leaving> done = new List<Leaving>();
        private static readonly Dictionary<CollectableRarityVisuals, float> dropPlayed = new Dictionary<CollectableRarityVisuals, float>();
        private static Coming coming;
        private static int failures;

        private static int puts, putsRefused, takes, takesRefused, drops, dropsRefused;

        internal static bool On => !Items.StoringBroken && !Items.Broken && Plugin.PredictStorage.Value;

        private static T Getter<T>(Type type, string name) where T : Delegate
        {
            return AccessTools.MethodDelegate<T>(AccessTools.PropertyGetter(type, name) ?? throw new MissingMethodException(type.Name, name));
        }

        internal static string TakeLog()
        {
            string s = string.Format(", put into a storage {0} (refused {1}), taken from it {2} (refused {3}), dropped {4} (refused {5})",
                puts, putsRefused, takes, takesRefused, drops, dropsRefused);
            puts = putsRefused = takes = takesRefused = drops = dropsRefused = 0;
            return s;
        }

        // The torch from a storage goes to the weapon slot and not to the hands, the game does that one itself
        internal static bool Handles(Interaction i) => i is PutIntoStorageInteraction || i.GetType() == typeof(TakeFromStorageInteraction);

        internal static bool IsLeaving(Collectable item) => leaving.Count > 0 && item != null && leaving.ContainsKey(item);

        // How many items the hands are ahead of the host's list
        internal static int Change(BaseInventory inv)
        {
            int n = coming != null && coming.To == inv ? 1 : 0;
            foreach (var l in leaving.Values)
            {
                if (l.From == inv && StillHeld(l)) n--;
            }
            return n;
        }

        private static bool Same(Leaving l) => Items.Alive(l.Item) && l.Item.Object.Id == l.Id;

        private static bool StillHeld(Leaving l) => Same(l) && l.Item.IsCollected && l.Item.CollectedBy == l.From;

        // The last item that is still in the hands on our screen
        private static Collectable Top(BaseInventory inv)
        {
            for (int i = inv.Items.Count - 1; i >= 0; i--)
            {
                Collectable item = inv.Items[i];
                if (!Items.Alive(item)) return null;
                if (IsLeaving(item)) continue;
                return item;
            }
            return null;
        }

        private static bool StorageBusy(IStorage storage)
        {
            if (coming != null && coming.Storage == storage) return true;
            foreach (var l in leaving.Values)
            {
                if (l.Storage == storage) return true;
            }
            return false;
        }

        // ---- Put ----

        internal static void BeginPut(PutIntoStorageInteraction interaction, Interactor interactor, uint predictionId)
        {
            // With something else still unanswered the host may take another item, better to wait for it
            if (!interactor.TryGetComponent<BaseInventory>(out var inv) || !Items.Alive(inv) || coming != null || Items.Unanswered(inv)) return;
            Collectable item = Top(inv);
            interactor.TryGetComponent<Character>(out var character);
            if (item == null || !StorageDepositRules.TryGetDepositStorage(PutStorage(interaction), item, character, out IStorage storage)) return;
            var l = Add(item, inv, predictionId);
            l.Storage = storage;
            // The game compares the shown number with one change of the host, a second one on top would make it jump
            if (!OtherAt(storage, l))
            {
                if (storage is GlobalStorage g) l.AmountShown = g.Add(item, interaction.Type);
                else if (storage is LocalStorage s) l.AmountShown = s.Add(item);
            }
            Hide(item);
            puts++;
        }

        private static bool OtherAt(IStorage storage, Leaving mine)
        {
            foreach (var l in leaving.Values)
            {
                if (l != mine && l.Storage == storage) return true;
            }
            return false;
        }

        private static Leaving Add(Collectable item, BaseInventory inv, uint predictionId)
        {
            var l = new Leaving
            {
                Item = item,
                Id = item.Object.Id,
                From = inv,
                PredictionId = predictionId,
                Deadline = Time.unscaledTime + Items.AnswerTime(item.Runner)
            };
            leaving[item] = l;
            return l;
        }

        // By size and not by switching off: the game does not return a switched off picture to its item
        private static void Hide(Collectable item)
        {
            Transform visual = Items.VisualRoot(item);
            if (visual != null) visual.localScale = Vector3.zero;
        }

        // ---- Take ----

        internal static void BeginTake(TakeFromStorageInteraction interaction, Interactor interactor, uint predictionId)
        {
            if (!interactor.TryGetComponent<BaseInventory>(out var inv) || !Items.Alive(inv) || coming != null || Change(inv) != 0 || Items.Unanswered(inv)) return;
            IStorage storage = TakeStorage(interaction);
            int rarity = storage is GlobalStorage g ? GlobalConfig(g).minTakeAmountRarity : 0;
            if (storage == null || !storage.TryGetCollectableConfig(out var config, rarity) || !inv.CanAdd(config)
                || !inv.TryGetCollectableContainer(inv.Items.Count, out var hand)) return;
            GameObject ghost = MakeGhost(config);
            if (ghost == null) return;
            var c = new Coming
            {
                To = inv,
                Storage = storage,
                PredictionId = predictionId,
                Deadline = Time.unscaledTime + Items.AnswerTime(interaction.Runner),
                Ghost = ghost
            };
            foreach (Collectable item in inv.Items)
            {
                if (Items.Alive(item)) c.Had.Add(item.Object.Id);
            }
            ghost.transform.SetParent(hand, false);
            ghost.transform.localRotation = Quaternion.identity;
            ghost.transform.localPosition = inv.GetVisualLocalPosition(inv.Items.Count);
            Vector3 scale = hand.lossyScale;
            ghost.transform.localScale = new Vector3(Inverse(scale.x), Inverse(scale.y), Inverse(scale.z));
            if (!StorageBusy(storage) && (storage is GlobalStorage || storage is LocalStorage)) c.AmountShown = storage.TryRemove(config.storageAmount);
            coming = c;
            takes++;
        }

        private static float Inverse(float v) => Mathf.Approximately(v, 0f) ? 1f : 1f / v;

        // Only the model of the item, without any of its logic
        private static GameObject MakeGhost(CollectableConfig config)
        {
            NetworkPrefabTable table = NetworkProjectConfig.Global.PrefabTable;
            if (!table.TryGetId((Guid)config.prefab, out var id) || !table.TryGetPrefab(id, out var prefab) || prefab == null
                || !prefab.TryGetComponent<Collectable>(out var source) || source.NetworkTransform == null) return null;
            Transform root = source.NetworkTransform.InterpolationTarget;
            if (root == null) return null;
            GameObject shown = null;
            var others = new List<GameObject>();
            CollectableRarityVisuals visuals = Items.Visuals(source);
            RarityVisualSet[] sets = visuals == null ? null : Sets(visuals);
            if (sets != null && sets.Length > 0)
            {
                int rarity = sets[0].databaseRarityIndex;
                if (sets.Length > 1 && Singleton<GlobalCollectableStorageManager>.TryGet(out var manager)) rarity = manager.Database.GetRarity(PrefabConfig(source) ?? config);
                foreach (var set in sets)
                {
                    if (set == null || set.visualRoot == null) continue;
                    if (shown == null && set.databaseRarityIndex == rarity) shown = set.visualRoot;
                    else others.Add(set.visualRoot);
                }
            }
            GameObject ghost = null;
            foreach (MeshRenderer r in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (!r.enabled || !r.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null || !Visible(r.transform, root, shown, others)) continue;
                if (ghost == null) ghost = new GameObject("SmoothNet item");
                var part = new GameObject(r.name) { layer = r.gameObject.layer };
                part.transform.SetParent(ghost.transform, false);
                part.transform.localPosition = root.InverseTransformPoint(r.transform.position);
                part.transform.localRotation = Quaternion.Inverse(root.rotation) * r.transform.rotation;
                Vector3 size = r.transform.lossyScale, whole = root.lossyScale;
                part.transform.localScale = new Vector3(size.x * Inverse(whole.x), size.y * Inverse(whole.y), size.z * Inverse(whole.z));
                part.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                var copy = part.AddComponent<MeshRenderer>();
                copy.sharedMaterials = r.sharedMaterials;
                copy.shadowCastingMode = r.shadowCastingMode;
                copy.renderingLayerMask = r.renderingLayerMask;
            }
            return ghost;
        }

        private static bool Visible(Transform t, Transform root, GameObject shown, List<GameObject> others)
        {
            for (; t != null && t != root; t = t.parent)
            {
                if (t.gameObject == shown) continue;
                if (!t.gameObject.activeSelf || others.Contains(t.gameObject)) return false;
            }
            return true;
        }

        // ---- Drop ----

        // A jump lets go of everything, the button only of the last item and only when it can't be thrown
        internal static void BeginDrop(Character actor, bool all, bool onlyHuge)
        {
            BaseInventory inv = Items.InventoryOf(actor);
            if (!Items.Alive(inv) || coming != null || Items.Unanswered(inv)) return;
            for (int n = inv.Items.Count; n > 0; n--)
            {
                Collectable item = Top(inv);
                CollectableConfig config = item == null ? null : item.CollectableConfig;
                if (config == null || (onlyHuge && !config.isHuge)) return;
                if (!all && item.TryGetComponent<Throwable>(out _)) return;
                Vector3 from = inv.PositionNetworked + Vector3.up * item.IndexInInventory;
                var l = Add(item, inv, 0);
                if (config.despawnOnDrop)
                {
                    Hide(item);
                }
                else
                {
                    l.Ground = new GameObject("SmoothNet drop").transform;
                    l.Ground.position = from.ClosestPointOnNavMeshWithFilter(config.NavMeshQueryFilter);
                    Items.SetParenting(item, l.Ground);
                    Items.SetLocalPosition(item, Vector3.zero);
                    var visuals = Items.Visuals(item);
                    if (visuals != null)
                    {
                        visuals.PlayDrop();
                        dropPlayed[visuals] = Time.unscaledTime + 2f;
                    }
                }
                drops++;
                if (!all) return;
            }
        }

        internal static bool KeepsSmall(JumpingCharacterState state)
        {
            GlobalBuffConfig buff = KeepSmall(state);
            return buff != null && buff.IsActive;
        }

        internal static bool SkipDrop(CollectableRarityVisuals visuals)
        {
            if (dropPlayed.Count == 0 || !dropPlayed.TryGetValue(visuals, out float until)) return false;
            dropPlayed.Remove(visuals);
            return Time.unscaledTime < until;
        }

        // ---- Answer ----

        internal static void Reject(uint predictionId)
        {
            if (predictionId == 0) return;
            if (coming != null && coming.PredictionId == predictionId) EndTake(false);
            foreach (var l in leaving.Values)
            {
                if (l.PredictionId != predictionId) continue;
                leaving.Remove(l.Item);
                if (StillHeld(l)) Refuse(l);
                return;
            }
        }

        private static void Refuse(Leaving l)
        {
            if (l.Storage != null) putsRefused++;
            else dropsRefused++;
            var visuals = Items.Visuals(l.Item);
            if (visuals != null && dropPlayed.Remove(visuals)) visuals.StopDrop();
            Items.PutBack(l.Item);
            if (l.AmountShown) ShowRealAmount(l.Storage);
            Remove(l.Ground);
        }

        private static void EndTake(bool given)
        {
            Coming c = coming;
            coming = null;
            if (c.Ghost != null) UnityEngine.Object.Destroy(c.Ghost);
            if (given) return;
            takesRefused++;
            if (c.AmountShown) ShowRealAmount(c.Storage);
        }

        private static void ShowRealAmount(IStorage storage)
        {
            if (storage is GlobalStorage g && Items.Alive(g)) GlobalAmount(g).ClearPrediction();
            else if (storage is LocalStorage s && Items.Alive(s)) LocalAmount(s).ClearPrediction();
        }

        private static void Remove(Transform ground)
        {
            // Never together with the item's picture, items are used again
            if (ground != null && ground.childCount == 0) UnityEngine.Object.Destroy(ground.gameObject);
        }

        internal static void Update()
        {
            if (coming != null)
            {
                if (!Items.Alive(coming.To)) EndTake(false);
                else if (Given(coming)) EndTake(true);
                else if (Time.unscaledTime > coming.Deadline) EndTake(false);
            }
            if (leaving.Count > 0)
            {
                done.Clear();
                foreach (var l in leaving.Values)
                {
                    if (!StillHeld(l) || Time.unscaledTime > l.Deadline) done.Add(l);
                }
                foreach (var l in done)
                {
                    leaving.Remove(l.Item);
                    if (StillHeld(l))
                    {
                        Refuse(l);
                        continue;
                    }
                    if (l.Ground == null) continue;
                    Vector3 position = l.Ground.position;
                    if (Same(l) && !l.Item.IsCollected)
                    {
                        Transform visual = Items.VisualRoot(l.Item);
                        if (visual != null && visual.parent == l.Ground) Items.PutBack(l.Item);
                        settling.Add(new Settling { Item = l.Item, Id = l.Id, Position = position, Since = Time.unscaledTime });
                    }
                    else if (Items.Alive(l.Item))
                    {
                        Transform visual = Items.VisualRoot(l.Item);
                        if (visual != null && visual.parent == l.Ground) Items.PutBack(l.Item);
                    }
                    else if (l.Item != null)
                    {
                        // The game is over, the item waits in the pool for the next one and needs its picture there
                        Transform visual = Items.VisualRoot(l.Item);
                        if (visual != null && visual.parent == l.Ground) visual.SetParent(l.Item.NetworkTransform.transform, false);
                    }
                    Remove(l.Ground);
                }
                done.Clear();
            }
            if (leaving.Count == 0 && dropPlayed.Count > 32) dropPlayed.Clear();
        }

        private static bool Given(Coming c)
        {
            foreach (Collectable item in c.To.Items)
            {
                if (Items.Alive(item) && !c.Had.Contains(item.Object.Id)) return true;
            }
            return false;
        }

        // After the game has placed the pictures
        internal static void LateUpdate()
        {
            for (int i = settling.Count - 1; i >= 0; i--)
            {
                Settling s = settling[i];
                float time = Time.unscaledTime - s.Since;
                if (time > SettleTime || !Items.Alive(s.Item) || s.Item.Object.Id != s.Id || s.Item.IsCollected || Items.IsPickPending(s.Item)
                    || s.Item.NetworkTransform.InterpolationTarget == null)
                {
                    settling.RemoveAt(i);
                    continue;
                }
                s.Item.NetworkTransform.InterpolationTarget.position = Vector3.Lerp(s.Position, s.Item.NetworkTransform.transform.position, Mathf.SmoothStep(0f, 1f, time / SettleTime));
            }
        }

        // One failure drops what is in progress, repeated ones switch the part off
        internal static void Guard(string where, Exception e)
        {
            failures++;
            Items.StoringBroken = failures >= 5;
            Plugin.Log.LogError("Storage, " + where + (Items.StoringBroken ? ", switched off: " : ", started over: ") + e);
            Clear();
        }

        internal static void Clear()
        {
            if (coming != null && coming.Ghost != null) UnityEngine.Object.Destroy(coming.Ghost);
            coming = null;
            foreach (var l in leaving.Values)
            {
                Items.PutBack(l.Item);
                Remove(l.Ground);
            }
            leaving.Clear();
            settling.Clear();
            dropPlayed.Clear();
        }
    }

    [HarmonyPatch(typeof(Interaction), "PredictStatus")]
    internal static class StorePredictPatch
    {
        private static void Postfix(Interaction __instance, Interactor interactor, InteractionStatus status, uint predictionId)
        {
            if (status != InteractionStatus.ImmediatelyComplete || !Storing.On || !Storing.Handles(__instance)) return;
            try
            {
                if (__instance is PutIntoStorageInteraction put) Storing.BeginPut(put, interactor, predictionId);
                else Storing.BeginTake((TakeFromStorageInteraction)__instance, interactor, predictionId);
            }
            catch (Exception e) { Storing.Guard("interaction", e); }
        }
    }

    [HarmonyPatch(typeof(Interaction), "RejectPrediction")]
    internal static class StoreRejectPatch
    {
        private static void Postfix(Interaction __instance, uint predictionId)
        {
            if (Items.StoringBroken || !Storing.Handles(__instance)) return;
            try { Storing.Reject(predictionId); }
            catch (Exception e) { Storing.Guard("refusal", e); }
        }
    }

    // The game's drop state does nothing on a client, so the common method is the only place to catch it
    [HarmonyPatch(typeof(StateNode), "OnEnterPredicted")]
    internal static class DropPredictPatch
    {
        private static void Postfix(StateNode __instance)
        {
            if (!(__instance is DropCharacterState state) || !Storing.On || !Items.Throwing || !state.Runner.IsForward) return;
            try { Storing.BeginDrop(state.Actor, false, false); }
            catch (Exception e) { Storing.Guard("drop", e); }
        }
    }

    [HarmonyPatch(typeof(JumpingCharacterState), "OnEnterPredicted")]
    internal static class JumpDropPatch
    {
        // Before the jump turns the character: the host still has the items where they were
        private static void Prefix(JumpingCharacterState __instance)
        {
            if (!Storing.On || !__instance.Runner.IsForward) return;
            try { Storing.BeginDrop(__instance.Actor, true, Storing.KeepsSmall(__instance)); }
            catch (Exception e) { Storing.Guard("jump", e); }
        }
    }

    [HarmonyPatch(typeof(CollectableRarityVisuals), "PlayDrop")]
    internal static class DropSoundPatch
    {
        private static bool Prefix(CollectableRarityVisuals __instance)
        {
            return !Storing.SkipDrop(__instance);
        }
    }
}
