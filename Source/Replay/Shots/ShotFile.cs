using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Replay.Shots
{
    /// <summary>
    /// A camera move timed in replay seconds. Positions and look targets are world points or offsets from recorded actors,
    /// so the camera stays in step with the fight at any playback speed. Schema documented in the README.
    /// </summary>
    public sealed class ShotFile
    {
        public int schemaVersion = 1;
        public string replay = "";
        public string name = "";
        public float start;
        public float end;
        public List<SpeedKey> speed = new();
        /// <summary>Frozen moments: the fight stops at each freeze's replay time for its seconds while the camera keeps moving.</summary>
        public List<FreezeKey> freezes = new();
        public List<CameraKey> camera = new();
        /// <summary>Named camera moves (see <see cref="RigSpec"/>), expanded into <see cref="camera"/> keys when the shot loads. Use rigs or camera, not both.</summary>
        public List<JObject> rigs = new();
        /// <summary>Seconds of output time the aim takes to catch up with its target; 0 aims exactly.</summary>
        public float lookSmoothing;
        public List<ShakeKey> shake = new();
        public List<ShakeRule> shakeOnEvents = new();
        public List<string> keepInFrame = new();
        /// <summary>What to hide while the shot runs: "drops" hides dropped items and their loot beams; any other entry hides every object whose name starts with it, including objects spawned during the shot. "Player" hides real players only: fake players are named ct_fake_player_&lt;id&gt; ("ct_fake_player" hides them all). Every shot also hides <see cref="AlwaysHidden"/>.</summary>
        public List<string> hide = new();
        /// <summary>Objects that appear or go during the shot grow to their size or shrink away in a short time, in place of a jump.</summary>
        public bool softAppearance;
        /// <summary>
        /// Section planes: the shot hides every building piece part whose bounds centre is on the normal side of any
        /// plane, so the inside of a build shows. A vertical plane cuts the build in half; a normal of [0, 1, 0] at a
        /// height takes off everything above it.
        /// </summary>
        public List<CutPlane> cut = new();

        /// <summary>Hidden in every shot: the dashed range circles of crafting stations and other pieces.</summary>
        public static readonly string[] AlwaysHidden = { "AreaMarker" };

        /// <summary>The hide list with <see cref="AlwaysHidden"/> added.</summary>
        public List<string> HiddenNames() =>
            hide.Concat(AlwaysHidden.Where(name => !hide.Contains(name, StringComparer.OrdinalIgnoreCase))).ToList();
        /// <summary>Prefab models shown on actor bones during replay time windows, for example a nocked arrow. See <see cref="PropSpec"/>.</summary>
        public List<PropSpec> props = new();
        /// <summary>Build moves the shot needs. They must be loaded with ct_build_move; the shot is refused without them.</summary>
        public List<string> moves = new();
        public DofSettings? dof;
        /// <summary>Lights, fog and ambient light that exist only in this shot. See <see cref="LightingSpec"/>.</summary>
        public LightingSpec? lighting;
        /// <summary>What the shot is meant to show; the check measures framing against it. See <see cref="FramingSpec"/>.</summary>
        public FramingSpec? framing;
        /// <summary>Free text for the agent or editor: what the shot is for.</summary>
        public string note = "";
    }

    public sealed class CutPlane
    {
        /// <summary>[x, y, z] world point on the plane.</summary>
        public float[] point = new float[3];
        /// <summary>[x, y, z] direction toward the side that is hidden.</summary>
        public float[] normal = { 0f, 1f, 0f };

        public bool Hides(Vector3 position)
        {
            Vector3 from = position - new Vector3(point[0], point[1], point[2]);
            return Vector3.Dot(from, new Vector3(normal[0], normal[1], normal[2])) > 0f;
        }
    }

    public sealed class SpeedKey
    {
        public float t;
        public float speed = 1f;
    }

    public sealed class FreezeKey
    {
        /// <summary>Replay time the fight stops at.</summary>
        public float t;
        /// <summary>Output seconds the fight stays stopped.</summary>
        public float seconds;
    }

    public sealed class CameraKey
    {
        public float t;
        /// <summary>For a key inside a freeze at <see cref="t"/>: output seconds into the freeze, from 0 to the freeze's seconds.</summary>
        public float? freeze;
        /// <summary>
        /// [x, y, z] world point, or {"actor": "user:id", "offset": [x, y, z], "frame": "world"|"actor"}, or
        /// {"mix": [a, b], "weight": w}: the point w of the way from position a to position b, each worked out at the frame's time.
        /// </summary>
        public JToken? position;
        /// <summary>
        /// [x, y, z] world point, or {"actor": "user:id", "height": 0-1 of body height, "offset": [x, y, z]}; with
        /// "between": "user:id" the target is the midpoint of the two actors (each at "height" of its own body); or
        /// {"mix": [a, b], "weight": w} as for <see cref="position"/>.
        /// </summary>
        public JToken? lookAt;
        public float? fov;
        public float? roll;
        /// <summary>How the move eases from this key to the next: linear, ease, in or out.</summary>
        public string ease = "ease";
    }

    public sealed class ShakeKey
    {
        public float t;
        /// <summary>Largest rotation in degrees.</summary>
        public float strength = 0.6f;
        public float duration = 0.3f;
    }

    public sealed class ShakeRule
    {
        /// <summary>death, hit, damage or attack.</summary>
        public string type = "hit";
        /// <summary>Only events of this actor (user:id); any actor when empty.</summary>
        public string? actor;
        public float strength = 0.6f;
        public float duration = 0.25f;
        /// <summary>For hit and damage: only events that took at least this much health.</summary>
        public float minTaken;
    }

    public sealed class DofSettings
    {
        public bool enabled = true;
        /// <summary>A distance in meters, or "lookAt" to focus on the look target.</summary>
        public JToken? focus;
        public float aperture = 0.6f;
        public float focalSize = 0.4f;
    }

    /// <summary>
    /// One moment of a shot: a replay time and, inside a freeze at that time, the output seconds spent in it. Outside freezes
    /// <see cref="Frozen"/> is 0.
    /// </summary>
    public readonly struct ShotTime
    {
        public readonly float Replay;
        public readonly float Frozen;
        public readonly bool IsFrozen;
        public ShotTime(float replay, float frozen = 0f, bool isFrozen = false) { Replay = replay; Frozen = frozen; IsFrozen = isFrozen; }
    }

    /// <summary>The camera a shot asks for at one replay time.</summary>
    public struct ShotPose
    {
        public Vector3 Position;
        public Vector3 LookAt;
        public float Fov;
        public float Roll;
        public float Speed;
    }

    /// <summary>Evaluates a shot against a recording's tracks. The same math drives play, check, preview and render.</summary>
    public sealed class ShotEvaluator
    {
        public const float DefaultFov = 65f;
        public readonly ShotFile Shot;
        private readonly ReplayTracks _tracks;
        private readonly Dictionary<(long, uint), float> _heights;
        private readonly List<(float Time, float Strength, float Duration)> _shakes = new();
        // Each camera key's place on the camera clock (see CameraClock), in key order.
        private readonly float[] _keyClock;
        private const float SameTime = 0.00001f;

        public ShotEvaluator(ShotFile shot, ReplayTracks tracks, Dictionary<(long, uint), float> heights, ReplayEventList events)
        {
            Shot = shot;
            _tracks = tracks;
            _heights = heights;
            Shot.keepInFrame = Shot.keepInFrame.Select(_tracks.Resolve).ToList();
            if (Shot.framing is FramingSpec named)
            {
                if (named.subject != null) named.subject = _tracks.Resolve(named.subject);
                if (named.partner != null) named.partner = _tracks.Resolve(named.partner);
            }
            if (Shot.rigs.Count > 0)
            {
                if (Shot.camera.Count > 0) throw new ArgumentException("A shot has rigs or camera keys, not both");
                Shot.freezes.Sort((a, b) => a.t.CompareTo(b.t));
                Shot.camera = RigKeys.Expand(this, Shot.rigs.Select(RigSpec.Parse).ToList());
            }
            Validate();
            Shot.camera.Sort((a, b) => a.t != b.t ? a.t.CompareTo(b.t) : (a.freeze ?? 0f).CompareTo(b.freeze ?? 0f));
            Shot.speed.Sort((a, b) => a.t.CompareTo(b.t));
            Shot.freezes.Sort((a, b) => a.t.CompareTo(b.t));
            _keyClock = Shot.camera.Select(key => CameraClock(key.t, key.freeze ?? 0f)).ToArray();
            foreach (ShakeKey key in shot.shake) _shakes.Add((key.t, key.strength, key.duration));
            foreach (ShakeRule rule in shot.shakeOnEvents)
                foreach (ReplayEvent tag in events.Events)
                {
                    if (!Matches(rule, tag)) continue;
                    if (rule.actor != null && rule.actor.Length > 0 && rule.actor != tag.Actor) continue;
                    if ((tag.Type == ReplayEventType.Hit || tag.Type == ReplayEventType.DamageTaken) && tag.Amount < rule.minTaken) continue;
                    _shakes.Add((tag.Time, rule.strength, rule.duration));
                }
        }

        private static bool Matches(ShakeRule rule, ReplayEvent tag) => rule.type.ToLowerInvariant() switch
        {
            "death" => tag.Type == ReplayEventType.Death,
            "hit" => tag.Type == ReplayEventType.Hit,
            "damage" => tag.Type == ReplayEventType.DamageTaken,
            "attack" => tag.Type == ReplayEventType.AttackStart,
            _ => false
        };

        private void Validate()
        {
            if (Shot.camera.Count == 0) throw new ArgumentException("A shot needs at least one camera key");
            if (Shot.end <= Shot.start) throw new ArgumentException($"Shot end ({Shot.end}) must be after start ({Shot.start})");
            foreach (CameraKey key in Shot.camera)
            {
                if (key.position == null) throw new ArgumentException($"Camera key at {key.t} has no position");
                if (key.lookAt == null) throw new ArgumentException($"Camera key at {key.t} has no lookAt");
                ValidatePoint(key.position, key.t); ValidatePoint(key.lookAt, key.t);
                Ease(key.ease);
            }
            foreach (string actor in Shot.keepInFrame) _tracks.Get(actor);
            foreach (PropSpec prop in Shot.props) ShotProps.Validate(prop, _tracks);
            if (Shot.lighting is LightingSpec lighting)
            {
                ShotLights.Validate(lighting);
                foreach (LightSpec light in lighting.lights)
                {
                    ValidatePoint(light.position!, Shot.start);
                    if (light.lookAt != null) ValidatePoint(light.lookAt, Shot.start);
                }
            }
            foreach (SpeedKey key in Shot.speed)
                if (key.speed < 0.05f || key.speed > ReplayPlayer.MaxSpeed) throw new ArgumentException($"Speed {key.speed} at {key.t} must be from 0.05 to {ReplayPlayer.MaxSpeed}");
            foreach (FreezeKey freeze in Shot.freezes)
            {
                if (freeze.t < Shot.start || freeze.t >= Shot.end) throw new ArgumentException($"Freeze at {freeze.t} must be inside the shot, from its start to before its end ({Shot.start}-{Shot.end})");
                if (freeze.seconds <= 0f || freeze.seconds > 60f) throw new ArgumentException($"Freeze at {freeze.t} must last from 0 to 60 seconds, not {freeze.seconds}");
                if (Shot.freezes.Count(other => Mathf.Abs(other.t - freeze.t) < 0.001f) > 1) throw new ArgumentException($"Two freezes at {freeze.t}; join them into one");
            }
            foreach (CameraKey key in Shot.camera)
            {
                if (key.freeze is not float frozen) continue;
                FreezeKey freeze = FreezeAt(key.t) ?? throw new ArgumentException($"Camera key at {key.t} has \"freeze\" but the shot has no freeze at {key.t}");
                if (frozen < 0f || frozen > freeze.seconds + SameTime) throw new ArgumentException($"Camera key at {key.t} has freeze {frozen}, outside the freeze's 0-{freeze.seconds} seconds");
            }
            if (Shot.framing is FramingSpec framing)
            {
                if (framing.subject != null) _tracks.Get(framing.subject);
                if (framing.partner != null) _tracks.Get(framing.partner);
                if (framing.subject == null && Shot.keepInFrame.Count == 0) throw new ArgumentException("framing needs a subject, or keepInFrame actors to take it from");
                Framing.ParseSize(framing.size);
                Framing.ParsePlace(framing.place, 16f / 9f);
                if (framing.minVisible is float visible && (visible < 0f || visible > 1f)) throw new ArgumentException($"framing.minVisible {visible} must be from 0 to 1");
                if (framing.maxForeground is float foreground && (foreground < 0f || foreground > 1f)) throw new ArgumentException($"framing.maxForeground {foreground} must be from 0 to 1");
                if (framing.moment is float moment && (moment < Shot.start || moment > Shot.end)) throw new ArgumentException($"framing.moment {moment} is outside the shot ({Shot.start}-{Shot.end})");
                if (framing.action != null && (framing.action.Length != 2 || framing.action[1] < framing.action[0] || framing.action[0] > Shot.end || framing.action[1] < Shot.start))
                    throw new ArgumentException("framing.action is [from, to] replay seconds inside the shot");
                if (framing.weights != null)
                    foreach (string name in framing.weights.Keys)
                        if (!Framing.DefaultWeights.ContainsKey(name)) throw new ArgumentException($"framing.weights has unknown term '{name}'; use {string.Join(", ", Framing.DefaultWeights.Keys)}");
            }
        }

        /// <summary>Checks a position or lookAt: its actors exist and a mix has two parts and a weight from 0 to 1.</summary>
        private void ValidatePoint(JToken token, float t)
        {
            if (Mix(token) is (JToken a, JToken b, float weight))
            {
                if (weight < 0f || weight > 1f) throw new ArgumentException($"Camera key at {t} has mix weight {weight}; use 0 to 1");
                ValidatePoint(a, t); ValidatePoint(b, t);
                return;
            }
            Actor(token);
            if (token is JObject look && look["between"] != null) _tracks.Get((string)look["between"]!);
        }

        /// <summary>The two parts and the weight of a {"mix": [a, b], "weight": w} point, or null for any other point.</summary>
        private static (JToken A, JToken B, float Weight)? Mix(JToken token)
        {
            if (token is not JObject obj || obj["mix"] == null) return null;
            if (obj["mix"] is not JArray parts || parts.Count != 2) throw new ArgumentException($"\"mix\" is a list of two points, not {obj["mix"]!.ToString(Formatting.None)}");
            if (obj["weight"] == null) throw new ArgumentException("A \"mix\" point needs \"weight\" (0 to 1)");
            return (parts[0], parts[1], (float)obj["weight"]!);
        }

        private ActorTrack? Actor(JToken token) =>
            token is JObject obj && obj["actor"] != null ? _tracks.Get((string)obj["actor"]!) : null;

        internal static Vector3 Vector(JToken? token, Vector3 fallback)
        {
            if (token is not JArray array) return fallback;
            if (array.Count != 3) throw new ArgumentException($"A point is [x, y, z], not {token.ToString(Formatting.None)}");
            return new Vector3((float)array[0], (float)array[1], (float)array[2]);
        }

        internal static CreativeZoneCameraController.MoveEase Ease(string? ease) =>
            CreativeZoneCameraController.ParseEase(string.IsNullOrEmpty(ease) ? "ease" : ease!);

        /// <summary>Where an actor is at a replay time, holding its first or last sample outside its lifetime.</summary>
        private (Vector3 Position, Quaternion Rotation) ActorPose(ActorTrack track, float time)
        {
            track.Sample(Mathf.Clamp(time, track.Start, track.End), out Vector3 position, out Quaternion rotation);
            return (position, rotation);
        }

        internal float Height(ActorTrack track) => _heights.TryGetValue((track.User, track.Id), out float height) && height > 0f ? height : 1.8f;

        internal Vector3 Position(JToken token, float time)
        {
            if (token is JArray) return Vector(token, Vector3.zero);
            if (Mix(token) is (JToken a, JToken b, float weight)) return Vector3.Lerp(Position(a, time), Position(b, time), weight);
            ActorTrack track = Actor(token) ?? throw new ArgumentException("A position object needs \"actor\"");
            (Vector3 position, Quaternion rotation) = ActorPose(track, time);
            Vector3 offset = Vector(token["offset"], Vector3.zero);
            bool local = string.Equals((string?)token["frame"], "actor", StringComparison.OrdinalIgnoreCase);
            if (local)
            {
                Quaternion yaw = Quaternion.Euler(0f, rotation.eulerAngles.y, 0f);
                offset = yaw * offset;
            }
            return position + offset;
        }

        internal Vector3 Look(JToken token, float time)
        {
            if (token is JArray) return Vector(token, Vector3.zero);
            if (Mix(token) is (JToken a, JToken b, float weight)) return Vector3.Lerp(Look(a, time), Look(b, time), weight);
            ActorTrack track = Actor(token) ?? throw new ArgumentException("A lookAt object needs \"actor\"");
            (Vector3 position, Quaternion rotation) = ActorPose(track, time);
            float fraction = token["height"] != null ? (float)token["height"]! : 0.6f;
            Vector3 offset = Vector(token["offset"], Vector3.zero);
            if (string.Equals((string?)token["frame"], "actor", StringComparison.OrdinalIgnoreCase)) offset = Quaternion.Euler(0f, rotation.eulerAngles.y, 0f) * offset;
            Vector3 target = position + Vector3.up * Height(track) * fraction;
            if (token["between"] != null)
            {
                // The midpoint of the two actors; an actor that died holds its last recorded place.
                ActorTrack other = _tracks.Get((string)token["between"]!);
                (Vector3 otherPosition, _) = ActorPose(other, time);
                target = (target + otherPosition + Vector3.up * Height(other) * fraction) * 0.5f;
            }
            return target + offset;
        }

        public float SpeedAt(float time)
        {
            List<SpeedKey> keys = Shot.speed;
            if (keys.Count == 0) return 1f;
            if (time <= keys[0].t) return keys[0].speed;
            if (time >= keys[keys.Count - 1].t) return keys[keys.Count - 1].speed;
            for (int index = 0; index < keys.Count - 1; index++)
                if (time < keys[index + 1].t)
                {
                    float span = keys[index + 1].t - keys[index].t;
                    float u = span > 0.0001f ? Mathf.SmoothStep(0f, 1f, (time - keys[index].t) / span) : 1f;
                    return Mathf.Lerp(keys[index].speed, keys[index + 1].speed, u);
                }
            return keys[keys.Count - 1].speed;
        }

        /// <summary>Output seconds the shot lasts: each replay second plays for 1 / speed seconds, and each freeze for its seconds.</summary>
        public float OutputDuration(float step = 0.001f)
        {
            float total = 0f;
            for (float time = Shot.start; time < Shot.end; time += step) total += Mathf.Min(step, Shot.end - time) / SpeedAt(time);
            return total + FrozenBefore(Shot.end);
        }

        /// <summary>The output time at which a replay time plays (the first frame of a freeze at that time).</summary>
        public float OutputTime(float replayTime, float step = 0.001f)
        {
            float total = 0f;
            for (float time = Shot.start; time < replayTime; time += step) total += Mathf.Min(step, replayTime - time) / SpeedAt(time);
            return total + FrozenBefore(replayTime);
        }

        /// <summary>The freeze at a replay time, if there is one.</summary>
        public FreezeKey? FreezeAt(float time)
        {
            foreach (FreezeKey freeze in Shot.freezes) if (Mathf.Abs(freeze.t - time) < SameTime) return freeze;
            return null;
        }

        /// <summary>Output seconds spent in freezes before a replay time.</summary>
        public float FrozenBefore(float time)
        {
            float total = 0f;
            foreach (FreezeKey freeze in Shot.freezes) if (freeze.t < time - SameTime) total += freeze.seconds;
            return total;
        }

        /// <summary>
        /// Where a moment sits on the camera clock: replay time plus every second frozen before it. Camera keys are placed on
        /// this clock, so the camera moves through a freeze on output time and through the rest of the shot on replay time.
        /// </summary>
        public float CameraClock(float replay, float frozen) => replay + FrozenBefore(replay) + frozen;

        /// <summary>The replay time, and the seconds into a freeze there, of a moment on the camera clock.</summary>
        public (float Replay, float Frozen) FromClock(float clock)
        {
            float frozenBefore = 0f;
            foreach (FreezeKey freeze in Shot.freezes)
            {
                float freezeClock = freeze.t + frozenBefore;
                if (clock < freezeClock - SameTime) break;
                if (clock <= freezeClock + freeze.seconds + SameTime) return (freeze.t, Mathf.Clamp(clock - freezeClock, 0f, freeze.seconds));
                frozenBefore += freeze.seconds;
            }
            return (clock - frozenBefore, 0f);
        }

        internal ReplayTracks Tracks => _tracks;

        /// <summary>The shot's first output frame.</summary>
        public ShotTime First() => new(Shot.start, 0f, FreezeAt(Shot.start) != null);

        /// <summary>
        /// The next output frame, <paramref name="step"/> output seconds later: on through a freeze's seconds while it lasts,
        /// otherwise replay time moves by step times the speed and stops on the next freeze's time so the freeze starts exactly
        /// there.
        /// </summary>
        public ShotTime Next(ShotTime at, float step)
        {
            if (at.IsFrozen && FreezeAt(at.Replay) is FreezeKey freeze && at.Frozen + step <= freeze.seconds - 0.5f * step)
                return new ShotTime(at.Replay, at.Frozen + step, true);
            float next = at.Replay + step * SpeedAt(at.Replay);
            foreach (FreezeKey upcoming in Shot.freezes)
                if (upcoming.t > at.Replay + SameTime && upcoming.t <= next + SameTime) return new ShotTime(upcoming.t, 0f, true);
            return new ShotTime(next);
        }

        /// <summary>The camera at a replay time, at the start of any freeze there.</summary>
        public ShotPose Evaluate(float time) => Evaluate(new ShotTime(time));

        public ShotPose Evaluate(ShotTime at)
        {
            float time = at.Replay;
            float clock = CameraClock(at.Replay, at.Frozen);
            List<CameraKey> keys = Shot.camera;
            int segment = 0;
            while (segment < keys.Count - 1 && clock >= _keyClock[segment + 1]) segment++;
            float u = 0f;
            if (segment < keys.Count - 1 && clock > _keyClock[segment])
            {
                float span = _keyClock[segment + 1] - _keyClock[segment];
                u = span > 0.0001f ? Mathf.Clamp01((clock - _keyClock[segment]) / span) : 1f;
                u = CreativeZoneCameraController.ApplyEasePublic(u, Ease(keys[segment].ease));
            }
            CameraKey Key(int index) => keys[Mathf.Clamp(index, 0, keys.Count - 1)];
            Vector3 position, look;
            if (keys.Count == 1 || segment >= keys.Count - 1)
            {
                position = Position(Key(segment).position!, time);
                look = Look(Key(segment).lookAt!, time);
            }
            else
            {
                position = CatmullRom(Position(Key(segment - 1).position!, time), Position(Key(segment).position!, time),
                    Position(Key(segment + 1).position!, time), Position(Key(segment + 2).position!, time), u);
                look = CatmullRom(Look(Key(segment - 1).lookAt!, time), Look(Key(segment).lookAt!, time),
                    Look(Key(segment + 1).lookAt!, time), Look(Key(segment + 2).lookAt!, time), u);
            }
            return new ShotPose
            {
                Position = position,
                LookAt = look,
                Fov = Interpolate(keys, segment, u, key => key.fov, DefaultFov),
                Roll = Interpolate(keys, segment, u, key => key.roll, 0f),
                Speed = at.IsFrozen ? 0f : SpeedAt(time)
            };
        }

        /// <summary>A key without the value takes it from the nearest earlier key that has it.</summary>
        private static float Interpolate(List<CameraKey> keys, int segment, float u, Func<CameraKey, float?> value, float fallback)
        {
            float At(int index)
            {
                for (int i = Mathf.Min(index, keys.Count - 1); i >= 0; i--) if (value(keys[i]).HasValue) return value(keys[i])!.Value;
                for (int i = 0; i < keys.Count; i++) if (value(keys[i]).HasValue) return value(keys[i])!.Value;
                return fallback;
            }
            return segment >= keys.Count - 1 ? At(segment) : Mathf.Lerp(At(segment), At(segment + 1), u);
        }

        private static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
        {
            float t2 = t * t, t3 = t2 * t;
            return 0.5f * (2f * p1 + (-p0 + p2) * t + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 + (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
        }

        /// <summary>Rotation offset in degrees (yaw, pitch, roll) from every shake active at the replay time. Same result every run.</summary>
        public Vector3 Shake(float time)
        {
            Vector3 total = Vector3.zero;
            foreach ((float start, float strength, float duration) in _shakes)
            {
                float age = time - start;
                if (age < 0f || age > duration || duration <= 0f) continue;
                float fade = 1f - age / duration;
                float amplitude = strength * fade * fade;
                float phase = age * 28f + start * 13.7f;
                total += new Vector3(Noise(phase, 1.3f), Noise(phase, 7.9f), Noise(phase, 4.1f) * 0.5f) * amplitude;
            }
            return total;
        }

        private static float Noise(float x, float seed) => Mathf.PerlinNoise(x, seed) * 2f - 1f;

        /// <summary>The camera rotation for a pose, with roll and shake.</summary>
        public static Quaternion Rotation(Vector3 position, Vector3 look, float roll, Vector3 shake)
        {
            Vector3 direction = look - position;
            if (direction.sqrMagnitude < 0.0001f) direction = Vector3.forward;
            return Quaternion.LookRotation(direction) * Quaternion.Euler(shake.y, shake.x, roll + shake.z);
        }

        internal static string F(float value) => value.ToString("F2", CultureInfo.InvariantCulture);
        internal static string F(Vector3 value) => $"{F(value.x)},{F(value.y)},{F(value.z)}";
    }

    /// <summary>Turns a shot's rigs into camera keys on the shot's camera clock, a key every <see cref="Step"/> seconds.</summary>
    internal static class RigKeys
    {
        internal const float Step = 0.2f;
        /// <summary>A camera jump larger than this between two rigs is refused unless the later rig says cut.</summary>
        internal const float MaxJoin = 0.5f;

        internal static List<CameraKey> Expand(ShotEvaluator evaluator, List<RigSpec> rigs)
        {
            ShotFile shot = evaluator.Shot;
            rigs = rigs.OrderBy(r => r.At).ToList();
            float shotEnd = evaluator.CameraClock(shot.end, 0f);
            List<CameraKey> keys = new();
            RigRun? previous = null;
            for (int index = 0; index < rigs.Count; index++)
            {
                RigSpec rig = rigs[index];
                RigSpec? next = index + 1 < rigs.Count ? rigs[index + 1] : null;
                float end = rig.Seconds is float seconds ? rig.At + seconds : next != null ? next.At : shotEnd;
                if (end <= rig.At) throw new ArgumentException($"Rig {rig.Kind} at {rig.At} ends at {end}, before it starts");
                // A rig may run on through the next rig's blend, so the camera keeps moving while the next rig takes over.
                if (next != null && end > next.At + next.Blend + 0.001f)
                    throw new ArgumentException(next.Blend > 0f
                        ? $"Rig {rig.Kind} at {rig.At} runs to {end}, past the end of the next rig's blend at {next.At + next.Blend}"
                        : $"Rig {rig.Kind} at {rig.At} runs to {end}, past the next rig at {next.At}");
                if (rig.Blend > 0f && previous == null) throw new ArgumentException($"Rig {rig.Kind} at {rig.At} blends, but no rig comes before it");
                if (rig.Blend > end - rig.At + 0.001f) throw new ArgumentException($"Rig {rig.Kind} at {rig.At} blends for {rig.Blend} s but runs only {end - rig.At} s");
                RigRun run = new(evaluator, rig, end);
                if (previous != null && rig.Blend <= 0f && !rig.Cut)
                {
                    float jump = Vector3.Distance(previous.Sample(previous.End).Position, run.Sample(rig.At).Position);
                    if (jump > MaxJoin) throw new ArgumentException($"The camera jumps {jump:F2} m where rig {rig.Kind} starts at {rig.At}; start it where the last rig ended, set blend=<seconds> or set cut=true");
                }
                // The next rig's first key replaces this rig's last one, so two keys never share a clock time.
                float keyEnd = next != null ? Mathf.Min(end, next.At) : end;
                bool handover = next != null && Mathf.Abs(next.At - keyEnd) < 0.001f;
                int count = Mathf.Max(1, Mathf.CeilToInt((keyEnd - rig.At) / Step - 0.001f));
                for (int i = 0; i <= count; i++)
                {
                    if (i == count && handover) continue;
                    float clock = i == count ? keyEnd : rig.At + i * Step;
                    (float time, float frozen) = evaluator.FromClock(clock);
                    (Vector3 Position, Vector3 Look) pose = run.Sample(clock);
                    if (previous != null && clock < rig.At + rig.Blend)
                    {
                        float w = (clock - rig.At) / rig.Blend;
                        pose = RigSpec.Mix(previous.Sample(clock), pose, w);
                        float? fov = previous.Rig.Fov is float a && rig.Fov is float b ? Mathf.Lerp(a, b, w) : rig.Fov ?? previous.Rig.Fov;
                        keys.Add(WorldKey(time, frozen, evaluator, pose, fov));
                    }
                    else keys.Add(Key(rig, time, frozen, evaluator, pose.Position, run.SubjectAt(time), pose.Look));
                }
                previous = run;
            }
            return keys;
        }

        /// <summary>
        /// One rig over its run: the camera at any clock time from its start to its end, held at the end after that. Clock times
        /// must not go back, because a trail rig keeps state from step to step.
        /// </summary>
        private sealed class RigRun
        {
            private readonly ShotEvaluator _evaluator;
            private readonly Vector3 _startPosition;
            private readonly float _startYaw, _height;
            private readonly TrailFollower? _trail;
            private float _trailClock;
            private (Vector3 Position, Vector3 Look) _last;
            public readonly RigSpec Rig;
            public readonly float End;

            public RigRun(ShotEvaluator evaluator, RigSpec rig, float end)
            {
                _evaluator = evaluator;
                Rig = rig;
                End = end;
                (float startTime, _) = evaluator.FromClock(rig.At);
                (_startPosition, _startYaw, _height) = Subject(evaluator, rig, startTime);
                _trail = rig.Kind == "trail" ? new TrailFollower(rig) : null;
                _trailClock = rig.At;
            }

            public Vector3 SubjectAt(float time) => Subject(_evaluator, Rig, time).Position;

            public (Vector3 Position, Vector3 Look) Sample(float clock)
            {
                clock = Mathf.Min(clock, End);
                if (_trail != null)
                {
                    if (clock < _trailClock - 1e-4f) return _last;
                    return _last = StepTrail(_evaluator, Rig, _trail, ref _trailClock, clock, _height);
                }
                (float time, _) = _evaluator.FromClock(clock);
                (Vector3 subject, float yawNow, _) = Subject(_evaluator, Rig, time);
                return _last = Rig.Pose((clock - Rig.At) / (End - Rig.At), subject, _height, _startPosition, _startYaw, yawNow);
            }
        }

        /// <summary>Steps a trail rig in <see cref="TrailStep"/> second steps up to <paramref name="clock"/>, so its swing and its
        /// wall pull-in come out the same whatever the key spacing.</summary>
        private static (Vector3 Position, Vector3 Look) StepTrail(ShotEvaluator evaluator, RigSpec rig, TrailFollower trail, ref float trailClock, float clock, float height)
        {
            (Vector3 Position, Vector3 Look) pose = default;
            bool first = trailClock <= rig.At + 1e-4f && clock <= rig.At + 1e-4f;
            do
            {
                float next = first ? clock : Mathf.Min(trailClock + TrailStep, clock);
                (float time, _) = evaluator.FromClock(next);
                (Vector3 feet, float yaw, _) = Subject(evaluator, rig, time);
                pose = trail.Step(next - trailClock, feet, yaw, height);
                trailClock = next;
                first = false;
            } while (trailClock < clock - 1e-4f);
            return pose;
        }

        internal const float TrailStep = 0.05f;

        /// <summary>A key whose position moves with the subject, so the camera keeps the rig's spacing between keys too.</summary>
        private static CameraKey Key(RigSpec rig, float time, float frozen, ShotEvaluator evaluator, Vector3 position, Vector3 subject, Vector3 look)
        {
            // A trail camera stays where it is while the subject turns, so its keys are world points.
            bool actor = rig.TargetPoint == null && rig.Kind != "static" && rig.Kind != "trail" && !(rig.Kind == "fpv" && rig.WorldFrame);
            JToken Point(Vector3 v) => new JArray(v.x, v.y, v.z);
            CameraKey key = new()
            {
                t = time,
                freeze = evaluator.FreezeAt(time) != null ? frozen : null,
                position = actor ? new JObject { ["actor"] = rig.Target, ["offset"] = Point(position - subject) } : Point(position),
                lookAt = rig.TargetPoint is Vector3 || rig.LookAlongPath || rig.Kind == "trail" || rig.Weave > 0f
                    ? Point(look)
                    : new JObject { ["actor"] = rig.Target, ["height"] = rig.LookHeight },
                fov = rig.Fov,
                // An explicit 0: a key with no roll takes the roll of the key before it, so a hand-keyed roll would carry into the rig.
                roll = 0f,
                ease = "linear"
            };
            return key;
        }

        /// <summary>A key during a blend: both rigs move, so the key holds the mixed camera as world points.</summary>
        private static CameraKey WorldKey(float time, float frozen, ShotEvaluator evaluator, (Vector3 Position, Vector3 Look) pose, float? fov) => new()
        {
            t = time,
            freeze = evaluator.FreezeAt(time) != null ? frozen : null,
            position = new JArray(pose.Position.x, pose.Position.y, pose.Position.z),
            lookAt = new JArray(pose.Look.x, pose.Look.y, pose.Look.z),
            fov = fov,
            roll = 0f,
            ease = "linear"
        };

        private static (Vector3 Position, float Yaw, float Height) Subject(ShotEvaluator evaluator, RigSpec rig, float time)
        {
            if (rig.TargetPoint is Vector3 point) return (point, 0f, 0f);
            ActorTrack track = evaluator.Tracks.Get(rig.Target);
            track.Sample(Mathf.Clamp(time, track.Start, track.End), out Vector3 position, out Quaternion rotation);
            return (position, rotation.eulerAngles.y, evaluator.Height(track));
        }
    }
}
