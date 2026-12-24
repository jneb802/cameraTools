using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CaptureArmorNames
{
    // Use: only in a capture profile on a Mac that has ShaderHelperForMac and Southsil Armor. Not for a release.
    // Remove: when ShaderHelperForMac no longer matches a mod's material to a vanilla material by name alone, and the mod's
    // red carpet cloth (bearchest, bearlegs) is solid without this plugin.
    // Reason: some of the armor uses the names and the shader of vanilla carpets. The vanilla carpet shader leaves out each
    // part of the texture whose alpha is below _Cutoff. The armor's carpet textures use alpha for something else, so about
    // 90 % of the cloth is not drawn.
    // Rule for every material of the mod's items: a material with the carpet shader gets no cutoff, and a material with the
    // Standard shader gets a name that no vanilla material has, so that it keeps its shader.
    [BepInPlugin("odin.capture.armornames", "CaptureArmorNames", "0.2.0")]
    [BepInDependency(ArmorMod)]
    public class Plugin : BaseUnityPlugin
    {
        private const string ArmorMod = "southsil.SouthsilArmor";
        private const string Prefix = "southsil_";
        private const string CarpetShader = "Custom/Rug";
        private static readonly int Cutoff = Shader.PropertyToID("_Cutoff");
        private static BepInEx.Logging.ManualLogSource Log;

        private void Awake()
        {
            Log = Logger;
            new Harmony("odin.capture.armornames").PatchAll();
        }

        private static void Correct(string when)
        {
            HashSet<Material> seen = new HashSet<Material>();
            int items = 0, renamed = 0;
            List<string> carpets = new List<string>();
            // The mod keeps its items in its own copy of the ItemManager library.
            Type item = Chainloader.PluginInfos[ArmorMod].Instance.GetType().Assembly.GetType("ItemManager.Item", true);
            foreach (object entry in (IEnumerable)AccessTools.Field(item, "registeredItems").GetValue(null))
            {
                GameObject prefab = (GameObject)AccessTools.Field(item, "Prefab").GetValue(entry);
                if (prefab == null) continue;
                items++;
                foreach (Renderer renderer in prefab.GetComponentsInChildren<Renderer>(true))
                {
                    if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer)) continue;
                    foreach (Material material in renderer.sharedMaterials)
                    {
                        if (material == null || material.shader == null || !seen.Add(material)) continue;
                        bool standard = material.shader.name == "Standard";
                        if (material.shader.name == CarpetShader)
                        {
                            carpets.Add(material.name);
                            material.SetFloat(Cutoff, 0f);
                        }
                        if (!standard || material.name.StartsWith(Prefix)) continue;
                        material.name = Prefix + material.name;
                        renamed++;
                    }
                }
            }
            Log.LogInfo($"{when}: {items} items, {seen.Count} materials, {renamed} renamed; carpets: {string.Join(", ", carpets)}");
        }

        [HarmonyPatch(typeof(ObjectDB), nameof(ObjectDB.CopyOtherDB))]
        private static class CopyPatch { [HarmonyPriority(Priority.First)] private static void Postfix() => Correct("CopyOtherDB"); }

        [HarmonyPatch(typeof(ZNetScene), "Awake")]
        private static class ScenePatch { [HarmonyPriority(Priority.First)] private static void Postfix() => Correct("ZNetScene"); }
    }
}
