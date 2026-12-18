using System.Collections.Generic;
using UnityEngine;

namespace cameraTools.Replay
{
    public class WorldStatePlayer
    {
        private readonly List<WorldEvent> _events;
        private readonly GhostManager _ghostManager;
        private int _eventIndex;

        // Real objects hidden during playback (Created events for objects still in world)
        private readonly Dictionary<ZDOID, ZNetView> _hiddenObjects = new Dictionary<ZDOID, ZNetView>();

        // Real objects whose visual state was overridden
        private readonly Dictionary<ZDOID, OriginalState> _overriddenObjects = new Dictionary<ZDOID, OriginalState>();

        // Lookup for real objects
        private readonly Dictionary<ZDOID, ZNetView> _zdoidLookup = new Dictionary<ZDOID, ZNetView>();

        // Track which world ghosts exist
        private readonly HashSet<ZDOID> _activeWorldGhosts = new HashSet<ZDOID>();

        // Pre-categorized ZDOIDs
        private readonly HashSet<ZDOID> _destroyedCategory = new HashSet<ZDOID>();  // existed before, destroyed during recording
        private readonly HashSet<ZDOID> _createdCategory = new HashSet<ZDOID>();    // created during recording, still exists

        private static readonly int Hash_State = Animator.StringToHash("state");

        // Real fires whose burning the recording changed: their fuel and switch before playback, put back at the end.
        private readonly Dictionary<ZDOID, (Fireplace Fire, (float Fuel, int State) Saved)> _fires = new();
        // True while SeekTo replays the events up to the new time: fires change without their flash and sound.
        private bool _seeking;

        private struct OriginalState
        {
            public float HealthFraction;
            public int State;
        }

        // Recorded scale of each object that was not placed at scale 1 (a blueprint's scaled skull or stump).
        private readonly Dictionary<ZDOID, Vector3> _scales = new Dictionary<ZDOID, Vector3>();

        public WorldStatePlayer(List<WorldEvent> events, GhostManager ghostManager, List<SceneObject>? scene = null)
        {
            // A copy: the scene objects below add events that are not part of the recording.
            _events = new List<WorldEvent>(events);
            _ghostManager = ghostManager;
            if (scene != null) AddSceneObjects(scene);
        }

        /// <summary>
        /// The recorder writes world events only for build pieces. A blueprint also holds objects with no build recipe (a
        /// giant skull, a treasure chest, a pickable) that a creative build places in the same way (odin #563). Their
        /// recorded scene data gives the time they appeared and went, their place and their scale: add Created and Destroyed
        /// events for them, so the overlay replay shows them at the moment they were placed, at their recorded scale.
        /// </summary>
        private void AddSceneObjects(List<SceneObject> scene)
        {
            var withEvents = new HashSet<ZDOID>();
            foreach (var evt in _events) withEvents.Add(new ZDOID(evt.ZdoUserID, evt.ZdoID));
            var package = new ZPackage();
            int added = 0;
            foreach (SceneObject item in scene)
            {
                if (item.States.Count == 0) continue;
                GameObject prefab = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(item.Prefab) : null;
                if (prefab == null) continue;
                var id = new ZDOID(item.User, item.Id);
                // Read the first recorded state into a scratch object id, so the live object's data is not touched.
                var scratch = new ZDO { m_uid = new ZDOID(SceneTimelinePlayer.ReplayOwner + 1, item.Id) };
                package.Load(item.States[0].Data);
                scratch.Deserialize(package);
                Vector3 scale = scratch.GetVec3(ZDOVars.s_scaleHash, Vector3.zero);
                if (scale == Vector3.zero)
                {
                    float scalar = scratch.GetFloat(ZDOVars.s_scaleScalarHash, 0f);
                    scale = scalar > 0f ? new Vector3(scalar, scalar, scalar) : Vector3.one;
                }
                Vector3 rotation = scratch.GetRotation().eulerAngles;
                ZDOExtraData.Release(scratch, scratch.m_uid);
                if (scale != Vector3.one) _scales[id] = scale;
                // Pieces have their own events; characters, drops and shots are replayed from the frames. An object that
                // moved (a falling log) is not a placed object.
                if (item.Created <= 0f || withEvents.Contains(id) || !IsPlacedObject(prefab) || Moved(item)) continue;
                _events.Add(new WorldEvent { Time = item.Created, Type = WorldEventType.Created, ZdoUserID = item.User, ZdoID = item.Id,
                    PrefabHash = item.Prefab, Position = item.States[0].Position, Rotation = rotation, HealthFraction = 1f });
                if (!float.IsPositiveInfinity(item.Destroyed))
                    _events.Add(new WorldEvent { Time = item.Destroyed, Type = WorldEventType.Destroyed, ZdoUserID = item.User, ZdoID = item.Id,
                        PrefabHash = item.Prefab, Position = item.States[0].Position, Rotation = rotation, HealthFraction = 1f });
                added++;
            }
            if (added == 0) return;
            // A stable sort keeps the recorded order of events at the same time.
            var sorted = new List<WorldEvent>(_events);
            _events.Clear();
            _events.AddRange(System.Linq.Enumerable.OrderBy(sorted, e => e.Time));
            cameraToolsPlugin.TemplateLogger.LogInfo($"[WorldStatePlayer] {added} placed objects with no build recipe added from the scene data");
        }

