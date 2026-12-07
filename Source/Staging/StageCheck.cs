using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using cameraTools.Markers;
using cameraTools.Replay.Shots;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// ct_stage check: measures a scene's start places and walk routes without moving anyone. Every 0.5 m along a route it
    /// checks the ground slope, water depth and obstacles in the walking direction, and at the end of a route whether the
    /// actor walks into a wall.
    /// </summary>
    internal static class StageCheck
    {
        private const float Spacing = 0.5f;
        private const float MaxSlope = 32f;
        private const float MaxWater = 0.4f;
        private const float WallAhead = 2.5f;
        private const float RoomLift = 1f;
        private static readonly int ObstacleMask = LayerMask.GetMask("piece", "static_solid", "Default", "Default_small", "vehicle");
        private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

        public static string Run(StageScene scene)
        {
            List<string> issues = new();
            Dictionary<string, Vector3> places = new(StringComparer.OrdinalIgnoreCase);
            foreach (StageActorSpec actor in scene.Actors)
            {
                Vector3? at = actor.At?.Ground() ?? (actor.IsPlayer && Player.m_localPlayer != null ? Player.m_localPlayer.transform.position : null);
                if (at is not Vector3 start) continue;
                places[actor.Id] = start;
                Ground(start, actor.Id, "start", issues);
                if (Physics.CheckCapsule(start + Vector3.up * 0.4f, start + Vector3.up * 1.6f, 0.3f, ObstacleMask, QueryTriggerInteraction.Ignore))
                    issues.Add($"issue type=start_blocked actor={actor.Id} at={Point(start)} detail=an object overlaps the actor's start place");
            }
            int routes = 0, samples = 0;
            foreach (StageAction action in scene.Actions.Where(a => a.Do == "walk").OrderBy(a => a.T ?? 0f))
            {
                List<Vector3> route = Route(action, places);
                if (route.Count < 2) continue;
                routes++;
                Vector3 previous = route[0];
                float previousGround = previous.y;
                for (int leg = 1; leg < route.Count; leg++)
                {
                    Vector3 from = route[leg - 1], to = route[leg];
                    Vector3 flat = new(to.x - from.x, 0f, to.z - from.z);
                    float length = flat.magnitude;
                    if (length < 0.05f) continue;
                    Vector3 direction = flat / length;
                    for (float d = Spacing; d <= length + 0.001f; d += Spacing)
                    {
                        Vector3 here = Vector3.Lerp(from, to, Mathf.Min(d, length) / length);
                        samples++;
                        float ground = Ground(here, action.Actor, action.Name, issues, indoor: action.Route.Length > 0) ?? previousGround;
                        float rise = ground - previousGround, run = new Vector2(here.x - previous.x, here.z - previous.z).magnitude;
                        float slope = run > 0.01f ? Mathf.Atan2(Mathf.Abs(rise), run) * Mathf.Rad2Deg : 0f;
                        if (slope > MaxSlope) issues.Add($"issue type=steep actor={action.Actor} action={action.Name} at={Point(here)} value={slope.ToString("F0", Ci)} detail=ground slope over {MaxSlope:F0} degrees");
                        Vector3 feet = new(here.x, ground, here.z);
                        foreach (float height in new[] { 0.5f, 1.3f })
                            if (Physics.Raycast(new Vector3(previous.x, previousGround + height, previous.z), direction, out RaycastHit hit, run + 0.3f, ObstacleMask, QueryTriggerInteraction.Ignore))
                            {
                                issues.Add($"issue type=blocked actor={action.Actor} action={action.Name} at={Point(feet)} detail={Name(hit.collider)} at {height.ToString("F1", Ci)} m in the walking direction");
                                break;
                            }
                        previous = feet;
                        previousGround = ground;
                    }
                }
                Vector3 last = route[route.Count - 1], before = route[route.Count - 2];
                Vector3 heading = new Vector3(last.x - before.x, 0f, last.z - before.z).normalized;
                if (Physics.Raycast(new Vector3(last.x, previousGround + 1.3f, last.z), heading, out RaycastHit wall, WallAhead, ObstacleMask, QueryTriggerInteraction.Ignore))
                    issues.Add($"issue type=wall_ahead actor={action.Actor} action={action.Name} at={Point(last)} value={wall.distance.ToString("F1", Ci)} detail=the route ends facing {Name(wall.collider)} {wall.distance:F1} m ahead");
                places[action.Actor] = new Vector3(last.x, previousGround, last.z);
            }
            issues = issues.Distinct().ToList();
            return $"OK: pass={(issues.Count == 0).ToString().ToLowerInvariant()} scene={scene.Name} actors={places.Count} routes={routes} samples={samples} issues={issues.Count}"
                   + string.Concat(issues.Select(i => "\n" + i));
        }

        /// <summary>The points an actor walks: from where it stands, through the action's points, path or target.</summary>
        private static List<Vector3> Route(StageAction action, Dictionary<string, Vector3> places)
        {
            List<Vector3> route = new();
            if (places.TryGetValue(action.Actor, out Vector3 start)) route.Add(start);
            if (action.Points.Count > 0) route.AddRange(action.Points.Select(p => float.IsNaN(p.y) || p.y == 0f ? StageTarget.SnapToGround(p) : p));
            else if (action.Route.Length > 0) route.AddRange(StageRoute.Load(action.Route).Walk().Points);
            else if (action.Path.Length > 0 && MarkerStore.Find(action.Path) is Marker marker) route.AddRange(marker.waypoints.Select(w => w.position));
            else if (action.To != null)
            {
                // A scene actor is not spawned during a check: use the place the scene gives it.
                Vector3 to = action.To.Point == null && places.TryGetValue(action.To.Name, out Vector3 actorPlace) ? actorPlace : action.To.Ground();
                if (action.Stop is float stop && route.Count > 0)
                {
                    Vector3 away = new Vector3(route[0].x - to.x, 0f, route[0].z - to.z);
                    if (away.magnitude > stop) to += away.normalized * stop;
                }
                route.Add(to);
            }
            return route;
        }

        /// <summary>The ground height at a point; reports water deeper than the actor can walk in. In a room far from the
        /// terrain (a dungeon), the floor under the point, not the room's roof.</summary>
        private static float? Ground(Vector3 at, string actor, string action, List<string> issues, bool indoor = false)
        {
            // In a dungeon, or on a route through a build, the ray starts just above the route (ceilings can be 3 m low);
            // outside, high above the terrain.
            bool room = indoor || StageFloor.PlayerAwayFromTerrain(out _);
            Vector3 top = new(at.x, at.y + (room ? RoomLift : 50f), at.z);
            if (!Physics.Raycast(top, Vector3.down, out RaycastHit hit, 120f, Framing.SolidMask, QueryTriggerInteraction.Ignore)) return null;
            float water = Floating.GetLiquidLevel(hit.point);
            if (water - hit.point.y > MaxWater)
                issues.Add($"issue type=water actor={actor} action={action} at={Point(hit.point)} value={(water - hit.point.y).ToString("F1", Ci)} detail=water deeper than {MaxWater:F1} m");
            return hit.point.y;
        }

        private static string Name(Collider collider) => (collider.attachedRigidbody != null ? collider.attachedRigidbody.name : collider.transform.root.name).Replace("(Clone)", "").Replace(' ', '_');

        private static string Point(Vector3 v) => $"{v.x.ToString("F1", Ci)},{v.y.ToString("F1", Ci)},{v.z.ToString("F1", Ci)}";
    }
}
