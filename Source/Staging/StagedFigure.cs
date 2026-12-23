using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using cameraTools.Replay;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>What the stage log, events and status need from any staged actor: a creature, the player or a fake player.</summary>
    internal interface IStageActor
    {
        string Id { get; }
        /// <summary>The label of the last action begun: its events are also recorded as &lt;label&gt;.&lt;event&gt;.</summary>
        string EventLabel { get; }
        bool Busy { get; }
        string StatusLine();
    }

    /// <summary>
    /// How a fake player looks, with the character creator's choices: body, hair, beard, skin tone and hair colour.
    /// Unset values come from the actor's id, so each fake player looks different and the same every time.
    /// </summary>
    internal sealed class FigureLook
    {
        // The character creator's colour ranges (NewCharacterPanel, PlayerCustomizaton).
        private static readonly Color SkinLight = Color.white;
        private static readonly Color SkinDark = new(0.3f, 0.3f, 0.3f);
        private static readonly Color HairFair = new(1f, 0.931f, 0.706f);
        private static readonly Color HairRed = new(1f, 0.488f, 0.279f);

        public string Body = "";
        public string Hair = "";
        public string Beard = "";
        /// <summary>0 is the lightest skin, 1 the darkest.</summary>
        public float? Skin;
        /// <summary>0 is fair hair, 1 red.</summary>
        public float? HairTone;
        /// <summary>0 is near black, 1 the lightest.</summary>
        public float? HairShade;

        /// <summary>Reads a "look" object, or the same keys on the actor itself (body, hair, beard, skin, hair_tone, hair_shade).</summary>
        public static FigureLook Parse(JObject actor)
        {
            JObject json = actor["look"] as JObject ?? actor;
            FigureLook look = new()
            {
                Body = (StageActorSpec.Text(json, "body") ?? "").ToLowerInvariant(),
                Hair = StageActorSpec.Text(json, "hair") ?? "",
                Beard = StageActorSpec.Text(json, "beard") ?? "",
                Skin = json.Value<float?>("skin"),
                HairTone = json.Value<float?>("hair_tone"),
                HairShade = json.Value<float?>("hair_shade")
            };
            if (look.Body is not ("" or "male" or "female")) throw new ArgumentException($"body is male or female, not '{look.Body}'");
            foreach (float? value in new[] { look.Skin, look.HairTone, look.HairShade })
                if (value is float v && (v < 0f || v > 1f)) throw new ArgumentException("skin, hair_tone and hair_shade are 0 to 1");
            return look;
        }

        /// <summary>Fills every unset value from the id, and checks the hair and beard names.</summary>
        public FigureLook Resolve(string id)
        {
            System.Random random = new(id.ToLowerInvariant().GetStableHashCode());
            string body = Body.Length > 0 ? Body : random.Next(2) == 0 ? "male" : "female";
            return new FigureLook
            {
                Body = body,
                Hair = Customization(Hair, "Hair", random, noneChance: 0.05),
                Beard = Customization(Beard, "Beard", random, noneChance: body == "female" ? 1.0 : 0.2),
                Skin = Skin ?? (float)Math.Round(random.NextDouble() * 0.7, 2),
                HairTone = HairTone ?? (float)Math.Round(random.NextDouble(), 2),
                HairShade = HairShade ?? (float)Math.Round(0.15 + random.NextDouble() * 0.85, 2)
            };
        }

        private static string Customization(string chosen, string prefix, System.Random random, double noneChance)
        {
            if (chosen.Equals("none", StringComparison.OrdinalIgnoreCase)) return "none";
            string[] all = ObjectDB.instance.m_items
                .Where(i => i != null && i.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            && i.GetComponent<ItemDrop>()?.m_itemData.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Customization)
                .Select(i => i.name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            if (chosen.Length > 0)
                return all.FirstOrDefault(n => n.Equals(chosen, StringComparison.OrdinalIgnoreCase))
                       ?? throw new ArgumentException($"No {prefix.ToLowerInvariant()} '{chosen}': use none or one of {string.Join(", ", all)}");
            double roll = random.NextDouble();
            return roll < noneChance || all.Length == 0 ? "none" : all[random.Next(all.Length)];
        }

        public void Apply(VisEquipment vis)
        {
            vis.SetModel(Body == "female" ? 1 : 0);
            vis.SetHairItem(Hair is "" or "none" ? 0 : Hair.GetStableHashCode());
            vis.SetBeardItem(Beard is "" or "none" ? 0 : Beard.GetStableHashCode());
            vis.SetSkinColor(Utils.ColorToVec3(Color.Lerp(SkinLight, SkinDark, Skin ?? 0f)));
            vis.SetHairColor(Utils.ColorToVec3(Color.Lerp(HairFair, HairRed, HairTone ?? 0f) * Mathf.Lerp(0.1f, 1f, HairShade ?? 1f)));
        }

        public JObject ToJson() => new()
        {
            ["body"] = Body, ["hair"] = Hair, ["beard"] = Beard,
            ["skin"] = Skin, ["hair_tone"] = HairTone, ["hair_shade"] = HairShade
        };

        public override string ToString() =>
            $"{Body} hair={Hair} beard={Beard} skin={Skin?.ToString("F2", CultureInfo.InvariantCulture)} hair_tone={HairTone?.ToString("F2", CultureInfo.InvariantCulture)} hair_shade={HairShade?.ToString("F2", CultureInfo.InvariantCulture)}";
    }

    /// <summary>The game's emotes (the Emotes list the emote wheel uses), by lower-case name.</summary>
    internal static class FigureEmotes
    {
        public static string[] Names => Enum.GetNames(typeof(Emotes)).Where(n => n != nameof(Emotes.Count)).Select(n => n.ToLowerInvariant()).ToArray();

        /// <summary>Player.UpdateEmote: a one-shot emote is an Animator trigger; the others (sit) are a bool that stays on.</summary>
        public static bool OneShot(string name)
        {
            FieldInfo field = typeof(Emotes).GetFields(BindingFlags.Public | BindingFlags.Static)
                                  .FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                              ?? throw new ArgumentException($"No emote '{name}': use one of {string.Join(", ", Names)}");
            return field.GetCustomAttribute<Emote>()?.OneShot ?? true;
        }
    }

    internal enum FigureMode { Hold, Face, Walk, Sit, Craft, Emote, Light, Open, Work, Anim, Attack, Block, Dodge }

    /// <summary>
    /// A fake player: a copy of the player prefab with every gameplay script removed (the replay's character copy,
    /// <see cref="GhostManager.CreateVisual"/>), dressed through its VisEquipment and moved by setting its Animator's
    /// parameters, the same ones a real player's movement sets. It has no ZNetView, Character or collider: it is never
    /// saved, never sent to other players, and creatures and wards do not see it. It is gone when it is removed, when the
    /// player logs out and when the world reloads. The replay recorder samples it like a character under the key
    /// (<see cref="User"/>, <see cref="Key"/>), so it plays in replays and renders.
    /// </summary>
    internal sealed partial class StagedFigure : MonoBehaviour, IStageActor
    {
        /// <summary>The user part of every fake player's replay key. No game peer has this id.</summary>
        public const long User = 0x63745F666967;
        public const string PrefabName = "Player";
        /// <summary>
        /// The name of every fake player's object, live and in replays: it does not start with "Player", so a shot or
        /// ct_hide entry "Player" hides only real players, and "ct_fake_player" hides every fake player.
        /// </summary>
        public const string NamePrefix = "ct_fake_player_";
        private static readonly List<StagedFigure> All = new();
        private static uint _nextKey = 1;

        // The player prefab's speeds and turn rate (Player m_walkSpeed, m_speed, m_runSpeed, m_turnSpeed).
        private const float WalkSpeed = 1.6f;
        private const float RunSpeed = 4f;
        private const float SprintSpeed = 7f;
        private const float TurnRate = 300f;
        private const float Acceleration = 8f;
        private const float Arrive = 0.12f;
        private const float ChairSearch = 3f;
        private const float StationSearch = 5f;
        /// <summary>How far from a fire a fake player may stand to light it.</summary>
        private const float FireReach = 3.5f;
        /// <summary>How far from a door a fake player may stand to open it, and how far from the point it looks for the door.</summary>
        private const float DoorReach = 2.5f;
        /// <summary>How far from a chest's centre a fake player may stand to open it.</summary>
        private const float ChestReach = 2f;
        /// <summary>How long an opened chest stays open, unless the action sets hold.</summary>
        private const float ChestOpenSeconds = 2.5f;
        /// <summary>A work action's swings per stop and seconds between swings, unless the action sets count and gap.</summary>
        private const int WorkSwings = 3;
        private const float WorkGap = 1.4f;
        /// <summary>How far above its feet a fake player looks for the floor, so it climbs stairs but stays under a ceiling.</summary>
        private const float StepUp = 1f;

        private static readonly int ForwardSpeed = Animator.StringToHash("forward_speed");
        private static readonly int SidewaySpeed = Animator.StringToHash("sideway_speed");
        private static readonly int TurnSpeed = Animator.StringToHash("turn_speed");
        private static readonly int OnGround = Animator.StringToHash("onGround");
        private static readonly int Wakeup = Animator.StringToHash("wakeup");
        private static readonly int StateF = Animator.StringToHash("statef");
        private static readonly int StateI = Animator.StringToHash("statei");
        private static readonly int Crafting = Animator.StringToHash("crafting");
        private static readonly int EmoteTag = Animator.StringToHash("emote");
        private static readonly int EmoteStop = Animator.StringToHash("emote_stop");
        private static readonly int Interact = Animator.StringToHash("interact");
        private static int _floorMask;
        private static int FloorMask => _floorMask != 0 ? _floorMask : _floorMask = LayerMask.GetMask("terrain", "piece", "static_solid", "Default", "Default_small", "vehicle");

        public static IReadOnlyList<StagedFigure> Live => All;

        public string Id { get; private set; } = "";
        public string EventLabel { get; private set; } = "";
        /// <summary>The id part of this fake player's replay key.</summary>
        public uint Key { get; private set; }
        public FigureLook Look = new();
        public FigureMode Mode = FigureMode.Hold;
        /// <summary>The scene actor this fake player was made from, kept for ct_stage save.</summary>
        public JObject SpecJson = new();
        /// <summary>The behaviour it was last given (walk, sit, craft, emote), kept for ct_stage save.</summary>
        public StageAction? Behaviour;

        private Animator _animator = null!;
        private VisEquipment _vis = null!;
        private GameObject? _visual;
        private StageAction? _action;
        private float _speed;
        private Vector3 _look;
        private bool _sheathed;
        private readonly Dictionary<ItemDrop.ItemData.ItemType, GameObject> _worn = new();
        private GameObject? _right;
        private GameObject? _left;
        private float _actionStart;
        // walk
        private int _index;
        private int _step = 1;
        private float _pauseUntil;
        private Vector3? _pauseLook;
        // sit and craft
        private Chair? _chair;
        private string _attachBool = "";
        private CraftingStation? _station;
        private float _nextPoke;
        /// <summary>The hands as they were before a craft action put the station's tool in the right hand.</summary>
        private (GameObject? Right, GameObject? Left, bool Sheathed)? _beforeCraft;
        // light
        private Fireplace? _fire;
        private int _presses;
        private int _pressCount;
        private float _pressGap;
        private float _nextPress;
        private float _igniteAt;
        // open
        private List<Door> _doors = new();
        private Vector3 _doorAt;
        private Container? _chest;
        private float _chestOpenAt;
        private float _chestCloseAt;
        // work
        private string _swing = "";
        private float _swingGap;
        private float _nextSwing;
        // anim: an outside clip (ct_anim) on this body
        private CustomAnimation? _clip;
        // emote
        private string _emote = "";
        private bool _emoteBool;
        private bool _emoteLoop;
        private float _emoteAt;

        public bool Busy => Mode is FigureMode.Walk or FigureMode.Face or FigureMode.Light or FigureMode.Open or FigureMode.Attack or FigureMode.Block or FigureMode.Dodge && _action != null && _action.Loop.Length == 0;

        public Vector3 Position => transform.position;
        public Vector3 AimPoint => transform.position + Vector3.up;
        public int AnimationState { get; private set; }

        public static StagedFigure Create(StageActorSpec spec, Vector3 at, Vector3? facing)
        {
            if (ObjectDB.instance == null || ZNetScene.instance == null) throw new InvalidOperationException("Load a world first");
            FigureLook look = spec.Look.Resolve(spec.Id);
            Quaternion rotation = facing is Vector3 f && Flat(f) is Vector3 flat ? Quaternion.LookRotation(flat) : Quaternion.identity;
            at = Settle(at);
            GameObject body = GhostManager.CreateVisual(StageRunner.FindPrefab(PrefabName), at, rotation);
            body.name = NamePrefix + spec.Id;
            StagedFigure figure = body.AddComponent<StagedFigure>();
            figure.Id = spec.Id;
            figure.Look = look;
            try
            {
                figure.SpecJson = (JObject)spec.Json.DeepClone();
                figure._look = rotation * Vector3.forward;
                figure._vis = body.GetComponent<VisEquipment>() ?? throw new InvalidOperationException("The player prefab has no VisEquipment");
                figure._visual = figure._vis.m_visual;
                figure._animator = body.GetComponentInChildren<Animator>() ?? throw new InvalidOperationException("The player prefab has no Animator");
                // The copy has no CharacterAnimEvent to take the clips' root motion, and a recording must see it move when no
                // camera does.
                figure._animator.applyRootMotion = false;
                figure._animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                figure._animator.SetBool(OnGround, true);
                // The player prefab's Animator starts in the spawn pose, kneeling while its "wakeup" flag is set (Player clears
                // it a second after spawn); a fake player starts standing. Without clearing the flag an actor with no action
                // at the start stays hunched over, and walks hunched, until an emote or clip moves it out of that state.
                figure._animator.SetBool(Wakeup, false);
                figure._animator.Update(3f);
                // The player prefab's rigidbody interpolates: each frame it pulls the transform back toward its last
                // physics position, so a walk set through the transform moves at about half speed.
                foreach (Rigidbody rigidbody in body.GetComponentsInChildren<Rigidbody>(true)) rigidbody.interpolation = RigidbodyInterpolation.None;
                look.Apply(figure._vis);
                figure._sheathed = spec.Sheathed;
                foreach (string item in spec.Gear) figure.Wear(item);
                if (spec.Item.Length > 0) figure.Wear(spec.Item);
                figure.ShowEquipment();
            }
            catch
            {
                // Not yet known to the runner: nothing else holds the copy.
                figure.Id = "";
                DestroyImmediate(body);
                throw;
            }
            figure.Key = _nextKey++;
            All.Add(figure);
            return figure;
        }

        /// <summary>Removes the fake player now: its seat is free and recordings stop sampling it this frame.</summary>
        public void Discard()
        {
            All.Remove(this);
            ReleaseChair();
            Destroy(gameObject);
        }

        private void OnDestroy()
        {
            All.Remove(this);
            ReleaseChair();
            StageRunner.Instance?.ActorGone(this);
        }

        private void Event(string name, string detail = "") => StageRunner.Instance?.Event(this, name, detail);

        // ---- actions ----

        public void Apply(StageAction action)
        {
            StageRunner runner = StageRunner.Instance ?? throw new InvalidOperationException("The stage runner is not loaded");
            if (_action != null && Busy)
            {
                runner.Log(this, $"{_action.Do} interrupted by {action.Do} after {Time.time - _actionStart:F2} s");
                runner.ActionFinished(_action);
            }
            switch (action.Do)
            {
                case "hold":
                    EndState();
                    Mode = FigureMode.Hold;
                    _action = null;
                    Behaviour = null;
                    if (action.Toward != null) _look = action.Toward.Ground() - Position;
                    else if (action.Facing is float facing) _look = StagedActor.Compass(facing);
                    runner.ActionFinished(action);
                    return;
                case "place":
                {
                    EndState();
                    Vector3 at = Settle(action.At!.Ground());
                    Vector3? look = action.Toward != null ? action.Toward.Ground() - at : action.Facing is float f ? StagedActor.Compass(f) : null;
                    transform.position = at;
                    if (Flat(look) is Vector3 flat)
                    {
                        transform.rotation = Quaternion.LookRotation(flat);
                        _look = flat;
                    }
                    Mode = FigureMode.Hold;
                    _action = null;
                    Behaviour = null;
                    runner.ActionFinished(action);
                    return;
                }
                case "face":
                    EndState();
                    _look = action.Toward != null ? action.Toward.Ground() - Position : StagedActor.Compass(action.Facing ?? 0f);
                    Begin(action, FigureMode.Face);
                    return;
                case "walk":
                    EndState();
                    action.ResolvePath();
                    if (action.Points.Count == 0) throw new ArgumentException($"{action.Name}: the walk has no points");
                    if (action.Route.Length > 0)
                    {
                        int opened = StageRoute.Load(action.Route).OpenRouteDoors();
                        if (opened > 0) runner.Log(this, $"opened {opened} doors on route {action.Route}");
                    }
                    _index = 0;
                    _step = 1;
                    _pauseUntil = 0f;
                    _pauseLook = null;
                    Begin(action, FigureMode.Walk);
                    Behaviour = action;
                    // A looping walk never ends: its label fires as it starts.
                    if (action.Loop.Length > 0) runner.ActionFinished(action);
                    return;
                case "sit":
                    EndState();
                    Sit(Near(action.At));
                    Begin(action, FigureMode.Sit);
                    Behaviour = action;
                    runner.ActionFinished(action);
                    return;
                case "craft":
                    EndState();
                    Craft(Near(action.At), action.Item);
                    Begin(action, FigureMode.Craft);
                    Behaviour = action;
                    runner.ActionFinished(action);
                    return;
                case "light":
                    EndState();
                    Light(action);
                    Begin(action, FigureMode.Light);
                    return;
                case "open":
                    EndState();
                    Open(action);
                    Begin(action, FigureMode.Open);
                    return;
                case "work":
                    EndState();
                    StartWork(action);
                    if (action.Points.Count > 0)
                    {
                        _index = 0;
                        _step = 1;
                        _pauseUntil = 0f;
                        _pauseLook = null;
                    }
                    Begin(action, action.Points.Count > 0 ? FigureMode.Walk : FigureMode.Work);
                    Behaviour = action;
                    // Work goes on until the next action: its label fires as it starts.
                    runner.ActionFinished(action);
                    return;
                case "anim":
                    EndState();
                    PlayClip(action);
                    Begin(action, FigureMode.Anim);
                    Behaviour = action;
                    runner.ActionFinished(action);
                    return;
                case "emote":
                    EndState();
                    if (action.Toward != null) _look = action.Toward.Ground() - Position;
                    else if (action.Facing is float emoteFacing) _look = StagedActor.Compass(emoteFacing);
                    StartEmote(action.Emote, action.Loop.Length > 0);
                    Begin(action, FigureMode.Emote);
                    Behaviour = action;
                    runner.ActionFinished(action);
                    return;
                case "equip":
                    Wear(action.Item);
                    runner.ActionFinished(action);
                    return;
                case "unequip":
                    TakeOff(action.Item);
                    runner.ActionFinished(action);
                    return;
                case "sheathe":
                case "draw":
                    _sheathed = action.Do == "sheathe";
                    ShowEquipment();
                    runner.ActionFinished(action);
                    return;
                case "attack":
                case "press":
                    EndState();
                    StartAttack(action);
                    Begin(action, FigureMode.Attack);
                    return;
                case "block":
                case "parry":
                    EndState();
                    StartBlock(action);
                    Begin(action, FigureMode.Block);
                    return;
                case "dodge":
                    EndState();
                    StartDodge(action);
                    Begin(action, FigureMode.Dodge);
                    return;
                default:
                    throw new InvalidOperationException($"A fake player cannot {action.Do}; it can {string.Join(", ", StageAction.FigureKinds)}");
            }
        }

        private void Begin(StageAction action, FigureMode mode)
        {
            _action = action;
            EventLabel = action.Label;
            _actionStart = Time.time;
            Mode = mode;
        }

        /// <summary>Ends sitting, crafting and emotes, so the next behaviour starts from standing.</summary>
        private void EndState()
        {
            if (_attachBool.Length > 0)
            {
                _animator.SetBool(_attachBool, false);
                _attachBool = "";
                // Stand up where the seat is, on the floor under it.
                Vector3 seat = transform.position;
                transform.position = new Vector3(seat.x, Floor(seat, seat.y - 0.05f) ?? seat.y, seat.z);
            }
            if (_clip != null && _clip.Clip != null)
            {
                _clip.Stop(0.3f);
                StandUp();
            }
            ReleaseChair();
            if (_station != null) _animator.SetInteger(Crafting, 0);
            _station = null;
            if (_beforeCraft is var (right, left, sheathed))
            {
                _right = right;
                _left = left;
                _sheathed = sheathed;
                _beforeCraft = null;
                ShowEquipment();
            }
            _fire = null;
            _doors.Clear();
            CloseChest();
            _swing = "";
            EndCombat();
            if (_emote.Length > 0)
            {
                if (_emoteBool) _animator.SetBool("emote_" + _emote, false);
                _animator.SetTrigger(EmoteStop);
                _emote = "";
            }
        }

        private void Finish(string result)
        {
            StageAction? action = _action;
            if (action == null) return;
            StageRunner.Instance?.Log(this, $"{action.Do} {result} after {Time.time - _actionStart:F2} s");
            if (result == "arrived") Event("arrived");
            Mode = FigureMode.Hold;
            _action = null;
            Behaviour = null;
            StageRunner.Instance?.ActionFinished(action);
        }

        // ---- sit, craft, emote ----

        private static readonly HashSet<Chair> Taken = new();

        /// <summary>
        /// Where to look for a seat or a station: the action's point, else where the actor stands. A point without a height
        /// ([x, z]) is matched across the ground only, because indoors the ground snap can land on the roof; the height
        /// then comes from the actor.
        /// </summary>
        private Vector3 Near(StageTarget? target)
        {
            if (target == null) return Position;
            Vector3 point = target.Ground();
            return target.Point != null && target.GroundSnap ? new Vector3(point.x, Position.y, point.z) : point;
        }

        /// <summary>Distance across the ground, with things more than 2.5 m above or below left out (another floor).</summary>
        private static float Reach(Vector3 from, Vector3 to) => Mathf.Abs(from.y - to.y) > 2.5f ? float.MaxValue : Utils.DistanceXZ(from, to);

        /// <summary>Takes the nearest free chair, bench or throne within reach of the point.</summary>
        private Chair TakeChair(Vector3 near)
        {
            Chair chair = UnityEngine.Object.FindObjectsByType<Chair>(FindObjectsSortMode.None)
                              .Where(c => c != null && c.m_attachPoint != null && !Taken.Contains(c) && !c.m_inShip
                                          && Reach(c.m_attachPoint.position, near) <= ChairSearch)
                              .OrderBy(c => Reach(c.m_attachPoint.position, near))
                              .FirstOrDefault()
                          ?? throw new InvalidOperationException($"No free chair, bench or throne within {ChairSearch:F0} m of {Point(near)}");
            _chair = chair;
            Taken.Add(chair);
            return chair;
        }

        private void Sit(Vector3 near)
        {
            Chair chair = TakeChair(near);
            _attachBool = chair.m_attachAnimation;
            transform.SetPositionAndRotation(chair.m_attachPoint.position, chair.m_attachPoint.rotation);
            _look = transform.forward;
            _speed = 0f;
            _animator.SetBool(_attachBool, true);
            StageRunner.Instance?.Log(this, $"sits on {Utils.GetPrefabName(chair.transform.root.gameObject)} at {Point(chair.m_attachPoint.position)} ({_attachBool})");
        }

        /// <summary>
        /// Plays an outside clip (ct_anim) and places the body by the clip's fit (animations/fits.json): a seat clip on the
        /// nearest free chair or bench's sit point, a wall clip against the wall nearest the point (behind the facing,
        /// when given), and any other clip where the point is. The feet of a fitted clip stay on the ground.
        /// </summary>
        private void PlayClip(StageAction action)
        {
            AnimationClip clip = AnimCommands.Clip(action.Clip);
            ClipFit? fit = ClipFit.Find(clip.name);
            bool contact = fit != null && fit.Contact != "none";
            Vector3? facing = action.Toward != null ? action.Toward.Ground() - Position : action.Facing is float f ? StagedActor.Compass(f) : null;
            _speed = 0f;
            _animator.SetFloat(ForwardSpeed, 0f);
            _clip = _animator.GetComponent<CustomAnimation>() ?? _animator.gameObject.AddComponent<CustomAnimation>();
            _clip.Play(clip, action.Speed, contact ? 0f : action.Fade ?? 0.3f, action.Root && !contact, true, fit, PropFit.Choose(fit, action.Prop));
            string result;
            try
            {
                switch (fit?.Contact)
                {
                    case "seat":
                        result = AnimFitter.Seat(transform, _clip, TakeChair(Near(action.At)), fit);
                        break;
                    case "wall":
                        result = AnimFitter.Wall(transform, _clip, Near(action.At), facing, fit);
                        break;
                    default:
                        if (action.At != null) transform.position = Settle(action.At.Ground());
                        if (Flat(facing) is Vector3 flat) transform.rotation = Quaternion.LookRotation(flat);
                        result = fit != null ? AnimFitter.Stand(transform, _clip) : $"no fit: the clip plays where the actor stands (ct_anim fit {clip.name})";
                        break;
                }
            }
            catch
            {
                _clip.Stop(0f);
                ReleaseChair();
                throw;
            }
            _look = transform.forward;
            _clip.FitResult = result;
            StageRunner.Instance?.Log(this, $"plays {clip.name} at {Point(Position)}: {result}{(_clip.Prop != null ? " " + _clip.Prop.Result : "")}");
        }

        /// <summary>Puts the body on the floor where it is (a seat clip's body is lifted onto the seat).</summary>
        private void StandUp()
        {
            Vector3 at = transform.position;
            transform.position = new Vector3(at.x, Floor(at, at.y + 0.1f) ?? at.y, at.z);
        }

        private void ReleaseChair()
        {
            if (_chair != null) Taken.Remove(_chair);
            _chair = null;
        }

        private void Craft(Vector3 near, string item)
        {
            CraftingStation station = CraftingStation.m_allStations
                                          .Where(s => s != null && s.m_useAnimation > 0 && Reach(s.transform.position, near) <= StationSearch)
                                          .OrderBy(s => Reach(s.transform.position, near))
                                          .FirstOrDefault()
                                      ?? throw new InvalidOperationException($"No crafting station within {StationSearch:F0} m of {Point(near)}");
            _station = station;
            // Stand where a player can use the station: step in when the actor is too far away, keep its side.
            Vector3 away = Flat(Position - station.transform.position) ?? station.transform.forward;
            float reach = Mathf.Max(0.8f, station.m_useDistance - 0.3f);
            if (Utils.DistanceXZ(Position, station.transform.position) > reach)
            {
                Vector3 stand = station.transform.position + away * reach;
                transform.position = new Vector3(stand.x, Floor(stand, Position.y + StepUp) ?? Position.y, stand.z);
            }
            _look = station.transform.position - Position;
            // A player hammers at a workbench or a forge with an empty hand; the actor holds a hammer, so the work reads.
            string tool = item.Length > 0 ? item : HammerAnimations.Contains(station.m_useAnimation) ? "Hammer" : "";
            if (tool.Length > 0 && !tool.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                _beforeCraft = (_right, _left, _sheathed);
                _sheathed = false;
                Wear(tool);
            }
            _animator.SetInteger(Crafting, station.m_useAnimation);
            StageRunner.Instance?.Log(this, $"uses {Utils.GetPrefabName(station.gameObject)} (crafting animation {station.m_useAnimation}){(_beforeCraft != null ? " with " + tool : "")}");
        }

        /// <summary>The workbench's and the forge's crafting animations: every station that uses one is worked with a hammer.</summary>
        private static HashSet<int> HammerAnimations => _hammerAnimations ??= new HashSet<int>(
            new[] { "piece_workbench", "forge" }.Select(name => ZNetScene.instance.GetPrefab(name)?.GetComponent<CraftingStation>()?.m_useAnimation ?? 0).Where(a => a > 0));
        private static HashSet<int>? _hammerAnimations;

        /// <summary>The nearest fire (a campfire, hearth, brazier, sconce or standing torch) within 5 m of a point.</summary>
        private static Fireplace FireNear(Vector3 near) =>
            UnityEngine.Object.FindObjectsByType<Fireplace>(FindObjectsSortMode.None)
                .Where(f => f != null && f.GetComponent<ZNetView>()?.GetZDO() != null && Reach(f.transform.position, near) <= StationSearch)
                .OrderBy(f => Reach(f.transform.position, near))
                .FirstOrDefault()
            ?? throw new InvalidOperationException($"No fire within {StationSearch:F0} m of {Point(near)}");

        /// <summary>Puts out the fire a light action will light, so it is dark until the actor lights it (at the start of a scene).</summary>
        public void PutOutFire(StageAction action)
        {
            Fireplace fire = FireNear(Near(action.At));
            FireState.Set(fire, false, false);
            StageRunner.Instance?.Log(this, $"put out {Utils.GetPrefabName(fire.gameObject)} at {Point(fire.transform.position)} for {action.Name}");
        }

        /// <summary>
        /// Faces the fire, reaches into it (the game's interact animation, count times, gap seconds apart) and lights it
        /// just after the last reach. A burning fire is put out first. An actor further away than a reach from the fire's
        /// edge steps in on its own side, as a crafter steps up to a station.
        /// </summary>
        private void Light(StageAction action)
        {
            Fireplace fire = FireNear(Near(action.At));
            float distance = Utils.DistanceXZ(Position, fire.transform.position);
            if (distance > FireReach)
                throw new InvalidOperationException($"{Utils.GetPrefabName(fire.gameObject)} is {distance:F1} m away: stand within {FireReach:F1} m of the fire (walk or place the actor first)");
            Vector3 away = Flat(Position - fire.transform.position) ?? fire.transform.forward;
            float reach = FireEdge(fire, away) + 0.45f;
            if (distance > reach + 0.2f)
            {
                // Step in only onto the same floor: next to a fire there can be a chest or a bench to land on.
                Vector3 stand = fire.transform.position + away * reach;
                if (Floor(stand, Position.y + StepUp) is float floor && Mathf.Abs(floor - Position.y) < 0.3f)
                    transform.position = new Vector3(stand.x, floor, stand.z);
                else StageRunner.Instance?.Log(this, $"stays {distance:F1} m from the fire: the floor beside it is not level with the actor's");
            }
            if (FireState.Burning(fire)) FireState.Set(fire, false, false);
            _fire = fire;
            _look = fire.transform.position - Position;
            _speed = 0f;
            _pressCount = action.Json["count"] != null ? Math.Max(1, action.Count) : 2;
            _pressGap = action.Json["gap"] != null ? Math.Max(0.3f, action.Gap) : 1.1f;
            _presses = 0;
            // Turn to the fire first.
            _nextPress = Time.time + 0.4f;
            _igniteAt = float.PositiveInfinity;
            StageRunner.Instance?.Log(this, $"lights {Utils.GetPrefabName(fire.gameObject)} at {Point(fire.transform.position)} after {_pressCount} reaches");
        }

        /// <summary>How far the fire's solid parts reach from its centre toward a side, across the ground.</summary>
        private static float FireEdge(Fireplace fire, Vector3 side)
        {
            Vector3 centre = fire.transform.position;
            Vector3 probe = centre + side * 5f;
            float edge = 0.2f;
            foreach (Collider collider in fire.GetComponentsInChildren<Collider>())
            {
                if (collider == null || !collider.enabled || collider.isTrigger) continue;
                Vector3 closest = collider is MeshCollider { convex: false } ? collider.bounds.ClosestPoint(probe) : collider.ClosestPoint(probe);
                edge = Mathf.Max(edge, Utils.DistanceXZ(closest, centre));
            }
            return Mathf.Min(edge, 2.5f);
        }

        private void StepLight()
        {
            if (_fire == null)
            {
                Finish("stopped: the fire is gone");
                return;
            }
            Turn(_fire.transform.position - Position, Time.deltaTime);
            if (_presses < _pressCount && Time.time >= _nextPress)
            {
                _animator.SetTrigger(Interact);
                _presses++;
                _nextPress = Time.time + _pressGap;
                // The hand reaches the fire about half a second into the interact clip.
                if (_presses == _pressCount) _igniteAt = Time.time + 0.5f;
            }
            if (Time.time < _igniteAt) return;
            FireState.Set(_fire, true, true);
            _fire = null;
            Finish("lit");
        }

        /// <summary>The nearest door within 2.5 m of a point, with the other leaf of a double gate (a door within 2.5 m of it).</summary>
        private static List<Door> DoorsNear(Vector3 near)
        {
            List<Door> doors = UnityEngine.Object.FindObjectsByType<Door>(FindObjectsSortMode.None)
                .Where(d => d != null && d.m_nview != null && d.m_nview.IsValid()).ToList();
            Door first = doors.Where(d => Reach(d.transform.position, near) <= DoorReach).OrderBy(d => Reach(d.transform.position, near)).FirstOrDefault()
                ?? throw new InvalidOperationException($"No door within {DoorReach:F1} m of {Point(near)}");
            return doors.Where(d => d == first || Reach(d.transform.position, first.transform.position) <= DoorReach).ToList();
        }

        private static string Names(List<Door> doors) => string.Join("+", doors.Select(d => Utils.GetPrefabName(d.gameObject)));

        /// <summary>Closes the door an open action will open, so it is shut until the actor opens it (at the start of a scene).</summary>
        public void CloseDoor(StageAction action)
        {
            List<Door> doors = DoorsNear(Near(action.At));
            if (doors.Count == 0 && ChestNear(Near(action.At)) is Container chest)
            {
                // A chest that an actor opens is shut until then.
                if (chest.IsInUse()) chest.SetInUse(false);
                StageRunner.Instance?.Log(this, $"shut {chest.name.Replace("(Clone)", "")} at {Point(chest.transform.position)} for {action.Name}");
                return;
            }
            foreach (Door door in doors)
                if (door.m_nview.GetZDO().GetInt(ZDOVars.s_state) != 0) door.m_nview.InvokeRPC("UseDoor", true);
            StageRunner.Instance?.Log(this, $"closed {Names(doors)} at {Point(doors[0].transform.position)} for {action.Name}");
        }

        /// <summary>
        /// Faces the door and opens it away from the actor after a short pause, as a player does (a player's door use has
        /// no animation; the game's interact reach is a bend to the floor). The action ends when the door opens, so a walk
        /// out can follow with after=.
        /// </summary>
        private void Open(StageAction action)
        {
            if (ChestNear(Near(action.At)) is Container chest && !AnyDoorNear(Near(action.At)))
            {
                OpenChest(action, chest);
                return;
            }
            List<Door> doors = DoorsNear(Near(action.At));
            _doorAt = doors.Select(DoorCentre).Aggregate(Vector3.zero, (sum, c) => sum + c) / doors.Count;
            float distance = Utils.DistanceXZ(Position, _doorAt);
            if (distance > DoorReach)
                throw new InvalidOperationException($"{Names(doors)} is {distance:F1} m away: stand within {DoorReach:F1} m of the door (walk or place the actor first)");
            _doors = doors;
            _look = _doorAt - Position;
            _speed = 0f;
            _igniteAt = Time.time + 0.5f;
            StageRunner.Instance?.Log(this, $"opens {Names(doors)} at {Point(_doorAt)}");
        }

        private static bool AnyDoorNear(Vector3 near) =>
            UnityEngine.Object.FindObjectsByType<Door>(FindObjectsSortMode.None).Any(d => d != null && Reach(d.transform.position, near) <= DoorReach);

        /// <summary>The chest (any container piece) within 2.5 m of a point that is nearest to it in 3D, so the point's height picks one chest of a stack; or null.</summary>
        private static Container? ChestNear(Vector3 near) =>
            UnityEngine.Object.FindObjectsByType<Container>(FindObjectsSortMode.None)
                .Where(c => c != null && c.m_nview != null && c.m_nview.IsValid() && c.GetComponent<Piece>() != null && Reach(c.transform.position, near) <= DoorReach)
                .OrderBy(c => Vector3.Distance(c.transform.position, near)).FirstOrDefault();

        /// <summary>
        /// Faces the chest, reaches to it (the game's interact animation), lifts its lid as a player's use does, holds it
        /// open for hold seconds (default 2.5) and shuts it. The action ends when the lid shuts.
        /// </summary>
        private void OpenChest(StageAction action, Container chest)
        {
            float distance = Utils.DistanceXZ(Position, chest.transform.position);
            if (distance > ChestReach)
                throw new InvalidOperationException($"{Utils.GetPrefabName(chest.gameObject)} is {distance:F1} m away: stand within {ChestReach:F1} m of the chest (walk or place the actor first)");
            _chest = chest;
            _look = chest.transform.position - Position;
            _speed = 0f;
            // Turn to the chest first; the hand reaches it about half a second into the interact clip.
            _chestOpenAt = Time.time + 0.4f;
            _chestCloseAt = float.PositiveInfinity;
            float hold = action.Json["hold"] != null ? Math.Max(0.3f, action.Hold) : ChestOpenSeconds;
            _chestHold = hold;
            StageRunner.Instance?.Log(this, $"opens {Utils.GetPrefabName(chest.gameObject)} at {Point(chest.transform.position)} for {hold:F1} s");
        }

        private float _chestHold;

        private void StepChest()
        {
            if (_chest == null)
            {
                _chestCloseAt = 0f;
                Finish("stopped: the chest is gone");
                return;
            }
            Turn(_chest.transform.position - Position, Time.deltaTime);
            if (float.IsPositiveInfinity(_chestCloseAt))
            {
                if (Time.time < _chestOpenAt) return;
                _animator.SetTrigger(Interact);
                _chestOpenAt = Time.time + 0.5f;
                _chestCloseAt = _chestOpenAt + _chestHold;
                return;
            }
            if (Time.time >= _chestOpenAt && !_chest.IsInUse()) _chest.SetInUse(true);
            if (Time.time < _chestCloseAt) return;
            CloseChest();
            Finish("opened and shut the chest");
        }

        /// <summary>Shuts the chest this actor opened.</summary>
        private void CloseChest()
        {
            if (_chest != null && _chest.IsInUse()) _chest.SetInUse(false);
            _chest = null;
            _chestCloseAt = 0f;
        }

        /// <summary>The middle of the door leaf: a door's own position is its hinge.</summary>
        private static Vector3 DoorCentre(Door door)
        {
            Collider[] colliders = (door.GetComponentInChildren<Animator>()?.gameObject ?? door.gameObject).GetComponentsInChildren<Collider>()
                .Where(c => c != null && c.enabled && !c.isTrigger).ToArray();
            if (colliders.Length == 0) return door.transform.position;
            Bounds bounds = colliders[0].bounds;
            foreach (Collider collider in colliders) bounds.Encapsulate(collider.bounds);
            return bounds.center;
        }

        private void StepOpen()
        {
            if (_chest != null || _chestCloseAt > 0f)
            {
                StepChest();
                return;
            }
            _doors.RemoveAll(d => d == null);
            if (_doors.Count == 0)
            {
                Finish("stopped: the door is gone");
                return;
            }
            Turn(_doorAt - Position, Time.deltaTime);
            if (Time.time < _igniteAt) return;
            foreach (Door door in _doors)
                if (door.m_nview.GetZDO().GetInt(ZDOVars.s_state) == 0)
                    door.m_nview.InvokeRPC("UseDoor", Vector3.Dot(door.transform.forward, Position - door.transform.position) < 0f);
            _doors.Clear();
            Finish("opened");
        }

        /// <summary>
        /// Swings the right hand's tool (its own use animation: a hoe, hammer, cultivator, pickaxe or axe) count times at
        /// each point, gap seconds apart, and walks on to the next point; without points it swings in place until the next action.
        /// </summary>
        private void StartWork(StageAction action)
        {
            if (action.Item.Length > 0) Wear(action.Item);
            GameObject tool = _right ?? throw new InvalidOperationException("work needs a tool in the right hand: give the actor one in gear or item=<Hoe|Hammer|Cultivator|PickaxeIron|AxeBronze>");
            if (_sheathed)
            {
                _sheathed = false;
                ShowEquipment();
            }
            Attack attack = Shared(tool).m_attack;
            _swing = attack.m_attackAnimation + (attack.m_attackChainLevels > 1 ? "0" : "");
            if (attack.m_attackAnimation.Length == 0) throw new InvalidOperationException($"{tool.name} has no use animation");
            _swingGap = action.Json["gap"] != null ? Math.Max(0.3f, action.Gap) : WorkGap;
            int swings = action.Json["count"] != null ? Math.Max(1, action.Count) : WorkSwings;
            for (int i = 0; i < action.PointHolds.Count; i++) action.PointHolds[i] = swings * _swingGap;
            if (Flat(action.Toward?.Ground() - Position) is Vector3 toward) _look = toward;
            else if (action.Facing is float facing) _look = StagedActor.Compass(facing);
            _nextSwing = Time.time + 0.3f;
            StageRunner.Instance?.Log(this, $"works with {tool.name} ({_swing}, every {_swingGap:F1} s{(action.Points.Count > 0 ? $", {swings} swings at each of {action.Points.Count} points" : "")})");
        }

        private void StepSwing()
        {
            if (_swing.Length == 0 || Time.time < _nextSwing) return;
            _animator.SetTrigger(_swing);
            _nextSwing = Time.time + _swingGap;
        }

        private void StartEmote(string name, bool loop)
        {
            bool oneShot = FigureEmotes.OneShot(name);
            _emote = name.ToLowerInvariant();
            _emoteBool = !oneShot;
            _emoteLoop = loop && oneShot;
            _speed = 0f;
            TriggerEmote();
        }

        private void TriggerEmote()
        {
            _animator.ResetTrigger(EmoteStop);
            if (_emoteBool) _animator.SetBool("emote_" + _emote, true);
            else _animator.SetTrigger("emote_" + _emote);
            _emoteAt = Time.time;
        }

        // ---- equipment ----

        private static GameObject ItemPrefab(string name)
        {
            GameObject? prefab = ObjectDB.instance.GetItemPrefab(name)
                                 ?? ObjectDB.instance.m_items.FirstOrDefault(i => i != null && i.name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (prefab == null || prefab.GetComponent<ItemDrop>() == null) throw new ArgumentException($"No item '{name}'");
            return prefab;
        }

        private static ItemDrop.ItemData.SharedData Shared(GameObject item) => item.GetComponent<ItemDrop>().m_itemData.m_shared;

        /// <summary>Puts on or takes in hand one item, by the rules Humanoid.EquipItem uses for each item type.</summary>
        public void Wear(string name)
        {
            GameObject item = ItemPrefab(name);
            ItemDrop.ItemData.ItemType type = Shared(item).m_itemType;
            ItemDrop.ItemData.ItemType? Held(GameObject? hand) => hand != null ? Shared(hand).m_itemType : null;
            switch (type)
            {
                case ItemDrop.ItemData.ItemType.Helmet:
                case ItemDrop.ItemData.ItemType.Chest:
                case ItemDrop.ItemData.ItemType.Legs:
                case ItemDrop.ItemData.ItemType.Shoulder:
                case ItemDrop.ItemData.ItemType.Utility:
                case ItemDrop.ItemData.ItemType.Trinket:
                    _worn[type] = item;
                    break;
                case ItemDrop.ItemData.ItemType.Torch:
                    if (Held(_right) == ItemDrop.ItemData.ItemType.OneHandedWeapon && _left == null) _left = item;
                    else
                    {
                        if (Held(_left) is ItemDrop.ItemData.ItemType held && held != ItemDrop.ItemData.ItemType.Shield) _left = null;
                        _right = item;
                    }
                    break;
                case ItemDrop.ItemData.ItemType.OneHandedWeapon:
                    if (Held(_right) == ItemDrop.ItemData.ItemType.Torch && _left == null) _left = _right;
                    if (Held(_left) is ItemDrop.ItemData.ItemType other && other != ItemDrop.ItemData.ItemType.Shield && other != ItemDrop.ItemData.ItemType.Torch) _left = null;
                    _right = item;
                    break;
                case ItemDrop.ItemData.ItemType.Shield:
                    if (Held(_right) is ItemDrop.ItemData.ItemType inRight && inRight != ItemDrop.ItemData.ItemType.OneHandedWeapon && inRight != ItemDrop.ItemData.ItemType.Torch) _right = null;
                    _left = item;
                    break;
                case ItemDrop.ItemData.ItemType.Bow:
                case ItemDrop.ItemData.ItemType.TwoHandedWeaponLeft:
                    _right = null;
                    _left = item;
                    break;
                case ItemDrop.ItemData.ItemType.TwoHandedWeapon:
                case ItemDrop.ItemData.ItemType.Tool:
                    _left = null;
                    _right = item;
                    break;
                default:
                    throw new ArgumentException($"{name} is a {type} item: a fake player cannot wear or hold it");
            }
            ShowEquipment();
        }

        /// <summary>Takes off one item by name, or everything with "all".</summary>
        public void TakeOff(string name)
        {
            if (name.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                _worn.Clear();
                _right = _left = null;
            }
            else
            {
                bool Is(GameObject? item) => item != null && item.name.Equals(name, StringComparison.OrdinalIgnoreCase);
                int before = _worn.Count + (_right != null ? 1 : 0) + (_left != null ? 1 : 0);
                foreach (ItemDrop.ItemData.ItemType slot in _worn.Where(pair => Is(pair.Value)).Select(pair => pair.Key).ToList()) _worn.Remove(slot);
                if (Is(_right)) _right = null;
                if (Is(_left)) _left = null;
                if (before == _worn.Count + (_right != null ? 1 : 0) + (_left != null ? 1 : 0)) throw new ArgumentException($"{Id} does not wear or hold {name}");
            }
            ShowEquipment();
        }

        /// <summary>Sends the equipment to the VisEquipment (hand items to the back while sheathed) and sets the weapon pose.</summary>
        private void ShowEquipment()
        {
            static int Hash(GameObject? item) => item != null ? item.name.GetStableHashCode() : 0;
            GameObject? Slot(ItemDrop.ItemData.ItemType type) => _worn.TryGetValue(type, out GameObject item) ? item : null;
            _vis.SetHelmetItem(Hash(Slot(ItemDrop.ItemData.ItemType.Helmet)));
            _vis.SetChestItem(Hash(Slot(ItemDrop.ItemData.ItemType.Chest)));
            _vis.SetLegItem(Hash(Slot(ItemDrop.ItemData.ItemType.Legs)));
            _vis.SetShoulderItem(Hash(Slot(ItemDrop.ItemData.ItemType.Shoulder)), 0, 1);
            _vis.SetUtilityItem(Hash(Slot(ItemDrop.ItemData.ItemType.Utility)));
            _vis.SetTrinketItem(Slot(ItemDrop.ItemData.ItemType.Trinket)?.name ?? "");
            _vis.SetRightItem(_sheathed ? 0 : Hash(_right), 1);
            _vis.SetLeftItem(_sheathed ? 0 : Hash(_left), 0, 1);
            _vis.SetRightBackItem(_sheathed ? Hash(_right) : 0, 1);
            _vis.SetLeftBackItem(_sheathed ? Hash(_left) : 0, 0, 1);
            // Humanoid.SetupAnimationState: the left hand's item sets the pose (a torch there has its own), then the right's.
            ItemDrop.ItemData.AnimationState state = ItemDrop.ItemData.AnimationState.Unarmed;
            if (!_sheathed && _left != null)
                state = Shared(_left).m_itemType == ItemDrop.ItemData.ItemType.Torch ? ItemDrop.ItemData.AnimationState.LeftTorch : Shared(_left).m_animationState;
            else if (!_sheathed && _right != null) state = Shared(_right).m_animationState;
            AnimationState = (int)state;
            _animator.SetFloat(StateF, AnimationState);
            _animator.SetInteger(StateI, AnimationState);
        }

        /// <summary>What the actor wears and holds, without the tool a craft action put in its hand.</summary>
        public IEnumerable<string> Gear() =>
            _worn.Values.Concat(_beforeCraft is var (right, left, _) ? new[] { right, left } : new[] { _right, _left }).Where(i => i != null).Select(i => i!.name);

        private bool Sheathed => _beforeCraft?.Sheathed ?? _sheathed;

        // ---- every frame ----

        private void Update()
        {
            // While a replay plays over the world it shows the recorded fake players; hide the live ones.
            if (_visual != null && _visual.activeSelf == ReplayPlayer.IsPlaying) _visual.SetActive(!ReplayPlayer.IsPlaying);
            float dt = Time.deltaTime;
            if (dt <= 0f) return;
            switch (Mode)
            {
                case FigureMode.Walk:
                    StepWalk(dt);
                    break;
                case FigureMode.Sit:
                    if (_chair == null || _chair.m_attachPoint == null)
                    {
                        StageRunner.Instance?.Log(this, "the seat is gone; standing");
                        EndState();
                        Mode = FigureMode.Hold;
                    }
                    else transform.SetPositionAndRotation(_chair.m_attachPoint.position, _chair.m_attachPoint.rotation);
                    break;
                case FigureMode.Craft:
                    if (_station == null)
                    {
                        EndState();
                        Mode = FigureMode.Hold;
                        break;
                    }
                    Turn(_station.transform.position - Position, dt);
                    // The station's own in-use look (Player.UpdateStations pokes it every frame); local only.
                    if (Time.time >= _nextPoke)
                    {
                        _station.PokeInUse();
                        _nextPoke = Time.time + 0.5f;
                    }
                    break;
                case FigureMode.Light:
                    StepLight();
                    break;
                case FigureMode.Open:
                    StepOpen();
                    break;
                case FigureMode.Work:
                    Turn(_look, dt);
                    StepSwing();
                    break;
                case FigureMode.Anim:
                    // The clip and its fit hold the body; when the clip was stopped (ct_anim stop), the body stands where it is.
                    if (_clip == null || _clip.Clip == null)
                    {
                        StandUp();
                        ReleaseChair();
                        Behaviour = null;
                        Mode = FigureMode.Hold;
                    }
                    break;
                case FigureMode.Emote:
                    Turn(_look, dt);
                    if (_emoteLoop && Time.time > _emoteAt + 0.5f && !_animator.IsInTransition(0) && _animator.GetCurrentAnimatorStateInfo(0).tagHash != EmoteTag)
                        TriggerEmote();
                    break;
                case FigureMode.Face:
                    if (Turn(_look, dt) < 1f) Finish("faced");
                    break;
                case FigureMode.Attack:
                    StepAttack(dt);
                    break;
                case FigureMode.Block:
                    StepBlock(dt);
                    break;
                case FigureMode.Dodge:
                    StepDodge(dt);
                    break;
                default:
                    Turn(_look, dt);
                    break;
            }
            if (Mode != FigureMode.Walk && !Approaching) _speed = Mathf.MoveTowards(_speed, 0f, Acceleration * dt);
            _animator.SetFloat(ForwardSpeed, _speed);
            _animator.SetFloat(SidewaySpeed, 0f);
            _animator.SetFloat(TurnSpeed, 0f);
        }

        private float Pace => _action?.Pace switch { "sprint" => SprintSpeed, "run" => RunSpeed, _ => WalkSpeed };

        private Vector3 PointAt(int index)
        {
            StageAction action = _action!;
            if (index != action.ToIndex || action.To == null) return action.Points[index];
            Vector3 goal = action.To.Ground();
            float stop = action.Stop ?? (action.To.Point == null && StageRunner.ActorPosition(action.To.Name) != null ? 1.5f : 0f);
            Vector3 from = goal - Position;
            from.y = 0f;
            return from.magnitude <= stop ? Position : goal - from.normalized * stop;
        }

        private void StepWalk(float dt)
        {
            StageAction action = _action!;
            if (Time.time < _pauseUntil)
            {
                _speed = Mathf.MoveTowards(_speed, 0f, Acceleration * dt);
                if (_pauseLook is Vector3 look) Turn(look - Position, dt);
                else if (action.Do == "work" && action.Toward != null) Turn(action.Toward.Ground() - Position, dt);
                if (action.Do == "work") StepSwing();
                return;
            }
            Vector3 target = PointAt(_index);
            Vector3 offset = target - Position;
            offset.y = 0f;
            float distance = offset.magnitude;
            bool last = action.Loop.Length == 0 && _index == action.Points.Count - 1;
            bool stops = last || (action.PointHolds.Count > _index && action.PointHolds[_index] > 0f);
            float want = Pace;
            // Slow into a stop, and slow down to turn a sharp corner instead of walking sideways.
            if (stops) want = Mathf.Min(want, Mathf.Max(0.6f, Mathf.Sqrt(2f * Acceleration * Mathf.Max(0f, distance - Arrive))));
            if (distance > 0.001f) want *= Mathf.Clamp(Vector3.Dot(transform.forward, offset / distance) * 0.5f + 0.5f, 0.3f, 1f);
            _speed = Mathf.MoveTowards(_speed, want, Acceleration * dt);
            float move = _speed * dt;
            Vector3 next = distance <= Mathf.Max(Arrive, move) ? new Vector3(target.x, Position.y, target.z) : Position + offset / distance * move;
            next.y = Mathf.Lerp(Position.y, Floor(next, Position.y + StepUp) ?? target.y, 1f - Mathf.Exp(-20f * dt));
            transform.position = next;
            if (distance > 0.05f) Turn(offset, dt);
            if (distance <= Mathf.Max(Arrive, move)) Reached(action);
        }

        private void Reached(StageAction action)
        {
            float hold = action.PointHolds.Count > _index ? action.PointHolds[_index] : 0f;
            if (hold > 0f)
            {
                _pauseUntil = Time.time + hold;
                _nextSwing = Time.time + 0.3f;
                _pauseLook = action.PointLooks.Count > _index ? action.PointLooks[_index] : null;
            }
            int count = action.Points.Count;
            switch (action.Loop)
            {
                case "circle":
                    _index = (_index + 1) % count;
                    break;
                case "back":
                    if (_index + _step < 0 || _index + _step >= count) _step = -_step;
                    _index = Mathf.Clamp(_index + _step, 0, count - 1);
                    break;
                default:
                    if (_index + 1 >= count)
                    {
                        Vector3 previous = count > 1 ? PointAt(count - 2) : Position;
                        _look = action.Toward != null ? action.Toward.Ground() - Position
                            : action.Facing is float facing ? StagedActor.Compass(facing)
                            : PointAt(count - 1) - previous;
                        _speed = 0f;
                        if (action.Do == "work")
                        {
                            // A work walk that does not loop works on at its last point.
                            _pauseUntil = 0f;
                            Mode = FigureMode.Work;
                            return;
                        }
                        Finish("arrived");
                        return;
                    }
                    _index++;
                    break;
            }
        }

        /// <summary>Turns toward a direction at the player's turn rate; returns the angle left.</summary>
        private float Turn(Vector3 direction, float dt)
        {
            if (Flat(direction) is not Vector3 flat) return 0f;
            Quaternion goal = Quaternion.LookRotation(flat);
            transform.rotation = Quaternion.RotateTowards(transform.rotation, goal, TurnRate * dt);
            return Quaternion.Angle(transform.rotation, goal);
        }

        /// <summary>The floor under a point given up to 1 m too high or too low (a point read from a map or a save).</summary>
        internal static Vector3 Settle(Vector3 point) => new(point.x, Floor(point, point.y + StepUp) ?? point.y, point.z);

        /// <summary>The highest surface under a point, searched from 'top' down 4 m.</summary>
        private static float? Floor(Vector3 point, float top) =>
            Physics.Raycast(new Vector3(point.x, top, point.z), Vector3.down, out RaycastHit hit, 4f, FloorMask, QueryTriggerInteraction.Ignore) ? hit.point.y : null;

        private static Vector3? Flat(Vector3? direction)
        {
            if (direction is not Vector3 d) return null;
            d.y = 0f;
            return d.sqrMagnitude < 0.0001f ? null : d.normalized;
        }

        private static string Point(Vector3 p) => string.Format(CultureInfo.InvariantCulture, "{0:F1},{1:F1},{2:F1}", p.x, p.y, p.z);

        // ---- recording ----

        /// <summary>This frame's sample for the replay recorder, as a character under the key (User, Key).</summary>
        public EntitySnapshot Snapshot() => new()
        {
            Kind = 0,
            ZdoUserID = User,
            ZdoID = Key,
            PrefabHash = PrefabName.GetStableHashCode(),
            Position = transform.position,
            Rotation = transform.rotation,
            ForwardSpeed = _speed,
            AnimBools = EntitySnapshot.PackBools(false, true, false, false, false, false, Mode == FigureMode.Block),
            StateF = AnimationState,
            StateI = AnimationState
        };

        /// <summary>The scene actor and behaviour that rebuild this fake player as it is now (ct_stage save).</summary>
        public (JObject Actor, JObject? Action) Save()
        {
            JObject actor = (JObject)SpecJson.DeepClone();
            foreach (string key in new[] { "body", "hair", "beard", "skin", "hair_tone", "hair_shade", "toward", "item" }) actor.Remove(key);
            actor["id"] = Id;
            actor["prefab"] = PrefabName;
            actor["look"] = Look.ToJson();
            actor["gear"] = new JArray(Gear().Cast<object>().ToArray());
            if (Behaviour == null || Mode is FigureMode.Hold or FigureMode.Face or FigureMode.Emote)
            {
                // Standing in place: start where it stands now, facing the same way. A walk starts on its route and a
                // seat or station user walks to its seat or station, so those keep their spawn place.
                Vector3 p = Position;
                actor["at"] = new JArray(Math.Round(p.x, 2), Math.Round(p.y, 2), Math.Round(p.z, 2));
                Vector3 f = transform.forward;
                actor["facing"] = Math.Round((Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg + 360f) % 360f, 1);
            }
            JObject? action = Behaviour?.Json.DeepClone() as JObject;
            if (action != null)
            {
                action["actor"] = Id;
                action.Remove("actors");
                action.Remove("stagger");
                action.Remove("after");
                action.Remove("delay");
                action["t"] = 0;
            }
            if (Sheathed) actor["sheathed"] = true;
            else actor.Remove("sheathed");
            return (actor, action);
        }

        public string StatusLine()
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            Vector3 p = Position;
            Vector3 f = transform.forward;
            float heading = (Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg + 360f) % 360f;
            string detail = Mode switch
            {
                FigureMode.Walk when _action?.Do == "work" => $" point={_index + 1}/{_action.Points.Count} swing={_swing}",
                FigureMode.Walk when _action != null => $" point={_index + 1}/{_action.Points.Count} pace={_action.Pace}{(_action.Loop.Length > 0 ? " loop=" + _action.Loop : "")}",
                FigureMode.Sit when _chair != null => $" seat={Utils.GetPrefabName(_chair.transform.root.gameObject)}",
                FigureMode.Craft when _station != null => $" station={Utils.GetPrefabName(_station.gameObject)}",
                FigureMode.Light when _fire != null => $" fire={Utils.GetPrefabName(_fire.gameObject)} reach={_presses}/{_pressCount}",
                FigureMode.Open when _doors.Count > 0 => $" door={Names(_doors)}",
                FigureMode.Open when _chest != null => $" chest={Utils.GetPrefabName(_chest.gameObject)}",
                FigureMode.Work => $" swing={_swing}",
                FigureMode.Attack or FigureMode.Block or FigureMode.Dodge => CombatStatus(),
                FigureMode.Emote => $" emote={_emote}{(_emoteLoop ? " loop" : "")}",
                FigureMode.Anim when _clip?.Clip != null => $" clip={_clip.Clip.name}{(_clip.Fit != null ? " contact=" + _clip.Fit.Contact : "")}{(_clip.Prop != null ? " prop=" + _clip.Prop.Fit.Item : "")}",
                _ => ""
            };
            string gear = string.Join(",", Gear());
            return $"actor {Id} fake player mode={Mode.ToString().ToLowerInvariant()}{detail} " +
                   $"pos={p.x.ToString("F1", ci)},{p.y.ToString("F1", ci)},{p.z.ToString("F1", ci)} facing={heading.ToString("F0", ci)} " +
                   $"look={Look} gear={(gear.Length > 0 ? gear : "none")}{(_beforeCraft != null ? " holding=" + _right?.name : "")}{(Sheathed ? " sheathed" : "")} replay={User}:{Key}";
        }
    }
}
