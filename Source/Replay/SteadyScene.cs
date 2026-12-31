using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace cameraTools.Replay
{
    /// <summary>
    /// Keeps the picture steady while recorded terrain and objects change in a replay session. The game makes
    /// the grass of a zone again after each terrain change: the new grass gets other random positions, and grass
    /// more than a few metres away grows back from nothing during one second. Both show as flashing grass.
    /// Here one grass plant keeps its position when the ground under its neighbour changes, and new grass has its
    /// full amount at once.
    /// </summary>
    internal static class SteadyScene
    {
        /// <summary>Starts of the names of grass prefabs that the playing shot hides, for example "instanced_vass" for reeds
        /// that stand through a bridge. Grass has no renderer that a shot can switch off.</summary>
        internal static List<string> HiddenGrass = new();

        [HarmonyPatch(typeof(InstanceRenderer), nameof(InstanceRenderer.CustomUpdate))]
        private static class GrassAmountPatch
        {
            private static bool Prefix(InstanceRenderer __instance)
            {
                if (HiddenGrass.Any(name => __instance.name.StartsWith(name, StringComparison.OrdinalIgnoreCase))) return false;
                if (!ReplaySession.Active || !__instance.m_useLod) return true;
                Camera camera = Utils.GetMainCamera();
                if (camera == null) return true;
                Vector3 eye = camera.transform.position, place = __instance.transform.position;
                float distance = __instance.m_useXZLodDistance ? Utils.DistanceXZ(eye, place) : Vector3.Distance(eye, place);
                __instance.m_lodCount = (1f - Utils.LerpStep(__instance.m_lodMinDistance, __instance.m_lodMaxDistance, distance)) * __instance.m_instanceCount;
                __instance.m_firstFrame = false;
                return true;
            }
        }

        /// <summary>The game renews the reflection of the surroundings every three seconds from 5 m above the camera, and each
        /// 64 m square of water changes to the new one at its own moment. Between trees and open land this shows as squares
        /// of green and blue water. From high above the trees the reflection is the sky in every picture.</summary>
        [HarmonyPatch(typeof(ReflectionUpdate), nameof(ReflectionUpdate.UpdateReflection))]
        private static class WaterReflectionPatch
        {
            private static void Prefix(ReflectionUpdate __instance)
            {
                if (ReplaySession.Active) __instance.m_reflectionHeight = 60f;
            }
        }

        /// <summary>The game shows the ground in detail only in the zones near the camera. Behind that it is a coarse picture
        /// without roads, and a far hill changes in one frame when the camera comes near. A replay session simulates nothing,
        /// so it uses the largest simulation distance of the game's settings.</summary>
        [HarmonyPatch(typeof(ZNet), nameof(ZNet.GetSyncedSimulationDistance))]
        private static class FarGroundPatch
        {
            private static void Postfix(ref SimulationDistance __result)
            {
                if (ReplaySession.Active) __result = new SimulationDistance(5, 2);
            }
        }

        /// <summary>Snow, rain and motes fall close around the camera. One that passes directly before the lens fills a large
        /// part of the picture for one or two frames and looks like a flash. This limits the size on the screen.</summary>
        [HarmonyPatch(typeof(EnvMan), nameof(EnvMan.SetParticleArrayEnabled))]
        private static class WeatherSizePatch
        {
            private static void Postfix(GameObject[] psystems, bool enabled)
            {
                if (!enabled || !ReplaySession.Active) return;
                foreach (GameObject weather in psystems)
                    foreach (ParticleSystemRenderer renderer in weather.GetComponentsInChildren<ParticleSystemRenderer>(true))
                        renderer.maxParticleSize = Mathf.Min(renderer.maxParticleSize, renderer.renderMode == ParticleSystemRenderMode.Stretch ? 0.12f : 0.008f);
            }
        }

        /// <summary>The same limit for the leaves that fall from trees.</summary>
        [HarmonyPatch(typeof(ZNetScene), nameof(ZNetScene.CreateObject))]
        private static class LeafSizePatch
        {
            private static void Postfix(GameObject __result)
            {
                if (!ReplaySession.Active || __result == null || __result.GetComponent<TreeBase>() == null) return;
                foreach (ParticleSystemRenderer renderer in __result.GetComponentsInChildren<ParticleSystemRenderer>(true))
                    renderer.maxParticleSize = Mathf.Min(renderer.maxParticleSize, 0.015f);
            }
        }

        /// <summary>The plants that stand in a grass patch, as kind and number: the part of the full size that each has, and
        /// the replay time at which the ground was last flat enough for it.</summary>
        internal sealed class Plants : Dictionary<(int Kind, int Index), (float Size, float FlatAt)>
        {
            internal readonly float Time = ReplayPlayer.Instance.PlaybackTime;
        }

        internal static readonly Dictionary<Vector2Int, Plants> Standing = new();
        private const float SteepSeconds = 1f, PlantSeconds = 0.3f;

        /// <summary>The game's own grass rules (ClutterSystem.GenerateVegPatch) with three differences. Every plant
        /// takes all its random values first, so a plant that is left out does not move the plants after it. A plant that
        /// stands leaves only when the ground stays steep: it is steep for a moment while a recorded change moves along it.
        /// After a change of the ground a plant grows or shrinks in a short time.</summary>
        [HarmonyPatch(typeof(ClutterSystem), nameof(ClutterSystem.GenerateVegPatch))]
        private static class GrassPlacePatch
        {
            private static bool Prefix(ClutterSystem __instance, Vector2Int patchID, float size, ref ClutterSystem.PatchData? __result)
            {
                if (!ReplaySession.Active) return true;
                __result = Generate(__instance, patchID, size);
                return false;
            }
        }

        private static ClutterSystem.PatchData? Generate(ClutterSystem system, Vector2Int patchID, float width)
        {
            Vector3 center = system.GetVegPatchCenter(patchID);
            float half = width / 2f;
            Heightmap.Biome biomes = system.GetPatchBiomes(center, half);
            if (biomes == Heightmap.Biome.None) return null;
            UnityEngine.Random.State state = UnityEngine.Random.state;
            ClutterSystem.PatchData patch = system.AllocatePatch();
            patch.center = center;
            Plants standing = new();
            Plants? stood = system.m_patches.ContainsKey(patchID) && Standing.TryGetValue(patchID, out Plants before) ? before : null;
            // While the replay stands still, as before the first picture of a render, the grass takes its final state at once.
            if (stood != null && standing.Time == stood.Time) stood = null;
            // A patch rests while its ground does not change, so the first step after that is one short one.
            float passed = stood == null ? 0f : Mathf.Clamp(standing.Time - stood.Time, 0f, 0.05f);
            bool changing = false;
            Standing[patchID] = standing;
            for (int kind = 0; kind < system.m_clutter.Count; kind++)
            {
                ClutterSystem.Clutter clutter = system.m_clutter[kind];
                if (!clutter.m_enabled || (biomes & clutter.m_biome) == Heightmap.Biome.None) continue;
                InstanceRenderer? renderer = null;
                UnityEngine.Random.InitState(patchID.x * (patchID.y * 1374) + kind * 9321);
                Vector3 fractalOffset = new(clutter.m_fractalOffset, 0f, 0f);
                float flattest = Mathf.Cos(Mathf.Deg2Rad * clutter.m_maxTilt), steepest = Mathf.Cos(Mathf.Deg2Rad * clutter.m_minTilt);
                int amount = system.m_quality switch
                {
                    ClutterSystem.Quality.Low => clutter.m_amount / 4,
                    ClutterSystem.Quality.Med => clutter.m_amount / 2,
                    _ => clutter.m_amount
                };
                amount = (int)(amount * system.m_amountScale);
                for (int index = 0; index < amount; index++)
                {
                    Vector3 place = new(UnityEngine.Random.Range(center.x - half, center.x + half), 0f, UnityEngine.Random.Range(center.z - half, center.z + half));
                    float turn = UnityEngine.Random.Range(0, 360);
                    float lift = UnityEngine.Random.Range(-clutter.m_randomOffset, clutter.m_randomOffset);
                    float scale = UnityEngine.Random.Range(clutter.m_scaleMin, clutter.m_scaleMax);
                    if (clutter.m_inForest)
                    {
                        float forest = WorldGenerator.GetForestFactor(place);
                        if (forest < clutter.m_forestTresholdMin || forest > clutter.m_forestTresholdMax) continue;
                    }
                    if (clutter.m_fractalScale > 0f)
                    {
                        float fractal = Utils.Fbm(place * 0.01f * clutter.m_fractalScale + fractalOffset, 3, 1.6f, 0.7f);
                        if (fractal < clutter.m_fractalTresholdMin || fractal > clutter.m_fractalTresholdMax) continue;
                    }
                    if (!system.GetGroundInfo(place, out Vector3 point, out Vector3 normal, out Heightmap map, out Heightmap.Biome biome) || (clutter.m_biome & biome) == Heightmap.Biome.None) continue;
                    (float Size, float FlatAt) plant = default;
                    bool stands = stood != null && stood.TryGetValue((kind, index), out plant);
                    if (!stands) plant = (stood == null ? 1f : 0f, float.MinValue);
                    if (normal.y >= flattest && normal.y <= steepest) plant.FlatAt = standing.Time;
                    bool fits = standing.Time - plant.FlatAt <= SteepSeconds && Fits(system, clutter, map, place, point);
                    if (!fits && !stands) continue;
                    if (stood != null) plant.Size = Mathf.MoveTowards(plant.Size, fits ? 1f : 0f, passed / PlantSeconds);
                    if (!fits && plant.Size <= 0f) continue;
                    changing |= !fits || plant.Size < 1f;
                    standing[(kind, index)] = plant;
                    float size = Mathf.Max(0.02f, Mathf.SmoothStep(0f, 1f, plant.Size));
                    if (clutter.m_snapToWater) point.y = system.m_waterLevel;
                    point.y += lift;
                    Quaternion rotation = clutter.m_terrainTilt ? Quaternion.AngleAxis(turn, normal) : Quaternion.Euler(0f, turn, 0f);
                    if (!clutter.m_instanced)
                    {
                        GameObject single = UnityEngine.Object.Instantiate(clutter.m_prefab, point, rotation, system.m_grassRoot.transform);
                        single.transform.localScale *= size;
                        patch.m_objects.Add(single);
                        continue;
                    }
                    if (renderer == null)
                    {
                        GameObject holder = UnityEngine.Object.Instantiate(clutter.m_prefab, center, Quaternion.identity, system.m_grassRoot.transform);
                        renderer = holder.GetComponent<InstanceRenderer>();
                        renderer.m_lodMaxDistance = Mathf.Min(renderer.m_lodMaxDistance, system.m_distance - system.m_grassPatchSize / 2f);
                        patch.m_objects.Add(holder);
                    }
                    renderer.AddInstance(point, rotation, scale * size);
                }
            }
            UnityEngine.Random.state = state;
            if (changing) patch.m_reset = system.m_forceRebuild = true;
            return patch;
        }

        /// <summary>The game's rules that a change of the ground can break, without the slope.</summary>
        private static bool Fits(ClutterSystem system, ClutterSystem.Clutter clutter, Heightmap map, Vector3 place, Vector3 point)
        {
            float altitude = point.y - system.m_waterLevel;
            if (altitude < clutter.m_minAlt || altitude > clutter.m_maxAlt) return false;
            if (clutter.m_minOceanDepth != clutter.m_maxOceanDepth)
            {
                float depth = map.GetOceanDepth(place);
                if (depth < clutter.m_minOceanDepth || depth > clutter.m_maxOceanDepth) return false;
            }
            if (clutter.m_minVegetation != clutter.m_maxVegetation)
            {
                float vegetation = map.GetVegetationMask(point);
                if (vegetation > clutter.m_maxVegetation || vegetation < clutter.m_minVegetation) return false;
            }
            if (clutter.m_onCleared && clutter.m_onUncleared) return true;
            bool cleared = map.IsCleared(point);
            return cleared ? clutter.m_onCleared : clutter.m_onUncleared;
        }
    }

    /// <summary>
    /// For shots with softAppearance: objects that appear or go grow to their size or shrink to nothing in a short
    /// time, in place of a jump from one frame to the next. Objects that were there from the start are not touched.
    /// </summary>
    internal sealed class SoftAppearance
    {
        internal const float GrowSeconds = 0.3f, ShrinkSeconds = 0.6f;
        internal static SoftAppearance? Current;
        internal static bool Enabled;

        private readonly HashSet<ZDOID> _expected = new();
        private readonly List<(GameObject Object, Vector3 Scale, float Start)> _growing = new();
        private readonly List<(ZDOID Id, GameObject Object, Vector3 Scale, float Start)> _shrinking = new();
        private float _time;

        internal static bool StandsStill(GameObject shown) => shown.GetComponent<Character>() == null && shown.GetComponent<ItemDrop>() == null;

        internal void Expect(ZDOID id) => _expected.Add(id);

        /// <summary>An object that leaves while it still grows shrinks from the size it has now.</summary>
        internal void Shrink(ZDOID id, GameObject shown, float time)
        {
            Vector3 scale = shown.transform.localScale;
            float grown = 1f;
            int index = _growing.FindIndex(entry => entry.Object == shown);
            if (index >= 0)
            {
                scale = _growing[index].Scale;
                grown = Mathf.Clamp01((time - _growing[index].Start) / GrowSeconds);
                _growing.RemoveAt(index);
            }
            _shrinking.Add((id, shown, scale, time - (1f - grown) * ShrinkSeconds));
        }

        /// <summary>An object that comes back while it still shrinks grows again from the size it has now.</summary>
        internal void Keep(ZDOID id)
        {
            for (int index = _shrinking.Count - 1; index >= 0; index--)
            {
                (ZDOID shrinking, GameObject shown, Vector3 scale, float start) = _shrinking[index];
                if (shrinking != id) continue;
                float left = 1f - Mathf.Clamp01((_time - start) / ShrinkSeconds);
                _growing.Add((shown, scale, _time - left * GrowSeconds));
                _shrinking.RemoveAt(index);
            }
        }

        internal void Update(float time)
        {
            _time = time;
            for (int index = _growing.Count - 1; index >= 0; index--)
            {
                (GameObject shown, Vector3 scale, float start) = _growing[index];
                float part = Mathf.Clamp01((time - start) / GrowSeconds);
                if (shown != null) shown.transform.localScale = scale * Mathf.Max(0.02f, Mathf.SmoothStep(0f, 1f, part));
                if (shown == null || part >= 1f) _growing.RemoveAt(index);
            }
            for (int index = _shrinking.Count - 1; index >= 0; index--)
            {
                (ZDOID id, GameObject shown, Vector3 scale, float start) = _shrinking[index];
                float part = Mathf.Clamp01((time - start) / ShrinkSeconds);
                if (shown != null) shown.transform.localScale = scale * Mathf.Max(0.02f, 1f - Mathf.SmoothStep(0f, 1f, part));
                if (shown != null && part < 1f) continue;
                ZDOMan.instance.HandleDestroyedZDO(id);
                _shrinking.RemoveAt(index);
            }
        }

        /// <summary>A seek shows the finished state at once.</summary>
        internal void Finish()
        {
            _expected.Clear();
            foreach ((GameObject shown, Vector3 scale, float _) in _growing) if (shown != null) shown.transform.localScale = scale;
            _growing.Clear();
            foreach ((ZDOID id, GameObject shown, Vector3 scale, float _) in _shrinking)
            {
                if (shown != null) shown.transform.localScale = scale;
                ZDOMan.instance.HandleDestroyedZDO(id);
            }
            _shrinking.Clear();
        }

        // The game makes the object of a new ZDO some frames later, so the growth starts when the object exists.
        [HarmonyPatch(typeof(ZNetScene), nameof(ZNetScene.CreateObject))]
        private static class CreatedPatch
        {
            private static void Postfix(ZDO zdo, GameObject __result)
            {
                if (Current == null || __result == null || !Current._expected.Remove(zdo.m_uid)) return;
                // A character takes its weapons in hand while it is made: a small body would give them a giant size.
                if (!StandsStill(__result)) return;
                Vector3 scale = __result.transform.localScale;
                Current._growing.Add((__result, scale, Current._time));
                __result.transform.localScale = scale * 0.02f;
            }
        }
    }
}
