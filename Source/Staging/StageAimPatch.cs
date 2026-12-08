using HarmonyLib;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// A staged player's thrown or shot projectile flies to its target. The game aims a player's projectile along the
    /// look direction, which the camera sets, and adds a random spread; neither hits a small or moving target from a
    /// running jump. For a staged attack with 'toward', the aim leads the target's motion and lifts for the
    /// projectile's gravity, and the spread is off, so the take shows a hit every time.
    /// </summary>
    internal static class StageAimPatch
    {
        private static bool Aims(Attack attack, out StagedActor actor, out StageTarget target)
        {
            actor = null!;
            target = null!;
            if (attack.m_attackProjectile == null || StagedActor.Of(attack.m_character) is not StagedActor staged) return false;
            if (!staged.IsPlayer || staged.Mode != StageMode.Attack || staged.Action?.Toward is not StageTarget toward) return false;
            actor = staged;
            target = toward;
            return true;
        }

        [HarmonyPatch(typeof(Attack), nameof(Attack.FireProjectileBurst))]
        private static class NoSpreadPatch
        {
            private static void Prefix(Attack __instance)
            {
                if (!Aims(__instance, out _, out _)) return;
                __instance.m_projectileAccuracy = 0f;
                __instance.m_projectileAccuracyMin = 0f;
                __instance.m_randomVelocity = false;
            }
        }

        [HarmonyPatch(typeof(Attack), nameof(Attack.GetProjectileSpawnPoint))]
        private static class LeadPatch
        {
            private static void Postfix(Attack __instance, Vector3 spawnPoint, ref Vector3 aimDir)
            {
                if (!Aims(__instance, out StagedActor actor, out StageTarget target)) return;
                Projectile? projectile = __instance.m_attackProjectile.GetComponent<Projectile>();
                float gravity = projectile != null ? projectile.m_gravity : 0f;
                float speed = Mathf.Max(1f, __instance.m_projectileVel);
                Vector3 goal = target.AimPoint();
                Vector3 velocity = target.Character is Character moving ? moving.GetVelocity() : Vector3.zero;
                // Solve the flight time a few times: where the target will be, plus the height gravity takes away.
                Vector3 aimPoint = goal;
                float time = 0f;
                for (int i = 0; i < 4; i++)
                {
                    time = Vector3.Distance(spawnPoint, goal + velocity * time) / speed;
                    aimPoint = goal + velocity * time + Vector3.up * (0.5f * gravity * time * time);
                }
                aimDir = (aimPoint - spawnPoint).normalized;
                StageRunner.Instance?.Log(actor, $"aimed at {target.Name} {Vector3.Distance(spawnPoint, goal):F1} m away, flight {time:F2} s, lift {0.5f * gravity * time * time:F2} m");
            }
        }
    }
}
