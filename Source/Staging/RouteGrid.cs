using System;
using System.Collections.Generic;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// Finds a path a player can really walk, by testing the world's colliders with a player-sized body. The game's
    /// navigation mesh is made for creatures: it climbs half-metre steps such as a hearth's top and squeezes through
    /// gaps a player's body sticks in, so its paths stop the player. This search moves in 0.25 m steps over the floors
    /// under the walker: each step must land on a floor (normal at most 60 degrees from up) no more than
    /// <see cref="MaxStep"/> above or below the last, with room for a <see cref="Radius"/> m body up to 1.8 m. Stairs
    /// and ramps pass; furniture tops, ladders and walls do not. Places closer than <see cref="Comfort"/> m to a solid
    /// cost more, so the path keeps to the middle of halls and doorways.
    /// </summary>
    internal sealed class RouteGrid
    {
        public const float Cell = 0.25f;
        public const float Radius = 0.4f;
        private const float Comfort = 0.75f;
        private const float MaxStep = 0.4f;
        private const float BodyTop = 1.8f;
        private const int MaxNodes = 250000;
        private static readonly int Solid = Replay.Shots.Framing.SolidMask;

        private readonly struct Node
        {
            public readonly int X, Z;
            public readonly float Y;
            public Node(int x, int z, float y) { X = x; Z = z; Y = y; }
            public Vector3 Position => new(X * Cell, Y, Z * Cell);
            public long Key => ((long)(X & 0xFFFFF) << 40) | ((long)(Z & 0xFFFFF) << 20) | (long)(Mathf.RoundToInt(Y * 4f) & 0xFFFFF);
        }

        /// <summary>The floor under a point, searched from <see cref="MaxStep"/> above <paramref name="nearY"/> to 1 m below it.</summary>
        public static bool Floor(float x, float z, float nearY, out float y)
        {
            y = nearY;
            if (!Physics.Raycast(new Vector3(x, nearY + MaxStep + 0.05f, z), Vector3.down, out RaycastHit hit, MaxStep + 1.05f, Solid, QueryTriggerInteraction.Ignore)) return false;
            if (hit.normal.y < 0.5f) return false;
            y = hit.point.y;
            return true;
        }

        /// <summary>Room for the walker's body standing at a floor point.</summary>
        public static bool Clear(Vector3 feet, float radius = Radius) =>
            !Physics.CheckCapsule(feet + Vector3.up * (radius + 0.3f), feet + Vector3.up * (BodyTop - radius), radius, Solid, QueryTriggerInteraction.Ignore);

        /// <summary>A floor point near <paramref name="at"/> where the walker fits, within <paramref name="search"/> metres.</summary>
        public static Vector3? Stand(Vector3 at, float search = 1.5f)
        {
            Vector3? best = null;
            float bestDistance = float.MaxValue;
            for (float dx = -search; dx <= search + 1e-3f; dx += Cell)
            for (float dz = -search; dz <= search + 1e-3f; dz += Cell)
            {
                float d = dx * dx + dz * dz;
                if (d >= bestDistance || d > search * search) continue;
                if (!Floor(at.x + dx, at.z + dz, at.y, out float y)) continue;
                Vector3 feet = new(at.x + dx, y, at.z + dz);
                if (!Clear(feet)) continue;
                best = feet;
                bestDistance = d;
            }
            return best;
        }

        /// <summary>Whether the walker can go straight from a to b, sampled every <see cref="Cell"/> metres.</summary>
        public static bool Straight(Vector3 a, Vector3 b, float radius = Radius)
        {
            Vector3 flat = new(b.x - a.x, 0f, b.z - a.z);
            float length = flat.magnitude;
            float y = a.y;
            for (float d = Cell; d < length + Cell * 0.5f; d += Cell)
            {
                Vector3 here = a + flat * (Mathf.Min(d, length) / Mathf.Max(length, 1e-4f));
                if (!Floor(here.x, here.z, y, out float floor) || Mathf.Abs(floor - y) > MaxStep) return false;
                y = floor;
                if (!Clear(new Vector3(here.x, y, here.z), radius)) return false;
            }
            return Mathf.Abs(y - b.y) <= MaxStep;
        }

        /// <summary>
        /// The walkable path from a to b as corner points (both ends included), or null when there is none. Runs over
        /// several frames: <paramref name="perFrame"/> nodes each.
        /// </summary>
        public static IEnumerator<object?> Find(Vector3 a, Vector3 b, Action<List<Vector3>?> done, int perFrame = 3000)
        {
            Node start = new(Mathf.RoundToInt(a.x / Cell), Mathf.RoundToInt(a.z / Cell), a.y);
            Node goal = new(Mathf.RoundToInt(b.x / Cell), Mathf.RoundToInt(b.z / Cell), b.y);
            Dictionary<long, float> cost = new() { [start.Key] = 0f };
            Dictionary<long, Node> from = new();
            Dictionary<long, Node> nodes = new() { [start.Key] = start };
            SortedSet<(float F, long Key)> open = new() { (H(start, goal), start.Key) };
            HashSet<long> closed = new();
            int expanded = 0;
            long? reached = null;
            while (open.Count > 0 && expanded < MaxNodes)
            {
                (float _, long key) = open.Min;
                open.Remove(open.Min);
                if (!closed.Add(key)) continue;
                Node node = nodes[key];
                if (Mathf.Abs(node.X - goal.X) <= 1 && Mathf.Abs(node.Z - goal.Z) <= 1 && Mathf.Abs(node.Y - goal.Y) <= MaxStep)
                {
                    reached = key;
                    break;
                }
                if (++expanded % perFrame == 0) yield return null;
                for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (dx == 0 && dz == 0) continue;
                    int x = node.X + dx, z = node.Z + dz;
                    if (!Floor(x * Cell, z * Cell, node.Y, out float y) || Mathf.Abs(y - node.Y) > MaxStep) continue;
                    Node next = new(x, z, y);
                    long nextKey = next.Key;
                    if (closed.Contains(nextKey)) continue;
                    Vector3 feet = next.Position;
                    if (!Clear(feet)) continue;
                    float step = (dx != 0 && dz != 0 ? 1.4142f : 1f) * Cell + Mathf.Abs(y - node.Y) * 0.5f;
                    if (!Clear(feet, Comfort)) step *= 3f;
                    float total = cost[key] + step;
                    if (cost.TryGetValue(nextKey, out float known) && known <= total) continue;
                    cost[nextKey] = total;
                    from[nextKey] = node;
                    nodes[nextKey] = next;
                    open.Add((total + H(next, goal), nextKey));
                }
            }
            if (reached is not long end)
            {
                done(null);
                yield break;
            }
            List<Vector3> cells = new() { b };
            for (long at = end; from.TryGetValue(at, out Node previous); at = previous.Key) cells.Add(previous.Position);
            cells[cells.Count - 1] = a;
            cells.Reverse();
            done(Simplify(cells));
        }

        /// <summary>Keeps a corner only where the walker cannot go straight past it (with a little more room than a cell
        /// needs, so a straight run does not graze a corner the cells went round).</summary>
        private static List<Vector3> Simplify(List<Vector3> cells)
        {
            List<Vector3> corners = new() { cells[0] };
            int i = 0;
            while (i < cells.Count - 1)
            {
                int j = i + 1;
                while (j + 1 < cells.Count && Straight(cells[i], cells[j + 1], Radius + 0.1f)) j++;
                corners.Add(cells[j]);
                i = j;
            }
            return corners;
        }

        private static float H(Node a, Node b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z)) * Cell + Mathf.Abs(a.Y - b.Y) * 0.5f;
    }
}
