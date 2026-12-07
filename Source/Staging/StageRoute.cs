using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>A place on a route where the walker stops, and what it looks at while it stands there.</summary>
    internal sealed class RouteStop
    {
        public Vector3 At;
        public string Label = "";
        public float Hold;
        public Vector3? Look;
    }

    /// <summary>
    /// A walk through a build, in BepInEx/config/cameraTools/routes/&lt;name&gt;.json. The author writes the stops: where
    /// the walker goes, how long it stands at each one and what it looks at there. <c>ct_stage route plan</c> finds the
    /// path a player can walk between each pair of stops (<see cref="RouteGrid"/>: through open doors, up stairs, round
    /// furniture) and writes it into the file as "planned", so every walk of the route follows the same points.
    /// </summary>
    internal sealed class StageRoute
    {
        private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;
        /// <summary>A door this close to the planned path is opened before the walk.</summary>
        private const float DoorReach = 1.5f;
        /// <summary>Doors this close to the stops' bounds are opened before planning, so the path search sees the openings.</summary>
        private const float PlanDoorMargin = 6f;

        public string Name = "";
        public string Pace = "walk";
        public bool OpenDoors = true;
        public List<RouteStop> Stops = new();
        /// <summary>The planned path; empty until planned. <see cref="PlannedStops"/> holds the path index of each stop.</summary>
        public List<Vector3> Planned = new();
        public List<int> PlannedStops = new();
        public List<Vector3> PlannedDoors = new();
        public List<string> PlanIssues = new();
        public JObject Json = new();

        public static string Directory => Path.Combine(BepInEx.Paths.ConfigPath, "cameraTools", "routes");

        public static string FilePath(string name) =>
            Path.Combine(Directory, name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name : name + ".json");

        public static string[] List() =>
            System.IO.Directory.Exists(Directory)
                ? System.IO.Directory.GetFiles(Directory, "*.json").Select(Path.GetFileNameWithoutExtension).OrderBy(n => n).ToArray()!
                : Array.Empty<string>();

        public static StageRoute Load(string name)
        {
            string path = FilePath(name);
            if (!File.Exists(path)) throw new ArgumentException($"No route file {path}");
            JObject json = JObject.Parse(File.ReadAllText(path));
            StageRoute route = new()
            {
                Json = json,
                Name = (string?)json["name"] ?? Path.GetFileNameWithoutExtension(path),
                Pace = ((string?)json["pace"] ?? "walk").ToLowerInvariant(),
                OpenDoors = !string.Equals((string?)json["doors"], "leave", StringComparison.OrdinalIgnoreCase)
            };
            if (route.Pace is not ("walk" or "run" or "sprint")) throw new ArgumentException($"{route.Name}: pace is walk, run or sprint");
            if (json["stops"] is not JArray stops || stops.Count < 2) throw new ArgumentException($"{route.Name}: a route needs at least two stops");
            foreach (JToken token in stops)
            {
                if (token is not JObject stop) throw new ArgumentException($"{route.Name}: each stop is {{\"at\": [x, y, z], ...}}");
                route.Stops.Add(new RouteStop
                {
                    At = Vector(stop["at"]) ?? throw new ArgumentException($"{route.Name}: every stop needs at=[x, y, z]"),
                    Label = (string?)stop["label"] ?? "",
                    Hold = stop.Value<float?>("hold") ?? 0f,
                    Look = Vector(stop["look"])
                });
            }
            if (json["planned"] is JObject planned)
            {
                route.Planned = (planned["points"] as JArray ?? new JArray()).Select(p => Vector(p) ?? Vector3.zero).ToList();
                route.PlannedStops = (planned["stops"] as JArray ?? new JArray()).Select(i => (int)i).ToList();
                route.PlannedDoors = (planned["doors"] as JArray ?? new JArray()).Select(p => Vector(p) ?? Vector3.zero).ToList();
                // A plan made before the stops changed no longer matches them (a planned stop is at most 1.5 m from its
                // stop, where the walker fits).
                if (route.PlannedStops.Count != route.Stops.Count || route.PlannedStops.Any(i => i < 0 || i >= route.Planned.Count)
                    || route.Stops.Where((stop, i) => Vector3.Distance(stop.At, route.Planned[route.PlannedStops[i]]) > 2f).Any())
                {
                    route.Planned.Clear();
                    route.PlannedStops.Clear();
                    route.PlannedDoors.Clear();
                }
            }
            return route;
        }

        public bool IsPlanned => Planned.Count > 0;

        /// <summary>The points to walk, with each point's hold and look: the planned path, or the stops when not planned.</summary>
        public (List<Vector3> Points, List<float> Holds, List<Vector3?> Looks, List<string> Labels) Walk()
        {
            List<Vector3> points = IsPlanned ? new List<Vector3>(Planned) : Stops.Select(s => s.At).ToList();
            List<float> holds = Enumerable.Repeat(0f, points.Count).ToList();
            List<Vector3?> looks = Enumerable.Repeat<Vector3?>(null, points.Count).ToList();
            List<string> labels = Enumerable.Repeat("", points.Count).ToList();
            for (int i = 0; i < Stops.Count; i++)
            {
                int index = IsPlanned ? PlannedStops[i] : i;
                holds[index] = Stops[i].Hold;
                looks[index] = Stops[i].Look;
                labels[index] = Stops[i].Label;
            }
            return (points, holds, looks, labels);
        }

        /// <summary>Length of the walk in metres, along the planned path or straight between the stops.</summary>
        public float Length()
        {
            List<Vector3> points = IsPlanned ? Planned : Stops.Select(s => s.At).ToList();
            float length = 0f;
            for (int i = 1; i < points.Count; i++) length += Vector3.Distance(points[i - 1], points[i]);
            return length;
        }

        public string Describe()
        {
            float holds = Stops.Sum(s => s.Hold);
            string state = IsPlanned ? $"planned points={Planned.Count} doors={PlannedDoors.Count}" : "not planned";
            return $"route={Name} stops={Stops.Count} {state} length={Length().ToString("F0", Ci)} holds={holds.ToString("F0", Ci)} pace={Pace}";
        }

        // ---- doors ----

        /// <summary>Opens every closed door within <paramref name="reach"/> metres of a point; returns how many it opened.</summary>
        public static int OpenDoorsNear(IList<Vector3> points, float reach, Vector3? from = null)
        {
            int opened = 0;
            foreach (Door door in UnityEngine.Object.FindObjectsByType<Door>(FindObjectsSortMode.None))
            {
                if (door.m_nview == null || !door.m_nview.IsValid()) continue;
                Vector3 position = door.transform.position;
                int nearest = Nearest(points, position, out float distance);
                if (nearest < 0 || distance > reach) continue;
                if (door.m_nview.GetZDO().GetInt(ZDOVars.s_state) != 0) continue;
                // Swing the leaf away from the walker, as a person opening it would: the side the path comes from.
                Vector3 user = (from ?? (nearest > 0 ? points[nearest - 1] : points[Mathf.Min(nearest + 1, points.Count - 1)])) - position;
                door.m_nview.InvokeRPC("UseDoor", Vector3.Dot(door.transform.forward, user) < 0f);
                opened++;
            }
            return opened;
        }

        private static int Nearest(IList<Vector3> points, Vector3 position, out float distance)
        {
            int best = -1;
            distance = float.MaxValue;
            for (int i = 0; i < points.Count; i++)
            {
                // A segment's distance, so a door between two far-apart points counts.
                Vector3 a = points[i], b = i + 1 < points.Count ? points[i + 1] : points[i];
                Vector3 ab = b - a;
                float u = ab.sqrMagnitude > 1e-6f ? Mathf.Clamp01(Vector3.Dot(position - a, ab) / ab.sqrMagnitude) : 0f;
                float d = Vector3.Distance(position, a + ab * u);
                if (d < distance)
                {
                    distance = d;
                    best = u > 0.5f && i + 1 < points.Count ? i + 1 : i;
                }
            }
            return best;
        }

        /// <summary>Opens the doors on the planned path (or near the stops when not planned).</summary>
        public int OpenRouteDoors() => OpenDoors ? OpenDoorsNear(IsPlanned ? Planned : Stops.Select(s => s.At).ToList(), DoorReach) : 0;

        // ---- planning ----

        /// <summary>
        /// Plans the route: opens the doors near the stops, then finds the path a player-sized walker can take between each
        /// pair of stops. Writes "planned" into the route file. A leg with no path is kept as a straight line and listed in
        /// the issues.
        /// </summary>
        public IEnumerator Plan(Action<string> done)
        {
            PlanIssues.Clear();
            int opened = 0;
            if (OpenDoors)
            {
                Bounds bounds = new(Stops[0].At, Vector3.zero);
                foreach (RouteStop stop in Stops) bounds.Encapsulate(stop.At);
                bounds.Expand(PlanDoorMargin * 2f);
                foreach (Door door in UnityEngine.Object.FindObjectsByType<Door>(FindObjectsSortMode.None))
                {
                    if (!bounds.Contains(door.transform.position) || door.m_nview == null || !door.m_nview.IsValid()) continue;
                    if (door.m_nview.GetZDO().GetInt(ZDOVars.s_state) != 0) continue;
                    door.m_nview.InvokeRPC("UseDoor", true);
                    opened++;
                }
            }
            // The door leaves swing open over about a second; the search must see the open doorways.
            if (opened > 0) yield return new WaitForSeconds(1.5f);
            List<Vector3> points = new() { Stops[0].At };
            List<int> stopIndex = new() { 0 };
            for (int i = 1; i < Stops.Count; i++)
            {
                Vector3 from = points[points.Count - 1], to = Stops[i].At;
                // A stop may sit a little inside furniture or a wall: start and end at the nearest place the walker fits.
                Vector3? start = RouteGrid.Stand(from), end = RouteGrid.Stand(to);
                List<Vector3>? leg = null;
                if (start != null && end != null)
                {
                    IEnumerator<object?> search = RouteGrid.Find(start.Value, end.Value, found => leg = found);
                    while (search.MoveNext()) yield return null;
                }
                if (leg != null)
                {
                    foreach (Vector3 corner in leg.Skip(1).Take(leg.Count - 2))
                        if (Vector3.Distance(corner, points[points.Count - 1]) > 0.3f) points.Add(corner);
                    to = end!.Value;
                }
                else PlanIssues.Add($"issue type=no_path leg={i}/{Stops.Count - 1} from={Point(from)} to={Point(to)} detail={(start == null || end == null ? "the walker does not fit at a stop" : "no walkable path for a player")}; walked as a straight line");
                points.Add(to);
                stopIndex.Add(points.Count - 1);
            }
            Planned = points;
            PlannedStops = stopIndex;
            PlannedDoors = UnityEngine.Object.FindObjectsByType<Door>(FindObjectsSortMode.None)
                .Select(d => d.transform.position)
                .Where(p => Nearest(points, p, out float d) >= 0 && d <= DoorReach)
                .ToList();
            Save();
            done($"OK: {Describe()} opened={opened} issues={PlanIssues.Count}" + string.Concat(PlanIssues.Select(i => "\n" + i)));
        }

        private void Save()
        {
            JArray Points(IEnumerable<Vector3> list) => new(list.Select(p => (JToken)new JArray(Round(p.x), Round(p.y), Round(p.z))));
            Json["planned"] = new JObject
            {
                ["points"] = Points(Planned),
                ["stops"] = new JArray(PlannedStops),
                ["doors"] = Points(PlannedDoors),
                ["length"] = Round(Length()),
                ["issues"] = new JArray(PlanIssues),
                ["made"] = DateTime.UtcNow.ToString("u", Ci)
            };
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(FilePath(Name), Json.ToString(Newtonsoft.Json.Formatting.Indented));
        }

        private static float Round(float value) => (float)Math.Round(value, 2);

        private static Vector3? Vector(JToken? token)
        {
            if (token is not JArray array) return null;
            if (array.Count != 3) throw new ArgumentException($"A route point is [x, y, z], not {array.ToString(Newtonsoft.Json.Formatting.None)}");
            return new Vector3((float)array[0], (float)array[1], (float)array[2]);
        }

        private static string Point(Vector3 v) => $"{v.x.ToString("F1", Ci)},{v.y.ToString("F1", Ci)},{v.z.ToString("F1", Ci)}";
    }
}
