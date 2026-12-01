using System;
using System.Collections.Generic;
using UnityEngine;

namespace cameraTools
{
    /// <summary>
    /// Hides the renderers of scene objects by name near the camera, for clean shots
    /// (for example the ForceField dome that trader locations copy from Haldor's camp).
    /// Only drawing is turned off on this client: colliders, effect areas and saved data are unchanged.
    /// </summary>
    internal static class HideCommands
    {
        internal static readonly string[] Reference =
        {
            "ct_hide <name> [radius=80] - stop drawing objects whose name starts with <name> within radius of the camera (this client only; rerun after new areas load).",
            "ct_hide show - draw everything ct_hide hid again. ct_hide status - how many renderers are hidden."
        };

        private static readonly List<Renderer> Hidden = new List<Renderer>();

        internal static void Register()
        {
            new Terminal.ConsoleCommand("ct_hide", "Hide objects by name near the camera: ct_hide <name> [radius=80] | show | status", args =>
            {
                try { args.Context.AddString("OK: " + Run(args)); }
                catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
            });
        }

        private static string Run(Terminal.ConsoleEventArgs args)
        {
            string first = CommandText.Arg(args, 1, "ct_hide <name> [radius=80] | show | status");
            string action = first.ToLowerInvariant();
            Hidden.RemoveAll(renderer => renderer == null);
            if (action == "status") return $"hidden={Hidden.Count}";
            if (action == "show")
            {
                int shown = 0;
                foreach (Renderer renderer in Hidden)
                {
                    renderer.enabled = true;
                    shown++;
                }
                Hidden.Clear();
                return $"shown={shown} hidden=0";
            }

            float radius = args.Length > 2 ? CommandText.Number(args[2], 1f, 5000f, "Radius") : 80f;
            Camera camera = Utils.GetMainCamera() ?? throw new InvalidOperationException("GameCamera is not ready.");
            Vector3 center = camera.transform.position;
            int objects = 0;
            int renderers = 0;
            foreach (Transform transform in UnityEngine.Object.FindObjectsOfType<Transform>())
            {
                if (!transform.name.StartsWith(first, StringComparison.OrdinalIgnoreCase)) continue;
                if (Vector3.Distance(transform.position, center) > radius) continue;
                objects++;
                foreach (Renderer renderer in transform.GetComponentsInChildren<Renderer>(true))
                {
                    if (!renderer.enabled) continue;
                    renderer.enabled = false;
                    Hidden.Add(renderer);
                    renderers++;
                }
            }
            return $"name={first} radius={radius:F0} objects={objects} renderers={renderers} hidden={Hidden.Count}";
        }
    }
}
