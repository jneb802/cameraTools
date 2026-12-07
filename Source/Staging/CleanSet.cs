using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using cameraTools.Replay;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// What a take must not start with: objects an earlier take left in the set. A hatching chest (EggHatch) leaves
    /// debris for 5 s and a creature spawner that lasts; both get the chest's take tag, or <see cref="HatchTake"/>
    /// when the chest had none, so a scene's clear removes them like any other tagged object.
    /// </summary>
    internal static class CleanSet
    {
        /// <summary>Take tag of what an untagged chest left when it hatched.</summary>
        public const string HatchTake = "hatch";
        private static string? _hatchTake;
        private static HashSet<int>? _hatchDebris;

        /// <summary>
        /// Objects in the set that an earlier take left: any tagged object that is not one of this run's own
        /// actors and props, chest debris, and creatures, ragdolls and dropped items that are not staged. With
        /// <paramref name="tagsOnly"/> (a scene that does not clear, such as a walk through a lived-in base), only tagged
        /// objects and chest debris count: the base's own animals and the food laid out on its tables belong to the set.
        /// </summary>
        public static List<string> Leftovers(Vector3 centre, float radius, ICollection<GameObject> own, bool tagsOnly)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            List<string> found = new();
            foreach (ZNetView view in ZNetScene.instance.m_instances.Values)
            {
                if (view == null || !view.IsValid() || own.Contains(view.gameObject)) continue;
                Vector3 at = view.transform.position;
                if (Vector3.Distance(at, centre) > radius) continue;
                Character? character = view.GetComponent<Character>();
                if (character != null && (character.IsPlayer() || character.GetComponent<StagedActor>() != null)) continue;
                string take = view.GetZDO().GetString(StageRunner.TakeKey);
                string? kind = take.Length > 0 ? $"take={take}"
                    : HatchDebris.Contains(view.GetZDO().GetPrefab()) ? "chest_debris"
                    : tagsOnly ? null
                    : character != null ? "creature"
                    : view.GetComponent<Ragdoll>() != null ? "ragdoll"
                    : ReplayRecorder.LooseDrop(view) != null ? "drop"
                    : null;
                if (kind != null)
                    found.Add($"leftover {Utils.GetPrefabName(view.gameObject)} {kind} at={at.x.ToString("F1", ci)},{at.y.ToString("F1", ci)},{at.z.ToString("F1", ci)}");
            }
            return found;
        }

        /// <summary>Prefabs of every hatch effect, such as the lid and stones of a crypt chest.</summary>
        private static HashSet<int> HatchDebris => _hatchDebris ??= new HashSet<int>(ZNetScene.instance.m_prefabs
            .Where(prefab => prefab != null)
            .Select(prefab => prefab.GetComponent<EggHatch>())
            .Where(hatch => hatch != null && hatch.m_hatchEffect?.m_effectPrefabs != null)
            .SelectMany(hatch => hatch.m_hatchEffect.m_effectPrefabs)
            .Where(effect => effect.m_prefab != null)
            .Select(effect => effect.m_prefab.name.GetStableHashCode()));

        [HarmonyPatch(typeof(EggHatch), nameof(EggHatch.Hatch))]
        private static class HatchPatch
        {
            private static void Prefix(EggHatch __instance)
            {
                ZDO? zdo = __instance.GetComponent<ZNetView>()?.GetZDO();
                string take = zdo?.GetString(StageRunner.TakeKey) ?? "";
                _hatchTake = take.Length > 0 ? take : HatchTake;
            }

            private static void Finalizer() => _hatchTake = null;
        }

        [HarmonyPatch(typeof(ZDOMan), nameof(ZDOMan.CreateNewZDO), typeof(Vector3), typeof(int))]
        private static class HatchObjectPatch
        {
            // The hatch effect and the spawner are created inside EggHatch.Hatch.
            private static void Postfix(ZDO __result)
            {
                if (_hatchTake != null && __result != null) __result.Set(StageRunner.TakeKey, _hatchTake);
            }
        }
    }
}
