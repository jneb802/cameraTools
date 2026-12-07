using HarmonyLib;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// Debug fly takes its up and down from the keyboard (Jump and LeftControl), which a staged player does not press.
    /// For a player on a flying walk (StagedActor.FlyHeight) this sets the vertical speed toward that height instead.
    /// </summary>
    [HarmonyPatch(typeof(Character), "UpdateDebugFly")]
    internal static class StageFlyPatch
    {
        private const float Gain = 3f;

        private static void Postfix(Character __instance)
        {
            if (__instance != Player.m_localPlayer || StageRunner.Instance?.Find(StageRunner.PlayerId) is not StagedActor actor) return;
            if (actor.FlyHeight is not float height) return;
            Rigidbody body = __instance.m_body;
            float speed = Character.m_debugFlySpeed;
            Vector3 velocity = body.linearVelocity;
            velocity.y = Mathf.Clamp((height - __instance.transform.position.y) * Gain, -speed, speed);
            body.linearVelocity = velocity;
        }
    }
}
