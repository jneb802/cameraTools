using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using UnityEngine;

namespace cameraTools.Staging
{
    /// <summary>
    /// Renders one build piece alone, with the game's own shaders, sun and ambient light, to a PNG with a transparent
    /// background. The piece is made without a ZDO high above the player, and a separate camera renders it twice, over
    /// black and over white: the difference gives exact alpha, also on anti-aliased edges and cut-out thatch.
    /// </summary>
    internal static class PieceRender
    {
        private const string Usage = "ct_piece_render <prefab> [views=iso,front,top] [size=1024] [yaw=-32] [pitch=24] [light=-15] [lift=200]";
        private const string UnitUsage = "ct_unit_render <unit file> [light=-15] [lift=200]";

        internal static void Register()
        {
            new Terminal.ConsoleCommand("ct_piece_render", "Render a build piece to a transparent PNG: " + Usage, args =>
            {
                try
                {
                    foreach (string line in Run(args)) args.Context.AddString(line);
                }
                catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
            }, isCheat: false);
            new Terminal.ConsoleCommand("ct_unit_render", "Render a group of build pieces to transparent PNGs: " + UnitUsage, args =>
            {
                try
                {
                    foreach (string line in RunUnit(args)) args.Context.AddString(line);
                }
                catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
            }, isCheat: false);
        }

        /// <summary>A unit file (the odin build guide unit_files.py format, also read by the Unity OdinTools.UnitRender).</summary>
        private sealed class UnitFile
        {
            public string name = "unit";
            public float frameYaw;
            public string[] views = { "front", "top" };
            public int longSide = 2048;
            public UnitPiece[] pieces = Array.Empty<UnitPiece>();
        }

        private sealed class UnitPiece
        {
            public string prefab = "";
            public float[] pos = new float[3];
            public float[] rot = { 0f, 0f, 0f, 1f };
        }

