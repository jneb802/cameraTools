using HarmonyLib;

namespace cameraTools.Staging
{
    /// <summary>
    /// Fight events of staged actors read from the game: an attack's hit frame, a projectile landing, and a stagger.
    /// Blocked and parried come from HitCapture, which resolves every hit. Actors that are not staged are ignored.
    /// </summary>
    internal static class StageEventPatches
    {
        [HarmonyPatch(typeof(Attack), nameof(Attack.OnAttackTrigger))]
        private static class HitFramePatch
        {
            private static void Postfix(Attack __instance)
            {
                if (StagedActor.Of(__instance.m_character) is StagedActor actor) actor.HitFrame(__instance);
            }
        }

        [HarmonyPatch(typeof(Projectile), nameof(Projectile.OnHit))]
        private static class ProjectileLandsPatch
        {
            private static void Prefix(Projectile __instance)
            {
                if (!__instance.m_didHit && StagedActor.Of(__instance.m_owner) is StagedActor actor) actor.ProjectileLanded();
            }
        }

        // RPC_Stagger runs on the owner and starts a stagger only when the character is not staggering already.
        [HarmonyPatch(typeof(Character), nameof(Character.RPC_Stagger))]
        private static class StaggerPatch
        {
            private static void Prefix(Character __instance)
            {
                if (!__instance.IsStaggering() && StagedActor.Of(__instance) is StagedActor actor) actor.Staggered();
            }
        }
    }
}
