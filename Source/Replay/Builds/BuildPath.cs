using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace cameraTools.Replay.Builds
{
    /// <summary>One key of a build's path. Set <see cref="position"/> or <see cref="offset"/>, and <see cref="t"/> or a speed.</summary>
    public sealed class PathKey
    {
        /// <summary>Replay seconds. Without it the time comes from the distance and the speeds.</summary>
        public float? t;
        /// <summary>[x, y, z] world point the build's pivot passes.</summary>
        public float[]? position;
        /// <summary>[x, y, z] metres from the pivot's recorded place.</summary>
        public float[]? offset;
        /// <summary>Metres per second at the key. A key with no t and no speed keeps the speed of the key before it.</summary>
        public float? speed;
        /// <summary>World direction of the nose in degrees at the key. Without it the nose follows the path.</summary>
        public float? yaw;
        /// <summary>Degrees nose up, added to the pitch from the climb.</summary>
        public float pitch;
        /// <summary>Degrees right side down, added to the bank from the turn.</summary>
        public float roll;
        /// <summary>Share of the bob at the key, 0 to 1. Use 0 where the build stands on the ground.</summary>
        public float bob = 1f;
    }

    public sealed class BobSpec
    {
        /// <summary>Metres up and down.</summary>
        public float height = 0.15f;
        /// <summary>Degrees of roll to each side.</summary>
        public float roll = 1f;
        /// <summary>Degrees of pitch to each side.</summary>
        public float pitch = 0.5f;
        /// <summary>Length of one slow wave.</summary>
        public float seconds = 5f;
    }

    /// <summary>How the build flies: the motion fields of a move file.</summary>
    public class PathSpec
    {
        public List<PathKey> path = new();
        /// <summary>World direction in degrees that the build's nose points in at its recorded place.</summary>
        public float nose;
        /// <summary>"path": the nose follows the path. "fixed": the nose keeps its recorded direction.</summary>
        public string face = "path";
        /// <summary>Share of the real bank angle for the speed and the turn, 0 to 1.</summary>
        public float bank = 0.6f;
        public float maxBank = 25f;
        /// <summary>Share of the path's slope the nose follows, 0 to 1.</summary>
        public float climb = 0.4f;
        /// <summary>Seconds over which direction and bank changes are spread.</summary>
        public float smooth = 1f;
        public BobSpec bob = new();
    }

    /// <summary>
    /// The pose of a moving build at every replay time, worked out before the move starts from the move file alone, so every
    /// render of one file shows the same poses. Uses no engine calls, so it also runs outside the game.
    /// </summary>
    internal sealed class BuildPath
    {
        internal const float Rate = 120f;
        private const int Steps = 64;
        private const float Same = 0.001f;

        internal readonly List<float> Times = new();
        internal readonly List<Vector3> Positions = new();
        internal readonly List<Quaternion> Rotations = new();
        /// <summary>Replay time of each key, given or worked out from the speeds.</summary>
        internal readonly float[] KeyTimes;
        internal float Length { get; private set; }
        internal float MaxSpeed { get; private set; }
        internal float MaxBank { get; private set; }

        private readonly PathSpec _spec;
        private readonly Vector3[] _points;
        private readonly Vector3[] _out, _in;
        // Distance along the path at each of the Steps + 1 points of each segment.
        private readonly float[][] _arc;
        private readonly float[] _distances, _speeds;

        internal BuildPath(PathSpec spec, Vector3 rest, float duration)
        {
            _spec = spec;
            Validate();
            int count = spec.path.Count;
            _points = spec.path.Select(key => key.position != null ? Vector(key.position) : rest + Vector(key.offset!)).ToArray();
            _out = new Vector3[count];
            _in = new Vector3[count];
            for (int index = 0; index < count; index++) Tangents(index);
            _arc = new float[Math.Max(0, count - 1)][];
            _distances = new float[count];
            for (int segment = 0; segment < count - 1; segment++) Measure(segment);
            Length = _distances[count - 1];
            KeyTimes = new float[count];
            _speeds = new float[count];
            Schedule();
            if (KeyTimes[0] < 0f || KeyTimes[count - 1] > duration + 0.01f)
                throw new ArgumentException($"The path runs from {KeyTimes[0]:F2} to {KeyTimes[count - 1]:F2} s, outside the replay (0 to {duration:F2} s)");
            Sample(duration);
        }

        private void Validate()
        {
            if (_spec.path.Count == 0) throw new ArgumentException("A move needs \"path\" with at least one key");
            if (_spec.path[0].t == null) throw new ArgumentException("The first path key needs \"t\"");
            if (_spec.face != "path" && _spec.face != "fixed") throw new ArgumentException($"face is \"path\" or \"fixed\", not \"{_spec.face}\"");
            Range(_spec.bank, 0f, 1f, "bank"); Range(_spec.climb, 0f, 1f, "climb"); Range(_spec.maxBank, 0f, 80f, "maxBank");
            Range(_spec.smooth, 0f, 10f, "smooth"); Range(_spec.bob.seconds, 0.5f, 60f, "bob.seconds");
            for (int index = 0; index < _spec.path.Count; index++)
            {
                PathKey key = _spec.path[index];
                if ((key.position == null) == (key.offset == null)) throw new ArgumentException($"Path key {index} needs \"position\" or \"offset\", not both");
                if ((key.position ?? key.offset)!.Length != 3) throw new ArgumentException($"Path key {index}: a point is [x, y, z]");
                if (key.speed is float speed) Range(speed, 0f, 200f, $"speed of path key {index}");
                Range(key.bob, 0f, 1f, $"bob of path key {index}");
            }
        }

        private static void Range(float value, float low, float high, string name)
        {
            if (!(value >= low && value <= high)) throw new ArgumentException($"{name} must be from {low} to {high}, not {value}");
        }

        private static Vector3 Vector(float[] value) => new(value[0], value[1], value[2]);

        // ---------------------------------------------------------------- shape

        /// <summary>
        /// The path's direction at a key, from the points on both sides and their distances. At the first and last key, and
        /// beside a hold (two keys at one place), it comes from the one side that moves.
        /// </summary>
        private void Tangents(int index)
        {
            Vector3 before = index > 0 ? _points[index] - _points[index - 1] : Vector3.zero;
            Vector3 after = index < _points.Length - 1 ? _points[index + 1] - _points[index] : Vector3.zero;
            float a = before.magnitude, b = after.magnitude;
            if (a > Same && b > Same)
                _in[index] = _out[index] = (after / b * a + before / a * b) / (a + b);
            else
            {
                _in[index] = a > Same ? before / a : Vector3.zero;
                _out[index] = b > Same ? after / b : Vector3.zero;
            }
        }

        private Vector3 Point(int segment, float u)
        {
            Vector3 p0 = _points[segment], p1 = _points[segment + 1];
            float d = (p1 - p0).magnitude, u2 = u * u, u3 = u2 * u;
            return p0 * (2f * u3 - 3f * u2 + 1f) + _out[segment] * (d * (u3 - 2f * u2 + u)) + p1 * (3f * u2 - 2f * u3) + _in[segment + 1] * (d * (u3 - u2));
        }

        private Vector3 Direction(int segment, float u)
        {
            Vector3 p0 = _points[segment], p1 = _points[segment + 1];
            float d = (p1 - p0).magnitude, u2 = u * u;
            Vector3 slope = (p1 - p0) * (6f * u - 6f * u2) + _out[segment] * (d * (3f * u2 - 4f * u + 1f)) + _in[segment + 1] * (d * (3f * u2 - 2f * u));
            return slope.magnitude > 1e-5f ? slope / slope.magnitude : Vector3.zero;
        }

        /// <summary>
        /// A segment that goes mostly up or down, or nowhere. Its curve bows a little to the sides, and a nose that followed
        /// the bow would turn the build around during a takeoff.
        /// </summary>
        private bool Climbs(int segment)
        {
            Vector3 way = _points[segment + 1] - _points[segment];
            return Math.Sqrt(way.x * way.x + way.z * way.z) <= 0.25 * way.magnitude;
        }

        private void Measure(int segment)
        {
            float[] arc = new float[Steps + 1];
            arc[0] = _distances[segment];
            Vector3 last = _points[segment];
            for (int step = 1; step <= Steps; step++)
            {
                Vector3 next = Point(segment, step / (float)Steps);
                arc[step] = arc[step - 1] + (next - last).magnitude;
                last = next;
            }
            _arc[segment] = arc;
            _distances[segment + 1] = arc[Steps];
        }

        // ---------------------------------------------------------------- time

        /// <summary>Works out the time and the speed at every key. The distance over time never goes back.</summary>
        private void Schedule()
        {
            List<PathKey> keys = _spec.path;
            int count = keys.Count;
            float?[] speeds = keys.Select(key => key.speed).ToArray();
            KeyTimes[0] = keys[0].t!.Value;
            for (int index = 1; index < count; index++)
            {
                if (keys[index].t is float time) KeyTimes[index] = time;
                else
                {
                    float from = speeds[index - 1] ?? throw new ArgumentException($"Path key {index} has no \"t\", so key {index - 1} needs \"speed\"");
                    float to = speeds[index] ??= from;
                    float distance = _distances[index] - _distances[index - 1];
                    if (from + to <= 0f || distance <= Same) throw new ArgumentException($"Path key {index} needs \"t\": the build does not move to it");
                    KeyTimes[index] = KeyTimes[index - 1] + 2f * distance / (from + to);
                }
                if (KeyTimes[index] <= KeyTimes[index - 1]) throw new ArgumentException($"Path key {index} at {KeyTimes[index]:F2} s is not after key {index - 1} at {KeyTimes[index - 1]:F2} s");
            }
            float Average(int segment) => (_distances[segment + 1] - _distances[segment]) / (KeyTimes[segment + 1] - KeyTimes[segment]);
            for (int index = 0; index < count; index++)
            {
                float? before = index > 0 ? Average(index - 1) : null, after = index < count - 1 ? Average(index) : null;
                if (speeds[index] is float given)
                {
                    float limit = 3f * Math.Min(before ?? float.MaxValue, after ?? float.MaxValue);
                    if (count > 1 && given > limit + Same)
                        throw new ArgumentException($"Path key {index}: speed {given:F1} m/s does not fit its times; the build moves {limit / 3f:F1} m/s on average beside it");
                    _speeds[index] = given;
                }
                else if (before is float a && after is float b) _speeds[index] = a <= 0f || b <= 0f ? 0f : 2f * a * b / (a + b);
                else _speeds[index] = before ?? after ?? 0f;
            }
        }

        private (int Segment, float U, float Speed) At(float time)
        {
            int last = KeyTimes.Length - 1;
            if (last == 0 || time <= KeyTimes[0]) return (0, 0f, 0f);
            if (time >= KeyTimes[last]) return (last - 1, 1f, 0f);
            int segment = 0;
            while (time >= KeyTimes[segment + 1]) segment++;
            float span = KeyTimes[segment + 1] - KeyTimes[segment], x = (time - KeyTimes[segment]) / span, x2 = x * x, x3 = x2 * x;
            float s0 = _distances[segment], s1 = _distances[segment + 1], v0 = _speeds[segment] * span, v1 = _speeds[segment + 1] * span;
            float distance = s0 * (2f * x3 - 3f * x2 + 1f) + v0 * (x3 - 2f * x2 + x) + s1 * (3f * x2 - 2f * x3) + v1 * (x3 - x2);
            float speed = ((s0 - s1) * (6f * x2 - 6f * x) + v0 * (3f * x2 - 4f * x + 1f) + v1 * (3f * x2 - 2f * x)) / span;
            float[] arc = _arc[segment];
            int low = 0, high = Steps;
            while (low < high - 1)
            {
                int middle = (low + high) / 2;
                if (arc[middle] <= distance) low = middle; else high = middle;
            }
            float step = arc[high] - arc[low];
            float part = step > 1e-6f ? Clamp((distance - arc[low]) / step, 0f, 1f) : 0f;
            return (segment, (low + part) / Steps, Math.Max(0f, speed));
        }

        /// <summary>A key value at a time, blended smoothly between keys and held outside them.</summary>
        private float Blend(float time, float[] values)
        {
            int last = KeyTimes.Length - 1;
            if (time <= KeyTimes[0]) return values[0];
            if (time >= KeyTimes[last]) return values[last];
            int segment = 0;
            while (time >= KeyTimes[segment + 1]) segment++;
            float x = (time - KeyTimes[segment]) / (KeyTimes[segment + 1] - KeyTimes[segment]);
            return values[segment] + (values[segment + 1] - values[segment]) * x * x * (3f - 2f * x);
        }

        // ---------------------------------------------------------------- poses

        private void Sample(float duration)
        {
            int count = Math.Max(2, (int)Math.Ceiling(duration * Rate) + 1);
            float[] headings = new float[count], pitches = new float[count], speeds = new float[count];
            float heading = _spec.nose;
            bool[] climbs = new bool[Math.Max(1, _points.Length - 1)];
            for (int segment = 0; segment < _points.Length - 1; segment++) climbs[segment] = Climbs(segment);
            for (int index = 0; index < count; index++)
            {
                float time = Math.Min(index / Rate, duration);
                (int segment, float u, float speed) = At(time);
                Times.Add(time);
                Vector3 direction = Vector3.zero;
                if (_points.Length > 1) { Positions.Add(Point(segment, u)); direction = Direction(segment, u); }
                else Positions.Add(_points[0]);
                speeds[index] = speed;
                MaxSpeed = Math.Max(MaxSpeed, speed);
                float level = (float)Math.Sqrt(direction.x * direction.x + direction.z * direction.z);
                // A climb or a hold has no direction over the ground: keep the last one, at the start the recorded one.
                if (_spec.face == "path" && level > 0.05f && !climbs[segment])
                    heading += Delta(heading, (float)(Math.Atan2(direction.x, direction.z) * 180.0 / Math.PI));
                headings[index] = heading;
                pitches[index] = _spec.climb * level * (float)(Math.Asin(Clamp(direction.y, -1f, 1f)) * 180.0 / Math.PI);
            }
            headings = Smooth(headings);
            pitches = Smooth(pitches);
            float[] banks = new float[count];
            for (int index = 1; index < count - 1; index++)
            {
                double turn = (headings[index + 1] - headings[index - 1]) * Math.PI / 180.0 * Rate / 2.0;
                banks[index] = Clamp(_spec.bank * (float)(Math.Atan(speeds[index] * turn / 9.81) * 180.0 / Math.PI), -_spec.maxBank, _spec.maxBank);
            }
            banks = Smooth(banks);

            // A key's yaw is a turn away from the path's own heading; each turn takes the short way from the one before it.
            float[] turns = new float[KeyTimes.Length];
            for (int index = 0; index < turns.Length; index++)
            {
                float own = headings[Math.Max(0, Math.Min(count - 1, (int)Math.Round(KeyTimes[index] * Rate)))];
                float turn = _spec.path[index].yaw is float yaw ? Delta(own, yaw) : 0f;
                turns[index] = index == 0 ? turn : turns[index - 1] + Delta(turns[index - 1], turn);
            }
            float[] extraPitch = _spec.path.Select(key => key.pitch).ToArray(), extraRoll = _spec.path.Select(key => key.roll).ToArray();
            float[] bobs = _spec.path.Select(key => key.bob).ToArray();
            BobSpec bob = _spec.bob;
            for (int index = 0; index < count; index++)
            {
                float time = Times[index], amount = Blend(time, bobs);
                Positions[index] += Vector3.up * (amount * bob.height * Wave(time, bob.seconds, 0f));
                MaxBank = Math.Max(MaxBank, Math.Abs(banks[index]));
                float pitch = pitches[index] + Blend(time, extraPitch) + amount * bob.pitch * Wave(time, bob.seconds * 1.13f, 2.1f);
                float roll = banks[index] + Blend(time, extraRoll) + amount * bob.roll * Wave(time, bob.seconds * 1.27f, 0.7f);
                Rotations.Add(Turn(headings[index] + Blend(time, turns), pitch, roll));
            }
        }

        /// <summary>Two sine waves whose lengths do not match, so the motion does not visibly repeat. From -1 to 1.</summary>
        private static float Wave(float time, float seconds, float phase) =>
            (float)(0.7 * Math.Sin(2.0 * Math.PI * time / seconds + phase) + 0.3 * Math.Sin(2.0 * Math.PI * time / (seconds * 0.618) + 1.3 + phase));

        /// <summary>Two passes of a moving average centred on each sample, so nothing lags behind the path.</summary>
        private float[] Smooth(float[] values)
        {
            int half = (int)(_spec.smooth * Rate / 4f);
            for (int pass = 0; pass < 2 && half > 0; pass++)
            {
                double[] sums = new double[values.Length + 1];
                for (int index = 0; index < values.Length; index++) sums[index + 1] = sums[index] + values[index];
                float[] result = new float[values.Length];
                for (int index = 0; index < values.Length; index++)
                {
                    // The same reach on both sides near the ends, so a steady turn stays steady there.
                    int reach = Math.Min(half, Math.Min(index, values.Length - 1 - index));
                    result[index] = (float)((sums[index + reach + 1] - sums[index - reach]) / (2 * reach + 1));
                }
                values = result;
            }
            return values;
        }

        /// <summary>Heading, then nose up, then right side down, in degrees.</summary>
        internal static Quaternion Turn(float yaw, float noseUp, float rightDown)
        {
            static Quaternion Axis(float x, float y, float z, float degrees)
            {
                double half = degrees * Math.PI / 360.0;
                float sin = (float)Math.Sin(half);
                return new Quaternion(x * sin, y * sin, z * sin, (float)Math.Cos(half));
            }
            return Axis(0f, 1f, 0f, yaw) * Axis(1f, 0f, 0f, -noseUp) * Axis(0f, 0f, 1f, -rightDown);
        }

        /// <summary>The short way from one angle to another, -180 to 180.</summary>
        private static float Delta(float from, float to)
        {
            float delta = (to - from) % 360f;
            return delta > 180f ? delta - 360f : delta < -180f ? delta + 360f : delta;
        }

        private static float Clamp(float value, float low, float high) => Math.Min(high, Math.Max(low, value));
    }
}
