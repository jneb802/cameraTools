using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using cameraTools.Markers;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// A place or something to face: a world point, a staged actor ("player" or an actor id) or a marker.
    /// </summary>
    internal sealed class StageTarget
    {
        public Vector3? Point;
        public bool GroundSnap;
        public string Name = "";

        public static StageTarget? Parse(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type == JTokenType.Array)
            {
                List<float> values = token.Select(v => v.Type == JTokenType.Null ? float.NaN : v.Value<float>()).ToList();
                if (values.Count == 2) return new StageTarget { Point = new Vector3(values[0], 0f, values[1]), GroundSnap = true };
                if (values.Count == 3)
                    return float.IsNaN(values[1])
                        ? new StageTarget { Point = new Vector3(values[0], 0f, values[2]), GroundSnap = true }
                        : new StageTarget { Point = new Vector3(values[0], values[1], values[2]) };
                throw new ArgumentException($"A point is [x, z] or [x, y, z], not {token.ToString(Newtonsoft.Json.Formatting.None)}");
            }
            string text = token.Value<string>()?.Trim() ?? "";
            if (text.Length == 0) return null;
            return new StageTarget { Name = text };
        }

        /// <summary>A point on the ground (actors and markers resolve to where they stand).</summary>
        public Vector3 Ground()
        {
            if (Point is Vector3 point) return GroundSnap ? SnapToGround(point) : point;
            if (StageRoom.IsRoomName(Name)) return StageRoom.Resolve(Name);
            if (StageRunner.ActorPosition(Name) is Vector3 actor) return actor;
            Marker marker = MarkerStore.Find(Name) ?? throw new ArgumentException($"'{Name}' is not an actor, a marker or a point");
            Vector3 anchor = marker.Kind == MarkerKind.Path && marker.waypoints.Count > 0 ? marker.waypoints[0].position : marker.position;
            return marker.Kind == MarkerKind.Shot ? marker.cameraPosition : anchor;
        }

        /// <summary>False when the target names an actor that is gone (a creature that died and was removed).</summary>
        public bool Present => Point != null || StageRoom.IsRoomName(Name) || StageRunner.ActorPosition(Name) != null || MarkerStore.Find(Name) != null;

        /// <summary>The point to aim at: an actor's body centre, otherwise the ground point raised 1 m.</summary>
        public Vector3 AimPoint()
        {
            if (Point == null && StageRunner.FindActorCharacter(Name) is Character character) return character.GetCenterPoint();
            if (Point == null && StageRunner.Instance?.FindFigure(Name) is StagedFigure figure) return figure.AimPoint;
            Vector3 ground = Ground();
            return Point is Vector3 && !GroundSnap ? ground : ground + Vector3.up;
        }

        public Character? Character => Point == null ? StageRunner.FindActorCharacter(Name) : null;

        public override string ToString() => Point is Vector3 p ? $"{p.x:F1},{(GroundSnap ? "ground" : p.y.ToString("F1", CultureInfo.InvariantCulture))},{p.z:F1}" : Name;

        public static Vector3 SnapToGround(Vector3 point)
        {
            ZoneSystem? zones = ZoneSystem.instance;
            if (zones == null) return point;
            // In a room far above the terrain (Endgame rooms near y 5,000), the floor is the one under the point at
            // the player's height, not the terrain thousands of metres below.
            if (StageFloor.PlayerAwayFromTerrain(out float playerY) && StageFloor.Below(point.x, point.z, playerY) is float room)
                return new Vector3(point.x, room, point.z);
            float terrain = zones.GetGroundHeight(point);
            return zones.FindFloor(new Vector3(point.x, terrain + 30f, point.z), out float floor)
                ? new Vector3(point.x, floor, point.z)
                : new Vector3(point.x, terrain, point.z);
        }
    }

    /// <summary>One staged creature, the player, or a fake player (prefab "Player"), placed when the scene starts.</summary>
    internal sealed class StageActorSpec
    {
        public string Id = "";
        public string Prefab = "";
        public string Take = "";
        public float TakeRadius = 40f;
        public StageTarget? At;
        public float? Facing;
        public StageTarget? Toward;
        public int Level = 1;
        public float? Health;
        public string State = "hold";
        /// <summary>The actor this one fights: between moves it faces the opponent and keeps its distance.</summary>
        public string Opponent = "";
        /// <summary>The distance to keep from the opponent between moves; the distance when a move ends when unset.</summary>
        public float? Distance;
        public string Item = "";
        /// <summary>Items the actor carries and wears (player or humanoid): added when missing, then equipped.</summary>
        public List<string> Gear = new();
        /// <summary>ZDO strings to keep while staged, for example {"VE_Encounter": ""} to keep a boss out of an Endgame run.</summary>
        public Dictionary<string, string> Zdo = new(StringComparer.Ordinal);
        /// <summary>A fake player's body, hair, beard and colours.</summary>
        public FigureLook Look = new();
        /// <summary>A fake player starts with its hand items on its back.</summary>
        public bool Sheathed;
        /// <summary>The actor as written in the scene file or the command.</summary>
        public JObject Json = new();

        public bool IsPlayer => string.Equals(Id, StageRunner.PlayerId, StringComparison.OrdinalIgnoreCase);
        /// <summary>A fake player: the player model and animations without a networked player (<see cref="StagedFigure"/>).</summary>
        public bool IsFigure => !IsPlayer && string.Equals(Prefab, StagedFigure.PrefabName, StringComparison.OrdinalIgnoreCase);

        public static StageActorSpec Parse(JObject json)
        {
            StageActorSpec spec = new()
            {
                Id = Text(json, "id") ?? throw new ArgumentException("Every actor needs an id"),
                Prefab = Text(json, "prefab") ?? "",
                Take = Text(json, "take") ?? "",
                TakeRadius = json.Value<float?>("radius") ?? 40f,
                At = StageTarget.Parse(json["at"]),
                Facing = json.Value<float?>("facing"),
                Toward = StageTarget.Parse(json["toward"]),
                Level = json.Value<int?>("level") ?? 1,
                Health = json.Value<float?>("health"),
                State = (Text(json, "state") ?? "hold").ToLowerInvariant(),
                Opponent = Text(json, "opponent") ?? "",
                Distance = json.Value<float?>("distance"),
                Item = Text(json, "item") ?? "",
                Gear = Names(json["gear"]),
                Sheathed = json.Value<bool?>("sheathed") ?? false,
                Json = (JObject)json.DeepClone()
            };
            if (json["zdo"] is JObject zdo)
                foreach (JProperty pair in zdo.Properties()) spec.Zdo[pair.Name] = pair.Value.Type == JTokenType.Null ? "" : pair.Value.ToString();
            if (!spec.IsPlayer && spec.Prefab.Length == 0 && spec.Take.Length == 0)
                throw new ArgumentException($"Actor {spec.Id} needs a prefab to spawn or a creature name to take");
            if (!spec.IsPlayer && spec.Take.Length == 0 && spec.At == null)
                throw new ArgumentException($"Actor {spec.Id} needs 'at'");
            if (spec.State != "hold" && spec.State != "sleep" && spec.State != "free")
                throw new ArgumentException($"Actor {spec.Id}: state is hold, sleep or free, not '{spec.State}'");
            if (spec.IsFigure)
            {
                if (spec.State != "hold") throw new ArgumentException($"Actor {spec.Id}: a fake player only holds (state=hold); give it a behaviour with an action");
                if (spec.Take.Length > 0 || spec.Opponent.Length > 0 || spec.Health != null || spec.Zdo.Count > 0 || spec.Level != 1)
                    throw new ArgumentException($"Actor {spec.Id}: a fake player has no take, opponent, health, level or zdo");
                try { spec.Look = FigureLook.Parse(json); }
                catch (ArgumentException error) { throw new ArgumentException($"Actor {spec.Id}: {error.Message}"); }
            }
            return spec;
        }

        /// <summary>A list of names: a JSON array, or one string of comma-separated names (the command form).</summary>
        internal static List<string> Names(JToken? token) => token switch
        {
            JArray array => array.Select(g => g.Value<string>() ?? "").Select(g => g.Trim()).Where(g => g.Length > 0).ToList(),
            JValue { Type: JTokenType.String } text => (text.Value<string>() ?? "").Split(',').Select(g => g.Trim()).Where(g => g.Length > 0).ToList(),
            _ => new List<string>()
        };

        internal static string? Text(JObject json, string key) => json[key]?.Type == JTokenType.Null ? null : json.Value<string>(key);
    }

    /// <summary>
    /// What happens to a staged actor during a fight. An action waits for one with after=&lt;actor or label&gt;.&lt;event&gt;:
    /// the actor id names every event of that actor, an action label names the events of that action.
    /// </summary>
    internal static class StageEvents
    {
        /// <summary>windup: an attack starts. hit: its hit frame (a projectile: where it lands). blocked and parried: the
        /// attack was blocked or parried (they belong to the attacker). staggered, recovered (an attack or a stagger
        /// ended), arrived (a walk or a footwork move reached its point), in_range (the opponent came within the
        /// weapon's reach), died, done (the action finished; the bare label means the same).</summary>
        public static readonly string[] Names = { "windup", "hit", "blocked", "parried", "staggered", "recovered", "arrived", "in_range", "died", "done", "jumped", "landed" };

        /// <summary>Splits "thrust.hit" into ("thrust", "hit"); a key without a known event is a bare label.</summary>
        public static (string Owner, string Event) Split(string key)
        {
            int dot = key.LastIndexOf('.');
            if (dot > 0 && Names.Contains(key.Substring(dot + 1).ToLowerInvariant())) return (key.Substring(0, dot), key.Substring(dot + 1).ToLowerInvariant());
            return (key, "");
        }
    }

    /// <summary>
    /// One step for one actor. It starts at scene time <see cref="T"/>, or <see cref="Delay"/> seconds after
    /// <see cref="After"/>: a labelled action finishing, a guide trigger, or an event of an actor or an action.
    /// </summary>
    internal sealed class StageAction
    {
        public static readonly string[] Kinds =
        {
            "hold", "walk", "face", "attack", "press", "release", "wake", "sleep", "place", "equip", "unequip", "sheathe", "draw", "pull", "letgo", "block", "parry", "dodge",
            "step", "backstep", "strafe", "circle", "guide", "health", "sit", "craft", "emote", "light", "open", "work", "anim"
        };
        /// <summary>What a fake player can do.</summary>
        public static readonly string[] FigureKinds = { "hold", "place", "face", "walk", "sit", "craft", "emote", "light", "open", "work", "anim", "equip", "unequip", "sheathe", "draw", "attack", "press", "block", "parry", "dodge" };
        /// <summary>What only a fake player can do.</summary>
        public static readonly string[] FigureOnly = { "sit", "craft", "emote", "light", "open", "work", "anim" };
        /// <summary>Moves that set the feet relative to the opponent.</summary>
        public static readonly string[] Footwork = { "step", "backstep", "strafe", "circle" };

        public string Actor = "";
        public string Do = "";
        public float? T;
        public string After = "";
        public float Delay;
        public string Label = "";

        public List<Vector3> Points = new();
        public List<float> PointHolds = new();
        /// <summary>What the walker looks at while it holds at each point (route stops), or null.</summary>
        public List<Vector3?> PointLooks = new();
        public string Path = "";
        /// <summary>A route file in routes/ to walk: its planned path, with each stop's hold and look.</summary>
        public string Route = "";
        public string Pace = "walk";
        public string Then = "hold";
        /// <summary>The walk's last point, followed while it moves: an actor, a marker or a point.</summary>
        public StageTarget? To;
        /// <summary>How far short of 'to' the walk stops: 1.5 m for an actor, 0 otherwise.</summary>
        public float? Stop;
        /// <summary>
        /// A player walk in debug fly mode at this height in metres above the ground of the walk's last point: the
        /// player rises (or sinks) to the height first, then flies straight to the point, so it passes over a build
        /// instead of walking into it. The player stays in fly mode after the walk.
        /// </summary>
        public float? Fly;
        /// <summary>attack, creature in the air: it flies at its target at this speed (m/s) until the hit frame. Null: it stays in place.</summary>
        public float? Dive;
        /// <summary>A player walk that ends in a running jump at its last point, without stopping; fires jumped and landed.</summary>
        public bool Jump;

        public StageTarget? Toward;
        public StageTarget? At;
        public float? Facing;
        public List<string> Attacks = new();
        public float Gap = 0.3f;
        public bool Secondary;
        public int Count = 1;
        public float Hold = 0.1f;
        public bool Hunt = true;
        public StageTarget? Target;
        public string Item = "";
        /// <summary>block and parry: the event that ends it, such as thrust.hit.</summary>
        public string Until = "";
        /// <summary>dodge, strafe and circle: left, right, back or forward, seen from the actor facing its opponent.</summary>
        public string Side = "";
        /// <summary>step, backstep and strafe: how far; circle: the distance to keep from the opponent.</summary>
        public float? Metres;
        /// <summary>circle: how far around the opponent.</summary>
        public float Degrees = 90f;
        /// <summary>parry, footwork and press: the actor they answer; the actor's opponent when unset.</summary>
        public string Against = "";
        /// <summary>The health to set (do=health).</summary>
        public float? Value;
        /// <summary>A guide action: which guide, and the state to give it.</summary>
        public string Guide = "";
        public GuideState GuideState = GuideState.Active;
        /// <summary>emote: the emote's name, as in the game's emote list (laugh, cheer, wave, sit, ...).</summary>
        public string Emote = "";
        /// <summary>A fake player's walk that repeats (circle: back to the first point; back: turn round at each end), or an emote
        /// that plays again each time it ends (on).</summary>
        public string Loop = "";
        /// <summary>anim: an outside clip (ct_anim), placed by its fit in animations/fits.json.</summary>
        public string Clip = "";
        /// <summary>anim: the clip's play speed.</summary>
        public float Speed = 1f;
        /// <summary>anim: the fade in seconds; a clip that touches a seat or a wall starts at once.</summary>
        public float? Fade;
        /// <summary>anim: move the actor by the clip's own root motion (a walk clip).</summary>
        public bool Root;
        /// <summary>anim: the object the hands hold instead of the clip's own prop (fits.json), or none.</summary>
        public string Prop = "";
        /// <summary>The action as written in the scene file or the command.</summary>
        public JObject Json = new();

        public bool IsGuide => Do == "guide";
        public string Name => Label.Length > 0 ? Label : IsGuide ? $"guide.{Guide}" : $"{Actor}.{Do}";

        public static StageAction Parse(JObject json)
        {
            // {"guide": "<id>", "state": "active|next|off"} changes a guide; it has no actor.
            bool guide = json["guide"] != null && json["do"] == null;
            StageAction action = new()
            {
                Actor = guide ? "" : StageActorSpec.Text(json, "actor") ?? throw new ArgumentException("Every action needs an actor"),
                Do = guide ? "guide" : (StageActorSpec.Text(json, "do") ?? throw new ArgumentException("Every action needs 'do'")).ToLowerInvariant(),
                Guide = guide ? StageActorSpec.Text(json, "guide") ?? "" : "",
                GuideState = guide ? StageGuide.ParseState(StageActorSpec.Text(json, "state") ?? "active") : GuideState.Active,
                T = json.Value<float?>("t"),
                After = StageActorSpec.Text(json, "after") ?? "",
                Delay = json.Value<float?>("delay") ?? 0f,
                Label = StageActorSpec.Text(json, "label") ?? "",
                Path = StageActorSpec.Text(json, "path") ?? "",
                Route = StageActorSpec.Text(json, "route") ?? "",
                Pace = (StageActorSpec.Text(json, "pace") ?? "walk").ToLowerInvariant(),
                Then = (StageActorSpec.Text(json, "then") ?? "hold").ToLowerInvariant(),
                To = StageTarget.Parse(json["to"]),
                Stop = json.Value<float?>("stop"),
                Fly = json.Value<float?>("fly"),
                Dive = json.Value<float?>("dive"),
                Jump = json.Value<bool?>("jump") ?? false,
                Toward = StageTarget.Parse(json["toward"]),
                At = StageTarget.Parse(json["at"]),
                Facing = json.Value<float?>("facing"),
                Gap = json.Value<float?>("gap") ?? 0.3f,
                Secondary = json.Value<bool?>("secondary") ?? false,
                Count = json.Value<int?>("count") ?? 1,
                Hold = json.Value<float?>("hold") ?? 0.1f,
                Hunt = json.Value<bool?>("hunt") ?? true,
                Target = StageTarget.Parse(json["target"]),
                Item = StageActorSpec.Text(json, "item") ?? "",
                Until = StageActorSpec.Text(json, "until") ?? "",
                Side = (StageActorSpec.Text(json, "side") ?? "").ToLowerInvariant(),
                Metres = json.Value<float?>("metres"),
                Degrees = json.Value<float?>("degrees") ?? 90f,
                Against = StageActorSpec.Text(json, "against") ?? "",
                Value = json.Value<float?>("value"),
                Emote = (StageActorSpec.Text(json, "emote") ?? "").ToLowerInvariant(),
                Clip = StageActorSpec.Text(json, "clip") ?? "",
                Speed = json.Value<float?>("speed") ?? 1f,
                Fade = json.Value<float?>("fade"),
                Root = json.Value<bool?>("root") ?? false,
                Prop = StageActorSpec.Text(json, "prop") ?? "",
                Loop = json["loop"] is JToken loop && loop.Type == JTokenType.Boolean ? (loop.Value<bool>() ? "on" : "") : (StageActorSpec.Text(json, "loop") ?? "").ToLowerInvariant(),
                Json = (JObject)json.DeepClone()
            };
            if (!Kinds.Contains(action.Do)) throw new ArgumentException($"'do' is one of {string.Join(", ", Kinds)}, not '{action.Do}'");
            if (action.T == null && action.After.Length == 0) action.T = 0f;
            if (json["points"] is JArray points)
            {
                foreach (JToken point in points)
                {
                    StageTarget target = StageTarget.Parse(point) ?? throw new ArgumentException("A walk point is empty");
                    if (target.Point == null) throw new ArgumentException("Walk points are [x, z] or [x, y, z]");
                    action.Points.Add(target.Point.Value);
                    action.PointHolds.Add(0f);
                }
            }
            if (json["attacks"] is JToken attacks)
                action.Attacks = attacks.Type == JTokenType.Array
                    ? attacks.Select(a => a.Value<string>() ?? "").Where(a => a.Length > 0).ToList()
                    : (attacks.Value<string>() ?? "").Split(',').Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
            if (action.Do == "walk" && action.Points.Count == 0 && action.Path.Length == 0 && action.Route.Length == 0 && action.To == null)
                throw new ArgumentException($"{action.Name}: walk needs 'points', a path marker in 'path', a route file in 'route', or 'to'");
            if (action.Stop is float stop && (stop < 0f || stop > 50f))
                throw new ArgumentException($"{action.Name}: stop is 0 to 50 m");
            if (action.Do == "walk" && action.Pace != "walk" && action.Pace != "run" && action.Pace != "sprint")
                throw new ArgumentException($"{action.Name}: pace is walk, run or sprint");
            if (action.Do == "walk" && action.Then != "hold" && action.Then != "release")
                throw new ArgumentException($"{action.Name}: then is hold or release");
            if (action.Do == "face" && action.Toward == null && action.Facing == null)
                throw new ArgumentException($"{action.Name}: face needs 'toward' or 'facing'");
            if (action.Jump && action.Do != "walk")
                throw new ArgumentException($"{action.Name}: jump=true belongs on a walk: the walk ends in a running jump at its last point");
            if (action.Jump && action.Fly != null)
                throw new ArgumentException($"{action.Name}: a flying walk cannot jump");
            if (action.Do == "place" && action.At == null)
                throw new ArgumentException($"{action.Name}: place needs 'at'");
            if (action.Do == "health" && (action.Value is not float value || value < 1f))
                throw new ArgumentException($"{action.Name}: health needs value=<health of 1 or more>");
            if ((action.Do == "equip" || action.Do == "unequip") && action.Item.Length == 0)
                throw new ArgumentException($"{action.Name}: {action.Do} needs 'item'");
            if (action.Do == "block" && json["hold"] != null)
                throw new ArgumentException($"{action.Name}: block has no fixed hold; it ends on an event: until=<actor or label>.<event>, such as until=thrust.hit");
            if (action.Do == "block" && action.Until.Length == 0)
                throw new ArgumentException($"{action.Name}: block needs until=<actor or label>.<event>, such as until=thrust.hit");
            if (action.Do == "dodge" && action.Side.Length == 0) action.Side = "back";
            if (action.Do == "strafe" && action.Side != "left" && action.Side != "right")
                throw new ArgumentException($"{action.Name}: strafe needs side=left or side=right");
            if (action.Do == "circle" && action.Side.Length == 0) action.Side = "left";
            if ((action.Do == "dodge" || action.Do == "circle") && !new[] { "left", "right", "back", "forward" }.Contains(action.Side))
                throw new ArgumentException($"{action.Name}: side is left, right, back or forward");
            if (action.Metres is float metres && (metres <= 0f || metres > 20f))
                throw new ArgumentException($"{action.Name}: metres is above 0 and at most 20");
            if (action.Do == "emote" && !FigureEmotes.Names.Contains(action.Emote))
                throw new ArgumentException($"{action.Name}: emote is one of {string.Join(", ", FigureEmotes.Names)}, not '{action.Emote}'");
            if (action.Do == "anim" && action.Clip.Length == 0)
                throw new ArgumentException($"{action.Name}: anim needs clip=<clip name> (ct_anim list)");
            if (action.Do == "anim" && (action.Speed <= 0f || action.Speed > 10f))
                throw new ArgumentException($"{action.Name}: speed is above 0 and at most 10");
            if (action.Do is "walk" or "work" && action.Loop == "on") action.Loop = "circle";
            if (action.Loop.Length > 0 && !(action.Do is "walk" or "work" && action.Loop is "circle" or "back") && !(action.Do == "emote" && action.Loop == "on"))
                throw new ArgumentException($"{action.Name}: loop is circle or back on a walk or a work with points, or true on an emote");
            if (action.Do == "work" && action.Loop.Length > 0 && action.Points.Count < 2)
                throw new ArgumentException($"{action.Name}: a looping work needs 2 or more points");
            if (action.Do == "work" && (action.Path.Length > 0 || action.Route.Length > 0 || action.To != null))
                throw new ArgumentException($"{action.Name}: work takes its stops as points, not path, route or to");
            if (action.Do == "walk" && action.Loop.Length > 0 && (action.To != null || action.Jump || action.Fly != null || action.Then != "hold"))
                throw new ArgumentException($"{action.Name}: a looping walk has fixed points: no to, jump, fly or then");
            return action;
        }

        /// <summary>
        /// One action, or the same action for a group: "actors": ["a", "b", "c"] (or "actor": "a,b,c") gives each actor
        /// its own copy, each starting "stagger" seconds (default 0.2) after the one before, so a group does not move as one.
        /// </summary>
        public static List<StageAction> ParseGroup(JObject json)
        {
            List<string> actors = json["actors"] != null ? StageActorSpec.Names(json["actors"]) : StageActorSpec.Names(json["actor"]);
            if (actors.Count <= 1)
            {
                JObject single = (JObject)json.DeepClone();
                if (actors.Count == 1) single["actor"] = actors[0];
                single.Remove("actors");
                return new List<StageAction> { Parse(single) };
            }
            float stagger = json.Value<float?>("stagger") ?? 0.2f;
            List<StageAction> group = new();
            for (int i = 0; i < actors.Count; i++)
            {
                JObject copy = (JObject)json.DeepClone();
                copy.Remove("actors");
                copy["actor"] = actors[i];
                if (StageActorSpec.Text(copy, "after") != null) copy["delay"] = (copy.Value<float?>("delay") ?? 0f) + i * stagger;
                else copy["t"] = (copy.Value<float?>("t") ?? 0f) + i * stagger;
                group.Add(Parse(copy));
            }
            return group;
        }

        /// <summary>Index of the point that follows 'to', or -1.</summary>
        public int ToIndex = -1;

        public void ResolvePath()
        {
            if (To != null && ToIndex < 0)
            {
                ResolveMarkerPath();
                ToIndex = Points.Count;
                Points.Add(Vector3.zero);
                PointHolds.Add(0f);
                return;
            }
            ResolveMarkerPath();
        }

        /// <summary>Fills <see cref="Points"/> from the route file (its planned path, with each stop's hold and look) or the
        /// path marker (with each waypoint's hold).</summary>
        private void ResolveMarkerPath()
        {
            if (Route.Length > 0 && Points.Count == 0)
            {
                (Points, PointHolds, PointLooks, _) = StageRoute.Load(Route).Walk();
                return;
            }
            if (Path.Length == 0 || Points.Count > 0) return;
            Marker marker = MarkerStore.Find(Path) ?? throw new ArgumentException($"No path marker '{Path}'");
            if (marker.Kind != MarkerKind.Path || marker.waypoints.Count == 0) throw new ArgumentException($"Marker '{Path}' is not a path with waypoints");
            foreach (Waypoint waypoint in marker.waypoints)
            {
                Points.Add(waypoint.position);
                PointHolds.Add(waypoint.hold);
            }
        }

        public string Describe()
        {
            if (IsGuide) return $"guide {Guide} {GuideState.ToString().ToLowerInvariant()}";
            List<string> parts = new() { $"{Actor} {Do}" };
            if (Points.Count > 0) parts.Add($"{Points.Count} points {Pace}");
            else if (Path.Length > 0) parts.Add($"path {Path} {Pace}");
            else if (Route.Length > 0) parts.Add($"route {Route} {Pace}");
            if (Attacks.Count > 0) parts.Add(string.Join(",", Attacks));
            if (Do == "attack" && Attacks.Count == 0) parts.Add(Secondary ? "secondary" : "primary");
            if (Toward != null) parts.Add("toward " + Toward);
            if (Target != null) parts.Add("target " + Target);
            if (Item.Length > 0) parts.Add(Item);
            if (Side.Length > 0) parts.Add(Side);
            if (Metres is float metres) parts.Add(metres.ToString("F1", CultureInfo.InvariantCulture) + " m");
            if (Do == "circle") parts.Add(Degrees.ToString("F0", CultureInfo.InvariantCulture) + " degrees");
            if (Against.Length > 0) parts.Add("against " + Against);
            if (Until.Length > 0) parts.Add("until " + Until);
            if (Value is float health) parts.Add(health.ToString("F0", CultureInfo.InvariantCulture));
            if (Emote.Length > 0) parts.Add(Emote);
            if (Clip.Length > 0) parts.Add(Clip);
            if (Prop.Length > 0) parts.Add("prop " + Prop);
            if (Loop.Length > 0) parts.Add("loop " + Loop);
            if (Do is "sit" or "craft" or "light" or "open" or "anim" && At != null) parts.Add("near " + At);
            return string.Join(" ", parts);
        }
    }

    internal sealed class StageRecord
    {
        public string Name = "";
        public int? Rate;
        public float Lead = 1f;
        public float Tail = 2f;
        /// <summary>Start the recording when this label fires (a guide trigger or a labelled action), not at the start.</summary>
        public string After = "";
    }

    /// <summary>A mod room the scene is staged in: built before the actors are placed, removed when the stage is cleared.</summary>
    internal sealed class StageRoomSpec
    {
        public string Id = "";
        public bool MovePlayer = true;
        public bool HidePlayer = true;
        public float Height = StageRoom.DefaultHeight;

        public static StageRoomSpec Parse(JToken token)
        {
            JObject json = token as JObject ?? new JObject { ["id"] = token.Value<string>() };
            return new StageRoomSpec
            {
                Id = StageActorSpec.Text(json, "id") ?? throw new ArgumentException("A scene room needs an id"),
                MovePlayer = json.Value<bool?>("move") ?? true,
                HidePlayer = json.Value<bool?>("hide") ?? true,
                Height = json.Value<float?>("height") ?? StageRoom.DefaultHeight
            };
        }
    }

    /// <summary>An object a scene places: {"id", "prefab", "at": [x, z] or [x, y, z], "facing": degrees, "items": {"IronScrap": 18}}.</summary>
    internal sealed class StagePropSpec
    {
        public string Id = "";
        public string Prefab = "";
        public StageTarget? At;
        public float Facing;
        /// <summary>Item prefab names and how many slots of the object's container each one fills with one item.</summary>
        public Dictionary<string, int> Items = new(StringComparer.Ordinal);

        public static StagePropSpec Parse(JObject json)
        {
            StagePropSpec spec = new()
            {
                Id = StageActorSpec.Text(json, "id") ?? throw new ArgumentException("Every prop needs an id"),
                Prefab = StageActorSpec.Text(json, "prefab") ?? throw new ArgumentException("Every prop needs a prefab"),
                At = StageTarget.Parse(json["at"]),
                Facing = json.Value<float?>("facing") ?? 0f
            };
            if (spec.At == null) throw new ArgumentException($"Prop {spec.Id} needs 'at'");
            if (json["items"] is JObject items)
                foreach (JProperty item in items.Properties()) spec.Items[item.Name] = (int)item.Value;
            return spec;
        }
    }

    /// <summary>A scene file from BepInEx/config/cameraTools/scenes.</summary>
    internal sealed class StageScene
    {
        public string Name = "";
        public StageRecord? Record;
        public float ClearRadius = 40f;
        public StageTarget? ClearAt;
        public bool ClearDrops = true;
        public bool Clear = true;
        public StageRoomSpec? Room;
        public float? End;
        public List<StageActorSpec> Actors = new();
        public List<StageAction> Actions = new();
        public List<StageGuide> Guides = new();
        /// <summary>Objects (not creatures) the scene places, for example a chest. They carry the take tag.</summary>
        public List<StagePropSpec> Props = new();
        /// <summary>
        /// The take tag written to every creature and prop the scene spawns (ZDO string <see cref="StageRunner.TakeKey"/>),
        /// so the next clear removes them. Defaults to the scene name.
        /// </summary>
        public string Take = "";

        public static string Directory => System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "cameraTools", "scenes");

        public static string FilePath(string name) =>
            System.IO.Path.Combine(Directory, name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name : name + ".json");

        public static StageScene Load(string name)
        {
            string path = FilePath(name);
            if (!File.Exists(path)) throw new ArgumentException($"No scene file {path}");
            return Parse(JObject.Parse(File.ReadAllText(path)), System.IO.Path.GetFileNameWithoutExtension(path));
        }

        public static StageScene Parse(JObject json, string fallbackName)
        {
            StageScene scene = new() { Name = StageActorSpec.Text(json, "name") ?? fallbackName, End = json.Value<float?>("end") };
            scene.Take = StageActorSpec.Text(json, "take") ?? scene.Name;
            foreach (JObject prop in (json["props"] as JArray ?? new JArray()).OfType<JObject>()) scene.Props.Add(StagePropSpec.Parse(prop));
            if (json["record"] is JObject record)
                scene.Record = new StageRecord
                {
                    Name = StageActorSpec.Text(record, "name") ?? scene.Name,
                    Rate = record.Value<int?>("rate"),
                    Lead = record.Value<float?>("lead") ?? 1f,
                    Tail = record.Value<float?>("tail") ?? 2f,
                    After = StageActorSpec.Text(record, "after") ?? ""
                };
            if (json["room"] is JToken room && room.Type != JTokenType.Null) scene.Room = StageRoomSpec.Parse(room);
            JToken? clear = json["clear"];
            if (clear?.Type == JTokenType.Boolean) scene.Clear = clear.Value<bool>();
            else if (clear is JObject clearJson)
            {
                scene.ClearRadius = clearJson.Value<float?>("radius") ?? 40f;
                scene.ClearAt = StageTarget.Parse(clearJson["at"]);
                scene.ClearDrops = clearJson.Value<bool?>("drops") ?? true;
            }
            foreach (JObject actor in (json["actors"] as JArray ?? new JArray()).OfType<JObject>()) scene.Actors.Add(StageActorSpec.Parse(actor));
            foreach (JObject action in (json["actions"] as JArray ?? new JArray()).OfType<JObject>()) scene.Actions.AddRange(StageAction.ParseGroup(action));
            foreach (JObject guide in (json["guides"] as JArray ?? new JArray()).OfType<JObject>()) scene.Guides.Add(StageGuide.Parse(guide));

            HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
            foreach (StageActorSpec actor in scene.Actors)
                if (!ids.Add(actor.Id)) throw new ArgumentException($"Two actors are called {actor.Id}");
            HashSet<string> guideIds = new(StringComparer.OrdinalIgnoreCase);
            foreach (StageGuide guide in scene.Guides)
                if (!guideIds.Add(guide.Id)) throw new ArgumentException($"Two guides are called {guide.Id}");
            HashSet<string> labels = new(scene.Actions.Where(a => a.Label.Length > 0).Select(a => a.Label)
                .Concat(scene.Guides.Where(g => g.On.Length > 0).Select(g => g.On)), StringComparer.OrdinalIgnoreCase);
            bool Known(string key)
            {
                if (labels.Contains(key)) return true;
                (string owner, string evt) = StageEvents.Split(key);
                return evt.Length > 0 && (labels.Contains(owner) || ids.Contains(owner) || string.Equals(owner, StageRunner.PlayerId, StringComparison.OrdinalIgnoreCase));
            }
            foreach (StageActorSpec actor in scene.Actors)
                if (actor.Opponent.Length > 0 && !ids.Contains(actor.Opponent) && !string.Equals(actor.Opponent, StageRunner.PlayerId, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Actor {actor.Id} fights {actor.Opponent}, which the scene does not have");
            foreach (StageAction action in scene.Actions)
            {
                if (action.Until.Length > 0 && !Known(action.Until))
                    throw new ArgumentException($"Action {action.Name} lasts until '{action.Until}', which is not a label or <actor or label>.<{string.Join("|", StageEvents.Names)}>");
                if (action.Against.Length > 0 && !ids.Contains(action.Against) && !string.Equals(action.Against, StageRunner.PlayerId, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Action {action.Name} answers {action.Against}, which the scene does not have");
                if (action.IsGuide && !guideIds.Contains(action.Guide))
                    throw new ArgumentException($"Action {action.Name} changes guide {action.Guide}, which the scene does not have");
                if (!action.IsGuide && !ids.Contains(action.Actor) && !string.Equals(action.Actor, StageRunner.PlayerId, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Action {action.Name} names actor {action.Actor}, which the scene does not have");
                bool figure = scene.Actors.Any(a => a.IsFigure && a.Id.Equals(action.Actor, StringComparison.OrdinalIgnoreCase));
                if (!action.IsGuide && figure && !StageAction.FigureKinds.Contains(action.Do))
                    throw new ArgumentException($"Action {action.Name}: {action.Actor} is a fake player; it can {string.Join(", ", StageAction.FigureKinds)}");
                if (!action.IsGuide && !figure && StageAction.FigureOnly.Contains(action.Do))
                    throw new ArgumentException($"Action {action.Name}: only a fake player (prefab Player) can {action.Do}");
                if (!action.IsGuide && !figure && action.Loop.Length > 0)
                    throw new ArgumentException($"Action {action.Name}: only a fake player's walk or emote loops");
                if (action.After.Length > 0 && !Known(action.After))
                    throw new ArgumentException($"Action {action.Name} waits for '{action.After}', which is not a label or <actor or label>.<{string.Join("|", StageEvents.Names)}>");
            }
            if (scene.Record?.After is string recordAfter && recordAfter.Length > 0 && !labels.Contains(recordAfter))
                throw new ArgumentException($"The recording waits for '{recordAfter}', which no action or guide trigger is labelled");
            return scene;
        }
    }
}
