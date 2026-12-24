using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace cameraTools.Replay.Builds
{
    /// <summary>A move file (config/cameraTools/moves/&lt;name&gt;.json): the build and how it flies.</summary>
    public sealed class MoveFile : PathSpec
    {
        public string name = "";
        public SelectSpec select = new();
        /// <summary>[x, y, z] world point the build turns around at its recorded place; the middle of its box when not set.</summary>
        public float[]? pivot;
    }

    /// <summary>
    /// One moving build. The selected objects are never moved: the move draws copies of them under one root and hides the
    /// objects themselves. The copies have meshes, lights, particles and cloth only, so no game script, network object,
    /// support check or collider belongs to them, and the saved world cannot change.
    /// </summary>
    internal sealed class BuildMove
    {
        internal const long User = 0x6275696c64L;

        internal readonly MoveFile File;
        internal readonly BuildPath Path;
        internal readonly ActorTrack Track;
        internal readonly GameObject Root;
        internal readonly Vector3 Pivot;
        internal readonly Bounds Rest;
        internal readonly int Count;

        private sealed class Original
        {
            public long User;
            public uint Id;
            public GameObject? Shown;
            public UndoList Undo = new();
            public List<(Light Light, LightLod? Lod)> Lights = new();
            public Collider[] Colliders = Array.Empty<Collider>();
        }

        private sealed class Lamp
        {
            public Light Light = null!;
            public float Intensity, Flicker, FlickerSpeed, Phase;
        }

        private readonly List<Original> _originals = new();
        private readonly List<Lamp> _lamps = new();
        private readonly List<ParticleSystem> _particles = new();
        private readonly List<Cloth> _cloths = new();
        private readonly List<Material> _materials = new();
        private readonly SkyCover _sky;
        // Each piece's box around the pivot, with the nose toward +Z.
        private readonly List<Bounds> _boxes = new();
        private float _last = float.NaN;
        private bool _stood;

        internal string Name => File.name;
        internal IEnumerable<(long, uint)> Parts => _originals.Select(original => (original.User, original.Id));

        internal BuildMove(MoveFile file, List<BuildPart> parts, uint id, float duration)
        {
            File = file;
            Count = parts.Count;
            _sky = new SkyCover(_materials);
            List<Bounds> bounds = parts.Select(part => Box(part.Object)).ToList();
            Rest = bounds[0];
            foreach (Bounds box in bounds) { Bounds rest = Rest; rest.Encapsulate(box); Rest = rest; }
            if (file.pivot != null && file.pivot.Length != 3) throw new ArgumentException("pivot is [x, y, z]");
            Pivot = file.pivot != null ? new Vector3(file.pivot[0], file.pivot[1], file.pivot[2]) : Rest.center;
            Path = new BuildPath(file, Pivot, duration);
            Quaternion nose = Quaternion.Euler(0f, file.nose, 0f);
            foreach (Bounds box in bounds) _boxes.Add(Turned(box, Pivot, Quaternion.Inverse(nose)));

            // A character track stands at its feet: half the build's height under the pivot, so look height 0.5 is the pivot.
            Track = new ActorTrack
            {
                User = User, Id = id, Kind = ActorTrack.BuildKind, Label = file.name, Height = Rest.size.y,
                Radius = Mathf.Max(Rest.extents.x, Rest.extents.z)
            };
            for (int index = 0; index < Path.Times.Count; index++)
            {
                Track.Times.Add(Path.Times[index]);
                Track.Positions.Add(Path.Positions[index] - Vector3.up * Track.Height * 0.5f);
                Track.Rotations.Add(Path.Rotations[index]);
                Track.Bools.Add(0);
            }

            Root = new GameObject("cameraTools_build_" + file.name);
            try
            {
                // Inactive until every script is off the copies: a script that never wakes cannot run any game code.
                Root.SetActive(false);
                Root.transform.SetPositionAndRotation(Pivot, nose);
                Dictionary<Material, Material> materials = new();
                foreach (BuildPart part in parts) Copy(part, materials);
                Root.SetActive(true);
                // Full detail at every distance: the game drops small pieces far from the camera, which leaves holes in a hull.
                foreach (LODGroup lod in Root.GetComponentsInChildren<LODGroup>()) lod.ForceLOD(0);
                foreach (BuildPart part in parts) _originals.Add(new Original { User = part.User, Id = part.Id });
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // ---------------------------------------------------------------- copies

        private void Copy(BuildPart part, Dictionary<Material, Material> materials)
        {
            GameObject source = part.Object;
            GameObject copy = UnityEngine.Object.Instantiate(source, source.transform.position, source.transform.rotation, Root.transform);
            // The plain prefab name lets a shot's hide list find the copy.
            copy.name = part.Prefab;

            // The copy has the same parts in the same order until the scripts are removed.
            Renderer[] renderers = source.GetComponentsInChildren<Renderer>(true), drawn = copy.GetComponentsInChildren<Renderer>(true);
            for (int index = 0; index < drawn.Length; index++)
            {
                drawn[index].sharedMaterials = drawn[index].sharedMaterials.Select(material => Movable(material, materials)).ToArray();
                if (!renderers[index].HasPropertyBlock()) continue;
                MaterialPropertyBlock block = new();
                renderers[index].GetPropertyBlock(block);
                drawn[index].SetPropertyBlock(block);
            }
            Light[] lights = source.GetComponentsInChildren<Light>(true), copies = copy.GetComponentsInChildren<Light>(true);
            for (int index = 0; index < copies.Length; index++) Steady(lights[index], copies[index]);
            ParticleSystem[] systems = source.GetComponentsInChildren<ParticleSystem>(true), emitters = copy.GetComponentsInChildren<ParticleSystem>(true);
            for (int index = 0; index < emitters.Length; index++)
            {
                ParticleSystem emitter = emitters[index];
                emitter.useAutoRandomSeed = false;
                emitter.randomSeed = (uint)(_particles.Count + 1);
                ParticleSystem.MainModule main = emitter.main;
                main.playOnAwake = systems[index].isPlaying;
                // A flame that is simulated in the world stays behind its lamp when the lamp moves.
                if (main.simulationSpace == ParticleSystemSimulationSpace.World)
                {
                    main.simulationSpace = ParticleSystemSimulationSpace.Custom;
                    main.customSimulationSpace = Root.transform;
                }
                if (main.playOnAwake) _particles.Add(emitter);
            }
            foreach (Cloth cloth in copy.GetComponentsInChildren<Cloth>(true))
            {
                // The cloth hangs and waves as on a build that stands still; at flying speed it would stretch away.
                cloth.worldVelocityScale = 0f;
                cloth.worldAccelerationScale = 0f;
                _cloths.Add(cloth);
            }

            foreach (Joint joint in copy.GetComponentsInChildren<Joint>(true)) UnityEngine.Object.DestroyImmediate(joint);
            foreach (MonoBehaviour script in copy.GetComponentsInChildren<MonoBehaviour>(true).Reverse())
                if (script != null && script is not GlobalWind && !script.GetType().Assembly.GetName().Name.StartsWith("Unity")) UnityEngine.Object.DestroyImmediate(script);
            foreach (Collider collider in copy.GetComponentsInChildren<Collider>(true)) UnityEngine.Object.DestroyImmediate(collider);
            foreach (Rigidbody body in copy.GetComponentsInChildren<Rigidbody>(true)) UnityEngine.Object.DestroyImmediate(body);
            foreach (AudioSource audio in copy.GetComponentsInChildren<AudioSource>(true)) UnityEngine.Object.DestroyImmediate(audio);
        }

        /// <summary>
        /// The piece shader takes black marble's texture and every piece's colour noise from the world position, so both would
        /// slide over a moving build. Set the material the way the game does for the piece in the player's hand.
        /// </summary>
        private Material Movable(Material material, Dictionary<Material, Material> made)
        {
            if (material == null || !material.HasProperty("_TriplanarLocalPos")) return material!;
            if (made.TryGetValue(material, out Material copy)) return copy;
            copy = new Material(material);
            copy.SetFloat("_ValueNoise", 0f);
            copy.SetFloat("_TriplanarLocalPos", 1f);
            _materials.Add(copy);
            return made[material] = copy;
        }

        /// <summary>
        /// The game fades a lamp in and out by distance and flickers it from the game clock. The copy is always lit, and
        /// <see cref="Update"/> flickers it from the replay time.
        /// </summary>
        private void Steady(Light source, Light light)
        {
            // A script on an inactive part has not read its light yet; the light then still has its own values.
            LightLod lod = source.GetComponent<LightLod>();
            if (lod != null && lod.m_light == null) lod = null!;
            if (lod != null && lod.m_lightLod) { light.enabled = true; light.range = lod.m_baseRange; }
            if (lod != null && lod.m_shadowLod) light.shadows = LightShadows.None;
            LightFlicker flicker = source.GetComponent<LightFlicker>();
            Lamp lamp = new() { Light = light, Intensity = light.intensity, Phase = _lamps.Count * 1.7f };
            if (flicker != null && flicker.m_light != null)
            {
                lamp.Intensity = flicker.m_baseIntensity * flicker.m_multiplier;
                lamp.Flicker = flicker.m_reducedFlashing ? 0f : flicker.m_flickerIntensity;
                lamp.FlickerSpeed = flicker.m_flickerSpeed;
                light.transform.localPosition = flicker.m_basePosition;
            }
            _lamps.Add(lamp);
        }

        // ---------------------------------------------------------------- every frame

        internal void Update(float time)
        {
            foreach (Original original in _originals) Hide(original);
            Track.Sample(Mathf.Clamp(time, Track.Start, Track.End), out Vector3 feet, out Quaternion rotation);
            Root.transform.SetPositionAndRotation(feet + Vector3.up * Track.Height * 0.5f, rotation);
            _sky.Draw(Root.transform.position);
            foreach (Lamp lamp in _lamps)
            {
                float phase = lamp.Phase + time * lamp.FlickerSpeed;
                lamp.Light.intensity = lamp.Intensity * (1f + Mathf.Sin(phase) * Mathf.Sin(phase * 0.56436f) * Mathf.Cos(phase * 0.758348f) * lamp.Flicker);
            }
            // A render holds the replay still while it waits for the scene, for a different time each run. Start the particles
            // again when the replay moves on, so each render shows the same flames. A freeze stops the game's time as well.
            if (time == _last) _stood |= Time.timeScale > 0f;
            else
            {
                if (_stood || !(time > _last)) Restart();
                _stood = false;
            }
            _last = time;
        }

        private void Restart()
        {
            foreach (ParticleSystem system in _particles)
            {
                system.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                system.Simulate(3f, false, true);
                system.Play(false);
            }
            foreach (Cloth cloth in _cloths) cloth.ClearTransformMotion();
        }

        /// <summary>
        /// Stops drawing one selected object. A seek or a camera far away makes the game or the replay build the object again,
        /// so the object is looked up on every frame. Renderer.enabled is not used, because shots change it.
        /// </summary>
        private static void Hide(Original original)
        {
            GameObject? shown = ReplayPlayer.Instance.ShownPiece(original.User, original.Id);
            if (shown != original.Shown)
            {
                Restore(original);
                if (shown == null) return;
                original.Shown = shown;
                original.Colliders = shown.GetComponentsInChildren<Collider>(true);
                foreach (Renderer renderer in shown.GetComponentsInChildren<Renderer>(true))
                    if (!renderer.forceRenderingOff)
                        original.Undo.Do(() => renderer.forceRenderingOff = true, () => { if (renderer != null) renderer.forceRenderingOff = false; });
                foreach (Light light in shown.GetComponentsInChildren<Light>(true))
                {
                    bool lit = light.enabled;
                    LightLod lod = light.GetComponent<LightLod>();
                    if (lod != null && lod.enabled) original.Undo.Do(() => lod.enabled = false, () => { if (lod != null) lod.enabled = true; });
                    original.Undo.Do(() => light.enabled = false, () => { if (light != null) light.enabled = lit; });
                    original.Lights.Add((light, lod));
                }
                foreach (AudioSource audio in shown.GetComponentsInChildren<AudioSource>(true))
                    if (!audio.mute) original.Undo.Do(() => audio.mute = true, () => { if (audio != null) audio.mute = false; });
            }
            foreach ((Light light, LightLod? _) in original.Lights) if (light != null && light.enabled) light.enabled = false;
        }

        private static List<Exception> Restore(Original original)
        {
            original.Shown = null;
            original.Lights.Clear();
            original.Colliders = Array.Empty<Collider>();
            return original.Undo.Run();
        }

        /// <summary>Colliders of the hidden objects that are on now.</summary>
        internal IEnumerable<Collider> RestColliders() => _originals.SelectMany(original => original.Colliders).Where(collider => collider != null && collider.enabled);

        // ---------------------------------------------------------------- measures

        /// <summary>True when a point is inside a piece's box, or closer to it than the margin, at a replay time.</summary>
        internal bool Near(Vector3 point, float time, float margin)
        {
            Track.Sample(Mathf.Clamp(time, Track.Start, Track.End), out Vector3 feet, out Quaternion rotation);
            Vector3 local = Quaternion.Inverse(rotation) * (point - feet - Vector3.up * Track.Height * 0.5f);
            if (local.magnitude > (Rest.center - Pivot).magnitude + Rest.extents.magnitude + margin) return false;
            float limit = margin * margin;
            foreach (Bounds box in _boxes) if (box.SqrDistance(local) <= limit) return true;
            return false;
        }

        /// <summary>The smallest height of the build over the terrain between its first and last key, and the first time without loaded terrain.</summary>
        internal (float Gap, float Time, float? Unloaded) Clearance()
        {
            float lowest = float.PositiveInfinity, at = Path.KeyTimes[0];
            for (float time = Path.KeyTimes[0]; time <= Path.KeyTimes[Path.KeyTimes.Length - 1] + 0.001f; time += 0.25f)
            {
                Track.Sample(Mathf.Min(time, Track.End), out Vector3 feet, out Quaternion rotation);
                Vector3 pivot = feet + Vector3.up * Track.Height * 0.5f;
                foreach (Bounds box in _boxes)
                {
                    // The lowest corner of the turned box.
                    Vector3 down = Quaternion.Inverse(rotation) * Vector3.down;
                    Vector3 corner = box.center + new Vector3(Mathf.Sign(down.x) * box.extents.x, Mathf.Sign(down.y) * box.extents.y, Mathf.Sign(down.z) * box.extents.z);
                    float gap = Shots.TerrainClearance.Gap(pivot + rotation * corner);
                    if (float.IsInfinity(gap)) return (lowest, at, time);
                    if (gap < lowest) { lowest = gap; at = time; }
                }
            }
            return (lowest, at, null);
        }

        private static Bounds Box(GameObject piece)
        {
            Bounds? box = null;
            foreach (Renderer renderer in piece.GetComponentsInChildren<Renderer>())
            {
                if (renderer is not (MeshRenderer or SkinnedMeshRenderer) || !renderer.enabled) continue;
                if (box is Bounds bounds) { bounds.Encapsulate(renderer.bounds); box = bounds; }
                else box = renderer.bounds;
            }
            return box ?? new Bounds(piece.transform.position, Vector3.zero);
        }

        /// <summary>The box around a world box after a turn around the pivot, relative to the pivot.</summary>
        private static Bounds Turned(Bounds box, Vector3 pivot, Quaternion turn)
        {
            Bounds result = new(turn * (box.center - pivot), Vector3.zero);
            for (int corner = 0; corner < 8; corner++)
                result.Encapsulate(turn * (box.center - pivot + Vector3.Scale(box.extents, new Vector3((corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1))));
            return result;
        }

        /// <summary>Removes the copies and shows every selected object again.</summary>
        internal void Dispose()
        {
            foreach (Original original in _originals)
                foreach (Exception error in Restore(original)) cameraToolsPlugin.TemplateLogger.LogError($"[BuildMove] {Name}: could not restore a part of {original.User}:{original.Id}: {error}");
            _originals.Clear();
            if (Root != null) UnityEngine.Object.Destroy(Root);
            foreach (Material material in _materials) UnityEngine.Object.Destroy(material);
            _materials.Clear();
            _sky.Dispose();
        }
    }
}