        /// <summary>
        /// Renders a unit (pieces with blueprint positions and rotations) with the game's shaders and sun, in
        /// orthographic views along the building's own axes (frameYaw), to transparent PNGs. It writes
        /// &lt;name&gt;_&lt;view&gt;.png and &lt;name&gt;.json (width, height, pxPerMetre, marginMetres, widthMetres, heightMetres per
        /// view) next to the unit file. A relative path is read from BepInEx/config/cameraTools/units.
        /// </summary>
        private static IEnumerable<string> RunUnit(Terminal.ConsoleEventArgs args)
        {
            string path = CommandText.Arg(args, 1, UnitUsage);
            Dictionary<string, string> opts = args.Args.Skip(2).Select(a => a.Split(new[] { '=' }, 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0].ToLowerInvariant(), p => p[1]);
            float lightYaw = Float(opts, "light", -15f), lift = Float(opts, "lift", 200f);
            if (!Path.IsPathRooted(path)) path = Path.Combine(BepInEx.Paths.ConfigPath, "cameraTools", "units", path);
            UnitFile unit = JsonConvert.DeserializeObject<UnitFile>(File.ReadAllText(path)) ?? throw new ArgumentException("empty unit file " + path);
            if (unit.pieces.Length == 0) throw new ArgumentException("the unit has no pieces");
            if (ZNetScene.instance == null || Player.m_localPlayer == null) throw new InvalidOperationException("enter a world first");
            Light? sun = EnvMan.instance != null ? EnvMan.instance.m_dirLight : null;
            float sunFrom = sun != null ? Quaternion.LookRotation(-sun.transform.forward).eulerAngles.y : 0f;
            // The front camera stands on the unit's -Z side: turn the unit so the sun stands `light` degrees around from it.
            Quaternion turn = Quaternion.Euler(0f, sunFrom - (180f + lightYaw), 0f);
            Quaternion frame = turn * Quaternion.Euler(0f, -unit.frameYaw, 0f);
            Vector3 centre = Vector3.zero;
            foreach (UnitPiece p in unit.pieces) centre += new Vector3(p.pos[0], p.pos[1], p.pos[2]);
            centre /= unit.pieces.Length;
            Vector3 at = Player.m_localPlayer.transform.position + Vector3.up * lift;
            List<GameObject> made = new();
            bool fog = RenderSettings.fog;
            GameObject camGo = new("cameraTools unit render");
            RenderTexture? rt = null;
            List<string> lines = new();
            List<string> meta = new();
            bool wasDisabled = ZNetView.m_forceDisableInit;
            try
            {
                ZNetView.m_forceDisableInit = true;
                try
                {
                    foreach (UnitPiece p in unit.pieces)
                    {
                        GameObject prefab = ZNetScene.instance.GetPrefab(p.prefab) ?? throw new ArgumentException("no prefab " + p.prefab);
                        Vector3 pos = at + frame * (new Vector3(p.pos[0], p.pos[1], p.pos[2]) - centre);
                        made.Add(UnityEngine.Object.Instantiate(prefab, pos, frame * new Quaternion(p.rot[0], p.rot[1], p.rot[2], p.rot[3])));
                    }
                }
                finally { ZNetView.m_forceDisableInit = wasDisabled; }
                List<Renderer> renderers = new();
                foreach (GameObject go in made)
                {
                    foreach (LODGroup lod in go.GetComponentsInChildren<LODGroup>()) lod.ForceLOD(0);
                    renderers.AddRange(go.GetComponentsInChildren<Renderer>().Where(r => r.enabled && r.gameObject.activeInHierarchy && r is MeshRenderer));
                }
                if (renderers.Count == 0) throw new InvalidOperationException("the unit has no visible mesh");
                Bounds bounds = renderers[0].bounds;
                foreach (Renderer r in renderers) bounds.Encapsulate(r.bounds);
                float rad = bounds.extents.magnitude;
                int R = Mathf.Clamp(unit.longSide, 256, 4096) * 2;
                rt = new RenderTexture(R, R, 24, RenderTextureFormat.ARGB32) { antiAliasing = 8 };
                Camera cam = camGo.AddComponent<Camera>();
                cam.enabled = false; cam.clearFlags = CameraClearFlags.SolidColor; cam.allowMSAA = true; cam.allowHDR = false;
                cam.renderingPath = RenderingPath.Forward; cam.targetTexture = rt; cam.nearClipPlane = 0.05f;
                cam.orthographic = true; cam.orthographicSize = rad * 1.02f;
                RenderSettings.fog = false;
                string dir = Path.GetDirectoryName(path)!;
                const int ss = 2;
                float ppm = R / (2f * cam.orthographicSize) / ss;
                foreach (string view in unit.views)
                {
                    Quaternion rot = turn * (view switch
                    {
                        "front" => Quaternion.LookRotation(Vector3.forward, Vector3.up),
                        "back" => Quaternion.LookRotation(Vector3.back, Vector3.up),
                        "left" => Quaternion.LookRotation(Vector3.right, Vector3.up),
                        "right" => Quaternion.LookRotation(Vector3.left, Vector3.up),
                        "top" => Quaternion.LookRotation(Vector3.down, Vector3.forward),
                        _ => throw new ArgumentException("view must be front, back, left, right or top: " + view)
                    });
                    float dist = rad + 5f;
                    cam.farClipPlane = dist + rad * 2f;
                    camGo.transform.SetPositionAndRotation(bounds.center - rot * Vector3.forward * dist, rot);
                    Color[] black = Grab(cam, rt, Color.clear), white = Grab(cam, rt, new Color(1f, 1f, 1f, 0f));
                    string file = Path.Combine(dir, $"{unit.name}_{view}.png");
                    (int w, int h) = WriteMatte(black, white, R, ss, file);
                    float margin = 16f / ppm;
                    meta.Add(string.Format(CultureInfo.InvariantCulture,
                        "\"{0}\": {{\"width\": {1}, \"height\": {2}, \"pxPerMetre\": {3:0.###}, \"marginMetres\": {4:0.###}, \"widthMetres\": {5:0.###}, \"heightMetres\": {6:0.###}}}",
                        view, w, h, ppm, margin, w / ppm - 2f * margin, h / ppm - 2f * margin));
                    lines.Add($"OK: {view} {w}x{h} {ppm:0.0} px/m {file}");
                }
                File.WriteAllText(Path.Combine(dir, unit.name + ".json"), "{\n " + string.Join(",\n ", meta) + "\n}\n");
                lines.Add($"unit={unit.name} pieces={made.Count} size={bounds.size.x:0.0}x{bounds.size.y:0.0}x{bounds.size.z:0.0} sunFrom={sunFrom:0} env={(EnvMan.instance != null ? EnvMan.instance.GetCurrentEnvironment()?.m_name : "?")}");
            }
            finally
            {
                RenderSettings.fog = fog;
                UnityEngine.Object.Destroy(camGo);
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                foreach (GameObject go in made) UnityEngine.Object.Destroy(go);
            }
            return lines;
        }

