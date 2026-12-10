using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace cameraTools.Replay
{
    /// <summary>
    /// Whether a fire (Fireplace: campfire, hearth, brazier, sconce, standing torch) burns, read from and written to its
    /// object data the way the game does: it burns when it is switched on and has fuel, or has endless fuel.
    /// </summary>
    internal static class FireState
    {
        private static readonly MethodInfo UpdateState = AccessTools.Method(typeof(Fireplace), "UpdateState");

        /// <summary>From the object data, with the fire's prefab settings (endless fuel).</summary>
        public static bool Burning(Fireplace settings, ZDO zdo) =>
            zdo.GetInt(ZDOVars.s_state, 1) == 1 && (settings.m_infiniteFuel || zdo.GetFloat(ZDOVars.s_fuel, 0f) > 0f);

        public static bool Burning(Fireplace fire) => fire.GetComponent<ZNetView>()?.GetZDO() is ZDO zdo && Burning(fire, zdo);

        /// <summary>The fuel and switch the object data holds now, to put back later.</summary>
        public static (float Fuel, int State)? Read(Fireplace fire) =>
            fire.GetComponent<ZNetView>()?.GetZDO() is ZDO zdo ? (zdo.GetFloat(ZDOVars.s_fuel, 0f), zdo.GetInt(ZDOVars.s_state, 1)) : null;

        /// <summary>
        /// Lights the fire (half its fuel, switched on) or puts it out (no fuel; a fire with endless fuel is switched off)
        /// and shows it at once. effects plays the fire's fuel-added flash and sound, as when a player adds wood.
        /// </summary>
        public static void Set(Fireplace fire, bool burning, bool effects)
        {
            ZNetView view = fire.GetComponent<ZNetView>();
            if (view == null || view.GetZDO() is not ZDO zdo) return;
            if (!view.IsOwner()) view.ClaimOwnership();
            if (fire.m_infiniteFuel) zdo.Set(ZDOVars.s_state, burning ? 1 : 2);
            else
            {
                if (burning && zdo.GetInt(ZDOVars.s_state, 1) != 1) zdo.Set(ZDOVars.s_state, 1);
                zdo.Set(ZDOVars.s_fuel, burning ? Mathf.Max(1f, fire.m_maxFuel * 0.5f) : 0f);
            }
            if (burning && effects) fire.m_fuelAddedEffects.Create(fire.transform.position, fire.transform.rotation);
            UpdateState.Invoke(fire, null);
        }

        /// <summary>Puts back the fuel and switch read with <see cref="Read"/>.</summary>
        public static void Restore(Fireplace fire, (float Fuel, int State) saved)
        {
            ZNetView view = fire.GetComponent<ZNetView>();
            if (view == null || view.GetZDO() is not ZDO zdo) return;
            if (!view.IsOwner()) view.ClaimOwnership();
            zdo.Set(ZDOVars.s_fuel, saved.Fuel);
            zdo.Set(ZDOVars.s_state, saved.State);
            UpdateState.Invoke(fire, null);
        }
    }
}
