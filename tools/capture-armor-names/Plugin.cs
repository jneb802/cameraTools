using System.Collections.Generic;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace CaptureArmorNames
{
    // Use: only in a capture profile on a Mac that has ShaderHelperForMac and Southsil Armor. Not for a release.
    // Remove: when ShaderHelperForMac no longer matches a mod's material to a vanilla material by name alone.
    // Reason: the blue skirt of Heavy Fenrir uses the vanilla material name 'juteblue_carpet_l2'. After the first equip the
    // helper gives it the vanilla carpet shader, and most of the skirt is not drawn. A name of its own prevents that.
    [BepInPlugin("odin.capture.armornames", "CaptureArmorNames", "0.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        private static readonly HashSet<string> Names = new HashSet<string> { "juteblue_carpet_l2", "jute_carpet" };
        private static BepInEx.Logging.ManualLogSource Log;

        private void Awake()
        {
            Log = Logger;
            new Harmony("odin.capture.armornames").PatchAll();
            Rename("Awake");
        }

        private static void Rename(string when)
        {
            foreach (Material material in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (!Names.Contains(material.name) || material.shader == null || material.shader.name != "Standard") continue;
                Log.LogInfo($"{when}: renamed '{material.name}' ({material.shader.name})");
                material.name = "southsil_" + material.name;
            }
        }

        [HarmonyPatch(typeof(ObjectDB), nameof(ObjectDB.CopyOtherDB))]
        private static class CopyPatch { [HarmonyPriority(Priority.First)] private static void Postfix() => Rename("CopyOtherDB"); }

        [HarmonyPatch(typeof(ZNetScene), "Awake")]
        private static class ScenePatch { [HarmonyPriority(Priority.First)] private static void Postfix() => Rename("ZNetScene"); }
    }
}
