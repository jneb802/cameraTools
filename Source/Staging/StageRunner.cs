using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using cameraTools.Replay;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// Runs a scene: clears the area, spawns and places the actors, optionally starts a recording, then starts each
    /// action on time. When the scene records, every action and result is also written to the recording's
    /// highlights, so the replay tells exactly when each staged moment happened.
    /// </summary>
    internal sealed class StageRunner : MonoBehaviour
    {
        public const string PlayerId = "player";
        /// <summary>ZDO string that marks an object a scene spawned, with the scene's take tag as its value.</summary>
        public const string TakeKey = "ct_take";
        private readonly Dictionary<string, GameObject> _props = new(StringComparer.OrdinalIgnoreCase);
        // Each actor's ZDO id from the moment it was placed, so the stage map names actors that died during the take.
        private readonly Dictionary<string, string> _uids = new(StringComparer.OrdinalIgnoreCase);
        // Actors within weapon reach of their opponent in the last frame (in_range fires when one comes in).
        private readonly HashSet<string> _inRange = new(StringComparer.OrdinalIgnoreCase);
        private const float MaxSceneSeconds = 600f;

        public static StageRunner? Instance { get; private set; }

        private readonly Dictionary<string, StagedActor> _actors = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, StagedFigure> _figures = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<StageAction> _pending = new();
        private readonly Dictionary<string, float> _finished = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(float T, bool InScene, string Text)> _log = new();
        private readonly List<Highlight> _highlights = new();
        private StageScene? _scene;
        private float _start;
        private bool _running;
        private string _recording = "";
        private float _recordStart;
        private float _tail = 2f;
        private float? _idleSince;
        // A recording that starts when a label fires (scene record.after).
        private string _recordAfter = "";
        private string _recordName = "";
        private int? _recordRate;

        private void Awake() => Instance = this;

        public bool Running => _running;
        public IEnumerable<StagedActor> Actors => _actors.Values;
        public IEnumerable<StagedFigure> Figures => _figures.Values.Where(f => f != null);
        public float SceneTime => Time.time - _start;
        public string? WaitingToRecord => _running && _recordAfter.Length > 0 ? $"{_recordName} records on '{_recordAfter}'" : null;

        public static Character? FindActorCharacter(string id)
        {
            if (string.Equals(id, PlayerId, StringComparison.OrdinalIgnoreCase)) return Player.m_localPlayer;
            return Instance != null && Instance._actors.TryGetValue(id, out StagedActor actor) && actor != null ? actor.Character : null;
        }

        public StagedFigure? FindFigure(string id) => _figures.TryGetValue(id, out StagedFigure figure) && figure != null ? figure : null;

        /// <summary>Where a staged creature, the player or a fake player stands, or null when no actor has the id.</summary>
        public static Vector3? ActorPosition(string id)
        {
            if (FindActorCharacter(id) is Character character) return character.transform.position;
            return Instance?.FindFigure(id) is StagedFigure figure ? figure.Position : null;
        }

        /// <summary>Any staged actor by id: a fake player, a creature or the player.</summary>
        public IStageActor AnyActor(string id) => FindFigure(id) is StagedFigure figure ? figure : Actor(id);

        public StagedActor Actor(string id)
        {
            if (_actors.TryGetValue(id, out StagedActor actor) && actor != null) return actor;
            if (string.Equals(id, PlayerId, StringComparison.OrdinalIgnoreCase))
            {
                Player player = Player.m_localPlayer ?? throw new InvalidOperationException("No local player");
                StagedActor staged = StagedActor.Attach(player, PlayerId, spawned: false);
                staged.Release(false, null);
                _actors[PlayerId] = staged;
                return staged;
            }
            throw new ArgumentException($"No staged actor '{id}' (ct_stage status lists them)");
        }

        // ---- scenes ----

        public string Run(StageScene scene, string? recordName, int? rate)
        {
            if (Player.m_localPlayer == null || ZNetScene.instance == null) throw new InvalidOperationException("Load a world first");
            if (ReplayPlayer.IsPlaying || ReplaySession.Active) throw new InvalidOperationException("Leave the replay first");
            if (ReplayRecorder.IsRecording) throw new InvalidOperationException("A recording is already running; record stop first");
            Stop("replaced by a new run");
            RemoveAll();
            _log.Clear();
            _highlights.Clear();
            _finished.Clear();
            _uids.Clear();
            _inRange.Clear();
            _scene = scene;
            _start = Time.time;
            _recordAfter = "";

            if (scene.Room != null) StageRoom.Build(scene.Room.Id, scene.Room.MovePlayer, scene.Room.HidePlayer, scene.Room.Height);
            int cleared = 0;
            Vector3 centre = scene.ClearAt?.Ground() ?? scene.Actors.FirstOrDefault(a => a.At != null)?.At!.Ground() ?? Player.m_localPlayer.transform.position;
            if (scene.Clear) cleared = ClearArea(centre, scene.ClearRadius, scene.ClearDrops);
            foreach (StageActorSpec spec in scene.Actors)
            {
                IStageActor created = Create(spec);
                if (created is StagedActor { Spawned: true } spawned) spawned.ZdoStrings[TakeKey] = scene.Take;
            }
            // An actor placed before its opponent existed starts tracking now that every actor is placed.
            foreach (StagedActor placed in _actors.Values)
                if (placed != null && placed.Opponent.Length > 0 && placed.Mode == StageMode.Hold) placed.Hold(placed.Character.transform.forward);
            _props.Clear();
            foreach (StagePropSpec prop in scene.Props) _props[prop.Id] = SpawnProp(prop, scene.Take);
            // A fire that an actor lights in this scene is dark until then.
            foreach (StageAction light in scene.Actions.Where(a => a.Do == "light"))
            {
                try { (FindFigure(light.Actor) ?? throw new InvalidOperationException($"{light.Actor} is not a fake player")).PutOutFire(light); }
                catch (Exception error) { Log(null, $"{light.Name}: {error.Message}"); }
            }
            // A door that an actor opens in this scene is shut until then.
            foreach (StageAction open in scene.Actions.Where(a => a.Do == "open"))
            {
                try { (FindFigure(open.Actor) ?? throw new InvalidOperationException($"{open.Actor} is not a fake player")).CloseDoor(open); }
                catch (Exception error) { Log(null, $"{open.Name}: {error.Message}"); }
            }
            if (StageGuides.Instance != null)
            {
                StageGuides.Instance.Clear();
                foreach (StageGuide guide in scene.Guides) StageGuides.Instance.Set(guide);
            }

            string name = recordName ?? scene.Record?.Name ?? "";
            if (name.Length > 0) CheckCleanSet(centre, scene.ClearRadius, tagsOnly: !scene.Clear);
            _pending.AddRange(scene.Actions);
            float lead = scene.Record?.Lead ?? 1f;
            _tail = scene.Record?.Tail ?? 2f;
            string after = scene.Record?.After ?? "";
            if (name.Length > 0 && after.Length > 0)
            {
                // Recorded from the moment the label fires, so the take starts on the player's first move.
                _recording = "";
                _recordAfter = after;
                _recordName = name;
                _recordRate = rate ?? scene.Record?.Rate;
                lead = 0f;
            }
            else if (name.Length > 0)
            {
                if (!ReplayRecorder.Instance.StartRecording(name, rate ?? scene.Record?.Rate, scene.Actions.Any(a => a.Fly != null), out _))
                    throw new InvalidOperationException("The recording did not start (see the BepInEx log)");
                _recording = name;
                _recordStart = Time.time;
            }
            else
            {
                _recording = "";
                lead = 0f;
            }
            _start = Time.time + lead;
            _running = true;
            _idleSince = null;
            string recordText = name.Length == 0 ? "" : _recordAfter.Length > 0 ? $", recording {name} on '{_recordAfter}'" : $", recording {name}";
            Log(null, $"scene {scene.Name}: {_actors.Count + _figures.Count} actors, {scene.Guides.Count} guides, {_pending.Count} actions, {cleared} creatures cleared{recordText}");
            return $"ACCEPTED: scene {scene.Name} running with {_actors.Count + _figures.Count} actors, {scene.Guides.Count} guides and {_pending.Count} actions{recordText}; poll ct_stage status until state=idle";
        }

        /// <summary>
        /// Refuses to record a take whose set still holds what an earlier take left (chest debris, a chest's spawner,
        /// tagged props, creatures). The scene's actors and props are removed again, so nothing of this run stays.
        /// </summary>
        private void CheckCleanSet(Vector3 centre, float radius, bool tagsOnly)
        {
            HashSet<GameObject> own = new(_props.Values.Where(prop => prop != null));
            List<string> leftovers = CleanSet.Leftovers(centre, radius, own, tagsOnly);
            if (leftovers.Count == 0)
            {
                Log(null, $"clean set: nothing left from earlier takes within {radius:F0} m");
                return;
            }
            foreach (string leftover in leftovers) Log(null, "clean set: " + leftover);
            foreach (GameObject prop in own) DestroyCreature(prop);
            _props.Clear();
            RemoveAll();
            _scene = null;
            throw new InvalidOperationException($"clean set failed, nothing recorded: {leftovers.Count} objects from earlier takes within {radius:F0} m ({string.Join("; ", leftovers.Take(3))}); clear them (scene clear) and run again; ct_stage log lists all");
        }

        private void Update()
        {
            if (!_running)
            {
                // Actions queued by hand with after=<label> wait here for a guide trigger or a labelled action.
                if (_pending.Count > 0 && Player.m_localPlayer != null) RunDue(SceneTime);
                return;
            }
            if (Player.m_localPlayer == null)
            {
                Stop("the player left the world");
                return;
            }
            float now = SceneTime;
            CheckRange();
            RunDue(now);

            bool busy = _pending.Count > 0 || _recordAfter.Length > 0 || _actors.Values.Any(a => a != null && a.Busy) || Figures.Any(f => f.Busy);
            if (busy) _idleSince = null;
            else _idleSince ??= now;
            bool ended = _scene?.End is float end ? now >= end : _idleSince is float idle && now >= idle + _tail;
            if (ended) Stop("finished");
            else if (now > MaxSceneSeconds) Stop($"stopped after {MaxSceneSeconds:F0} s");
        }

        private void RunDue(float now)
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                StageAction action = _pending[i];
                bool due = action.After.Length > 0
                    ? _finished.TryGetValue(action.After, out float done) && now >= done + action.Delay
                    : now >= (action.T ?? 0f);
                if (!due) continue;
                _pending.RemoveAt(i--);
                Apply(action);
            }
        }

        /// <summary>Fires in_range when an actor's opponent comes within the reach of the actor's weapon.</summary>
        private void CheckRange()
        {
            foreach (StagedActor actor in _actors.Values)
            {
                if (actor == null || actor.Character == null || actor.Character.IsDead()) continue;
                Character? opponent = actor.OpponentCharacter;
                bool inside = opponent != null && Utils.DistanceXZ(opponent.transform.position, actor.Position) <= actor.Reach;
                if (inside && _inRange.Add(actor.Id)) Event(actor, "in_range", $"{Utils.DistanceXZ(opponent!.transform.position, actor.Position):F1} m from {actor.Opponent}");
                else if (!inside) _inRange.Remove(actor.Id);
            }
        }

        /// <summary>
        /// Something happened to an actor: logs it (and writes it to the take's highlights), and records
        /// &lt;actor&gt;.&lt;event&gt; and &lt;label&gt;.&lt;event&gt; for the actor's current or last labelled action,
        /// so actions waiting for either start.
        /// </summary>
        public void Event(IStageActor actor, string name, string detail = "")
        {
            float now = SceneTime;
            Log(actor, detail.Length > 0 ? $"{name} {detail}" : name, highlight: true);
            _finished[$"{actor.Id}.{name}"] = now;
            if (actor.EventLabel.Length > 0) _finished[$"{actor.EventLabel}.{name}"] = now;
        }

        /// <summary>True when the label or event fired at or after scene time 'since'.</summary>
        public bool FiredSince(string key, float since) => _finished.TryGetValue(key, out float at) && at >= since - 0.0001f;

        /// <summary>The scene time a label or event last fired, or minus infinity.</summary>
        public float EventTime(string key) => _finished.TryGetValue(key, out float at) ? at : float.NegativeInfinity;

        /// <summary>A Time.time moment on the scene clock.</summary>
        public float SceneTimeAt(float time) => time - _start;

        public StagedActor? Find(string id) => _actors.TryGetValue(id, out StagedActor actor) && actor != null ? actor : null;

        /// <summary>Queues an action that waits for its 'after' label, outside a scene too.</summary>
        public void Queue(StageAction action)
        {
            if (action.After.Length == 0) throw new ArgumentException("Only an action with after=<label> can wait");
            _finished.Remove(action.After);
            _pending.Add(action);
        }

        /// <summary>Queues an action to start its 't' seconds from now (a command group's later members).</summary>
        public void QueueTimed(StageAction action)
        {
            action.T = SceneTime + (action.T ?? 0f);
            _pending.Add(action);
        }

        public int PendingCount => _pending.Count;

        /// <summary>
        /// A guide trigger fired: records the label (actions and a recording waiting for it start), logs it, and writes
        /// it to the take's highlights.
        /// </summary>
        public void Fire(string label, string text)
        {
            if (_recordAfter.Length > 0 && string.Equals(label, _recordAfter, StringComparison.OrdinalIgnoreCase) && _running)
            {
                if (ReplayRecorder.IsRecording || !ReplayRecorder.Instance.StartRecording(_recordName, _recordRate, _scene?.Actions.Any(a => a.Fly != null) ?? false, out _))
                    Log(null, $"recording {_recordName} did not start (another recording is running, or see the BepInEx log)");
                else
                {
                    _recording = _recordName;
                    _recordStart = Time.time;
                    Log(null, $"recording {_recordName} started");
                }
                _recordAfter = "";
            }
            Log(null, text, highlight: true);
            if (label.Length > 0) _finished[label] = SceneTime;
        }

        /// <summary>Stops the timeline; a recording the scene started is saved. Actors stay where they are, held.</summary>
        public string Stop(string reason)
        {
            if (!_running) return "no scene running";
            _running = false;
            _pending.Clear();
            _recordAfter = "";
            if (_actors.TryGetValue(PlayerId, out StagedActor player) && player != null && player.Mode != StageMode.Free) player.Release(false, null);
            Log(null, $"scene {reason}");
            if (_recording.Length > 0 && ReplayRecorder.IsRecording)
            {
                SaveHighlights();
                SaveMap();
                ReplayRecorder.Instance.StopRecording();
            }
            string name = _recording;
            _recording = "";
            return name.Length > 0 ? $"scene {reason}; recording {name} saving (poll record status until state=idle)" : $"scene {reason}";
        }

        public void Apply(StageAction action)
        {
            if (action.IsGuide)
            {
                try
                {
                    Log(null, action.Describe(), highlight: true);
                    (StageGuides.Instance ?? throw new InvalidOperationException("Guides are not loaded")).SetState(action.Guide, action.GuideState);
                }
                catch (Exception error) { Log(null, $"{action.Name} failed: {error.Message}"); }
                ActionFinished(action);
                return;
            }
            try
            {
                if (FindFigure(action.Actor) is StagedFigure figure)
                {
                    Log(figure, action.Describe().Substring(action.Actor.Length + 1), highlight: true);
                    figure.Apply(action);
                    return;
                }
                if (StageAction.FigureOnly.Contains(action.Do) || action.Loop.Length > 0)
                    throw new InvalidOperationException($"only a fake player (prefab Player) can {action.Do}{(action.Loop.Length > 0 ? " with loop" : "")}");
                StagedActor actor = Actor(action.Actor);
                Log(actor, action.Describe().Substring(action.Actor.Length + 1), highlight: true);
                switch (action.Do)
                {
                    case "hold":
                        actor.HoldStill(action.Toward != null ? action.Toward.Ground() - actor.Position : action.Facing is float f ? StagedActor.Compass(f) : actor.Character.transform.forward);
                        ActionFinished(action);
                        break;
                    case "release":
                        actor.Release(action.Hunt, action.Target?.Character);
                        ActionFinished(action);
                        break;
                    case "wake":
                        actor.Wake();
                        ActionFinished(action);
                        break;
                    case "sleep":
                        actor.Sleep();
                        ActionFinished(action);
                        break;
                    case "place":
                        Vector3 at = action.At!.Ground();
                        actor.Place(at, action.Toward != null ? action.Toward.Ground() - at : action.Facing is float facing ? StagedActor.Compass(facing) : null);
                        ActionFinished(action);
                        break;
                    case "health":
                        float health = action.Value ?? 1f;
                        if (health > actor.Character.GetMaxHealth()) actor.Character.SetMaxHealth(health);
                        actor.Character.SetHealth(health);
                        ActionFinished(action);
                        break;
                    case "equip":
                        Equip(actor, action.Item);
                        ActionFinished(action);
                        break;
                    case "unequip":
                        Unequip(actor, action.Item);
                        ActionFinished(action);
                        break;
                    case "sheathe":
                        // Valheim's hide key: the held items go to the back, where VisEquipment draws them and a replay records them.
                        if (actor.Character is not Humanoid sheathing) throw new InvalidOperationException($"{actor.Id} cannot hold items");
                        sheathing.HideHandItems(onlyRightHand: false, animation: true);
                        ActionFinished(action);
                        break;
                    case "draw":
                        if (actor.Character is not Humanoid drawing) throw new InvalidOperationException($"{actor.Id} cannot hold items");
                        drawing.ShowHandItems(onlyRightHand: false, animation: true);
                        ActionFinished(action);
                        break;
                    case "pull":
                    case "letgo":
                        Cart(actor, action.Do == "pull");
                        ActionFinished(action);
                        break;
                    default:
                        actor.Begin(action);
                        break;
                }
            }
            catch (Exception error)
            {
                Log(null, $"{action.Name} failed: {error.Message}");
                ActionFinished(action);
            }
        }

        public void ActionFinished(StageAction action)
        {
            if (action.Label.Length == 0) return;
            _finished[action.Label] = SceneTime;
            _finished[action.Label + ".done"] = SceneTime;
        }

        public void ActorGone(StagedActor actor)
        {
            if (!_actors.TryGetValue(actor.Id, out StagedActor current) || current != actor) return;
            _actors.Remove(actor.Id);
            if (actor.Action != null) ActionFinished(actor.Action);
            if (actor.Character != null && actor.Character.IsDead()) Event(actor, "died");
            else Log(actor, "removed");
        }

        public void ActorGone(StagedFigure figure)
        {
            if (!_figures.TryGetValue(figure.Id, out StagedFigure current) || current != figure) return;
            _figures.Remove(figure.Id);
            Log(figure, "removed");
        }

        // ---- actors ----

        public IStageActor Create(StageActorSpec spec)
        {
            if (spec.IsFigure) return CreateFigure(spec);
            if (FindFigure(spec.Id) is StagedFigure figure) Remove(figure);
            StagedActor actor;
            IEnumerable<string> gear = spec.Gear;
            if (spec.IsPlayer)
            {
                actor = Actor(PlayerId);
                actor.Hold(actor.Character.transform.forward);
            }
            else if (spec.Take.Length > 0)
            {
                Vector3 centre = spec.At?.Ground() ?? Player.m_localPlayer.transform.position;
                Character found = Character.GetAllCharacters()
                    .Where(c => c != null && !c.IsPlayer() && !c.IsDead() && c.GetComponent<StagedActor>() == null && Matches(c, spec.Take) && Vector3.Distance(c.transform.position, centre) <= spec.TakeRadius)
                    .OrderBy(c => Vector3.Distance(c.transform.position, centre))
                    .FirstOrDefault() ?? throw new ArgumentException($"No {spec.Take} within {spec.TakeRadius:F0} m");
                actor = StagedActor.Attach(found, spec.Id, spawned: false);
            }
            else
            {
                GameObject prefab = FindPrefab(spec.Prefab);
                Vector3 at = spec.At!.Ground();
                // Facing is applied when the creature is made, so its own scripts never see another direction.
                Vector3? first = SpecFacing(spec, at);
                GameObject spawned = Instantiate(prefab, at, first is Vector3 look ? Quaternion.LookRotation(look) : Quaternion.identity);
                Character character = spawned.GetComponent<Character>() ?? throw new ArgumentException($"{spec.Prefab} is not a creature");
                if (spec.Level > 1) character.SetLevel(spec.Level);
                if (character is Humanoid armed) gear = spec.Gear.Where(name => !ChooseSet(armed, name)).ToList();
                actor = StagedActor.Attach(character, spec.Id, spawned: true);
            }
            foreach (KeyValuePair<string, string> pair in spec.Zdo) actor.ZdoStrings[pair.Key] = pair.Value;
            actor.Opponent = spec.Opponent;
            actor.Keep = spec.Distance;
            if (actor.Character.GetComponent<ZNetView>() is ZNetView placed && placed.IsValid()) _uids[spec.Id] = Key(placed.GetZDO().m_uid);
            if (_actors.TryGetValue(spec.Id, out StagedActor old) && old != null && old != actor) Remove(old);
            _actors[spec.Id] = actor;

            if (spec.At != null)
            {
                Vector3 at = spec.At.Ground();
                actor.Place(at, SpecFacing(spec, at));
            }
            else if (spec.Toward != null || spec.Facing != null)
                actor.Place(actor.Position, spec.Toward != null ? spec.Toward.Ground() - actor.Position : StagedActor.Compass(spec.Facing ?? 0f));
            if (spec.Health is float health)
            {
                if (health > actor.Character.GetMaxHealth()) actor.Character.SetMaxHealth(health);
                actor.Character.SetHealth(health);
            }
            if (spec.Gear.Count > 0 && actor.Character is Humanoid wearer)
            {
                // The player keeps what earlier takes put on (a cape): wear only the scene's gear.
                foreach (ItemDrop.ItemData worn in wearer.GetInventory().GetEquippedItems())
                    if (!spec.Gear.Any(name => StagedActor.FindWeapon(wearer, name) == worn)) wearer.UnequipItem(worn, triggerEquipEffects: false);
            }
            foreach (string item in gear) Give(actor, item);
            if (spec.Item.Length > 0) Equip(actor, spec.Item);
            if (spec.State == "sleep") actor.Sleep();
            else if (spec.State == "free") actor.Release(false, null);
            else actor.Hold(actor.Character.transform.forward);
            return actor;
        }

        private StagedFigure CreateFigure(StageActorSpec spec)
        {
            if (Player.m_localPlayer == null) throw new InvalidOperationException("Load a world first");
            if (spec.At == null) throw new ArgumentException($"Actor {spec.Id} needs 'at'");
            if (_actors.TryGetValue(spec.Id, out StagedActor old) && old != null) Remove(old);
            if (FindFigure(spec.Id) is StagedFigure previous) Remove(previous);
            Vector3 at = spec.At.Ground();
            StagedFigure figure = StagedFigure.Create(spec, at, SpecFacing(spec, at));
            _figures[spec.Id] = figure;
            _uids[spec.Id] = $"{StagedFigure.User}:{figure.Key}";
            Log(figure, $"fake player at {spec.At} look {figure.Look}");
            return figure;
        }

        /// <summary>The direction an actor starts facing: toward a target, a compass heading, or a room's boss direction when it stands on the boss marker.</summary>
        private static Vector3? SpecFacing(StageActorSpec spec, Vector3 at)
        {
            if (spec.Toward != null) return spec.Toward.Ground() - at;
            if (spec.Facing is float facing) return StagedActor.Compass(facing);
            if (spec.At != null && spec.At.Point == null && spec.At.Name.Equals(StageRoom.Boss, StringComparison.OrdinalIgnoreCase)) return StageRoom.BossForward;
            return null;
        }

        public void Remove(IStageActor any)
        {
            if (any is StagedFigure figure)
            {
                _figures.Remove(figure.Id);
                if (figure != null) figure.Discard();
                return;
            }
            StagedActor actor = (StagedActor)any;
            _actors.Remove(actor.Id);
            if (actor.Spawned && actor.Character != null) DestroyCreature(actor.Character.gameObject);
            else
            {
                actor.Release(false, null);
                Destroy(actor);
            }
        }

        public int RemoveAll()
        {
            int count = 0;
            foreach (StagedActor actor in _actors.Values.ToList())
            {
                if (actor == null) continue;
                Remove(actor);
                count++;
            }
            _actors.Clear();
            foreach (StagedFigure figure in Figures.ToList())
            {
                Remove(figure);
                count++;
            }
            _figures.Clear();
            StageRoom.Clear();
            return count;
        }

        public static int ClearArea(Vector3 centre, float radius, bool drops)
        {
            int count = 0;
            foreach (Character character in Character.GetAllCharacters().ToList())
            {
                if (character == null || character.IsPlayer() || character.GetComponent<StagedActor>() != null) continue;
                if (Vector3.Distance(character.transform.position, centre) > radius) continue;
                DestroyCreature(character.gameObject);
                count++;
            }
            if (drops)
            {
                foreach (ItemDrop drop in ItemDrop.s_instances.ToList())
                    if (drop != null && !drop.IsPiece() && Vector3.Distance(drop.transform.position, centre) <= radius) { DestroyCreature(drop.gameObject); count++; }
            }
            // Objects an earlier take spawned (any take tag), and ragdolls left by deaths.
            foreach (ZNetView view in ZNetScene.instance.m_instances.Values.ToList())
            {
                if (view == null || !view.IsValid() || Vector3.Distance(view.transform.position, centre) > radius) continue;
                if (view.GetComponent<Character>() is Character character && (character.IsPlayer() || character.GetComponent<StagedActor>() != null)) continue;
                if (view.GetZDO().GetString(TakeKey).Length == 0 && view.GetComponent<Ragdoll>() == null) continue;
                DestroyCreature(view.gameObject);
                count++;
            }
            return count;
        }

        private static void DestroyCreature(GameObject gameObject)
        {
            ZNetView view = gameObject.GetComponent<ZNetView>();
            if (view != null && view.IsValid())
            {
                if (!view.IsOwner()) view.ClaimOwnership();
                ZNetScene.instance.Destroy(gameObject);
            }
            else Destroy(gameObject);
        }

        public static GameObject FindPrefab(string name)
        {
            GameObject? prefab = ZNetScene.instance.GetPrefab(name)
                                 ?? ZNetScene.instance.m_prefabs.FirstOrDefault(p => p != null && string.Equals(p.name, name, StringComparison.OrdinalIgnoreCase));
            if (prefab == null) throw new ArgumentException($"No prefab '{name}'");
            return prefab;
        }

        private static bool Matches(Character character, string name) =>
            string.Equals(Utils.GetPrefabName(character.gameObject), name, StringComparison.OrdinalIgnoreCase)
            || character.m_name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// A new creature picks one of its random item sets in Start (a troll: fists or a log). When one of the sets has
        /// this item, the creature gets that set. Returns false when no set has it.
        /// </summary>
        private static bool ChooseSet(Humanoid creature, string item)
        {
            Humanoid.ItemSet? chosen = creature.m_randomSets?.FirstOrDefault(set =>
                set.m_items?.Any(i => i != null && string.Equals(i.name, item, StringComparison.OrdinalIgnoreCase)) == true);
            if (chosen == null) return false;
            creature.m_randomSets = new[] { chosen };
            return true;
        }

        /// <summary>Puts one of an item in the actor's inventory when it has none, then equips it.</summary>
        private static void Give(StagedActor actor, string prefabName)
        {
            if (actor.Character is not Humanoid humanoid) throw new InvalidOperationException($"{actor.Id} cannot wear items");
            ItemDrop.ItemData? item = StagedActor.FindWeapon(humanoid, prefabName);
            if (item == null)
            {
                ItemDrop drop = FindPrefab(prefabName).GetComponent<ItemDrop>() ?? throw new ArgumentException($"{prefabName} is not an item");
                ItemDrop.ItemData copy = drop.m_itemData.Clone();
                copy.m_dropPrefab = drop.gameObject;
                copy.m_stack = 1;
                if (!humanoid.GetInventory().AddItem(copy)) throw new InvalidOperationException($"{actor.Id} has no room for {prefabName}");
                item = copy;
            }
            // An item copied from a prefab has no durability, and the game does not equip a broken item.
            item.m_durability = item.GetMaxDurability();
            if (item.IsEquipable() && !humanoid.IsItemEquiped(item)) humanoid.EquipItem(item, triggerEquipEffects: false);
        }

        private static void Equip(StagedActor actor, string item)
        {
            if (actor.Character is not Humanoid humanoid) throw new InvalidOperationException($"{actor.Id} cannot hold items");
            ItemDrop.ItemData? found = StagedActor.FindWeapon(humanoid, item);
            if (found == null && humanoid is not Player)
            {
                // A creature carries only its default items: give it the item first, so a staged creature can hold
                // a prop such as a lantern or torch.
                GameObject prefab = FindPrefab(item);
                ItemDrop drop = prefab.GetComponent<ItemDrop>() ?? throw new ArgumentException($"'{item}' is not an item");
                ItemDrop.ItemData given = drop.m_itemData.Clone();
                given.m_dropPrefab = prefab;
                given.m_stack = 1;
                if (!humanoid.GetInventory().AddItem(given)) throw new InvalidOperationException($"{actor.Id} has no room for {item}");
                found = StagedActor.FindWeapon(humanoid, item);
            }
            if (found == null) throw new ArgumentException($"{actor.Id} has no {item} in its inventory");
            if (!humanoid.IsItemEquiped(found)) humanoid.EquipItem(found);
        }

        private static void Unequip(StagedActor actor, string item)
        {
            if (actor.Character is not Humanoid humanoid) throw new InvalidOperationException($"{actor.Id} cannot hold items");
            if (string.Equals(item, "all", StringComparison.OrdinalIgnoreCase))
            {
                humanoid.UnequipAllItems();
                return;
            }
            ItemDrop.ItemData found = StagedActor.FindWeapon(humanoid, item) ?? throw new ArgumentException($"{actor.Id} has no {item} in its inventory");
            if (humanoid.IsItemEquiped(found)) humanoid.UnequipItem(found, triggerEquipEffects: false);
        }

        /// <summary>
        /// Writes every fake player, its look, gear and what it is doing now (walk, sit, craft, emote) to a scene file that
        /// does not clear the area, so <c>ct_stage run &lt;name&gt;</c> brings the same people back.
        /// </summary>
        public string SaveFigures(string name, bool replace)
        {
            List<StagedFigure> figures = Figures.ToList();
            if (figures.Count == 0) throw new InvalidOperationException("There are no fake players to save");
            string path = StageScene.FilePath(name);
            if (File.Exists(path) && !replace) throw new InvalidOperationException($"{path} exists; add replace=true to write over it");
            JArray actors = new();
            JArray actions = new();
            foreach (StagedFigure figure in figures)
            {
                (JObject actor, JObject? action) = figure.Save();
                actors.Add(actor);
                if (action != null) actions.Add(action);
            }
            JObject scene = new() { ["name"] = Path.GetFileNameWithoutExtension(path), ["clear"] = false, ["actors"] = actors, ["actions"] = actions };
            StageScene.Parse(scene, name);
            Directory.CreateDirectory(StageScene.Directory);
            File.WriteAllText(path, scene.ToString(Newtonsoft.Json.Formatting.Indented));
            return $"wrote {figures.Count} fake players and {actions.Count} behaviours to {path}";
        }

        // ---- log and highlights ----

        public void Log(IStageActor? actor, string text, bool highlight = false)
        {
            bool inScene = _running || _scene != null;
            string line = actor != null ? $"{actor.Id} {text}" : text;
            _log.Add((inScene ? SceneTime : Time.time, inScene, line));
            if (_log.Count > 400) _log.RemoveAt(0);
            if (_recording.Length > 0 && ReplayRecorder.IsRecording && (highlight || actor != null))
            {
                _highlights.Add(new Highlight
                {
                    id = _highlights.Count + 1,
                    t = (float)Math.Round(Time.time - _recordStart, 3),
                    label = "stage: " + line,
                    target = "",
                    createdUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                });
            }
        }

        /// <summary>Writes &lt;recording&gt;.stage.json: each actor's user:id, the take tag and when scene time 0 plays.</summary>
        private void SaveMap()
        {
            StageMap map = new() { scene = _scene?.Name ?? "", take = _scene?.Take ?? "", sceneStart = (float)Math.Round(_start - _recordStart, 3) };
            foreach (KeyValuePair<string, string> pair in _uids) map.actors[pair.Key] = pair.Value;
            foreach (KeyValuePair<string, GameObject> pair in _props)
                if (pair.Value != null && pair.Value.GetComponent<ZNetView>() is ZNetView view && view.IsValid())
                    map.props[pair.Key] = Key(view.GetZDO().m_uid);
            string path = Path.Combine(ReplayFileIO.GetReplayDirectory(), _recording + ".valreplay");
            try { map.Save(path); }
            catch (Exception error) { cameraToolsPlugin.TemplateLogger.LogWarning("Stage map not saved: " + error.Message); }
        }

        private static string Key(ZDOID id) => $"{id.UserID}:{id.ID}";

        /// <summary>The actor takes the shafts of the nearest cart within 6 metres, or lets go of the cart it pulls.</summary>
        private static void Cart(StagedActor actor, bool pull)
        {
            if (actor.Character is not Humanoid humanoid) throw new InvalidOperationException($"{actor.Id} cannot pull a cart");
            if (!pull)
            {
                Vagon held = Vagon.m_instances.FirstOrDefault(v => v.IsAttached(humanoid)) ?? throw new InvalidOperationException($"{actor.Id} pulls no cart");
                held.Detach();
                return;
            }
            Vagon cart = Vagon.m_instances.Where(v => Vector3.Distance(v.transform.position, actor.Position) < 6f)
                .OrderBy(v => Vector3.Distance(v.m_attachPoint.position, actor.Position)).FirstOrDefault() ?? throw new InvalidOperationException($"no cart within 6 m of {actor.Id}");
            if (!cart.CanAttach(humanoid.gameObject))
                throw new InvalidOperationException($"{actor.Id} is {Vector3.Distance(humanoid.transform.position + cart.m_attachOffset, cart.m_attachPoint.position):F2} m from the shafts of the cart; the game allows {cart.m_detachDistance:F2} m");
            cart.AttachTo(humanoid.gameObject);
        }

        private static GameObject SpawnProp(StagePropSpec spec, string take)
        {
            Vector3 at = spec.At!.Ground();
            GameObject spawned = Instantiate(FindPrefab(spec.Prefab), at, Quaternion.Euler(0f, spec.Facing, 0f));
            if (spawned.GetComponent<ZNetView>() is ZNetView view && view.IsValid()) view.GetZDO().Set(TakeKey, take);
            if (spec.Items.Count > 0) Fill(spec, spawned);
            return spawned;
        }

        private static void Fill(StagePropSpec spec, GameObject spawned)
        {
            Container container = spawned.GetComponentInChildren<Container>();
            if (container == null) throw new ArgumentException($"Prop {spec.Id} has 'items' but {spec.Prefab} has no container");
            Inventory inventory = container.GetInventory();
            foreach (KeyValuePair<string, int> item in spec.Items)
                for (int count = 0; count < item.Value; count++)
                {
                    Vector2i slot = inventory.FindEmptySlot(true);
                    if (slot.x < 0) throw new ArgumentException($"Prop {spec.Id}: {spec.Prefab} has no free slot for {item.Key}");
                    ItemDrop.ItemData data = FindPrefab(item.Key).GetComponent<ItemDrop>().m_itemData.Clone();
                    data.m_dropPrefab = FindPrefab(item.Key);
                    data.m_stack = 1;
                    data.m_gridPos = slot;
                    inventory.m_inventory.Add(data);
                }
            inventory.Changed();
        }

        private void SaveHighlights()
        {
            if (_highlights.Count == 0) return;
            string path = Path.Combine(ReplayFileIO.GetReplayDirectory(), _recording + ".valreplay");
            try { Highlights.Save(path, _highlights.ToList()); }
            catch (Exception error) { cameraToolsPlugin.TemplateLogger.LogWarning("Stage highlights not saved: " + error.Message); }
        }

        public IEnumerable<string> LogLines(int last) =>
            _log.Skip(Math.Max(0, _log.Count - last)).Select(l => $"{(l.InScene ? "t" : "game")}={l.T.ToString("F2", CultureInfo.InvariantCulture)} {l.Text}");

        public string StatusLine()
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            string state = _running ? "running" : "idle";
            return $"state={state} scene={_scene?.Name ?? "none"} t={(_running ? SceneTime : 0f).ToString("F2", ci)} pending={_pending.Count} actors={_actors.Count + _figures.Count} recording={(_recording.Length > 0 ? _recording : "none")}";
        }
    }
}
