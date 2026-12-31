using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace cameraTools.Replay
{
    [DefaultExecutionOrder(10000)]
    public class ReplayRecorder : MonoBehaviour
    {
        public static ReplayRecorder Instance { get; private set; } = null!;
        public static bool IsRecording { get; private set; }
        public string RecordingName { get; private set; } = "";
        private string _stopReason = "";
        private Task? _saveTask;
        private string _savedFlyStatus = "";
        private string _saveSummary = "";
        public bool IsSaving => _saveTask != null;
        public string State => IsSaving ? "saving" : IsRecording ? "recording" : "idle";
        /// <summary>One line an agent can parse: state is idle, recording or saving.</summary>
        public string StatusLine => IsSaving ? $"state=saving name={RecordingName} {_savedFlyStatus}" : IsRecording
            ? $"state=recording name={RecordingName} rate={SampleRate} seconds={Time.time - _recordStartTime:F1} estimatedMiB={_estimatedBytes / (1024f * 1024f):F1} budgetMiB={cameraToolsPlugin.ReplayMemoryBudgetMiB.Value} maximumSeconds=600 {_currentReplay!.Info.FlyStatus}"
            : $"state=idle last={(RecordingName.Length > 0 ? RecordingName : "none")} result=\"{_stopReason.Trim()}\" {_savedFlyStatus}".TrimEnd();

        private const int ZdoSalt = 438569;

        // Cached animator parameter hashes
        private static readonly int Hash_ForwardSpeed = Animator.StringToHash("forward_speed");
        private static readonly int Hash_SidewaySpeed = Animator.StringToHash("sideway_speed");
        private static readonly int Hash_TurnSpeed = Animator.StringToHash("turn_speed");
        private static readonly int Hash_InWater = Animator.StringToHash("inWater");
        private static readonly int Hash_OnGround = Animator.StringToHash("onGround");
        private static readonly int Hash_Encumbered = Animator.StringToHash("encumbered");
        private static readonly int Hash_Flying = Animator.StringToHash("flying");
        private static readonly int Hash_Falling = Animator.StringToHash("falling");
        private static readonly int Hash_Crouching = Animator.StringToHash("crouching");
        private static readonly int Hash_Blocking = Animator.StringToHash("blocking");
        private static readonly int Hash_StateF = Animator.StringToHash("statef");
        private static readonly int Hash_StateI = Animator.StringToHash("statei");

        private ReplayFile? _currentReplay;
        private float _recordStartTime;
        private readonly List<TriggerEvent> _pendingTriggers = new List<TriggerEvent>();
        private SceneRecorder? _scene;
        private StructureRecorder? _structures;
        private bool _thumbnailPending;
        private readonly HashSet<(long, uint)> _actors = new();
        private ReplayMediaRecorder? _media;
        private static readonly Dictionary<int, GameObject?> SpawnedAreas = new();

        /// <summary>The object's item when it is a loose dropped item. A placed feast or an item placed with the
        /// serving platter is also an ItemDrop, but the game made it a piece: it is a structure, not a drop.</summary>
        internal static ItemDrop? LooseDrop(Component obj) =>
            obj.GetComponent<ItemDrop>() is ItemDrop drop && !drop.IsPiece() ? drop : null;

        /// <summary>The prefab when it is an area object (it carries an Aoe), otherwise null; cached per prefab.</summary>
        private static GameObject? SpawnedArea(int prefabHash)
        {
            if (SpawnedAreas.TryGetValue(prefabHash, out GameObject? area)) return area;
            GameObject prefab = ZNetScene.instance.GetPrefab(prefabHash);
            area = prefab != null && prefab.GetComponentInChildren<Aoe>(true) != null ? prefab : null;
            SpawnedAreas[prefabHash] = area;
            return area;
        }
        private ReplayEventRecorder? _events;
        private float _nextSample;
        private long _estimatedBytes;
        private readonly Dictionary<Animator, List<(string Path, Transform Bone)>> _bones = new();
        // Culling modes changed while recording, restored when it stops. An Animator that culls off screen keeps its
        // state machine but stops writing bones, so a creature the camera did not see would record a frozen pose while
        // its position moved (it slides without walking).
        private readonly Dictionary<Animator, AnimatorCullingMode> _culling = new();
        // Animators whose bones the recorder has seen move: a character created after this frame's animation update
        // still holds its prefab's rest pose (a TentaRoot stands at full height before it rises out of the ground).
        // The value counts the samples left out while the bones still held that pose.
        private readonly Dictionary<Animator, int> _restSamples = new();
        private const int MaxRestSamples = 3;

        private void Awake()
        {
            Instance = this;
        }

        /// <summary>Samples per second of the take in progress or the next one.</summary>
        public int SampleRate { get; private set; } = 30;

        public bool StartRecording(string? name = null, int? rate = null) =>
            StartRecording(name, rate, false, out _);

        internal bool StartRecording(string? name, int? rate, bool allowFly, out string error)
        {
            CompleteSave();
            error = "Recording needs a loaded world with no replay or save running.";
            if (IsSaving) return false;
            if (IsRecording)
            {
                cameraToolsPlugin.TemplateLogger.LogWarning("Already recording!");
                return false;
            }

            if (ReplayPlayer.IsPlaying || ReplaySession.Active)
            {
                cameraToolsPlugin.TemplateLogger.LogWarning("Cannot record while replaying!");
                return false;
            }

            // In the main menu there is nothing to record, and the take would carry into the next world.
            if (ZNetScene.instance == null || Player.m_localPlayer == null)
            {
                cameraToolsPlugin.TemplateLogger.LogWarning("Cannot record without a loaded world!");
                return false;
            }

            bool flying = Player.m_localPlayer.IsDebugFlying();
            if (flying && !allowFly)
            {
                error = "Player is in debug fly mode. Turn it off (fly) or pass --allowfly.";
                cameraToolsPlugin.TemplateLogger.LogWarning(error);
                return false;
            }

            RecordingName = name ?? DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
            SampleRate = rate ?? cameraToolsPlugin.ReplaySampleRate.Value;

            ZDOID recorder = Player.m_localPlayer.GetZDOID();
            _currentReplay = new ReplayFile
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                SampleRate = SampleRate,
                Recorder = (recorder.UserID, recorder.ID)
            };
            _pendingTriggers.Clear();
            _recordStartTime = Time.time;
            _nextSample = 0f;
            _bones.Clear();
            _restSamples.Clear();
            _estimatedBytes = 0;
            _stopReason = "";

            _currentReplay.Info = CreateInfo(RecordingName);
            _currentReplay.Info.AllowFly = allowFly;
            _currentReplay.Info.FlyDuringTake = flying;
            _scene = new SceneRecorder(_currentReplay);
            _thumbnailPending = true;
            _actors.Clear();

            IsRecording = true;
            _events = new ReplayEventRecorder(_currentReplay);
            _media = new ReplayMediaRecorder(_currentReplay, _events);
            _structures = new StructureRecorder(_currentReplay);
            // Switch the characters already loaded now, so that the first sample is a live pose and not a culled one.
            foreach (ZNetView nview in ZNetScene.instance.m_instances.Values)
                if (nview != null && nview.GetComponent<Character>() != null) AlwaysAnimate(nview.gameObject);
            cameraToolsPlugin.TemplateLogger.LogInfo($"Recording started: {RecordingName}");
            return true;
        }

        public void StopRecording()
        {
            if (!IsRecording || _currentReplay == null)
            {
                cameraToolsPlugin.TemplateLogger.LogWarning("Not currently recording!");
                return;
            }

            IsRecording = false;
            ReplayMediaRecorder.Active = null;
            _media = null;
            _events = null;
            _currentReplay.Duration = Time.time - _recordStartTime;
            _currentReplay.TriggerEvents.AddRange(_pendingTriggers);
            _scene?.Finish();
            _structures?.Finish();
            _structures = null;
            _currentReplay.Info.Duration = _currentReplay.Duration;
            _currentReplay.Info.Actors = _actors.Count;

            var path = System.IO.Path.Combine(ReplayFileIO.GetReplayDirectory(), RecordingName + ".valreplay");
            ReplayFile completed = _currentReplay;
            // The events read the stage moments a ct_stage scene saved beside the recording.
            completed.SourcePath = path;
            _savedFlyStatus = completed.Info.FlyStatus;
            _currentReplay = null;
            _pendingTriggers.Clear();
            _scene = null;
            RestoreCulling();
            _bones.Clear();
            _restSamples.Clear();
            _actors.Clear();
            _saveSummary = $"Recording saved: {RecordingName}.valreplay ({completed.Frames.Count} frames, {completed.Duration:F1}s, {completed.Scene.Count} world objects, {completed.Terrain.Count} zones, {completed.Structures.Count} mod structures, {completed.Effects.Count} effects, {completed.Sounds.Count} sounds, {completed.Deaths.Count} deaths, {completed.Attacks.Count} attacks, {completed.Damage.Count} damage samples, {completed.Hits.Count} hits, {completed.SampleRate} samples per second) {_savedFlyStatus}";
            // Sizes, sun angles and highlights come from loaded game data, so they are read here on the main thread.
            DigestContext digest = DigestContext.Capture(completed, path);
            // Samples contain copied structs and strings, not live Unity objects.
            _saveTask = Task.Run(() =>
            {
                ReplayFileIO.Write(path, completed);
                ReplayEvents.WriteJson(ReplayEvents.JsonPath(path), ReplayEvents.Build(completed, null));
                ReplayDigest.Write(ReplayDigest.JsonPath(path), completed, digest);
            });
        }

        private void AlwaysAnimate(GameObject root)
        {
            foreach (Animator child in root.GetComponentsInChildren<Animator>(true))
                if (child.cullingMode != AnimatorCullingMode.AlwaysAnimate && !_culling.ContainsKey(child))
                {
                    _culling[child] = child.cullingMode;
                    child.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                }
        }

        private void RestoreCulling()
        {
            foreach (KeyValuePair<Animator, AnimatorCullingMode> pair in _culling)
                if (pair.Key != null) pair.Key.cullingMode = pair.Value;
            _culling.Clear();
        }

        private void CompleteSave(bool notify = true)
        {
            if (_saveTask == null || !_saveTask.IsCompleted) return;
            if (_saveTask.IsFaulted || _saveTask.IsCanceled)
            {
                _stopReason = "Save failed: " + (_saveTask.Exception?.GetBaseException().Message ?? "cancelled");
                cameraToolsPlugin.TemplateLogger.LogError(_stopReason);
            }
            else
            {
                cameraToolsPlugin.TemplateLogger.LogInfo(_saveSummary);
                _stopReason = "Saved. " + _stopReason;
            }
            _saveTask = null;
            if (notify && MessageHud.instance != null)
                MessageHud.instance.ShowMessage(MessageHud.MessageType.Center, RecordingName + ": " + _stopReason);
        }

        public void CaptureTrigger(ZDOID zdoid, string triggerName)
        {
            if (!IsRecording)
                return;

            _pendingTriggers.Add(new TriggerEvent
            {
                Time = Time.time - _recordStartTime,
                ZdoUserID = zdoid.UserID,
                ZdoID = zdoid.ID,
                TriggerName = triggerName
            });
            _events?.Trigger(Time.time - _recordStartTime, zdoid, triggerName);
        }

        public void CaptureHit(HitEvent hit)
        {
            if (!IsRecording || _currentReplay == null) return;
            hit.Time = Time.time - _recordStartTime;
            _currentReplay.Hits.Add(hit);
            _estimatedBytes += 120;
        }

        private void LateUpdate()
        {
            CompleteSave();
            if (!IsRecording || _currentReplay == null)
            {
                if (!ReplaySession.Active) SceneRecorder.Prepare();
                return;
            }

            if (ZNetScene.instance == null)
                return;

            float elapsed = Time.time - _recordStartTime;
            if (elapsed < _nextSample) return;
            _nextSample = elapsed + 1f / SampleRate;
            if (elapsed >= 600f || _estimatedBytes >= (long)cameraToolsPlugin.ReplayMemoryBudgetMiB.Value * 1024 * 1024)
            {
                _stopReason = elapsed >= 600f ? "Reached the 10-minute limit." : "Reached the configured recording memory budget.";
                cameraToolsPlugin.TemplateLogger.LogWarning(_stopReason + " Saving take.");
                MessageHud.instance?.ShowMessage(MessageHud.MessageType.Center, "Saving replay: " + _stopReason);
                StopRecording(); return;
            }

            if (Player.m_localPlayer != null && Player.m_localPlayer.IsDebugFlying())
                _currentReplay.Info.FlyDuringTake = true;

            var frame = new ReplayFrame
            {
                Time = Time.time - _recordStartTime
            };
            if (GameCamera.m_instance != null)
            {
                frame.CameraPosition = GameCamera.m_instance.transform.position;
                frame.CameraRotation = GameCamera.m_instance.transform.rotation;
                if (_currentReplay.Frames.Count == 0)
                    _currentReplay.Info.StartCamera = new[] { frame.CameraPosition.x, frame.CameraPosition.y, frame.CameraPosition.z,
                        frame.CameraRotation.x, frame.CameraRotation.y, frame.CameraRotation.z, frame.CameraRotation.w };
            }
            if (_thumbnailPending) { _thumbnailPending = false; _currentReplay.Thumbnail = CaptureThumbnail(); }
            _media?.BeginSample();

            foreach (var kvp in ZNetScene.instance.m_instances)
            {
                var zdo = kvp.Key;
                var nview = kvp.Value;

                if (nview == null || !nview)
                    continue;

                var character = nview.GetComponent<Character>();
                Projectile projectile = nview.GetComponent<Projectile>();
                Ragdoll ragdoll = nview.GetComponent<Ragdoll>();
                ItemDrop? drop = LooseDrop(nview);
                Vagon? cart = nview.GetComponent<Vagon>();
                // A felled trunk falls and rolls: the scene recorder's five samples per second show it in steps.
                bool trunk = nview.GetComponent<TreeLog>() != null;
                // The Valkyrie has no Character. It flies the player, so it needs a sample with every frame too.
                bool valkyrie = nview.GetComponent<Valkyrie>() != null;
                if (character == null && projectile == null && ragdoll == null && drop == null && cart == null && !trunk && !valkyrie)
                {
                    // Area objects a projectile spawns on impact (a staff's lightning strike) are short-lived network
                    // objects made by Instantiate, not by EffectList, so neither the effect hook nor the scene
                    // recorder sees them. Record them as effects.
                    if (_media != null && !zdo.Persistent && SpawnedArea(zdo.GetPrefab()) is GameObject area)
                        _media.Effect(nview.gameObject, area);
                    continue;
                }
                if (Player.m_localPlayer != null && Vector3.Distance(nview.transform.position, Player.m_localPlayer.transform.position) > 150f)
                    continue;

                var snapshot = new EntitySnapshot
                {
                    IsProjectile = projectile != null,
                    Kind = projectile != null ? (byte)1 : ragdoll != null ? (byte)2 : drop != null ? (byte)3 : trunk ? TrunkKind : (byte)0,
                    ZdoUserID = zdo.m_uid.UserID,
                    ZdoID = zdo.m_uid.ID,
                    PrefabHash = zdo.GetPrefab(),
                    Position = nview.transform.position,
                    Rotation = nview.transform.rotation,
                    ForwardSpeed = zdo.GetFloat(ZdoSalt + Hash_ForwardSpeed, 0f),
                    SidewaySpeed = zdo.GetFloat(ZdoSalt + Hash_SidewaySpeed, 0f),
                    TurnSpeed = zdo.GetFloat(ZdoSalt + Hash_TurnSpeed, 0f),
                    AnimBools = EntitySnapshot.PackBools(
                        zdo.GetBool(ZdoSalt + Hash_InWater),
                        zdo.GetBool(ZdoSalt + Hash_OnGround),
                        zdo.GetBool(ZdoSalt + Hash_Encumbered),
                        zdo.GetBool(ZdoSalt + Hash_Flying),
                        zdo.GetBool(ZdoSalt + Hash_Falling),
                        zdo.GetBool(ZdoSalt + Hash_Crouching),
                        zdo.GetBool(ZdoSalt + Hash_Blocking)
                    ),
                    StateF = zdo.GetInt(ZdoSalt + Hash_StateF, 0),
                    StateI = zdo.GetInt(ZdoSalt + Hash_StateI, 0)
                };

                if (projectile != null && !_currentReplay.ProjectileOwners.ContainsKey((snapshot.ZdoUserID, snapshot.ZdoID)) && projectile.m_owner != null)
                {
                    ZDOID owner = projectile.m_owner.GetZDOID();
                    _currentReplay.ProjectileOwners[(snapshot.ZdoUserID, snapshot.ZdoID)] = (owner.UserID, owner.ID);
                }
                if (cart != null) CartVisual.Record(cart, ref snapshot);
                AddEntity(frame, snapshot, nview.gameObject, character, ragdoll != null || cart != null, elapsed);
            }

            // Fake players (ct_stage) have no ZDO; they are recorded as characters under their own keys.
            foreach (Staging.StagedFigure figure in Staging.StagedFigure.Live)
            {
                if (figure == null) continue;
                if (Player.m_localPlayer != null && Vector3.Distance(figure.transform.position, Player.m_localPlayer.transform.position) > 150f) continue;
                EntitySnapshot snapshot = figure.Snapshot();
                if (!_currentReplay.Actors.ContainsKey((snapshot.ZdoUserID, snapshot.ZdoID)))
                {
                    CombatData.Size(figure.gameObject, out float height, out float radius);
                    // Not a player: a shot that features "the player" must not pick a fake one.
                    _currentReplay.Actors[(snapshot.ZdoUserID, snapshot.ZdoID)] = new ActorInfo
                    {
                        Level = 1, Faction = Character.Faction.Players.ToString(), IsPlayer = false, Height = height, Radius = radius
                    };
                    _currentReplay.ActorNames[(snapshot.ZdoUserID, snapshot.ZdoID)] = figure.Id;
                }
                AddEntity(frame, snapshot, figure.gameObject, null, false, elapsed);
            }

            _currentReplay.Frames.Add(frame);
            _media?.Sample(elapsed, ref _estimatedBytes);
            _structures?.Sample(elapsed);

            _scene?.Update(frame.Time, ref _estimatedBytes);
        }

        /// <summary>The <see cref="EntitySnapshot.Kind"/> of a felled trunk; 5 is a cart.</summary>
        internal const byte TrunkKind = 6;

        /// <summary>
        /// Adds one character, projectile, ragdoll or item to the frame: its bone pose, equipment, look and visual state.
        /// A character whose Animator has not run yet is left out of the frame.
        /// </summary>
        private void AddEntity(ReplayFrame frame, EntitySnapshot snapshot, GameObject root, Character? character, bool nodes, float elapsed)
        {
            ReplayFile replay = _currentReplay!;
            (long, uint) key = (snapshot.ZdoUserID, snapshot.ZdoID);
            Animator animator = root.GetComponentInChildren<Animator>();
            if (animator != null)
            {
                if (!_bones.TryGetValue(animator, out List<(string Path, Transform Bone)> bones))
                {
                    AlwaysAnimate(root);
                    bones = new List<(string, Transform)>();
                    HashSet<Transform> included = new HashSet<Transform>();
                    foreach (SkinnedMeshRenderer renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>())
                        foreach (Transform bone in renderer.bones)
                            for (Transform current = bone; current != null && current != root.transform; current = current.parent)
                                if (included.Add(current)) bones.Add((PosePath(current, root.transform), current));
                    _bones[animator] = bones;
                }
                if (character != null && LeaveOutRestPose(animator, root, snapshot.PrefabHash, bones)) return;
                snapshot.Pose = new List<BonePose>(bones.Count);
                foreach ((string path, Transform bone) in bones)
                    if (bone != null) snapshot.Pose.Add(new BonePose { Path = path, Position = bone.localPosition, Rotation = bone.localRotation, Scale = bone.localScale });
            }

            VisEquipment visEquip = root.GetComponent<VisEquipment>();
            if (visEquip != null)
            {
                snapshot.HasEquipment = true;
                snapshot.LeftItem = visEquip.m_leftItem;
                snapshot.LeftItemVariant = visEquip.m_leftItemVariant;
                snapshot.RightItem = visEquip.m_rightItem;
                snapshot.ChestItem = visEquip.m_chestItem;
                snapshot.LegItem = visEquip.m_legItem;
                snapshot.HelmetItem = visEquip.m_helmetItem;
                snapshot.ShoulderItem = visEquip.m_shoulderItem;
                snapshot.ShoulderItemVariant = visEquip.m_shoulderItemVariant;
                snapshot.UtilityItem = visEquip.m_utilityItem;
                snapshot.TrinketItem = visEquip.m_trinketItem ?? "";
                snapshot.BeardItem = visEquip.m_beardItem;
                snapshot.HairItem = visEquip.m_hairItem;
                snapshot.LeftBackItem = visEquip.m_leftBackItem;
                snapshot.LeftBackItemVariant = visEquip.m_leftBackItemVariant;
                snapshot.RightBackItem = visEquip.m_rightBackItem;
            }

            if (character != null)
            {
                _events?.Sample(character, snapshot.ZdoUserID, snapshot.ZdoID, elapsed);
                if (!replay.Actors.ContainsKey(key))
                {
                    CombatData.Size(character.gameObject, out float height, out float radius);
                    replay.Actors[key] = new ActorInfo
                    {
                        Level = character.GetLevel(), MaxHealth = character.GetMaxHealth(), Faction = character.m_faction.ToString(),
                        IsPlayer = character.IsPlayer(), Height = height, Radius = radius
                    };
                }
            }
            // A player's body and colours: VisEquipment reads them from the ZDO when there is one (UpdateBaseModel, UpdateColors).
            if (visEquip != null && visEquip.m_isPlayer && replay.Actors.TryGetValue(key, out ActorInfo info) && !info.HasLook)
            {
                ZDO? zdo = root.GetComponent<ZNetView>() is ZNetView view && view.IsValid() ? view.GetZDO() : null;
                info.HasLook = true;
                info.Model = zdo?.GetInt(ZDOVars.s_modelIndex) ?? visEquip.m_modelIndex;
                info.SkinColor = zdo?.GetVec3(ZDOVars.s_skinColor, Vector3.one) ?? visEquip.m_skinColor;
                info.HairColor = zdo?.GetVec3(ZDOVars.s_hairColor, Vector3.one) ?? visEquip.m_hairColor;
                replay.Actors[key] = info;
            }
            snapshot.Visual = ReplayVisuals.Capture(root, nodes, ref _estimatedBytes);
            if (_actors.Add(key))
                replay.Info.Prefabs[snapshot.PrefabHash] = Utils.GetPrefabName(root);
            frame.Entities.Add(snapshot);
            _media?.Sounds(root, elapsed, ref _estimatedBytes);
            _estimatedBytes += 256 + (snapshot.Pose?.Count ?? 0) * 80L;
        }

        private void OnDestroy()
        {
            if (IsRecording) StopRecording();
            if (_saveTask != null)
            {
                try { _saveTask.Wait(); }
                catch (AggregateException) { /* Report the task failure below. */ }
                CompleteSave(false);
            }
        }

        private static ReplayInfo CreateInfo(string name)
        {
            ReplayInfo info = new() { Name = name, CreatedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), GameVersion = global::Version.GetVersionString() };
            World? world = ZNet.m_world;
            if (world != null)
            {
                info.WorldName = world.m_name; info.SeedName = world.m_seedName;
                info.Seed = world.m_seed; info.WorldGenVersion = world.m_worldGenVersion;
            }
            foreach (BepInEx.PluginInfo plugin in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
                info.Mods.Add(new ReplayMod { Guid = plugin.Metadata.GUID, Name = plugin.Metadata.Name, Version = plugin.Metadata.Version.ToString() });
            return info;
        }

        // A small preview for the replay browser, rendered from the game camera before the HUD is drawn.
        private static byte[] CaptureThumbnail()
        {
            Camera? camera = Utils.GetMainCamera();
            if (camera == null) return Array.Empty<byte>();
            RenderTexture target = RenderTexture.GetTemporary(384, 216, 24);
            RenderTexture? previousTarget = camera.targetTexture;
            RenderTexture? previousActive = RenderTexture.active;
            Texture2D image = new Texture2D(384, 216, TextureFormat.RGB24, false);
            try
            {
                camera.targetTexture = target;
                camera.Render();
                RenderTexture.active = target;
                image.ReadPixels(new Rect(0, 0, 384, 216), 0, 0);
                image.Apply();
                return image.EncodeToJPG(80);
            }
            finally
            {
                camera.targetTexture = previousTarget;
                RenderTexture.active = previousActive;
                RenderTexture.ReleaseTemporary(target);
                Destroy(image);
            }
        }

        /// <summary>
        /// True while a character that appeared after the take began still holds its prefab's rest pose, because its
        /// Animator has not run yet. Its sample is left out, so the replay starts it at its first animated pose.
        /// After <see cref="MaxRestSamples"/> samples the pose is kept: some characters really stand in their rest pose.
        /// </summary>
        private bool LeaveOutRestPose(Animator animator, GameObject root, int prefabHash, List<(string Path, Transform Bone)> bones)
        {
            if (_restSamples.TryGetValue(animator, out int left) && left < 0) return false;
            if (_currentReplay!.Frames.Count == 0 || left >= MaxRestSamples || !InRestPose(prefabHash, bones))
            {
                if (left > 0) cameraToolsPlugin.TemplateLogger.LogInfo($"[ReplayRecorder] {Utils.GetPrefabName(root)}: {left} samples left out until its Animator ran");
                _restSamples[animator] = -1;
                return false;
            }
            _restSamples[animator] = left + 1;
            return true;
        }

        private static bool InRestPose(int prefabHash, List<(string Path, Transform Bone)> bones)
        {
            GameObject? prefab = ZNetScene.instance.GetPrefab(prefabHash);
            if (prefab == null) return false;
            int compared = 0;
            foreach ((string path, Transform bone) in bones)
            {
                Transform? rest = prefab.transform.Find(path);
                if (bone == null || rest == null) continue;
                if (Quaternion.Angle(bone.localRotation, rest.localRotation) > 0.01f || (bone.localPosition - rest.localPosition).sqrMagnitude > 1e-8f) return false;
                compared++;
            }
            return compared > 0;
        }

        private static string PosePath(Transform bone, Transform root)
        {
            string path = bone.name;
            for (Transform parent = bone.parent; parent != null && parent != root; parent = parent.parent)
                path = parent.name + "/" + path;
            return path;
        }
    }
}
