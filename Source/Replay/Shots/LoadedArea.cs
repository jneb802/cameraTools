using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using UnityEngine;

namespace cameraTools.Replay.Shots
{
    /// <summary>
    /// Checks once, before a render or check, that the game has loaded the ground a shot shows. Over a loaded world the
    /// replay draws only actors; terrain, buildings and props come from the live world, which loads only the zones near the
    /// live player. An isolated session draws recorded terrain patches, which exist only near where the recording was made.
    /// A shot outside those areas renders distant low-detail hills with no near ground, so it is refused instead.
    /// </summary>
    internal static class LoadedArea
    {
        /// <summary>Points sampled between the shot's start and end, besides the start, the end and every camera key.</summary>
        private const int Between = 8;

        internal const string IssueType = "area_not_loaded";

        // The local player's last death in this world: the time (Time.realtimeSinceStartup) and where it died.
        private static float? _lastDeath;
        private static Vector3 _deathPosition;

        /// <summary>The first sampled point outside the loaded area, or null when the whole shot is loaded.</summary>
        internal sealed class Failure
        {
            public float Time;
            public Vector3 Point;
            public string Message = "";

            /// <summary>The failure as a check issue, so check reports and their readers show it like any other issue.</summary>
            internal Dictionary<string, object?> Issue() => new()
            {
                ["type"] = IssueType, ["subject"] = "", ["from"] = Math.Round(Time, 2), ["to"] = Math.Round(Time, 2), ["detail"] = Message
            };
        }

        internal static Failure? Find(ShotEvaluator evaluator)
        {
            if (ReplaySession.Active) return FindInSession(evaluator);
            if (ZoneSystem.instance == null) return null;
            Player? player = Player.m_localPlayer;
            string? playerProblem = player == null ? "there is no live local player (it is dead or has not spawned)" + Death()
                : player.IsDead() ? "the live local player is dead" + Death() : null;
            Vector2s playerZone = player != null ? ZoneSystem.GetZone(player.transform.position) : default;
            foreach ((float time, string what, Vector3 point) in Samples(evaluator))
            {
                bool loaded = ZoneSystem.instance.IsZoneLoaded(point) && Heightmap.FindHeightmap(point) != null;
                string? cause = playerProblem;
                if (cause == null && !WithinLoadedDistance(playerZone, point))
                {
                    Vector3 at = player!.transform.position;
                    float distance = Vector2.Distance(new Vector2(at.x, at.z), new Vector2(point.x, point.z));
                    cause = $"the live player is {distance.ToString("F0", CultureInfo.InvariantCulture)} m away at ({F(at.x)}, {F(at.z)}), beyond the loaded distance of {LoadedDistance()}" + Death();
                }
                else if (cause == null && !loaded) cause = "the zone is not loaded yet; wait a few seconds after moving the player and try again";
                if (cause == null) continue;
                return new Failure
                {
                    Time = time, Point = point,
                    Message = $"the shot's area is not loaded: {what} at {F(time)}s ({ShotEvaluator.F(point)}) is outside the loaded world, because {cause}"
                };
            }
            return null;
        }

        private static Failure? FindInSession(ShotEvaluator evaluator)
        {
            foreach ((float time, string what, Vector3 point) in Samples(evaluator))
            {
                if (ReplaySession.HasTerrain(point)) continue;
                return new Failure
                {
                    Time = time, Point = point,
                    Message = $"the shot's area is not recorded: {what} at {F(time)}s ({ShotEvaluator.F(point)}) is outside the recording's terrain patches, so the session would show no ground there"
                };
            }
            return null;
        }

        /// <summary>The camera and look target at the start, every camera key, a few points between, and the end.</summary>
        private static IEnumerable<(float Time, string What, Vector3 Point)> Samples(ShotEvaluator evaluator)
        {
            ShotFile shot = evaluator.Shot;
            List<ShotTime> times = new() { new ShotTime(shot.start) };
            for (int index = 1; index <= Between; index++) times.Add(new ShotTime(Mathf.Lerp(shot.start, shot.end, index / (Between + 1f))));
            foreach (CameraKey key in shot.camera)
            {
                if (key.t < shot.start || key.t > shot.end) continue;
                times.Add(key.freeze is float frozen ? new ShotTime(key.t, frozen, true) : new ShotTime(key.t));
            }
            times.Add(new ShotTime(shot.end));
            times.Sort((a, b) => a.Replay != b.Replay ? a.Replay.CompareTo(b.Replay) : a.Frozen.CompareTo(b.Frozen));
            foreach (ShotTime time in times)
            {
                ShotPose pose = evaluator.Evaluate(time);
                yield return (time.Replay, "the camera", pose.Position);
                yield return (time.Replay, "the look target", pose.LookAt);
            }
        }

        /// <summary>Whether the game keeps a point's zone loaded around the player's zone, by the game's own rule.</summary>
        private static bool WithinLoadedDistance(Vector2s playerZone, Vector3 point)
        {
            ZoneSystem zones = ZoneSystem.instance;
            SimulationDistance simulation = zones.m_simulationDistance;
            Vector2s zone = ZoneSystem.GetZone(point);
            int near = simulation.NearSimulationDistance;
            if (simulation.IsClassic) return Mathf.Abs(zone.x - playerZone.x) <= near && Mathf.Abs(zone.y - playerZone.y) <= near;
            return zones.ZonesWithinRadius(playerZone, zone, near);
        }

        private static string LoadedDistance()
        {
            SimulationDistance simulation = ZoneSystem.instance.m_simulationDistance;
            float meters = simulation.NearSimulationDistance * ZoneSystem.instance.m_zoneSize + 0.5f * ZoneSystem.instance.m_zoneSize;
            return $"{simulation.NearSimulationDistance} zones (about {meters.ToString("F0", CultureInfo.InvariantCulture)} m)";
        }

        private static string Death()
        {
            if (_lastDeath is not float time) return "";
            float minutes = (Time.realtimeSinceStartup - time) / 60f;
            return $"; it died at ({F(_deathPosition.x)}, {F(_deathPosition.z)}) {minutes.ToString("F1", CultureInfo.InvariantCulture)} min ago" +
                (Player.m_localPlayer != null && !Player.m_localPlayer.IsDead() ? " and respawned" : "");
        }

        private static string F(float value) => value.ToString("F2", CultureInfo.InvariantCulture);

        [HarmonyPatch(typeof(Player), nameof(Player.OnDeath))]
        private static class DeathPatch
        {
            private static void Prefix(Player __instance)
            {
                if (__instance != Player.m_localPlayer) return;
                _lastDeath = Time.realtimeSinceStartup;
                _deathPosition = __instance.transform.position;
            }
        }

        [HarmonyPatch(typeof(Game), nameof(Game.Shutdown))]
        private static class WorldShutdownPatch
        {
            // A death in a world the game has left says nothing about the next one.
            private static void Prefix() => _lastDeath = null;
        }
    }
}
