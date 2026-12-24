using System.Collections.Generic;
using UnityEngine;

namespace cameraTools.Replay
{
    /// <summary>
    /// Joins a character that dies to the ragdoll that replaces it. The game makes the ragdoll in its prefab's pose, so the
    /// body jumps to another pose within one frame, and it often pauses for some frames to make it, so the recording has no
    /// samples there. In slow motion this shows as a freeze and a jump. Playback shows the ragdoll from the character's
    /// last sample on, starts it in the character's last pose and blends to the recorded ragdoll
    /// in the time of the Replay.DeathBlendSeconds setting. At 0, the default, playback shows the kill as recorded.
    /// </summary>
    internal sealed class DeathHandover
    {
        private const float MaxPause = 0.3f;
        private const float MaxDistance = 0.5f;

        /// <summary>The character's last sample and its time.</summary>
        internal readonly EntitySnapshot Living;
        internal readonly float Time;
        /// <summary>The ragdoll's first sample.</summary>
        internal readonly EntitySnapshot Body;
        private readonly float _seconds;

        private Transform? _root;
        private readonly List<(Transform Bone, Vector3 Position, Quaternion Rotation)> _bones = new();
        private (Vector3 Position, Quaternion Rotation)[] _recorded = System.Array.Empty<(Vector3, Quaternion)>();

        private DeathHandover(EntitySnapshot living, float time, EntitySnapshot body, float seconds) { Living = living; Time = time; Body = body; _seconds = seconds; }

        /// <summary>The handovers of a recording, by the key of the character and by the key of the ragdoll.</summary>
        internal static Dictionary<(long, uint), DeathHandover> Find(ReplayFile replay)
        {
            Dictionary<(long, uint), DeathHandover> found = new();
            float seconds = cameraToolsPlugin.ReplayDeathBlend.Value;
            if (seconds <= 0f) return found;
            HashSet<(long, uint)> seen = new();
            for (int f = 0; f < replay.Frames.Count; f++)
            {
                ReplayFrame frame = replay.Frames[f];
                foreach (EntitySnapshot body in frame.Entities)
                {
                    if (body.Kind != 2 || !seen.Add((body.ZdoUserID, body.ZdoID)) || f == 0) continue;
                    ReplayFrame last = replay.Frames[f - 1];
                    if (frame.Time - last.Time > MaxPause) continue;
                    foreach (EntitySnapshot living in last.Entities)
                    {
                        (long, uint) key = (living.ZdoUserID, living.ZdoID);
                        if (living.Kind != 0 || living.IsProjectile || living.Pose == null || living.Pose.Count == 0 || found.ContainsKey(key)
                            || Vector3.Distance(living.Position, body.Position) > MaxDistance
                            || frame.Entities.Exists(entity => (entity.ZdoUserID, entity.ZdoID) == key)) continue;
                        found[key] = found[(body.ZdoUserID, body.ZdoID)] = new DeathHandover(living, last.Time, body, seconds);
                        break;
                    }
                }
            }
            return found;
        }

        /// <summary>Moves the ragdoll's bones from the recorded pose back toward the character's last pose.</summary>
        internal void Blend(Transform root, float time)
        {
            float left = 1f - Mathf.Clamp01((time - Time) / _seconds);
            if (left <= 0f || time < Time) return;
            // The blow moves the body at once, and it settles into the ragdoll's own motion.
            float weight = left * left;
            if (_root != root) Match(root);
            for (int i = 0; i < _bones.Count; i++) _recorded[i] = (_bones[i].Bone.position, _bones[i].Bone.rotation);
            Vector3 position = Living.Position;
            // Parents first: moving a parent moves its children, and each child is then set to its own place.
            for (int i = 0; i < _bones.Count; i++)
            {
                (Transform bone, Vector3 place, Quaternion turn) = _bones[i];
                bone.SetPositionAndRotation(
                    Vector3.Lerp(_recorded[i].Position, position + Living.Rotation * place, weight),
                    Quaternion.Slerp(_recorded[i].Rotation, Living.Rotation * turn, weight));
            }
        }

        /// <summary>Finds each bone of the character in the ragdoll by name, with its place in the last pose relative to the character.</summary>
        private void Match(Transform root)
        {
            _root = root;
            _bones.Clear();
            Vector3 scale = Living.Visual?.Scale ?? Vector3.one;
            Dictionary<string, (Vector3 Position, Quaternion Rotation, Vector3 Scale)> places = new();
            Dictionary<string, (Vector3 Position, Quaternion Rotation)?> names = new();
            List<BonePose> pose = new(Living.Pose!);
            pose.Sort((a, b) => a.Path.Length.CompareTo(b.Path.Length));
            foreach (BonePose bone in pose)
            {
                int cut = bone.Path.LastIndexOf('/');
                (Vector3 Position, Quaternion Rotation, Vector3 Scale) parent = (Vector3.zero, Quaternion.identity, scale);
                if (cut >= 0 && !places.TryGetValue(bone.Path.Substring(0, cut), out parent)) continue;
                (Vector3, Quaternion, Vector3) place = (parent.Position + parent.Rotation * Vector3.Scale(parent.Scale, bone.Position),
                    parent.Rotation * bone.Rotation, Vector3.Scale(parent.Scale, bone.Scale));
                places[bone.Path] = place;
                string name = bone.Path.Substring(cut + 1);
                // A name that two bones share names neither.
                names[name] = names.ContainsKey(name) ? null : (place.Item1, place.Item2);
            }
            HashSet<Transform> skinned = new();
            foreach (SkinnedMeshRenderer renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>())
                foreach (Transform bone in renderer.bones)
                    if (bone != null) skinned.Add(bone);
            foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
                if (skinned.Contains(child) && names.TryGetValue(child.name, out (Vector3 Position, Quaternion Rotation)? place) && place.HasValue)
                    _bones.Add((child, place.Value.Position, place.Value.Rotation));
            // A ragdoll with another skeleton would tear when only a part of it follows the character.
            bool same = skinned.Count > 0 && _bones.Count >= skinned.Count * 0.8f;
            cameraToolsPlugin.TemplateLogger.LogInfo($"[DeathHandover] {root.name}: {_bones.Count} of {skinned.Count} bones match the character{(same ? "" : "; not blended")}");
            if (!same) _bones.Clear();
            _recorded = new (Vector3, Quaternion)[_bones.Count];
        }
    }
}
