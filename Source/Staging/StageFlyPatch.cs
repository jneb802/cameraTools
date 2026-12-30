using HarmonyLib;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// Debug fly takes its up and down from the keyboard (Jump and LeftControl), which a staged player does not press.
    /// For a player on a flying walk (StagedActor.FlyHold) this sets the vertical speed toward that height instead.
    /// </summary>
    [HarmonyPatch(typeof(Character), "UpdateDebugFly")]
    internal static class StageFlyPatch
    {
        private const float Gain = 3f;

        private static void Postfix(Character __instance)
        {
            if (__instance != Player.m_localPlayer || StageRunner.Instance?.Find(StageRunner.PlayerId) is not StagedActor actor) return;
            if (actor.FlyHold is not float height) return;
            Rigidbody body = __instance.m_body;
            float speed = Character.m_debugFlySpeed;
            Vector3 velocity = body.linearVelocity;
            velocity.y = Mathf.Clamp((height - __instance.transform.position.y) * Gain, -speed, speed);
            body.linearVelocity = velocity;
        }
    }

    /// <summary>
    /// The game moves a flying creature only through its AI, which picks its own height. A staged creature in the air
    /// goes where its step says (StagedActor.FlyVelocity), with a soft start and stop.
    /// </summary>
    [HarmonyPatch(typeof(Character), "UpdateFlying")]
    internal static class StageCreatureFlyPatch
    {
        /// <summary>m/s of speed change in one second.</summary>
        private const float Acceleration = 60f;

        private static void Prefix(Character __instance, out Vector3 __state) => __state = __instance.m_currentVel;

        private static void Postfix(Character __instance, float dt, Vector3 __state)
        {
            if (__instance.m_baseAI == null || StagedActor.Of(__instance.m_baseAI)?.FlyVelocity is not Vector3 wanted) return;
            __instance.m_currentVel = Vector3.MoveTowards(__state, wanted, Acceleration * dt);
            __instance.m_body.linearVelocity = __instance.m_currentVel;
        }
    }
}
