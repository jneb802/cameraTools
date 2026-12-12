using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools
{
    /// <summary>
    /// A named camera move around a subject: static, follow, orbit, push, pull, crane, fpv or trail. The same math drives the live
    /// camera (ct_rig) and shot files (their "rigs" list becomes camera keys), so a move looks the same in a live take and a
    /// replay render. Bearings are degrees clockwise from the subject's facing when the rig starts: 0 in front, 90 on its
    /// right, 180 behind, 270 on its left.
    /// </summary>
    internal sealed class RigSpec
    {
        public static readonly string[] Kinds = { "static", "follow", "orbit", "push", "pull", "crane", "fpv", "trail" };

        public string Kind = "";
        /// <summary>Start time: replay seconds on the shot's camera clock (replay time plus every frozen second before it).</summary>
        public float At;
        /// <summary>Length in seconds; null runs until the next rig or the end of the shot.</summary>
        public float? Seconds;
        /// <summary>An actor (user:id, a stage actor id, or "player" live) or a world point "x,y,z".</summary>
        public string Target = "";
        public Vector3? TargetPoint;
        /// <summary>Look point as a fraction of the subject's body height.</summary>
        public float LookHeight = 0.6f;
        public float? Fov;
        public string Ease = "ease";
        public float Angle = 90f;
        public float Distance = 4f;
        public float From = float.NaN, To = float.NaN;
        public float Height = 1.6f;
        public float Turn = 360f;
        public Vector3 Offset = new(0f, 1.6f, -4f);
        public bool WorldFrame;
        public Vector3? Position;
        public List<Vector3> Points = new();
        public bool LookAlongPath;
        /// <summary>trail: seconds the camera takes to swing behind a new facing.</summary>
        public float Lag = 0.8f;
        /// <summary>trail: metres ahead of the subject's face that the camera aims at, so the frame shows where it looks.</summary>
        public float LookAhead = 2f;
        /// <summary>trail: what the camera swings behind: "facing" (the subject's body, so it turns when the walker turns to
        /// look at something) or "path" (the walking direction; while the subject stands still the camera holds its heading).</summary>
        public string Heading = "facing";
        /// <summary>trail: the fastest the camera may turn, degrees a second (0: no limit).</summary>
        public float MaxTurn;
        /// <summary>fpv: the pilot's yaw swing, degrees each side of the flight's look direction (0 holds the look steady).</summary>
        public float Weave;
        /// <summary>fpv: full left-right swings over the rig's length.</summary>
        public float Weaves = 2f;
        /// <summary>The rig starts where the one before it ended on purpose (a jump cut). Without it a jump is refused.</summary>
        public bool Cut;
        /// <summary>
        /// Seconds over which the camera moves from the rig before to this one, from <see cref="At"/>. The rig before keeps
        /// moving during the blend when its seconds reach into it, so a fly-in can hand over to a follow without a stop.
        /// </summary>
        public float Blend;

        public static RigSpec Parse(JObject json)
        {
            RigSpec rig = new()
            {
                Kind = ((string?)json["rig"] ?? (string?)json["kind"] ?? "").Trim().ToLowerInvariant(),
                At = json.Value<float?>("at") ?? 0f,
                Seconds = json.Value<float?>("seconds"),
                LookHeight = json.Value<float?>("look_height") ?? 0.6f,
                Fov = json.Value<float?>("fov"),
                Ease = (string?)json["ease"] ?? "ease",
                Cut = json.Value<bool?>("cut") ?? false,
                Blend = json.Value<float?>("blend") ?? 0f,
                WorldFrame = string.Equals((string?)json["frame"], "world", StringComparison.OrdinalIgnoreCase),
                LookAlongPath = string.Equals((string?)json["look"], "path", StringComparison.OrdinalIgnoreCase)
            };
            if (Array.IndexOf(Kinds, rig.Kind) < 0) throw new ArgumentException($"Rig '{rig.Kind}' is unknown; use {string.Join(", ", Kinds)}");
            JToken? target = json["target"];
            if (target is JArray targetPoint) rig.TargetPoint = Vector(targetPoint);
            else rig.Target = ((string?)target ?? "").Trim();
            if (rig.Target.Length == 0 && rig.TargetPoint == null) throw new ArgumentException($"Rig {rig.Kind} at {rig.At} needs a target");
            // Defaults per kind, then the values the rig names.
            switch (rig.Kind)
            {
                case "push": rig.From = 6f; rig.To = 2.5f; rig.Angle = 0f; break;
                case "pull": rig.From = 2.5f; rig.To = 6f; rig.Angle = 0f; break;
                case "crane": rig.From = 0.6f; rig.To = 5f; rig.Distance = 5f; rig.Angle = 0f; break;
                case "orbit": rig.Distance = 4f; break;
                case "trail": rig.Distance = 3.2f; rig.Height = 2.1f; rig.LookHeight = 0.85f; break;
            }
            rig.Weave = json.Value<float?>("weave") ?? rig.Weave;
            rig.Weaves = json.Value<float?>("weaves") ?? rig.Weaves;
            rig.Lag = json.Value<float?>("lag") ?? rig.Lag;
            rig.LookAhead = json.Value<float?>("look_ahead") ?? rig.LookAhead;
            rig.Heading = json.Value<string?>("heading") ?? rig.Heading;
            rig.MaxTurn = json.Value<float?>("max_turn") ?? rig.MaxTurn;
            rig.Angle = json.Value<float?>("angle") ?? rig.Angle;
            rig.Distance = json.Value<float?>("distance") ?? json.Value<float?>("radius") ?? rig.Distance;
            rig.Height = json.Value<float?>("height") ?? rig.Height;
            rig.Turn = json.Value<float?>("turn") ?? rig.Turn;
            rig.From = json.Value<float?>("from") ?? rig.From;
            rig.To = json.Value<float?>("to") ?? rig.To;
            if (json["offset"] is JArray offset) rig.Offset = Vector(offset);
            if (json["position"] is JArray position) rig.Position = Vector(position);
            if (json["points"] is JArray points) rig.Points = points.OfType<JArray>().Select(Vector).ToList();
            rig.Validate();
            return rig;
        }

        /// <summary>Parses "key=value" words from a console command, after the rig name.</summary>
        public static RigSpec Parse(string kind, IEnumerable<string> words)
        {
            JObject json = new() { ["rig"] = kind };
            foreach (string word in words)
            {
                int split = word.IndexOf('=');
                if (split <= 0) throw new ArgumentException($"Rig options are key=value, not '{word}'");
                string key = word.Substring(0, split).ToLowerInvariant(), value = word.Substring(split + 1);
                if (key is "offset" or "position") json[key] = new JArray(Numbers(value, 3, key).Select(v => (JToken)v));
                else if (key == "points") json[key] = new JArray(value.Split(';').Select(p => (JToken)new JArray(Numbers(p, 3, "a point").Select(v => (JToken)v))));
                else if (key == "target" && value.Contains(',')) json[key] = new JArray(Numbers(value, 3, "target").Select(v => (JToken)v));
                else if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number)) json[key] = number;
                else if (bool.TryParse(value, out bool flag)) json[key] = flag;
                else json[key] = value;
            }
            return Parse(json);
        }

        private static float[] Numbers(string text, int count, string name)
        {
            string[] parts = text.Split(',');
            if (parts.Length != count) throw new ArgumentException($"{name} is {count} numbers joined by commas, not '{text}'");
            return parts.Select(p => float.Parse(p, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
        }

        private static Vector3 Vector(JArray array)
        {
            if (array.Count != 3) throw new ArgumentException($"A point is [x, y, z], not {array.ToString(Newtonsoft.Json.Formatting.None)}");
            return new Vector3((float)array[0], (float)array[1], (float)array[2]);
        }

        private void Validate()
        {
            if (Seconds is float seconds && (seconds <= 0f || seconds > 600f)) throw new ArgumentException($"Rig {Kind} seconds must be from 0 to 600, not {seconds}");
            if (LookHeight < 0f || LookHeight > 1.5f) throw new ArgumentException($"look_height {LookHeight} must be from 0 to 1.5 of the body height");
            if (Distance <= 0.3f) throw new ArgumentException($"Rig {Kind} distance {Distance} must be more than 0.3 m");
            if (Kind is "push" && !(From > To)) throw new ArgumentException($"A push moves closer: from ({From}) must be more than to ({To})");
            if (Kind is "pull" && !(From < To)) throw new ArgumentException($"A pull moves away: from ({From}) must be less than to ({To})");
            if (Kind is "push" or "pull" && Mathf.Min(From, To) <= 0.3f) throw new ArgumentException($"Rig {Kind} distances must be more than 0.3 m");
            if (Kind == "fpv" && Points.Count < 2) throw new ArgumentException("An fpv rig needs at least two points");
            if (Weave != 0f && Kind != "fpv") throw new ArgumentException($"weave is an fpv option, not {Kind}");
            if (Weave < 0f || Weave > 60f) throw new ArgumentException($"weave {Weave} must be from 0 to 60 degrees");
            if (Weaves <= 0f || Weaves > 20f) throw new ArgumentException($"weaves {Weaves} must be above 0 and at most 20");
            if (Kind == "static" && Position == null && Distance <= 0f) throw new ArgumentException("A static rig needs a position or a distance");
            if (Kind == "trail" && TargetPoint != null) throw new ArgumentException("A trail rig follows an actor, not a point");
            if (Lag < 0.05f || Lag > 10f) throw new ArgumentException($"lag {Lag} must be from 0.05 to 10 seconds");
            if (Heading != "facing" && Heading != "path") throw new ArgumentException($"heading {Heading} must be facing or path");
            if ((Heading != "facing" || MaxTurn != 0f) && Kind != "trail") throw new ArgumentException($"heading and max_turn are trail options, not {Kind}");
            if (MaxTurn < 0f || MaxTurn > 720f) throw new ArgumentException($"max_turn {MaxTurn} must be from 0 to 720 degrees a second");
            if (Blend < 0f || Blend > 30f) throw new ArgumentException($"blend {Blend} must be from 0 to 30 seconds");
            if (Blend > 0f && Cut) throw new ArgumentException($"Rig {Kind} at {At} has blend and cut; a blend joins two rigs, a cut jumps");
            if (Blend > 0f && Seconds is float length && Blend > length) throw new ArgumentException($"Rig {Kind} at {At} blends for {Blend} s, longer than its {length} s");
            CreativeZoneCameraController.ParseEase(Ease);
        }

        /// <summary>
        /// The camera for this rig at progress u (0 to 1, before easing) with the subject at <paramref name="subject"/> now.
        /// <paramref name="startPosition"/> and <paramref name="startYaw"/> are the subject's place and facing when the rig
        /// started; <paramref name="yawNow"/> its facing now. Returns the camera position, the look point and the roll.
        /// </summary>
        public (Vector3 Position, Vector3 Look, float Roll) Pose(float u, Vector3 subject, float bodyHeight, Vector3 startPosition, float startYaw, float yawNow)
        {
            float e = CreativeZoneCameraController.ApplyEasePublic(Mathf.Clamp01(u), CreativeZoneCameraController.ParseEase(Ease));
            Vector3 look = subject + Vector3.up * bodyHeight * LookHeight;
            Vector3 Bearing(float degrees) => Quaternion.Euler(0f, startYaw + degrees, 0f) * Vector3.forward;
            switch (Kind)
            {
                case "static":
                    return (Position ?? startPosition + Bearing(Angle) * Distance + Vector3.up * Height, look, 0f);
                case "follow":
                {
                    Vector3 offset = WorldFrame ? Offset : Quaternion.Euler(0f, yawNow, 0f) * Offset;
                    return (subject + offset, look, 0f);
                }
                case "orbit":
                    return (subject + Bearing(Angle + Turn * e) * Distance + Vector3.up * Height, look, 0f);
                case "push":
                case "pull":
                    return (subject + Bearing(Angle) * Mathf.Lerp(From, To, e) + Vector3.up * Height, look, 0f);
                case "crane":
                    return (subject + Bearing(Angle) * Distance + Vector3.up * Mathf.Lerp(From, To, e), look, 0f);
                case "trail":
                    throw new InvalidOperationException("A trail rig keeps state between frames; step a TrailFollower instead of Pose");
                case "fpv":
                {
                    // Keep all three samples in one local frame. Subtracting world positions
                    // can turn millimetres of rounding into a large change in heading.
                    Vector3 origin = Points[Mathf.Min((int)(e * (Points.Count - 1)), Points.Count - 2)];
                    Vector3 here = Spline(Points, e, origin);
                    Vector3 ahead = Spline(Points, Mathf.Min(1f, e + 0.04f), origin);
                    Vector3 travel = ahead - here;
                    float roll = 0f;
                    // Bank into turns like a drone: roll follows how fast the heading turns, at most 20 degrees. Only level
                    // flight banks: in a climb or a drop the heading of the small level part of the travel is noise, and a
                    // straight rise would roll from side to side.
                    if (Points.Count > 2)
                    {
                        Vector3 incoming = here - Spline(Points, Mathf.Max(0f, e - 0.04f), origin);
                        Vector2 before = new(incoming.x, incoming.z);
                        Vector2 after = new(travel.x, travel.z);
                        if (before.sqrMagnitude > 1e-6f && after.sqrMagnitude > 1e-6f)
                        {
                            float level = Mathf.Min(before.magnitude / incoming.magnitude, after.magnitude / travel.magnitude);
                            float turn = Mathf.Atan2(before.y * after.x - before.x * after.y, Vector2.Dot(before, after));
                            roll = Mathf.Clamp(-turn * Mathf.Rad2Deg * 2f, -20f, 20f) * Mathf.InverseLerp(0.3f, 0.8f, level);
                        }
                    }
                    Vector3 position = origin + here;
                    if (!WorldFrame)
                    {
                        Quaternion yaw = Quaternion.Euler(0f, startYaw, 0f);
                        position = startPosition + yaw * position;
                        travel = yaw * travel;
                    }
                    Vector3 target = LookAlongPath && travel.sqrMagnitude > 1e-6f ? position + travel.normalized * 10f : look;
                    if (Weave > 0f)
                    {
                        // The pilot yaws the drone left and right while it flies; it banks a little into each swing.
                        float phase = 2f * Mathf.PI * Weaves * e;
                        target = position + Quaternion.Euler(0f, Weave * Mathf.Sin(phase), 0f) * (target - position);
                        roll = Mathf.Clamp(roll - Weave * 0.35f * Mathf.Cos(phase), -25f, 25f);
                    }
                    return (position, target, roll);
                }
            }
            throw new ArgumentException($"Rig '{Kind}' is unknown");
        }

        /// <summary>
        /// The camera part way through a blend from pose <paramref name="from"/> to pose <paramref name="to"/>: w is the share
        /// of the blend done (0 to 1, eased in and out here). The position moves in a straight line. The aim turns by heading
        /// (the short way round) and by pitch on their own: a turn along the arc between two look directions passes near
        /// straight down when the two headings are far apart, and the picture then spins round its centre.
        /// </summary>
        public static (Vector3 Position, Vector3 Look, float Roll) Mix((Vector3 Position, Vector3 Look, float Roll) from, (Vector3 Position, Vector3 Look, float Roll) to, float w)
        {
            float e = CreativeZoneCameraController.ApplyEasePublic(Mathf.Clamp01(w), CreativeZoneCameraController.MoveEase.EaseInOut);
            Vector3 position = Vector3.Lerp(from.Position, to.Position, e);
            Vector3 fromLook = from.Look - from.Position, toLook = to.Look - to.Position;
            if (fromLook.sqrMagnitude < 1e-6f || toLook.sqrMagnitude < 1e-6f) return (position, Vector3.Lerp(from.Look, to.Look, e), Mathf.Lerp(from.Roll, to.Roll, e));
            (float fromYaw, float fromPitch) = Aim(fromLook);
            (float toYaw, float toPitch) = Aim(toLook);
            Quaternion aim = Quaternion.Euler(-Mathf.Lerp(fromPitch, toPitch, e), fromYaw + Mathf.DeltaAngle(fromYaw, toYaw) * e, 0f);
            Vector3 look = aim * Vector3.forward * Mathf.Lerp(fromLook.magnitude, toLook.magnitude, e);
            return (position, position + look, Mathf.Lerp(from.Roll, to.Roll, e));
        }

        /// <summary>Heading (degrees clockwise from +z) and pitch (degrees up from level) of a look direction.</summary>
        private static (float Yaw, float Pitch) Aim(Vector3 direction)
        {
            Vector3 d = direction.normalized;
            return (Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg, Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg);
        }

        /// <summary>A Catmull-Rom curve through every point, u from 0 (first point) to 1 (last point).</summary>
        private static Vector3 Spline(List<Vector3> points, float u, Vector3 origin)
        {
            int segments = points.Count - 1;
            float scaled = Mathf.Clamp01(u) * segments;
            int i = Mathf.Min(segments - 1, Mathf.FloorToInt(scaled));
            float t = scaled - i;
            Vector3 P(int index) => points[Mathf.Clamp(index, 0, points.Count - 1)] - origin;
            Vector3 p0 = P(i - 1), p1 = P(i), p2 = P(i + 1), p3 = P(i + 2);
            float t2 = t * t, t3 = t2 * t;
            return 0.5f * (2f * p1 + (-p0 + p2) * t + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 + (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
        }

        public string Describe() => $"rig={Kind} at={At.ToString("F2", CultureInfo.InvariantCulture)} seconds={(Seconds?.ToString("F2", CultureInfo.InvariantCulture) ?? "auto")}{(Blend > 0f ? $" blend={Blend.ToString("F2", CultureInfo.InvariantCulture)}" : "")} target={(TargetPoint is Vector3 p ? $"{p.x:F1},{p.y:F1},{p.z:F1}" : Target)}";
    }

    /// <summary>
    /// The trail rig: a walking-tour camera behind and above the subject, like a game's third-person camera. It swings
    /// behind the subject over <see cref="RigSpec.Lag"/> seconds: behind its facing (<see cref="RigSpec.Heading"/> facing,
    /// so the camera comes round when the walker turns to look at something), or behind its walking direction (path, so
    /// the camera holds its heading while the walker stands), never faster than <see cref="RigSpec.MaxTurn"/>. It aims
    /// <see cref="RigSpec.LookAhead"/> metres ahead along its heading. When a wall, a ceiling or a door frame is
    /// between the subject's head and the camera, the camera moves in to just in front of it at once and eases back out
    /// at <see cref="ReleaseSpeed"/>, so it never looks through a wall. Shots step it every 0.05 s from the rig's start, so
    /// the same recording gives the same camera every time; the live ct_rig steps it every frame.
    /// </summary>
    internal sealed class TrailFollower
    {
        private const float SphereRadius = 0.25f;
        private const float MinDistance = 0.7f;
        private const float ReleaseSpeed = 1.2f;
        /// <summary>heading path: slower than this (m/s) the subject counts as standing, and the camera holds its heading.</summary>
        private const float MovingSpeed = 0.4f;
        private readonly RigSpec _rig;
        private float? _yaw;
        private Vector3? _lastFeet;
        private float _distance;

        public TrailFollower(RigSpec rig)
        {
            _rig = rig;
            _distance = rig.Distance;
        }

        public float Yaw => _yaw ?? 0f;

        public (Vector3 Position, Vector3 Look) Step(float dt, Vector3 feet, float facing, float bodyHeight)
        {
            float step = Mathf.Max(0f, dt);
            float wanted = facing;
            if (_rig.Heading == "path" && _yaw is float held)
            {
                Vector3 move = feet - (_lastFeet ?? feet);
                move.y = 0f;
                wanted = step > 0f && move.magnitude / step >= MovingSpeed ? Mathf.Atan2(move.x, move.z) * Mathf.Rad2Deg : held;
            }
            _lastFeet = feet;
            if (_yaw is float yaw)
            {
                float turn = Mathf.DeltaAngle(yaw, wanted) * (1f - Mathf.Exp(-step / _rig.Lag));
                if (_rig.MaxTurn > 0f) turn = Mathf.Clamp(turn, -_rig.MaxTurn * step, _rig.MaxTurn * step);
                _yaw = yaw + turn;
            }
            else _yaw = facing;
            Vector3 forward = Quaternion.Euler(0f, _yaw.Value, 0f) * Vector3.forward;
            Vector3 head = feet + Vector3.up * bodyHeight * _rig.LookHeight;
            Vector3 behind = feet + Vector3.up * _rig.Height - forward * _rig.Distance;
            Vector3 back = behind - head;
            float reach = back.magnitude;
            float clear = reach;
            if (reach > 0.01f && Physics.SphereCast(head, SphereRadius, back / reach, out RaycastHit hit, reach, Replay.Shots.Framing.SolidMask, QueryTriggerInteraction.Ignore))
                clear = Mathf.Max(MinDistance, hit.distance - 0.05f);
            float limit = clear / Mathf.Max(0.01f, reach) * _rig.Distance;
            _distance = limit < _distance ? limit : Mathf.Min(limit, _distance + ReleaseSpeed * Mathf.Max(0f, dt));
            float share = _distance / _rig.Distance;
            return (head + back * share, head + forward * _rig.LookAhead);
        }
    }
}