        private static bool Moved(SceneObject item)
        {
            foreach (SceneState state in item.States)
                if ((state.Position - item.States[0].Position).sqrMagnitude > 1e-4f) return true;
            return false;
        }

        private static bool IsPlacedObject(GameObject prefab) =>
            prefab.GetComponent<Piece>() == null && prefab.GetComponent<Character>() == null && prefab.GetComponent<ItemDrop>() == null &&
            prefab.GetComponent<Projectile>() == null && prefab.GetComponent<Ragdoll>() == null && prefab.GetComponent<TerrainComp>() == null &&
            prefab.GetComponent<TerrainModifier>() == null;

        private GameObject? CreateGhost(WorldEvent evt, Quaternion rot)
        {
            var ghost = _ghostManager.GetOrCreateWorldGhost(evt.ZdoUserID, evt.ZdoID, evt.PrefabHash, evt.Position, rot);
            if (ghost != null && _scales.TryGetValue(new ZDOID(evt.ZdoUserID, evt.ZdoID), out Vector3 scale))
                ghost.transform.localScale = scale;
            return ghost;
        }

        public void Initialize()
        {
            _eventIndex = 0;
            _hiddenObjects.Clear();
            _overriddenObjects.Clear();
            _activeWorldGhosts.Clear();
            _destroyedCategory.Clear();
            _createdCategory.Clear();

            // Build real-object lookup
            _zdoidLookup.Clear();
            if (ZNetScene.instance != null)
            {
                foreach (var kvp in ZNetScene.instance.m_instances)
                {
                    if (kvp.Value != null && kvp.Value)
                        _zdoidLookup[kvp.Key.m_uid] = kvp.Value;
                }
            }

            // Categorize events by ZDOID
            var hasCreated = new HashSet<ZDOID>();
            var hasDestroyed = new HashSet<ZDOID>();

            foreach (var evt in _events)
            {
                var zdoid = new ZDOID(evt.ZdoUserID, evt.ZdoID);
                if (evt.Type == WorldEventType.Created)
                    hasCreated.Add(zdoid);
                else if (evt.Type == WorldEventType.Destroyed)
                    hasDestroyed.Add(zdoid);
            }

            // Destroyed category: has Destroyed, no Created, real object missing
            foreach (var zdoid in hasDestroyed)
            {
                bool inCreated = hasCreated.Contains(zdoid);
                bool inWorld = _zdoidLookup.ContainsKey(zdoid);
                if (!inCreated && !inWorld)
                    _destroyedCategory.Add(zdoid);
                else
                    cameraToolsPlugin.TemplateLogger.LogInfo($"[WorldStatePlayer] Destroyed zdoid={zdoid.UserID}:{zdoid.ID} skipped category: inCreated={inCreated} inWorld={inWorld}");
            }

            cameraToolsPlugin.TemplateLogger.LogInfo($"[WorldStatePlayer] Init: {_events.Count} events, {hasCreated.Count} created, {hasDestroyed.Count} destroyed, {_destroyedCategory.Count} in destroyed category, {_zdoidLookup.Count} objects in world");

            // Created category: has Created, no Destroyed → hide real object
            foreach (var zdoid in hasCreated)
            {
                if (!hasDestroyed.Contains(zdoid) && _zdoidLookup.TryGetValue(zdoid, out var nview) && nview != null && nview)
                {
                    _createdCategory.Add(zdoid);
                    nview.gameObject.SetActive(false);
                    _hiddenObjects[zdoid] = nview;
                }
            }

            // A fire the recording lit or put out starts the way it was before its first change.
            var firstFire = new HashSet<ZDOID>();
            foreach (var evt in _events)
            {
                var zdoid = new ZDOID(evt.ZdoUserID, evt.ZdoID);
                if (evt.Type != WorldEventType.FireChanged || !firstFire.Add(zdoid)) continue;
                if (!_zdoidLookup.TryGetValue(zdoid, out var nview) || nview == null || !nview || nview.GetComponent<Fireplace>() is not Fireplace fire) continue;
                if (!_fires.ContainsKey(zdoid) && FireState.Read(fire) is (float, int) saved) _fires[zdoid] = (fire, saved);
                FireState.Set(fire, evt.State != 1, false);
            }

            // A door or chest the recording opened or closed starts the way it was before its first change: shut when that change
            // opens it, open when it shuts it. The live door can be in either state after the take.
            var firstDoor = new HashSet<ZDOID>();
            foreach (var evt in _events)
            {
                var zdoid = new ZDOID(evt.ZdoUserID, evt.ZdoID);
                if (evt.Type != WorldEventType.StateChanged || !firstDoor.Add(zdoid)) continue;
                if (!_zdoidLookup.TryGetValue(zdoid, out var nview) || nview == null || !nview || (nview.GetComponent<Door>() == null && nview.GetComponent<Container>() == null)) continue;
                SaveOriginal(zdoid, nview);
                ApplyVisualState(nview.gameObject, _overriddenObjects[zdoid].HealthFraction, evt.State != 0 ? 0 : 1);
                SnapDoor(nview.gameObject);
            }

            // Spawn ghosts for destroyed category at their first event state
            foreach (var evt in _events)
            {
                var zdoid = new ZDOID(evt.ZdoUserID, evt.ZdoID);
                if (_destroyedCategory.Contains(zdoid) && !_activeWorldGhosts.Contains(zdoid))
                {
                    cameraToolsPlugin.TemplateLogger.LogInfo($"[WorldStatePlayer] Spawning ghost for destroyed piece: zdoid={zdoid.UserID}:{zdoid.ID} prefabHash={evt.PrefabHash} pos={evt.Position}");
                    var rot = Quaternion.Euler(evt.Rotation);
                    var ghost = CreateGhost(evt, rot);
                    if (ghost != null)
                    {
                        _activeWorldGhosts.Add(zdoid);
                        ApplyVisualState(ghost, evt.HealthFraction, evt.State);
                        cameraToolsPlugin.TemplateLogger.LogInfo($"[WorldStatePlayer] Ghost spawned successfully");
                    }
                    else
                    {
                        cameraToolsPlugin.TemplateLogger.LogWarning($"[WorldStatePlayer] Ghost spawn FAILED for prefabHash={evt.PrefabHash}");
                    }
                }
            }
        }