        private static IEnumerable<string> Run(Terminal.ConsoleEventArgs args)
        {
            string prefabName = CommandText.Arg(args, 1, Usage);
            Dictionary<string, string> opts = args.Args.Skip(2).Select(a => a.Split(new[] { '=' }, 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0].ToLowerInvariant(), p => p[1]);
            string[] views = (opts.TryGetValue("views", out string v) ? v : "iso,front,top").Split(',');
            int size = Mathf.Clamp(Int(opts, "size", 1024), 64, 4096);
            float yaw = Float(opts, "yaw", -32f), pitch = Float(opts, "pitch", 24f);
            float lightYaw = Float(opts, "light", -15f), lift = Float(opts, "lift", 200f);

            if (ZNetScene.instance == null || Player.m_localPlayer == null) throw new InvalidOperationException("enter a world first");
            GameObject prefab = ZNetScene.instance.GetPrefab(prefabName) ?? throw new ArgumentException("no prefab " + prefabName);
            Light? sun = EnvMan.instance != null ? EnvMan.instance.m_dirLight : null;

            // Turn the piece so the sun stands behind the iso camera, `light` degrees around the piece from it.
            // The camera of yaw 0 stands on the piece's -Z side, so the sun's bearing in the piece frame is yaw + 180 + light.
            float sunFrom = sun != null ? Quaternion.LookRotation(-sun.transform.forward).eulerAngles.y : 0f;
            Quaternion turn = Quaternion.Euler(0f, sunFrom - (yaw + 180f + lightYaw), 0f);
            Vector3 at = Player.m_localPlayer.transform.position + Vector3.up * lift;

            bool wasDisabled = ZNetView.m_forceDisableInit;
            ZNetView.m_forceDisableInit = true;
            GameObject piece;
            try { piece = UnityEngine.Object.Instantiate(prefab, at, Quaternion.identity); }
            finally { ZNetView.m_forceDisableInit = wasDisabled; }

            bool fog = RenderSettings.fog;
            GameObject camGo = new("cameraTools piece render");
            int R = size * 2;
            RenderTexture rt = new(R, R, 24, RenderTextureFormat.ARGB32) { antiAliasing = 8 };
            List<string> lines = new();
            try
            {
                foreach (LODGroup lod in piece.GetComponentsInChildren<LODGroup>()) lod.ForceLOD(0);
                Renderer[] renderers = piece.GetComponentsInChildren<Renderer>().Where(r => r.enabled && r.gameObject.activeInHierarchy && r is MeshRenderer).ToArray();
                if (renderers.Length == 0) throw new InvalidOperationException(prefabName + " has no visible mesh");
                // Measure unturned, so the box fits the piece; then turn the piece and the box centre to face the sun.
                Bounds bounds = renderers[0].bounds;
                foreach (Renderer r in renderers) bounds.Encapsulate(r.bounds);
                float rad = bounds.extents.magnitude;
                piece.transform.rotation = turn;
                bounds.center = at + turn * (bounds.center - at);

                Camera cam = camGo.AddComponent<Camera>();
                cam.enabled = false; cam.clearFlags = CameraClearFlags.SolidColor; cam.allowMSAA = true; cam.allowHDR = false;
                cam.renderingPath = RenderingPath.Forward; cam.targetTexture = rt; cam.nearClipPlane = 0.05f;
                RenderSettings.fog = false;

                string dir = Path.Combine(BepInEx.Paths.ConfigPath, "cameraTools", "pieces");
                Directory.CreateDirectory(dir);
                foreach (string view in views)
                {
                    Quaternion rot = view switch
                    {
                        "iso" => Quaternion.Euler(pitch, yaw, 0f),
                        "front" => Quaternion.identity,
                        "top" => Quaternion.Euler(90f, 0f, 0f),
                        _ => throw new ArgumentException("view must be iso, front or top: " + view)
                    };
                    rot = turn * rot;
                    float dist;
                    if (view == "iso") { cam.orthographic = false; cam.fieldOfView = 18f; dist = rad / Mathf.Sin(9f * Mathf.Deg2Rad) * 1.02f; }
                    else { cam.orthographic = true; cam.orthographicSize = rad * 1.02f; dist = rad + 5f; }
                    cam.farClipPlane = dist + rad * 2f;
                    camGo.transform.SetPositionAndRotation(bounds.center - rot * Vector3.forward * dist, rot);

                    Color[] black = Grab(cam, rt, Color.clear), white = Grab(cam, rt, new Color(1f, 1f, 1f, 0f));
                    string file = Path.Combine(dir, $"{prefabName}_{view}.png");
                    (int w, int h) = WriteMatte(black, white, R, 2, file);
                    lines.Add($"OK: {view} {w}x{h} {file}");
                }
                lines.Add($"piece={prefabName} size={bounds.size.x:0.00}x{bounds.size.y:0.00}x{bounds.size.z:0.00} sunFrom={sunFrom:0} env={(EnvMan.instance != null ? EnvMan.instance.GetCurrentEnvironment()?.m_name : "?")}");
            }
            finally
            {
                RenderSettings.fog = fog;
                UnityEngine.Object.Destroy(camGo);
                rt.Release(); UnityEngine.Object.Destroy(rt);
                UnityEngine.Object.Destroy(piece);
            }
            return lines;
        }

