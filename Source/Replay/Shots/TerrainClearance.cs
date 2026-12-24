using System;
using System.Collections.Generic;
using UnityEngine;

namespace cameraTools.Replay.Shots
{
    internal static class TerrainClearance
    {
        internal const float Margin = 0.30f;

        // Sample the lens and a 3 x 3 grid on the near plane. At a ridge the lowest
        // clearance can be on the uphill edge even if the lens is above ground.
        internal static float Measure(CameraFrame frame, float aspect, float near)
        {
            float halfHeight = near * Mathf.Tan(frame.Fov * Mathf.Deg2Rad * 0.5f);
            float minimum = Gap(frame.Position);
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            {
                Vector3 offset = new(x * halfHeight * aspect, y * halfHeight, near);
                minimum = Mathf.Min(minimum, Gap(frame.Position + frame.Rotation * offset));
            }
            return minimum;
        }

        /// <summary>Metres from the terrain up to a point; infinite where no terrain is loaded.</summary>
        internal static float Gap(Vector3 point)
        {
            if (!ReplaySession.Active && ZoneSystem.instance != null)
            {
                if (Heightmap.FindHeightmap(point) == null) return float.NegativeInfinity;
                return point.y - ZoneSystem.instance.GetGroundHeight(point);
            }
            // Isolated replays supply terrain colliders instead of a live ZoneSystem.
            if (Physics.Raycast(point + Vector3.up * 1000f, Vector3.down, out RaycastHit hit,
                2000f, Framing.TerrainMask, QueryTriggerInteraction.Ignore)) return point.y - hit.point.y;
            return float.PositiveInfinity;
        }

        internal static float Near()
        {
            Camera camera = Utils.GetMainCamera();
            return camera != null ? camera.nearClipPlane : 0.3f;
        }

        internal static string? Inspect(List<CameraFrame> frames, float aspect, ShotAnalysis? report = null)
        {
            float near = Near();
            string? first = null;
            // Simulate includes the end boundary for framing. Render stops before it.
            for (int i = 0; i + 1 < frames.Count; i++)
            {
                CameraFrame frame = frames[i];
                float gap = Measure(frame, aspect, near);
                if (gap >= Margin) continue;
                string detail = float.IsNegativeInfinity(gap) ? $"frame {i}: terrain unavailable"
                    : $"frame {i}: terrain clearance {gap:F3} m, need {Margin:F2} m";
                if (report == null) return detail;
                first ??= detail;
                report.Issues.Add(new Dictionary<string, object?>
                {
                    ["type"] = "below_ground", ["subject"] = "camera", ["frame"] = i,
                    ["from"] = frame.Time, ["to"] = frame.Time, ["frozen"] = frame.Frozen,
                    ["detail"] = detail, ["value"] = gap
                });
            }
            return first;
        }
    }
}