        public void UpdatePlayback(float currentTime)
        {
            while (_eventIndex < _events.Count && _events[_eventIndex].Time <= currentTime)
            {
                ProcessEvent(_events[_eventIndex]);
                _eventIndex++;
            }
        }

        public void SeekTo(float time)
        {
            // Reset all state
            foreach (var zdoid in _activeWorldGhosts)
                _ghostManager.RemoveWorldGhost(zdoid.UserID, zdoid.ID);
            _activeWorldGhosts.Clear();

            // Unhide hidden objects
            foreach (var kvp in _hiddenObjects)
            {
                if (kvp.Value != null && kvp.Value)
                    kvp.Value.gameObject.SetActive(true);
            }
            _hiddenObjects.Clear();

            // Restore overridden objects
            foreach (var kvp in _overriddenObjects)
            {
                if (_zdoidLookup.TryGetValue(kvp.Key, out var nview) && nview != null && nview)
                    ApplyVisualState(nview.gameObject, kvp.Value.HealthFraction, kvp.Value.State);
            }
            _overriddenObjects.Clear();

            // Re-initialize and replay to target time
            Initialize();
            _eventIndex = 0;
            _seeking = true;
            UpdatePlayback(time);
            _seeking = false;
        }

        public void RestoreAll()
        {
            // Destroy world ghosts
            foreach (var zdoid in _activeWorldGhosts)
                _ghostManager.RemoveWorldGhost(zdoid.UserID, zdoid.ID);
            _activeWorldGhosts.Clear();

            // Reactivate hidden objects
            foreach (var kvp in _hiddenObjects)
            {
                if (kvp.Value != null && kvp.Value)
                    kvp.Value.gameObject.SetActive(true);
            }
            _hiddenObjects.Clear();

            // Restore original visual states
            foreach (var kvp in _overriddenObjects)
            {
                if (_zdoidLookup.TryGetValue(kvp.Key, out var nview) && nview != null && nview)
                    ApplyVisualState(nview.gameObject, kvp.Value.HealthFraction, kvp.Value.State);
            }
            _overriddenObjects.Clear();

            foreach (var fire in _fires.Values)
                if (fire.Fire != null) FireState.Restore(fire.Fire, fire.Saved);
            _fires.Clear();
        }