        private static Color[] Grab(Camera cam, RenderTexture rt, Color background)
        {
            cam.backgroundColor = background;
            cam.Render();
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = rt;
            Texture2D t = new(rt.width, rt.height, TextureFormat.RGBA32, false);
            t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            t.Apply();
            RenderTexture.active = previous;
            Color[] pixels = t.GetPixels();
            UnityEngine.Object.Destroy(t);
            return pixels;
        }

        /// <summary>Alpha from the black/white difference, colour un-premultiplied, cropped to the piece and shrunk by <paramref name="ss"/>.</summary>
        private static (int, int) WriteMatte(Color[] black, Color[] white, int R, int ss, string file)
        {
            float[] alpha = new float[R * R];
            int minX = R, minY = R, maxX = -1, maxY = -1;
            for (int i = 0; i < alpha.Length; i++)
            {
                float a = Mathf.Clamp01(1f - ((white[i].r - black[i].r) + (white[i].g - black[i].g) + (white[i].b - black[i].b)) / 3f);
                alpha[i] = a;
                if (a <= 0.004f) continue;
                int x = i % R, y = i / R;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            if (maxX < 0) throw new InvalidOperationException("the piece did not render");
            int pad = 16 * ss;
            minX = Math.Max(0, minX - pad); minY = Math.Max(0, minY - pad); maxX = Math.Min(R - 1, maxX + pad); maxY = Math.Min(R - 1, maxY + pad);
            int w = (maxX - minX + 1) / ss, h = (maxY - minY + 1) / ss;
            Color[] output = new Color[w * h];
            float n = ss * ss;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float a = 0, r = 0, g = 0, b = 0;
                for (int sy = 0; sy < ss; sy++)
                for (int sx = 0; sx < ss; sx++)
                {
                    int i = (minY + y * ss + sy) * R + minX + x * ss + sx;
                    a += alpha[i]; r += black[i].r; g += black[i].g; b += black[i].b;
                }
                a /= n;
                output[y * w + x] = a > 0.0001f ? new Color(Mathf.Clamp01(r / n / a), Mathf.Clamp01(g / n / a), Mathf.Clamp01(b / n / a), a) : Color.clear;
            }
            Texture2D o = new(w, h, TextureFormat.RGBA32, false);
            o.SetPixels(output); o.Apply();
            File.WriteAllBytes(file, o.EncodeToPNG());
            UnityEngine.Object.Destroy(o);
            return (w, h);
        }

        private static int Int(Dictionary<string, string> o, string k, int d) => o.TryGetValue(k, out string s) ? int.Parse(s, CultureInfo.InvariantCulture) : d;
        private static float Float(Dictionary<string, string> o, string k, float d) => o.TryGetValue(k, out string s) ? float.Parse(s, CultureInfo.InvariantCulture) : d;
    }
}
