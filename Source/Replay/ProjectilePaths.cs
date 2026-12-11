using System;
using System.Collections.Generic;
using UnityEngine;

namespace cameraTools.Replay
{
    /// <summary>
    /// Smooths the recorded path of each projectile when a replay is read. A projectile moves in the game's physics steps
    /// (50 a second), but the recorder samples it once per rendered frame, so a fast arrow's samples jump ahead and hold
    /// by up to a third of a metre against their times. Played back, the arrow stutters, and a camera that rides it shakes.
    /// Each sample is moved onto a quadratic fitted by least squares to the samples within <see cref="Window"/> seconds
    /// of it: a thrown or shot projectile falls on a parabola, so the fit keeps the flight's curve and removes the steps.
    /// A shorter window keeps some of the steps (at 30 frames a second, a 0.1 s window leaves the speed 10 % uneven). A projectile that stops (stuck in a target) keeps its
    /// resting samples unchanged, and the flight before the stop is fitted on its own.
    /// </summary>
    internal static class ProjectilePaths
    {
        /// <summary>Seconds on each side of a sample that its fit uses.</summary>
        internal const float Window = 0.5f;
        /// <summary>Distance under which two samples count as the same place.</summary>
        private const float Still = 0.01f;
        /// <summary>Samples in a row at one place that mean the projectile has stopped, not waited for a physics step.</summary>
        private const int StoppedRun = 4;

        internal static void Smooth(ReplayFile replay)
        {
            Dictionary<(long, uint), List<(int Frame, int Entity)>> paths = new();
            for (int f = 0; f < replay.Frames.Count; f++)
            {
                List<EntitySnapshot> entities = replay.Frames[f].Entities;
                for (int e = 0; e < entities.Count; e++)
                {
                    if (!entities[e].IsProjectile) continue;
                    (long, uint) key = (entities[e].ZdoUserID, entities[e].ZdoID);
                    if (!paths.TryGetValue(key, out List<(int, int)> path)) paths[key] = path = new List<(int, int)>();
                    path.Add((f, e));
                }
            }
            foreach (List<(int Frame, int Entity)> path in paths.Values) SmoothPath(replay, path);
        }

        private static void SmoothPath(ReplayFile replay, List<(int Frame, int Entity)> path)
        {
            int count = path.Count;
            double[] times = new double[count];
            Vector3[] positions = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                times[i] = replay.Frames[path[i].Frame].Time;
                positions[i] = replay.Frames[path[i].Frame].Entities[path[i].Entity].Position;
            }
            int flightEnd = FlightEnd(positions);
            if (flightEnd < 5) return;
            Vector3[] smoothed = new Vector3[flightEnd];
            for (int i = 0; i < flightEnd; i++) smoothed[i] = Fit(times, positions, flightEnd, i);
            for (int i = 0; i < flightEnd; i++)
            {
                List<EntitySnapshot> entities = replay.Frames[path[i].Frame].Entities;
                EntitySnapshot entity = entities[path[i].Entity];
                entity.Position = smoothed[i];
                entities[path[i].Entity] = entity;
            }
        }

        /// <summary>The number of samples before the projectile comes to rest, or all of them when it never does.</summary>
        private static int FlightEnd(Vector3[] positions)
        {
            int run = 0;
            for (int i = 1; i < positions.Length; i++)
            {
                run = Vector3.Distance(positions[i], positions[i - 1]) < Still ? run + 1 : 0;
                if (run >= StoppedRun) return i - run + 1;
            }
            return positions.Length;
        }

        /// <summary>The value at sample i of the least-squares quadratic through the samples within the window around it.</summary>
        private static Vector3 Fit(double[] times, Vector3[] positions, int count, int i)
        {
            // Normal equations for p(t) = a + b u + c u^2, u = t - t_i; the fitted value at sample i is a.
            double s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0;
            double[] y0 = new double[3], y1 = new double[3], y2 = new double[3];
            int used = 0;
            for (int j = 0; j < count; j++)
            {
                double u = times[j] - times[i];
                if (Math.Abs(u) > Window) continue;
                double u2 = u * u;
                s0 += 1; s1 += u; s2 += u2; s3 += u2 * u; s4 += u2 * u2;
                for (int k = 0; k < 3; k++)
                {
                    double y = positions[j][k];
                    y0[k] += y; y1[k] += y * u; y2[k] += y * u2;
                }
                used++;
            }
            if (used < 4) return positions[i];
            double det = s0 * (s2 * s4 - s3 * s3) - s1 * (s1 * s4 - s3 * s2) + s2 * (s1 * s3 - s2 * s2);
            if (Math.Abs(det) < 1e-18) return positions[i];
            Vector3 result = default;
            for (int k = 0; k < 3; k++)
            {
                // Cramer's rule for a.
                double a = (y0[k] * (s2 * s4 - s3 * s3) - s1 * (y1[k] * s4 - s3 * y2[k]) + s2 * (y1[k] * s3 - s2 * y2[k])) / det;
                result[k] = (float)a;
            }
            return result;
        }
    }
}
