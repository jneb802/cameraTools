using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace cameraTools.Replay.Builds
{
    /// <summary>Which pieces belong to the build. Use an area, or a file that lists the placed pieces.</summary>
    public sealed class SelectSpec
    {
        /// <summary>[x, z] or [x, y, z] centre of the area, with <see cref="radius"/> metres around it on the ground plane.</summary>
        public float[]? center;
        public float radius;
        public float? minY, maxY;
        /// <summary>The number of pieces the area must hold. Another number refuses the move.</summary>
        public int? count;
        /// <summary>
        /// A list of placed objects: the output of cli_prefabs_at, or a .blueprint file with <see cref="origin"/>. A relative
        /// path is read from the folder of the move file.
        /// </summary>
        public string? file;
        /// <summary>For a .blueprint: the [x, y, z] world point its zero point was placed at, and its turn in degrees.</summary>
        public float[]? origin;
        public float yaw;
        /// <summary>The number of listed pieces that may be absent.</summary>
        public int allowMissing;
        /// <summary>Metres between a listed place and the piece. cli_prefabs_at rounds to 0.1 m.</summary>
        public float tolerance = 0.15f;
        /// <summary>Prefab names of live objects that are not building pieces but belong to the build.</summary>
        public List<string> include = new();
        /// <summary>Prefab names to leave in place, for example support poles under the build.</summary>
        public List<string> exclude = new();
    }

    /// <summary>One selected object: its network id finds it again after a seek makes a new copy of it.</summary>
    internal readonly struct BuildPart
    {
        internal readonly long User;
        internal readonly uint Id;
        internal readonly GameObject Object;
        internal readonly string Prefab;
        internal BuildPart(long user, uint id, GameObject shown) { User = user; Id = id; Object = shown; Prefab = Utils.GetPrefabName(shown); }
    }

    internal static class BuildSelection
    {
        internal static List<BuildPart> Find(SelectSpec spec, string folder)
        {
            if ((spec.center == null) == (spec.file == null)) throw new ArgumentException("\"select\" needs \"center\" or \"file\", not both");
            HashSet<string> excluded = new(spec.exclude, StringComparer.OrdinalIgnoreCase);
            List<BuildPart> parts = Shown(spec.include).Where(part => !excluded.Contains(part.Prefab)).ToList();
            return spec.file != null ? Listed(spec, Path.IsPathRooted(spec.file) ? spec.file : Path.Combine(folder, spec.file), parts, excluded) : InArea(spec, parts);
        }

        /// <summary>
        /// Every placed object the replay shows now: its copies of recorded pieces, and the pieces of the loaded world. A
        /// live piece that the replay replaced with a copy is inactive.
        /// </summary>
        private static IEnumerable<BuildPart> Shown(ICollection<string> include)
        {
            HashSet<(long, uint)> seen = new();
            foreach ((long user, uint id, GameObject ghost) in ReplayPlayer.Instance.WorldGhosts())
                if (seen.Add((user, id))) yield return new BuildPart(user, id, ghost);
            foreach (KeyValuePair<ZDO, ZNetView> entry in ZNetScene.instance.m_instances)
            {
                ZNetView view = entry.Value;
                if (view == null || !view.gameObject.activeInHierarchy) continue;
                if (view.GetComponent<Piece>() == null && !include.Contains(Utils.GetPrefabName(view.gameObject), StringComparer.OrdinalIgnoreCase)) continue;
                ZDOID id = entry.Key.m_uid;
                if (seen.Add((id.UserID, id.ID))) yield return new BuildPart(id.UserID, id.ID, view.gameObject);
            }
        }

        private static List<BuildPart> InArea(SelectSpec spec, List<BuildPart> parts)
        {
            float[] center = spec.center!;
            if (center.Length is not (2 or 3)) throw new ArgumentException("select.center is [x, z] or [x, y, z]");
            if (!(spec.radius > 0f)) throw new ArgumentException("select.center needs \"radius\"");
            Vector2 middle = new(center[0], center[center.Length - 1]);
            List<BuildPart> found = parts.Where(part =>
            {
                Vector3 at = part.Object.transform.position;
                return Vector2.Distance(new Vector2(at.x, at.z), middle) <= spec.radius && at.y >= (spec.minY ?? float.MinValue) && at.y <= (spec.maxY ?? float.MaxValue);
            }).ToList();
            if (found.Count == 0) throw new InvalidOperationException("No pieces are loaded in the area");
            if (spec.count is int count && count != found.Count) throw new InvalidOperationException($"The area holds {found.Count} pieces, not {count}");
            return found;
        }

        private static List<BuildPart> Listed(SelectSpec spec, string path, List<BuildPart> parts, HashSet<string> excluded)
        {
            if (!File.Exists(path)) throw new ArgumentException($"Piece list not found: {path}");
            string[] lines = File.ReadAllLines(path);
            List<(string Prefab, Vector3 Position)> wanted = path.EndsWith(".blueprint", StringComparison.OrdinalIgnoreCase) ? Blueprint(spec, lines) : PrefabsAt(lines);
            Dictionary<string, List<BuildPart>> byPrefab = parts.GroupBy(part => part.Prefab, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
            List<BuildPart> found = new();
            List<string> missing = new();
            foreach ((string prefab, Vector3 position) in wanted)
            {
                if (excluded.Contains(prefab)) continue;
                int best = -1;
                float nearest = spec.tolerance;
                if (byPrefab.TryGetValue(prefab, out List<BuildPart> same))
                    for (int index = 0; index < same.Count; index++)
                    {
                        float distance = Vector3.Distance(same[index].Object.transform.position, position);
                        if (distance <= nearest) { nearest = distance; best = index; }
                    }
                if (best >= 0)
                {
                    found.Add(same![best]);
                    same.RemoveAt(best);
                }
                // An area list also names the player, trees and other objects that are not part of a build.
                else if (ZNetScene.instance.GetPrefab(prefab)?.GetComponent<Piece>() != null) missing.Add($"{prefab} at {position.x:F1},{position.y:F1},{position.z:F1}");
            }
            if (missing.Count > spec.allowMissing)
                throw new InvalidOperationException($"{missing.Count} listed pieces are not loaded at their place (allowMissing is {spec.allowMissing}): {string.Join("; ", missing.Take(5))}");
            if (found.Count == 0) throw new InvalidOperationException($"No listed piece is loaded; the list has {wanted.Count} entries");
            return found;
        }

        /// <summary>Lines of cli_prefabs_at: PREFAB name=X distance=N pos=x,y,z.</summary>
        private static List<(string, Vector3)> PrefabsAt(string[] lines)
        {
            List<(string, Vector3)> wanted = new();
            foreach (string line in lines)
            {
                string[] words = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                string? name = words.FirstOrDefault(word => word.StartsWith("name="))?.Substring(5), position = words.FirstOrDefault(word => word.StartsWith("pos="))?.Substring(4);
                if (words.Length > 0 && words[0] == "PREFAB" && !string.IsNullOrEmpty(name) && position != null) wanted.Add((name!, Point(position.Split(','), 0)));
            }
            return wanted;
        }

        /// <summary>Piece lines of a blueprint: prefab;category;x;y;z;...</summary>
        private static List<(string, Vector3)> Blueprint(SelectSpec spec, string[] lines)
        {
            if (spec.origin is not { Length: 3 }) throw new ArgumentException("A .blueprint list needs \"origin\": [x, y, z]");
            Vector3 origin = new(spec.origin[0], spec.origin[1], spec.origin[2]);
            Quaternion turn = Quaternion.Euler(0f, spec.yaw, 0f);
            List<(string, Vector3)> wanted = new();
            foreach (string line in lines)
            {
                string[] fields = line.Split(';');
                // Snap points have three fields.
                if (!line.StartsWith("#") && fields.Length >= 9) wanted.Add((fields[0], origin + turn * Point(fields, 2)));
            }
            return wanted;
        }

        private static Vector3 Point(string[] fields, int first)
        {
            float Number(int index) => float.Parse(fields[index], NumberStyles.Float, CultureInfo.InvariantCulture);
            return new Vector3(Number(first), Number(first + 1), Number(first + 2));
        }
    }
}
