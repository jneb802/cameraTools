using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace cameraTools.Staging
{
    internal enum StageMode { Free, Hold, Track, Sleep, Walk, Face, Attack, Block, Parry, Dodge, Footwork, Jump }

    /// <summary>
    /// Drives one staged creature or the player. A creature's own AI is replaced while it is staged
    /// (StageAIPatch calls <see cref="StepCreature"/> in its place); it moves with the game's own path finding and
    /// controls, so walk, run and attack animations play as in normal play. The player is driven through
    /// Player.SetControls with its PlayerController turned off, the same input path a person uses.
    /// An actor with an opponent tracks it between moves: it faces the opponent and keeps its distance.
    /// </summary>
    internal sealed class StagedActor : MonoBehaviour, IStageActor
    {
        private const float WalkArrive = 0.6f;
        private const float RunArrive = 1.1f;
        private const float ToArrive = 0.35f;
        private const float AttackStartTimeout = 3f;
        private const float FaceTimeout = 2f;
        private const float FaceTolerance = 1f;
        /// <summary>A block that becomes a parry must be raised less than 0.25 s before the hit (Humanoid.BlockAttack).
        /// The raise blends in over 0.1 s, so the parry raises it this long before the hit the move table predicts.</summary>
        private const float ParryLead = 0.12f;
        /// <summary>The hit lands this much after the clip's hit event: the attack state's blend in and one sample.</summary>
        private const float HitLag = 0.03f;
        /// <summary>Tracking never lets the opponent come closer than this.</summary>
        private const float MinGap = 1.1f;
        private const float BlockTimeout = 10f;

        private static readonly Dictionary<BaseAI, StagedActor> ByAI = new();

        public string Id { get; set; } = "";
        public Character Character = null!;
        public BaseAI? AI;
        public bool IsPlayer;
        /// <summary>The world height a flying walk ends at, or null on the ground.</summary>
        public float? FlyHeight;
        /// <summary>The world height StageFlyPatch holds now: the higher of the start and end heights while the
        /// player travels, so it never sinks into a build on the way, and the end height above the point.</summary>
        public float? FlyHold;
        private float _flyCruise;
        /// <summary>How far below its height a flying walk may start to move sideways.</summary>
        private const float FlyClimb = 0.8f;
        /// <summary>Flying walk speed in m/s, about a running player's.</summary>
        private const float FlySpeed = 7f;
        /// <summary>How near the point, in metres across the ground, a flying walk starts to sink to its end height.</summary>
        private const float FlyLand = 1.5f;
        /// <summary>Metres a flying walk keeps above the highest surface under its path while it travels.</summary>
        private const float FlyClear = 0.6f;
        private const float PathStep = 0.25f;
        private const float PathRadius = 0.5f;
        public StageMode Mode = StageMode.Hold;
        public StageAction? Action;
        public bool Spawned;
        /// <summary>The actor this one fights (ct_stage scene actor 'opponent').</summary>
        public string Opponent = "";
        /// <summary>The distance to keep from the opponent between moves; unset keeps the distance a move ends at.</summary>
        public float? Keep;
        /// <summary>The label of the last action begun: its events are also recorded as &lt;label&gt;.&lt;event&gt;.</summary>
        public string EventLabel { get; set; } = "";
        /// <summary>When the actor's last attack started, the item that made it and its animation trigger.</summary>
        public float WindupTime = -1f;
        public string WindupItem = "";
        public string WindupTrigger = "";
        /// <summary>
        /// ZDO strings kept at these values while staged. Other mods can tag a creature a moment after it spawns (an
        /// Endgame room tags every creature that starts inside it with its run), so the values are checked every step.
        /// </summary>
        public readonly Dictionary<string, string> ZdoStrings = new(StringComparer.Ordinal);

        private Vector3? _look;
        private int _index;
        private float _deadline;
        private float _pauseUntil;
        private bool _waitingForEnd;
        private float _nextStart;
        private float _pressStart;
        private Attack? _attackBefore;
        private bool _attackStarted;
        private float _actionStart;
        private PlayerController? _controller;
        private bool _busyBefore;
        private float _keep;
        // Footwork and dodge: where the feet go; circle: the angle travelled so far.
        private Vector3 _target;
        private Vector3 _direction;
        /// <summary>jump: when the feet left the ground.</summary>
        private float _takeoff;
        /// <summary>jump: the longest wait for the landing, so a fall off a high ledge still ends.</summary>
        private const float JumpTimeout = 15f;
        private float _travelled;
        private bool _seen;
        // Parry: when to raise the shield, and when the hit is due.
        private float _raiseAt;
        private float _hitAt;

        private void KeepZdoStrings()
        {
            if (ZdoStrings.Count == 0) return;
            ZNetView view = Character != null ? Character.GetComponent<ZNetView>() : null!;
            if (view == null || !view.IsValid() || !view.IsOwner()) return;
            ZDO zdo = view.GetZDO();
            foreach (KeyValuePair<string, string> pair in ZdoStrings)
                if (zdo.GetString(pair.Key) != pair.Value) zdo.Set(pair.Key, pair.Value);
        }

        public static StagedActor? Of(BaseAI ai) => ByAI.TryGetValue(ai, out StagedActor actor) ? actor : null;

        public static StagedActor? Of(Character? character) => character != null ? character.GetComponent<StagedActor>() : null;

        public static StagedActor Attach(Character character, string id, bool spawned)
        {
            StagedActor actor = character.gameObject.GetComponent<StagedActor>() ?? character.gameObject.AddComponent<StagedActor>();
            actor.Id = id;
            actor.Character = character;
            actor.AI = character.GetComponent<BaseAI>();
            actor.IsPlayer = character is Player;
            actor.Spawned = spawned;
            if (actor.AI != null) ByAI[actor.AI] = actor;
            if (!actor.IsPlayer) StageHooks.Notify(character, true);
            actor.HoldStill(character.transform.forward);
            return actor;
        }

        public Vector3 Position => Character.transform.position;

        /// <summary>The opponent, while it is alive.</summary>
        public Character? OpponentCharacter
        {
            get
            {
                if (Opponent.Length == 0) return null;
                Character? found = StageRunner.FindActorCharacter(Opponent);
                return found != null && !found.IsDead() ? found : null;
            }
        }

        /// <summary>Where the opponent stands while it is alive: a creature, the player or a fake player (which has no Character).</summary>
        public Vector3? OpponentPoint => OpponentCharacter is Character foe ? foe.transform.position
            : Opponent.Length > 0 && StageRunner.Instance?.FindFigure(Opponent) is StagedFigure figure ? figure.Position : null;

        /// <summary>The reach of the actor's weapon: how far its attack lands.</summary>
        public float Reach => Character is Humanoid humanoid && humanoid.GetCurrentWeapon() is ItemDrop.ItemData weapon
            ? weapon.m_shared.m_attack.m_attackRange
            : 2f;

        private void OnDestroy()
        {
            if (AI != null) ByAI.Remove(AI);
            if (IsPlayer) GiveBackControls();
            StageRunner.Instance?.ActorGone(this);
        }

        private void Event(string name, string detail = "") => StageRunner.Instance?.Event(this, name, detail);

        /// <summary>recovered: an attack or a stagger has ended.</summary>
        private void Update()
        {
            if (Character == null || Mode == StageMode.Free) return;
            bool busy = Character.InAttack() || Character.IsStaggering();
            if (_busyBefore && !busy && !Character.IsDead()) Event("recovered");
            _busyBefore = busy;
        }

        // ---- events from the game (StageEventPatches, HitCapture) ----

        /// <summary>An attack reached its hit frame. A projectile's hit is where it lands, so a bow's release is not one.</summary>
        public void HitFrame(Attack attack)
        {
            if (attack.m_attackProjectile == null) Event("hit", WindupItem);
        }

        public void ProjectileLanded() => Event("hit", WindupItem + " lands");

        public void Staggered() => Event("staggered");

        /// <summary>This actor's attack met a block.</summary>
        public void Blocked(bool parried, string by) => Event(parried ? "parried" : "blocked", "by " + by);

        // ---- state changes ----

        /// <summary>Rest between moves: with a living opponent the actor tracks it, otherwise it holds still.</summary>
        public void Hold(Vector3? look)
        {
            if (OpponentPoint != null) Track();
            else HoldStill(look);
        }

        /// <summary>Stands still facing 'look' (the hold action): no tracking.</summary>
        public void HoldStill(Vector3? look)
        {
            SetBlocking(false);
            Mode = StageMode.Hold;
            Action = null;
            _look = Flat(look);
            TakeControls();
        }

        private void Track()
        {
            SetBlocking(false);
            Mode = StageMode.Track;
            Action = null;
            Vector3? opponent = OpponentPoint;
            _keep = Keep ?? Mathf.Clamp(opponent is Vector3 at ? Utils.DistanceXZ(at, Position) : 2f, MinGap, 30f);
            TakeControls();
        }

        public void Sleep()
        {
            Mode = StageMode.Sleep;
            Action = null;
            if (AI is MonsterAI monster && !monster.IsSleeping()) monster.Sleep();
        }

        public void Wake()
        {
            if (AI is MonsterAI monster && monster.IsSleeping()) monster.Wakeup();
            if (Mode == StageMode.Sleep) Hold(Character.transform.forward);
        }

        /// <summary>Gives the actor back to its own AI (or the player back to the person playing).</summary>
        public void Release(bool hunt, Character? target)
        {
            SetBlocking(false);
            Mode = StageMode.Free;
            Action = null;
            if (IsPlayer)
            {
                GiveBackControls();
                return;
            }
            StageHooks.Notify(Character, false);
            if (AI is MonsterAI monster)
            {
                if (monster.IsSleeping()) monster.Wakeup();
                if (hunt) monster.SetHuntPlayer(true);
                if (target != null) monster.m_targetCreature = target;
                if (hunt || target != null) monster.SetAlerted(true);
            }
            else if (AI != null && hunt) AI.SetAlerted(true);
        }

        public void Place(Vector3 position, Vector3? facing)
        {
            Quaternion rotation = facing is Vector3 f && Flat(f) is Vector3 flat ? Quaternion.LookRotation(flat) : Character.transform.rotation;
            if (IsPlayer && Vector3.Distance(Position, position) > 100f)
            {
                Character.TeleportTo(position, rotation, distantTeleport: true);
            }
            else
            {
                Character.transform.SetPositionAndRotation(position, rotation);
                if (Character.m_body != null)
                {
                    Character.m_body.position = position;
                    Character.m_body.rotation = rotation;
                    Character.m_body.linearVelocity = Vector3.zero;
                }
            }
            Character.SetLookDir(rotation * Vector3.forward);
            if (Character is Player player) player.FaceLookDirection();
            if (Mode == StageMode.Hold) _look = rotation * Vector3.forward;
        }

        public void Begin(StageAction action)
        {
            // A new move cuts the running one short: end it in the log and fire its label, so its window closes and the
            // moves that wait for it start.
            if (Action is StageAction running && Busy)
            {
                StageRunner.Instance?.Log(this, $"{running.Do} interrupted by {action.Do} after {Time.time - _actionStart:F2} s");
                StageRunner.Instance?.ActionFinished(running);
            }
            Action = action;
            EventLabel = action.Label;
            _actionStart = Time.time;
            _index = 0;
            _pauseUntil = 0f;
            _waitingForEnd = false;
            _nextStart = 0f;
            _seen = false;
            _travelled = 0f;
            SetBlocking(false);
            switch (action.Do)
            {
                case "walk":
                    action.ResolvePath();
                    if (action.Route.Length > 0)
                    {
                        int opened = StageRoute.Load(action.Route).OpenRouteDoors();
                        if (opened > 0) StageRunner.Instance?.Log(this, $"opened {opened} doors on route {action.Route}");
                    }
                    if (action.Jump && !IsPlayer) throw new InvalidOperationException("Only the player jumps (jump=true)");
                    Mode = StageMode.Walk;
                    if (action.Fly is float fly)
                    {
                        if (!IsPlayer || Character is not Player flyer) throw new InvalidOperationException("Only the player flies (fly=<height>)");
                        if (!flyer.IsDebugFlying()) flyer.ToggleDebugFly();
                        FlyHeight = (action.To != null ? action.To.Ground().y : Position.y) + fly;
                        float top = action.To != null ? PathTop(Position, action.To.Ground()) : float.MinValue;
                        _flyCruise = Mathf.Max(FlyHeight.Value, Position.y, top + FlyClear);
                        StageRunner.Instance?.Log(this, $"fly: path top {top:F2}, cruise {_flyCruise:F2}, end {FlyHeight.Value:F2}");
                        FlyHold = _flyCruise;
                    }
                    else FlyHeight = FlyHold = null;
                    StartLeg();
                    break;
                case "face":
                    Mode = StageMode.Face;
                    _look = Flat(action.Toward != null ? action.Toward.Ground() - Position : Compass(action.Facing ?? 0f));
                    _deadline = Time.time + FaceTimeout;
                    break;
                case "attack":
                case "press":
                    if (!IsPlayer && Character is not Humanoid) throw new InvalidOperationException($"{Id} is not a humanoid creature and has no weapons to attack with");
                    if (action.Toward == null && Against(action) is string foe) action.Toward = new StageTarget { Name = foe };
                    if (action.Do == "press" && action.Toward?.Character == null) throw new InvalidOperationException($"{Id}: press needs an opponent or against=<actor> to walk in on");
                    Mode = StageMode.Attack;
                    _deadline = Time.time + AttackStartTimeout;
                    break;
                case "block":
                    if (!IsPlayer && Character is not Humanoid) throw new InvalidOperationException($"{Id} is not a humanoid creature and cannot block");
                    Mode = StageMode.Block;
                    // A creature plays its own block clip when its controller has one (the Charred: trigger 'block').
                    if (!IsPlayer) Character.m_zanim.SetTrigger("block");
                    SetBlocking(true);
                    _deadline = Time.time + BlockTimeout;
                    break;
                case "parry":
                    if (!IsPlayer) throw new InvalidOperationException("Only the player parries (a timed block); a creature blocks with do=block");
                    if (Against(action) == null) throw new InvalidOperationException($"{Id}: parry needs an opponent or against=<actor>");
                    Mode = StageMode.Parry;
                    _raiseAt = -1f;
                    _hitAt = -1f;
                    _deadline = Time.time + 4f;
                    break;
                case "dodge":
                    if (!IsPlayer) throw new InvalidOperationException("Only the player dodges");
                    Mode = StageMode.Dodge;
                    _direction = SideDirection(action.Side);
                    _deadline = Time.time + 2f;
                    break;
                case "step":
                case "backstep":
                case "strafe":
                case "circle":
                    Mode = StageMode.Footwork;
                    StartFootwork(action);
                    break;
                default:
                    throw new InvalidOperationException($"{action.Do} is not a running action");
            }
            TakeControls();
        }

        public bool Busy => Mode is StageMode.Walk or StageMode.Face or StageMode.Attack or StageMode.Block or StageMode.Parry or StageMode.Dodge or StageMode.Footwork or StageMode.Jump;

        /// <summary>The actor a move answers: the action's 'against', else the actor's opponent; null when neither is alive.</summary>
        private string? Against(StageAction action)
        {
            string id = action.Against.Length > 0 ? action.Against : Opponent;
            return id.Length > 0 && StageRunner.FindActorCharacter(id) is Character found && !found.IsDead() ? id : null;
        }

        private Character? AgainstCharacter(StageAction action) => Against(action) is string id ? StageRunner.FindActorCharacter(id) : null;

        /// <summary>A flat unit direction for left, right, back or forward, seen from the actor facing what it answers.</summary>
        private Vector3 SideDirection(string side)
        {
            Character? foe = Action != null ? AgainstCharacter(Action) : OpponentCharacter;
            Vector3 forward = Flat(foe != null ? foe.transform.position - Position : Character.transform.forward) ?? Vector3.forward;
            Vector3 right = Vector3.Cross(Vector3.up, forward);
            return side switch { "left" => -right, "right" => right, "forward" => forward, _ => -forward };
        }

        private void StartFootwork(StageAction action)
        {
            Character? foe = AgainstCharacter(action);
            if (foe == null && action.Do != "step") throw new InvalidOperationException($"{Id}: {action.Do} needs an opponent or against=<actor>");
            float metres = action.Metres ?? 1f;
            switch (action.Do)
            {
                case "step":
                    _direction = SideDirection("forward");
                    // Never closer than MinGap to what it steps toward.
                    float room = foe != null ? Utils.DistanceXZ(foe.transform.position, Position) - MinGap : metres;
                    _target = Position + _direction * Mathf.Clamp(metres, 0f, Mathf.Max(0f, room));
                    break;
                case "backstep":
                    _direction = SideDirection("back");
                    _target = Position + _direction * metres;
                    break;
                case "strafe":
                    _direction = SideDirection(action.Side);
                    _target = Position + _direction * metres;
                    break;
                case "circle":
                    _target = Position;
                    break;
            }
            _deadline = Time.time + 4f + (action.Do == "circle" ? action.Degrees / 45f : metres);
        }

        /// <summary>The point the feet go next. A circle keeps its distance around the opponent, 30 degrees ahead at a time.</summary>
        private Vector3 FootworkPoint(StageAction action)
        {
            if (action.Do != "circle") return _target;
            Character foe = AgainstCharacter(action)!;
            Vector3 offset = Position - foe.transform.position;
            offset.y = 0f;
            float radius = action.Metres ?? Mathf.Max(offset.magnitude, MinGap);
            float sign = action.Side == "right" ? -1f : 1f;
            float ahead = Mathf.Min(30f, action.Degrees - _travelled);
            return foe.transform.position + Quaternion.AngleAxis(sign * ahead, Vector3.up) * offset.normalized * radius;
        }

        /// <summary>True when the footwork move is over. Records the angle a circle has travelled.</summary>
        private bool FootworkDone(StageAction action, float arrive)
        {
            if (action.Do == "circle")
            {
                Character? foe = AgainstCharacter(action);
                if (foe == null) return true;
                Vector3 now = Position - foe.transform.position;
                Vector3 before = _target - foe.transform.position;
                now.y = 0f;
                before.y = 0f;
                _travelled += Vector3.Angle(before, now);
                _target = Position;
                return _travelled >= action.Degrees - 3f;
            }
            return Utils.DistanceXZ(_target, Position) < arrive || Vector3.Dot(_target - Position, _direction) < 0f;
        }

        // ---- creature steps (called from the AI update in place of the creature's own AI) ----

        /// <summary>The velocity StageFlyPatch gives a creature in the air (a Seeker after its take-off), or null for the game's own.</summary>
        public Vector3? FlyVelocity;
        /// <summary>How far from its target's centre a dive ends, across the ground.</summary>
        private const float DiveGap = 1.7f;
        /// <summary>How near a point in the air counts as arrived.</summary>
        private const float FlyArrive = 0.4f;

        public void StepCreature(float dt)
        {
            FlyVelocity = null;
            if (AI == null || Character.IsDead()) return;
            switch (Mode)
            {
                case StageMode.Sleep:
                    AI.StopMoving();
                    break;
                case StageMode.Hold:
                    AI.StopMoving();
                    if (_look is Vector3 look && !Character.InAttack()) AI.LookTowards(look);
                    break;
                case StageMode.Track:
                    StepCreatureTrack();
                    break;
                case StageMode.Face:
                    AI.StopMoving();
                    if (_look is Vector3 face)
                    {
                        AI.LookTowards(face);
                        if (AI.IsLookingTowards(face, 5f) || Time.time > _deadline) Finish("facing", face);
                    }
                    else Finish("facing", null);
                    break;
                case StageMode.Walk:
                    StepCreatureWalk(dt);
                    break;
                case StageMode.Attack:
                    StepCreatureAttack();
                    break;
                case StageMode.Block:
                    AI.StopMoving();
                    if (OpponentCharacter is Character foe) AI.LookTowards(Flat(foe.transform.position - Position) ?? Character.transform.forward);
                    if (UntilFired() || Time.time > _deadline) Finish("block done", null);
                    break;
                case StageMode.Footwork:
                {
                    // A creature has no strafe or backstep clip (the Charred's controller has only walk, run and turn):
                    // it turns and walks to the point, then faces what it answers.
                    StageAction action = Action!;
                    if (FootworkDone(action, 0.4f) || Time.time > _deadline)
                    {
                        Finish(Time.time > _deadline ? "stuck" : "arrived", AgainstCharacter(action) is Character answered ? answered.transform.position - Position : null);
                        break;
                    }
                    AI.MoveTowards((FootworkPoint(action) - Position).normalized, action.Pace != "walk");
                    break;
                }
            }
        }

        private void StepCreatureTrack()
        {
            if (OpponentPoint is not Vector3 foe)
            {
                HoldStill(Character.transform.forward);
                return;
            }
            Vector3 to = foe - Position;
            float distance = Utils.DistanceXZ(foe, Position);
            if (Keep == null) _keep = Mathf.Max(MinGap, Mathf.Min(_keep, distance));
            if (!Character.InAttack()) AI!.LookTowards(Flat(to) ?? Character.transform.forward);
            if (distance > _keep + 0.6f && !Character.InAttack()) AI!.MoveTowards(to.normalized, false);
            else AI!.StopMoving();
        }

        private void StepCreatureWalk(float dt)
        {
            StageAction action = Action!;
            if (Time.time < _pauseUntil)
            {
                AI!.StopMoving();
                if (HoldLook(action) is Vector3 sight) AI.LookTowards(sight - Position);
                return;
            }
            Vector3 point = PointAt(_index);
            bool run = action.Pace != "walk";
            bool flying = Character.IsFlying();
            float distance = flying ? Vector3.Distance(point, Position) : Utils.DistanceXZ(point, Position);
            if (distance < (flying ? FlyArrive : _index == action.ToIndex ? ToArrive : run ? RunArrive : WalkArrive))
            {
                NextLeg();
                return;
            }
            if (Time.time > _deadline)
            {
                StageRunner.Instance?.Log(this, $"walk stuck before point {_index + 1}/{action.Points.Count}, {distance:F1} m short");
                Finish("stuck", null);
                return;
            }
            if (flying)
            {
                // Straight through the air to the point's own height, slowing down near it. The game's MoveTo would
                // choose its own height above the ground.
                AI!.StopMoving();
                Vector3 to = point - Position;
                if ((action.Toward != null && action.Toward.Present ? Flat(action.Toward.Ground() - Position) : Flat(to)) is Vector3 ahead) AI.LookTowards(ahead);
                FlyVelocity = to.normalized * Mathf.Min(run ? Character.m_flyFastSpeed : Character.m_flySlowSpeed, distance * 2.5f);
                return;
            }
            // The game's MoveTo counts itself arrived within 1 m running (0.5 m walking), so the last metre to a 'to'
            // point is a straight step at walking speed, which also keeps a runner from overshooting a 0.35 m target.
            if (_index == action.ToIndex && distance < 1.5f) AI!.MoveTowards((point - Position).normalized, false);
            // The game's path finding when it finds a path; straight at the point when it does not (off the nav mesh).
            else if (AI!.FindPath(point) && AI.m_path.Count > 0) AI.MoveTo(dt, point, 0f, run);
            else AI.MoveTowards((point - Position).normalized, run);
        }

        private void StepCreatureAttack()
        {
            StageAction action = Action!;
            Humanoid humanoid = (Humanoid)Character;
            Vector3? aim = action.Toward is StageTarget toward && toward.Present ? toward.AimPoint() : null;
            if (aim is Vector3 aimPoint) AI!.LookAt(aimPoint);
            if (_waitingForEnd)
            {
                AI!.StopMoving();
                if (action.Dive is float dive && action.Toward != null && action.Toward.Present && Character.IsFlying() && Character.InAttack()) DiveAt(action.Toward.Ground(), dive);
                if (Character.InAttack()) return;
                _waitingForEnd = false;
                _nextStart = Time.time + action.Gap;
                _deadline = _nextStart + AttackStartTimeout;
            }
            if (Time.time < _nextStart)
            {
                AI!.StopMoving();
                return;
            }
            int total = action.Attacks.Count > 0 ? action.Attacks.Count : action.Count;
            if (_index >= total)
            {
                AI!.StopMoving();
                Finish("attacks done", aim is Vector3 a ? a - Position : null);
                return;
            }
            if (action.Attacks.Count > 0)
            {
                string name = action.Attacks[_index];
                ItemDrop.ItemData? item = FindWeapon(humanoid, name);
                if (item == null)
                {
                    StageRunner.Instance?.Log(this, $"has no attack '{name}' (ct_stage attacks {Id} lists them)");
                    _index++;
                    return;
                }
                if (humanoid.GetCurrentWeapon() != item) humanoid.EquipItem(item, triggerEquipEffects: false);
            }
            Character? victim = action.Toward?.Character;
            // press: walk in until the next attack reaches.
            if (action.Do == "press" && victim != null && Utils.DistanceXZ(victim.transform.position, Position) > Reach * 0.8f)
            {
                AI!.MoveTowards((victim.transform.position - Position).normalized, true);
                _deadline = Time.time + AttackStartTimeout;
                return;
            }
            AI!.StopMoving();
            if (aim is Vector3 target && !AI.IsLookingAt(target, 20f) && Time.time < _deadline - AttackStartTimeout * 0.5f) return;
            if (humanoid.StartAttack(victim, false))
            {
                Windup(humanoid);
                _index++;
                _waitingForEnd = true;
                return;
            }
            if (Time.time > _deadline)
            {
                StageRunner.Instance?.Log(this, $"attack {AttackName(humanoid)} could not start in {AttackStartTimeout:F0} s");
                _index++;
                _nextStart = Time.time;
                _deadline = Time.time + AttackStartTimeout;
            }
        }

        /// <summary>Flies at a target's feet until DiveGap metres in front of it, then stays there for the hit.</summary>
        private void DiveAt(Vector3 feet, float speed)
        {
            Vector3 back = Flat(Position - feet) ?? -Character.transform.forward;
            Vector3 to = feet + back.normalized * DiveGap - Position;
            FlyVelocity = to.normalized * Mathf.Min(speed, to.magnitude * 8f);
        }

        /// <summary>An attack started: records what it is, for a parry that answers it, and fires windup.</summary>
        private void Windup(Humanoid humanoid)
        {
            WindupTime = Time.time;
            WindupItem = AttackName(humanoid);
            Attack? attack = humanoid.m_currentAttack;
            WindupTrigger = attack == null ? "" : attack.m_attackChainLevels > 1 ? attack.m_attackAnimation + attack.m_currentAttackCainLevel : attack.m_attackAnimation;
            Event("windup", $"{WindupItem} {WindupTrigger}");
        }

        // ---- player steps ----

        private void FixedUpdate()
        {
            KeepZdoStrings();
            if (!IsPlayer || Mode == StageMode.Free || Character is not Player player || player != Player.m_localPlayer) return;
            Vector3 move = Vector3.zero;
            bool attack = false, attackHold = false, secondary = false, secondaryHold = false, block = false, run = false, dodge = false, jump = false;
            switch (Mode)
            {
                case StageMode.Hold:
                    if (_look is Vector3 look) player.SetLookDir(look);
                    break;
                case StageMode.Track:
                {
                    Character? foe = OpponentCharacter;
                    if (foe == null)
                    {
                        HoldStill(player.transform.forward);
                        break;
                    }
                    TurnToward(player, foe.transform.position - Position);
                    float distance = Utils.DistanceXZ(foe.transform.position, Position);
                    if (Keep == null) _keep = Mathf.Max(MinGap, Mathf.Min(_keep, distance));
                    player.SetWalk(true);
                    if (distance > _keep + 0.5f) move = Vector3.forward;
                    else if (distance < Mathf.Min(_keep, MinGap) - 0.2f || (Keep != null && distance < _keep - 0.5f))
                    {
                        // Giving ground with the shield up keeps the player facing the opponent while the feet move back.
                        move = Vector3.back;
                        block = true;
                    }
                    break;
                }
                case StageMode.Face:
                    if (_look is Vector3 face)
                    {
                        if (TurnToward(player, face) > FaceTolerance && Time.time < _deadline) break;
                    }
                    Finish("facing", _look);
                    break;
                case StageMode.Walk:
                {
                    StageAction action = Action!;
                    if (Time.time < _pauseUntil)
                    {
                        // A route stop: the walker turns to what a visitor would look at there.
                        if (HoldLook(action) is Vector3 sight) TurnToward(player, sight - Position);
                        break;
                    }
                    Vector3 point = PointAt(_index);
                    Vector3 to = point - Position;
                    to.y = 0f;
                    // A flying walk climbs to its cruise height before it moves and sinks to its end height only above
                    // the point, so it never crosses the build lower down.
                    if (FlyHeight != null) FlyHold = to.magnitude > FlyLand ? _flyCruise : FlyHeight;
                    if (FlyHold is float hold && Position.y < hold - FlyClimb && Time.time <= _deadline) break;
                    if (to.magnitude < (_index == action.ToIndex ? ToArrive : WalkArrive))
                    {
                        NextLeg();
                        break;
                    }
                    if (Time.time > _deadline)
                    {
                        StageRunner.Instance?.Log(this, $"walk stuck before point {_index + 1}/{action.Points.Count}, {to.magnitude:F1} m short");
                        Finish("stuck", null);
                        break;
                    }
                    player.SetLookDir(to.normalized);
                    player.SetWalk(action.Pace == "walk");
                    move = Vector3.forward;
                    run = action.Pace == "sprint";
                    // Debug fly moves at m_debugFlySpeed (20 m/s) times the move length: fly at a run, slowing near the point.
                    if (FlyHeight != null)
                    {
                        move *= Mathf.Clamp01(Mathf.Min(FlySpeed, to.magnitude * 2f) / Character.m_debugFlySpeed);
                        run = false;
                    }
                    break;
                }
                case StageMode.Attack:
                {
                    StageAction action = Action!;
                    Character? victim = action.Toward?.Character;
                    // A target that died is removed: keep the last look, or AimPoint throws every frame and the press never ends.
                    if (action.Toward != null && action.Toward.Present) player.SetLookDir((action.Toward.AimPoint() - player.GetEyePoint()).normalized);
                    // press: walk in while the swings come, so each one still reaches.
                    // Reach counts from the victim's skin: a large creature's body keeps the player's centre farther away.
                    if (action.Do == "press" && victim != null && !victim.IsDead() && Utils.DistanceXZ(victim.transform.position, Position) - victim.GetRadius() > Reach * 0.8f)
                    {
                        player.SetWalk(false);
                        move = Vector3.forward;
                        // Out of reach with no swing on the way: close in first, or the swing starts here and lands short.
                        if (!_waitingForEnd && !player.InAttack()) break;
                    }
                    if (Time.time < _nextStart) break;
                    // The target fell to an earlier swing: let go of the button, or the held press swings on at nothing.
                    bool targetDown = _index > 0 && action.Toward != null && action.Toward.Point == null && action.Toward.Name.Length > 0
                                      && (StageRunner.FindActorCharacter(action.Toward.Name) is not Character target || target.IsDead())
                                      && StageRunner.Instance?.FindFigure(action.Toward.Name) == null;
                    if (_index >= action.Count || targetDown)
                    {
                        // A bow counts as in attack while it can draw again; its shots are done once the last arrow is loosed.
                        bool bowDone = player.GetCurrentWeapon() is ItemDrop.ItemData held && held.m_shared.m_attack.m_bowDraw && !player.IsDrawingBow();
                        if (!player.InAttack() || bowDone) Finish(targetDown && _index < action.Count ? "attacks done, target down" : "attacks done", null);
                        break;
                    }
                    string kind = action.Secondary ? "secondary" : "primary";
                    if (!action.Secondary && player.GetCurrentWeapon() is ItemDrop.ItemData bow && bow.m_shared.m_attack.m_bowDraw)
                    {
                        // A bow draws while the button is held and shoots on release: hold it for hold=s, then let go.
                        if (!_waitingForEnd)
                        {
                            _waitingForEnd = true;
                            _pressStart = Time.time;
                            attack = true;
                            StageRunner.Instance?.Log(this, $"draws {bow.m_shared.m_name} {_index + 1}/{action.Count} for {action.Hold:F2} s");
                            Windup(player);
                        }
                        if (Time.time - _pressStart < action.Hold)
                        {
                            attackHold = true;
                            break;
                        }
                        StageRunner.Instance?.Log(this, $"looses shot {_index + 1}/{action.Count}");
                        _waitingForEnd = false;
                        _index++;
                        _nextStart = Time.time + Mathf.Max(action.Gap, 0.4f);
                        break;
                    }
                    if (!_waitingForEnd)
                    {
                        // A new press: hold the button until the game starts a new swing. A press made during a swing
                        // stays queued while the button is held, so a combo chains when the swing's chain window opens.
                        _waitingForEnd = true;
                        _attackStarted = false;
                        _pressStart = Time.time;
                        _attackBefore = player.m_currentAttack;
                        if (action.Secondary) secondary = true; else attack = true;
                        StageRunner.Instance?.Log(this, $"{kind} attack {_index + 1}/{action.Count} pressed");
                    }
                    if (!_attackStarted && player.m_currentAttack != null && player.m_currentAttack != _attackBefore)
                    {
                        _attackStarted = true;
                        StageRunner.Instance?.Log(this, $"{kind} attack {_index + 1}/{action.Count} started after {Time.time - _pressStart:F2} s");
                        Windup(player);
                    }
                    bool timedOut = !_attackStarted && Time.time - _pressStart > AttackStartTimeout;
                    if (timedOut) StageRunner.Instance?.Log(this, $"{kind} attack {_index + 1}/{action.Count} did not start in {AttackStartTimeout:F0} s");
                    if (timedOut || (_attackStarted && Time.time - _pressStart >= action.Hold))
                    {
                        _waitingForEnd = false;
                        _index++;
                        _nextStart = Time.time + Mathf.Max(action.Gap, Time.fixedDeltaTime);
                        break;
                    }
                    if (action.Secondary) secondaryHold = true; else attackHold = true;
                    break;
                }
                case StageMode.Block:
                    if (Action!.Toward != null && Action.Toward.Present) TurnToward(player, Action.Toward.Ground() - Position);
                    else if (OpponentCharacter is Character blocking) TurnToward(player, blocking.transform.position - Position);
                    block = true;
                    if (UntilFired() || Time.time > _deadline) Finish("block done", null);
                    break;
                case StageMode.Parry:
                    block = StepParry(player);
                    break;
                case StageMode.Dodge:
                {
                    if (OpponentCharacter is Character foe) player.SetLookDir(Flat(foe.transform.position - Position) ?? player.transform.forward);
                    if (!_seen)
                    {
                        if (player.InDodge()) _seen = true;
                        else
                        {
                            move = Local(player, _direction);
                            dodge = true;
                        }
                    }
                    else if (!player.InDodge()) Finish("dodged", OpponentCharacter is Character after ? after.transform.position - Position : null);
                    if (Time.time > _deadline) Finish(_seen ? "dodged" : "dodge did not start", null);
                    break;
                }
                case StageMode.Jump:
                {
                    // A walk with jump=true ends in a running jump: press jump until the feet leave the ground, then keep
                    // the stride going through the air until the player lands (off a ledge, that can be a long fall).
                    player.SetLookDir(_direction);
                    move = Vector3.forward;
                    run = Action!.Pace == "sprint";
                    if (!_seen)
                    {
                        if (!player.IsOnGround())
                        {
                            _seen = true;
                            _takeoff = Time.time;
                            Event("jumped", $"at {Position.x:F1},{Position.y:F1},{Position.z:F1}");
                        }
                        else jump = true;
                    }
                    else if (player.IsOnGround() && Time.time - _takeoff > 0.2f)
                    {
                        Event("landed", $"at {Position.x:F1},{Position.y:F1},{Position.z:F1} after {Time.time - _takeoff:F2} s in the air");
                        Finish("landed", _direction);
                        break;
                    }
                    if (Time.time > _deadline) Finish(_seen ? "still in the air" : "jump did not start", _direction);
                    break;
                }
                case StageMode.Footwork:
                {
                    StageAction action = Action!;
                    Character? foe = AgainstCharacter(action);
                    if (FootworkDone(action, 0.15f) || Time.time > _deadline)
                    {
                        Finish(Time.time > _deadline ? "stuck" : "arrived", foe != null ? foe.transform.position - Position : null);
                        break;
                    }
                    // Facing the opponent with the shield raised, the player's feet play its strafe and backstep clips.
                    if (foe != null) player.SetLookDir(Flat(foe.transform.position - Position) ?? player.transform.forward);
                    player.SetWalk(action.Pace == "walk");
                    move = Local(player, FootworkPoint(action) - Position);
                    block = foe != null;
                    break;
                }
            }
            player.SetControls(move, attack, attackHold, secondary, secondaryHold, block, block, jump, false, run, false, dodge);
        }

        /// <summary>
        /// The parry: faces the attacker, raises the shield ParryLead seconds before the hit the move table predicts for
        /// the attack it is making, and lowers it after the hit. With no prediction (a bow), it blocks until the hit.
        /// </summary>
        private bool StepParry(Player player)
        {
            StageAction action = Action!;
            string id = Against(action) ?? "";
            StagedActor? foe = StageRunner.Instance?.Find(id);
            Character? attacker = foe != null ? foe.Character : null;
            if (attacker != null) TurnToward(player, attacker.transform.position - Position);
            if (_raiseAt < 0f && foe != null && attacker != null && attacker.InAttack() && foe.WindupTime >= _actionStart - 2f)
            {
                float? hit = MoveTable.HitTime(attacker, foe.WindupItem, foe.WindupTrigger);
                _hitAt = hit is float seconds ? foe.WindupTime + seconds + HitLag : -1f;
                _raiseAt = hit != null ? _hitAt - ParryLead : Time.time;
                _deadline = (hit != null ? _hitAt : Time.time + 3f) + 1f;
                StageRunner.Instance?.Log(this, hit != null
                    ? $"parry: {foe.WindupItem} hits in {_hitAt - Time.time:F2} s; shield up in {_raiseAt - Time.time:F2} s"
                    : $"parry: the move table has no hit time for {foe.WindupItem}; blocking until it hits");
            }
            // The shield stays up 0.2 s after the hit, so the block reads; until=<event> ends it on that event instead.
            StageRunner? runner = StageRunner.Instance;
            bool landed = runner != null && runner.FiredSince($"{id}.hit", runner.SceneTimeAt(_actionStart)) && runner.SceneTime > runner.EventTime($"{id}.hit") + 0.2f;
            if (landed || UntilFired())
            {
                Finish("parry done", attacker != null ? attacker.transform.position - Position : null);
                return false;
            }
            if (Time.time > _deadline)
            {
                Finish(_raiseAt < 0f ? "no attack to parry" : "parry done", null);
                return false;
            }
            return _raiseAt >= 0f && Time.time >= _raiseAt;
        }

        private bool UntilFired() => Action != null && Action.Until.Length > 0 && StageRunner.Instance != null && StageRunner.Instance.FiredSince(Action.Until, StageRunner.Instance.SceneTimeAt(_actionStart));

        /// <summary>Turns the player toward a direction at its turn speed, as the game turns a walking player (a snap
        /// shows as a jump in the replay). Returns the angle still to turn.</summary>
        private static float TurnToward(Player player, Vector3 direction)
        {
            if (Flat(direction) is not Vector3 flat) return 0f;
            player.SetLookDir(flat);
            Quaternion target = Quaternion.LookRotation(flat);
            player.transform.rotation = Quaternion.RotateTowards(player.transform.rotation, target, player.m_turnSpeed * Time.fixedDeltaTime);
            return Quaternion.Angle(player.transform.rotation, target);
        }

        /// <summary>A world direction as the player's move input: x right and z forward of where it looks.</summary>
        private static Vector3 Local(Player player, Vector3 world)
        {
            if (Flat(world) is not Vector3 flat) return Vector3.zero;
            Vector3 forward = Flat(player.GetLookDir()) ?? player.transform.forward;
            Vector3 right = Vector3.Cross(Vector3.up, forward);
            return new Vector3(Vector3.Dot(flat, right), 0f, Vector3.Dot(flat, forward));
        }

        /// <summary>A humanoid blocks with its shield or weapon while this is on (Character.m_blocking).</summary>
        private void SetBlocking(bool on)
        {
            if (!IsPlayer && Character is Humanoid && Character.m_blocking != on) Character.m_blocking = on;
        }

        private void TakeControls()
        {
            if (!IsPlayer || _controller != null) return;
            _controller = Character.GetComponent<PlayerController>();
            if (_controller != null) _controller.enabled = false;
        }

        private void GiveBackControls()
        {
            if (Character is Player player)
            {
                player.SetWalk(false);
                player.SetControls(Vector3.zero, false, false, false, false, false, false, false, false, false, false);
            }
            if (_controller != null) _controller.enabled = true;
            _controller = null;
        }

        // ---- shared ----

        /// <summary>A walk point; the point that follows 'to' stops 'stop' metres short of it, on the side the actor comes from.</summary>
        private Vector3 PointAt(int index)
        {
            StageAction action = Action!;
            if (index != action.ToIndex || action.To == null) return action.Points[index];
            Vector3 goal = action.To.Ground();
            float stop = action.Stop ?? (action.To.Point == null && action.To.Character != null ? 1.5f : 0f);
            Vector3 from = goal - Position;
            from.y = 0f;
            return from.magnitude <= stop ? Position : goal - from.normalized * stop;
        }

        // Building pieces only: trees and rocks near the path would lift the player far out of frame, and a flying
        // player passes their thin trunks. Set on first use: Unity refuses LayerMask.GetMask in a constructor.
        private static int _flyMask;
        private static int FlyMask => _flyMask != 0 ? _flyMask : _flyMask = LayerMask.GetMask("piece", "vehicle");

        /// <summary>
        /// The highest building piece under the straight line from one point to another: a sphere as wide as the player
        /// dropped every PathStep metres, so a thin wall across the path is found.
        /// </summary>
        private static float PathTop(Vector3 from, Vector3 to)
        {
            float top = float.MinValue;
            int samples = Mathf.Max(2, Mathf.CeilToInt(Utils.DistanceXZ(from, to) / PathStep));
            for (int i = 0; i <= samples; i++)
            {
                Vector3 at = Vector3.Lerp(from, to, i / (float)samples);
                at.y = Mathf.Max(from.y, to.y) + 60f;
                if (Physics.SphereCast(at, PathRadius, Vector3.down, out RaycastHit hit, 120f, FlyMask)) top = Mathf.Max(top, hit.point.y);
            }
            return top;
        }

        /// <summary>What the walker looks at while it holds at the point it just reached, if the route gives one.</summary>
        private Vector3? HoldLook(StageAction action) =>
            _index >= 1 && _index - 1 < action.PointLooks.Count ? action.PointLooks[_index - 1] : null;

        private void StartLeg()
        {
            StageAction action = Action!;
            float distance = Utils.DistanceXZ(PointAt(_index), Position);
            float speed = action.Pace == "walk" ? 1f : 2.5f;
            _deadline = Time.time + Mathf.Max(6f, distance / speed * 2f + 4f);
        }

        private void NextLeg()
        {
            StageAction action = Action!;
            float hold = action.PointHolds.Count > _index ? action.PointHolds[_index] : 0f;
            _index++;
            if (_index >= action.Points.Count)
            {
                Vector3 last = PointAt(action.Points.Count - 1);
                Vector3 previous = action.Points.Count > 1 ? PointAt(action.Points.Count - 2) : Position;
                if (action.Jump)
                {
                    // Jump at the last point without stopping, along the last leg.
                    Mode = StageMode.Jump;
                    _direction = Flat(last - previous) ?? Flat(Character.transform.forward) ?? Vector3.forward;
                    _seen = false;
                    _deadline = Time.time + JumpTimeout;
                    StageRunner.Instance?.Log(this, "jump pressed at the end of the walk");
                    return;
                }
                Vector3 endLook = action.Toward != null ? action.Toward.Ground() - Position
                    : action.To != null ? action.To.Ground() - Position
                    : action.Facing is float facing ? Compass(facing)
                    : last - previous;
                Finish("arrived", Flat(endLook));
                return;
            }
            _pauseUntil = Time.time + hold;
            StartLeg();
            _deadline += hold;
        }

        private void Finish(string result, Vector3? look)
        {
            StageAction? action = Action;
            if (action == null) return;
            StageRunner.Instance?.Log(this, $"{action.Do} {result} after {Time.time - _actionStart:F2} s");
            if (result == "arrived") Event("arrived");
            if (action.Do == "walk" && action.Then == "release") Release(action.Hunt, action.Target?.Character);
            else Hold(look ?? Character.transform.forward);
            StageRunner.Instance?.ActionFinished(action);
        }

        private static Vector3? Flat(Vector3? direction)
        {
            if (direction is not Vector3 d) return null;
            d.y = 0f;
            return d.sqrMagnitude < 0.0001f ? null : d.normalized;
        }

        public static Vector3 Compass(float degrees)
        {
            float radians = degrees * Mathf.Deg2Rad;
            return new Vector3(Mathf.Sin(radians), 0f, Mathf.Cos(radians));
        }

        public static ItemDrop.ItemData? FindWeapon(Humanoid humanoid, string name) =>
            humanoid.GetInventory().GetAllItems().FirstOrDefault(i => i.m_dropPrefab != null && string.Equals(i.m_dropPrefab.name, name, StringComparison.OrdinalIgnoreCase))
            ?? humanoid.GetInventory().GetAllItems().FirstOrDefault(i => string.Equals(i.m_shared.m_name, name, StringComparison.OrdinalIgnoreCase));

        public static string AttackName(Humanoid humanoid)
        {
            ItemDrop.ItemData? weapon = humanoid.GetCurrentWeapon();
            return weapon == null ? "none" : weapon.m_dropPrefab != null ? weapon.m_dropPrefab.name : weapon.m_shared.m_name;
        }

        public string StatusLine()
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            Vector3 p = Position;
            Vector3 f = Character.transform.forward;
            float heading = (Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg + 360f) % 360f;
            string detail = Mode switch
            {
                StageMode.Walk when Action != null => $" point={_index + 1}/{Action.Points.Count}",
                StageMode.Attack when Action != null => $" attack={_index}/{(Action.Attacks.Count > 0 ? Action.Attacks.Count : Action.Count)}",
                StageMode.Track => $" opponent={Opponent} keep={_keep.ToString("F1", ci)}",
                _ => ""
            };
            string sleeping = AI is MonsterAI monster && monster.IsSleeping() ? " sleeping" : "";
            return $"actor {Id} {(IsPlayer ? "player" : Utils.GetPrefabName(Character.gameObject))} mode={Mode.ToString().ToLowerInvariant()}{detail}{sleeping} " +
                   $"pos={p.x.ToString("F1", ci)},{p.y.ToString("F1", ci)},{p.z.ToString("F1", ci)} facing={heading.ToString("F0", ci)} " +
                   $"health={Character.GetHealth().ToString("F0", ci)}/{Character.GetMaxHealth().ToString("F0", ci)}";
        }
    }
}