        private void ProcessEvent(WorldEvent evt)
        {
            var zdoid = new ZDOID(evt.ZdoUserID, evt.ZdoID);
            var rot = Quaternion.Euler(evt.Rotation);

            switch (evt.Type)
            {
                case WorldEventType.Created:
                {
                    var ghost = CreateGhost(evt, rot);
                    if (ghost != null)
                    {
                        _activeWorldGhosts.Add(zdoid);
                        ApplyVisualState(ghost, evt.HealthFraction, evt.State);

                        // Play placement VFX
                        var piece = ghost.GetComponent<Piece>();
                        if (piece != null && piece.m_placeEffect != null)
                            piece.m_placeEffect.Create(evt.Position, rot);
                    }
                    break;
                }

                case WorldEventType.Destroyed:
                {
                    // Play destruction VFX from ghost or prefab
                    var ghostObj = _ghostManager.GetWorldGhostObject(evt.ZdoUserID, evt.ZdoID);
                    if (ghostObj != null)
                    {
                        var wnt = ghostObj.GetComponent<WearNTear>();
                        if (wnt != null && wnt.m_destroyedEffect != null)
                            wnt.m_destroyedEffect.Create(evt.Position, rot);
                    }

                    _ghostManager.RemoveWorldGhost(evt.ZdoUserID, evt.ZdoID);
                    _activeWorldGhosts.Remove(zdoid);
                    break;
                }

                case WorldEventType.FireChanged:
                {
                    if (_fires.TryGetValue(zdoid, out var fire) && fire.Fire != null)
                        FireState.Set(fire.Fire, evt.State == 1, !_seeking);
                    break;
                }

                case WorldEventType.StateChanged:
                {
                    // Update ghost if it exists
                    var ghostObj = _ghostManager.GetWorldGhostObject(evt.ZdoUserID, evt.ZdoID);
                    if (ghostObj != null)
                    {
                        ApplyVisualState(ghostObj, evt.HealthFraction, evt.State);
                    }
                    else if (_zdoidLookup.TryGetValue(zdoid, out var nview) && nview != null && nview)
                    {
                        SaveOriginal(zdoid, nview);
                        ApplyVisualState(nview.gameObject, evt.HealthFraction, evt.State);
                        // While seeking a door jumps to its new state instead of swinging.
                        if (_seeking) SnapDoor(nview.gameObject);
                    }
                    break;
                }
            }
        }

        /// <summary>Caches a real object's health and state before the replay first overrides them, for RestoreAll.</summary>
        private void SaveOriginal(ZDOID zdoid, ZNetView nview)
        {
            if (_overriddenObjects.ContainsKey(zdoid)) return;
            var zdo = nview.GetZDO();
            var wnt = nview.GetComponent<WearNTear>();
            float origHealth = 1f;
            if (wnt != null && zdo != null && wnt.m_health > 0f)
                origHealth = Mathf.Clamp01(zdo.GetFloat(ZDOVars.s_health, wnt.m_health) / wnt.m_health);
            int state = zdo == null ? 0 : nview.GetComponent<Container>() is Container chest ? (chest.IsInUse() ? 1 : 0) : zdo.GetInt(ZDOVars.s_state, 0);
            _overriddenObjects[zdoid] = new OriginalState { HealthFraction = origHealth, State = state };
        }

        /// <summary>Moves a door's animation to the end of its swing at once.</summary>
        private static void SnapDoor(GameObject go)
        {
            if (go.GetComponent<Door>() == null) return;
            var animator = go.GetComponentInChildren<Animator>();
            if (animator != null) animator.Update(10f);
        }

        private static void ApplyVisualState(GameObject go, float healthFraction, int state)
        {
            // WearNTear visual tier. A piece without worn or broken models (portal_wood) points all three tiers at one
            // object, so, like WearNTear.SetHealthVisual, turn off only the tiers that are not the shown object.
            var wnt = go.GetComponent<WearNTear>();
            if (wnt != null)
            {
                GameObject shown = healthFraction > 0.75f ? wnt.m_new : healthFraction > 0.25f ? wnt.m_worn : wnt.m_broken;
                foreach (GameObject tier in new[] { wnt.m_new, wnt.m_worn, wnt.m_broken })
                    if (tier != null && tier != shown) tier.SetActive(false);
                if (shown != null) shown.SetActive(true);
            }

            // A chest's lid. Set its own in-use flag: as the owner, the chest shows that flag every second.
            var chest = go.GetComponent<Container>();
            if (chest != null)
            {
                // Container.UpdateUseVisual reads the chest's ZDO, which a replayed piece does not have: set the lid parts.
                chest.m_inUse = state != 0;
                if (chest.m_open != null) chest.m_open.SetActive(state != 0);
                if (chest.m_closed != null) chest.m_closed.SetActive(state == 0);
                return;
            }

            // Door state
            var animator = go.GetComponentInChildren<Animator>();
            if (animator != null)
                animator.SetInteger(Hash_State, state);
        }
    }
}
