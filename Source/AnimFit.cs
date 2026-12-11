using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools
{
    /// <summary>
    /// How one outside clip touches the world, read from BepInEx/config/cameraTools/animations/fits.json (clip name to
    /// entry). A seat clip is placed from a chair's or bench's own sit point, a wall clip from the wall surface behind the
    /// actor, and the feet of every fitted clip are held on the ground. The numbers are measured on the posed body mesh,
    /// so one entry fits every body and every seat or wall; the entry keeps only the small per-clip corrections.
    /// </summary>
    internal sealed class ClipFit
    {
        /// <summary>seat, wall or none (the clip stands where the actor is placed).</summary>
        public string Contact = "none";
        /// <summary>seat: how far the hips sit in front of (+) or behind (-) the seat's sit point, in metres.</summary>
        public float Forward;
        /// <summary>seat: how far the hips sit to the actor's right (+) or left (-) of the sit point, in metres.</summary>
        public float Side;
        /// <summary>seat: how far the body sinks into the seat top (a cushion or clothes); none: how far below its lowest point on the ground the body stands (a clip that kneels, then stands). Metres; below 0 lifts it.</summary>
        public float Sink;
        /// <summary>wall: the space left between the body (armor included, capes left out) and the wall, in metres.</summary>
        public float Gap = 0.01f;
        /// <summary>Hold each foot that is near the ground on the ground (foot IK).</summary>
        public bool Feet = true;
        /// <summary>The highest a foot may be lifted or lowered by the foot IK, in metres; a foot further off the ground is left as it is.</summary>
        public float FootReach = 0.25f;
        /// <summary>The object the hands hold while the clip plays, if any.</summary>
        public PropFit? Prop;

        public static string FilePath => Path.Combine(AnimCommands.Folder, "fits.json");

        public static readonly string[] Keys = new[] { "contact", "forward", "side", "sink", "gap", "feet", "foot_reach", "prop" }
            .Concat(PropFit.Keys.Select(k => "prop_" + k)).ToArray();

        public static ClipFit? Find(string clip)
        {
            JObject all = ReadAll();
            return all.Properties().FirstOrDefault(p => p.Name.Equals(clip, StringComparison.OrdinalIgnoreCase))?.Value is JObject json ? Parse(json) : null;
        }

        public static JObject ReadAll() => File.Exists(FilePath) ? JObject.Parse(File.ReadAllText(FilePath)) : new JObject();

        public static ClipFit Parse(JObject json)
        {
            ClipFit fit = new()
            {
                Contact = (json.Value<string>("contact") ?? "none").ToLowerInvariant(),
                Forward = json.Value<float?>("forward") ?? 0f,
                Side = json.Value<float?>("side") ?? 0f,
                Sink = json.Value<float?>("sink") ?? 0f,
                Gap = json.Value<float?>("gap") ?? 0.01f,
                Feet = json.Value<bool?>("feet") ?? true,
                FootReach = json.Value<float?>("foot_reach") ?? 0.25f,
                Prop = json["prop"] is JObject prop ? PropFit.Parse(prop) : null
            };
            if (fit.Contact != "seat" && fit.Contact != "wall" && fit.Contact != "none")
                throw new ArgumentException($"contact is seat, wall or none, not '{fit.Contact}'");
            return fit;
        }

        public JObject ToJson()
        {
            JObject json = new()
            {
                ["contact"] = Contact, ["forward"] = Round(Forward), ["side"] = Round(Side), ["sink"] = Round(Sink),
                ["gap"] = Round(Gap), ["feet"] = Feet, ["foot_reach"] = Round(FootReach)
            };
            if (Prop != null) json["prop"] = Prop.ToJson();
            return json;
        }

        /// <summary>Writes the clip's entry, changing only the keys given; the other clips' entries stay.</summary>
        public static ClipFit Save(string clip, IDictionary<string, string> keys)
        {
            JObject all = ReadAll();
            JProperty? old = all.Properties().FirstOrDefault(p => p.Name.Equals(clip, StringComparison.OrdinalIgnoreCase));
            JObject json = old?.Value as JObject ?? new JObject();
            foreach (KeyValuePair<string, string> pair in keys)
            {
                string key = pair.Key.ToLowerInvariant();
                if (!Keys.Contains(key)) throw new ArgumentException($"A fit key is one of {string.Join(", ", Keys)}, not '{pair.Key}'");
                if (key == "prop")
                {
                    if (pair.Value.Equals("none", StringComparison.OrdinalIgnoreCase)) json.Remove("prop");
                    else (json["prop"] as JObject ?? (JObject)(json["prop"] = new JObject()))["item"] = pair.Value;
                }
                else if (key.StartsWith("prop_", StringComparison.Ordinal))
                {
                    JObject prop = json["prop"] as JObject ?? throw new ArgumentException($"{key}: give the prop first, prop=<prefab>");
                    string name = key.Substring(5);
                    prop[name] = name == "hand" ? pair.Value.ToLowerInvariant()
                        : name is "turn" or "tilt" ? CommandText.Number(pair.Value, -360f, 360f, key)
                        : name is "from" or "to" ? CommandText.Number(pair.Value, 0f, 600f, key)
                        : CommandText.Number(pair.Value, -2f, 2f, key);
                }
                else if (key == "contact") json[key] = pair.Value.ToLowerInvariant();
                else if (key == "feet") json[key] = CommandText.Switch(pair.Value, true);
                else json[key] = key == "foot_reach" ? CommandText.Number(pair.Value, 0f, 1f, key) : CommandText.Number(pair.Value, -2f, 2f, key);
            }
            ClipFit fit = Parse(json);
            old?.Remove();
            all[clip] = fit.ToJson();
            Directory.CreateDirectory(AnimCommands.Folder);
            File.WriteAllText(FilePath, all.ToString(Newtonsoft.Json.Formatting.Indented));
            return fit;
        }

        public override string ToString() => ToJson().ToString(Newtonsoft.Json.Formatting.None);

        private static double Round(float value) => Math.Round(value, 3);
    }

    /// <summary>
    /// Places a body for a fitted clip: it poses the body at several times of the clip, reads the posed mesh, and moves
    /// the body so it sits on the seat top or rests against the wall without going into it, with its feet on the ground.
    /// </summary>
    internal static class AnimFitter
    {
        /// <summary>The times of the clip the pose is read at: contact must hold for the whole clip, not one frame.</summary>
        private const int Samples = 6;
        /// <summary>The heights above the ground the wall is looked for (a low wall, a fence, a rock: the nearest hit wins), and how far away.</summary>
        private static readonly float[] WallProbeHeights = { 1.2f, 0.8f, 0.4f };
        private const float WallSearch = 3f;
        /// <summary>The height of one band of the body checked against the wall (a slanted rock is nearer at the top).</summary>
        private const float Band = 0.1f;

        private static int _solidMask;
        /// <summary>Walls and props a body can touch: building pieces, rocks and static objects, not the terrain.</summary>
        internal static int SolidMask => _solidMask != 0 ? _solidMask : _solidMask = LayerMask.GetMask("piece", "static_solid", "Default", "Default_small", "vehicle");
        private static int _groundMask;
        internal static int GroundMask => _groundMask != 0 ? _groundMask : _groundMask = LayerMask.GetMask("terrain", "piece", "static_solid", "Default", "Default_small", "vehicle");

        /// <summary>
        /// Sits the body on the chair: hips over the chair's sit point (plus the clip's forward and side), the underside
        /// of the hips and thighs on the seat top found on the chair's own colliders.
        /// </summary>
        public static string Seat(Transform root, CustomAnimation anim, Chair chair, ClipFit fit)
        {
            Transform attach = chair.m_attachPoint;
            Quaternion facing = Quaternion.LookRotation(Flat(attach.forward) ?? Vector3.forward);
            root.SetPositionAndRotation(attach.position, facing);
            float seatTop = SeatTop(chair, attach.position);

            Vector3 hips = Vector3.zero;
            float bottom = float.MaxValue;
            foreach (Pose pose in anim.SamplePoses(Samples))
            {
                Vector3 h = pose.Hips - root.position;
                hips += h / Samples;
                // The seat carries the body under the hips: the thighs' undersides and the buttocks, not the hanging feet.
                foreach (Vector3 v in pose.Body)
                {
                    Vector3 local = v - root.position;
                    if (local.y > h.y || local.y < h.y - 0.4f) continue;
                    if (new Vector2(local.x - h.x, local.z - h.z).magnitude > 0.25f) continue;
                    bottom = Mathf.Min(bottom, local.y);
                }
            }
            if (bottom == float.MaxValue) throw new InvalidOperationException("The clip's pose has no body mesh under the hips: is it a sitting clip?");
            Vector3 seatPoint = attach.position + facing * new Vector3(fit.Side, 0f, fit.Forward);
            Vector3 position = new(seatPoint.x - hips.x, seatTop - fit.Sink - bottom, seatPoint.z - hips.z);
            root.position = position;
            anim.Feet = FootFit.Measure(anim.SamplePoses(1)[0], null);
            return Text("seat={0} seat_top={1:F2} sit_point={2} hips_above_root={3:F2} lift={4:F2}",
                Utils.GetPrefabName(chair.transform.root.gameObject), seatTop, Point(attach.position), hips.y, position.y - attach.position.y);
        }

        /// <summary>
        /// Stands the body against the wall nearest the point (the wall behind the facing, when one is given): it faces
        /// away from the wall, its standing foot is on the ground and the part of the body nearest the wall, checked in
        /// 10 cm bands of height, is the gap away from it.
        /// </summary>
        public static string Wall(Transform root, CustomAnimation anim, Vector3 near, Vector3? facing, ClipFit fit)
        {
            RaycastHit wall = FindWall(near, facing) ?? throw new InvalidOperationException(
                $"No wall within {WallSearch:F0} m of {Point(near)}{(facing != null ? " behind the facing" : "")}: lean clips need a wall, a building piece or a rock");
            Vector3 normal = Flat(wall.normal) ?? throw new InvalidOperationException("The surface found is not a wall (it faces up or down)");
            Vector3 start = wall.point + normal * 0.6f;
            root.SetPositionAndRotation(new Vector3(start.x, Ground(start, near.y + 1f) ?? near.y, start.z), Quaternion.LookRotation(normal));

            // Ground the standing foot, then move to the wall, then ground again where the body now stands.
            root.position += Vector3.up * GroundLift(root, anim.SamplePoses(Samples));
            List<Pose> poses = anim.SamplePoses(Samples);
            float clearance = float.MaxValue;
            int bands = 0;
            foreach (Pose pose in poses)
            {
                foreach (IGrouping<int, Vector3> band in pose.All.GroupBy(v => Mathf.FloorToInt((v.y - root.position.y) / Band)))
                {
                    Vector3 back = band.OrderBy(v => Vector3.Dot(v - wall.point, normal)).First();
                    if (!Physics.Raycast(back + normal * 0.8f, -normal, out RaycastHit hit, 2f, SolidMask, QueryTriggerInteraction.Ignore)) continue;
                    clearance = Mathf.Min(clearance, Vector3.Dot(back - hit.point, normal));
                    bands++;
                }
            }
            if (bands == 0) throw new InvalidOperationException("The wall is lower than the body or ends beside it: no part of the body has wall behind it");
            root.position -= normal * (clearance - fit.Gap);
            float lift = GroundLift(root, anim.SamplePoses(Samples));
            root.position += Vector3.up * lift;
            anim.Feet = FootFit.Measure(anim.SamplePoses(1)[0], normal);
            return Text("wall={0} wall_point={1} facing={2:F0} moved_to_wall={3:F2} ground_lift={4:F2}",
                Name(wall.collider), Point(wall.point), Heading(normal), clearance - fit.Gap, lift);
        }

        /// <summary>
        /// Stands the body where it is, the lowest point of the whole clip on the ground, then lowers it by the fit's sink.
        /// A clip that kneels and then stands up needs a sink: the lowest point is a knee in the kneel, so without it the
        /// standing pose it ends and holds on floats.
        /// </summary>
        public static string Stand(Transform root, CustomAnimation anim)
        {
            float lift = GroundLift(root, anim.SamplePoses(Samples)) - (anim.Fit?.Sink ?? 0f);
            root.position += Vector3.up * lift;
            anim.Feet = FootFit.Measure(anim.SamplePoses(1)[0], null);
            return Text("ground_lift={0:F2}", lift);
        }

        /// <summary>
        /// The current pose against the world, in metres (below 0 is inside): each sole's height above the ground, the gap
        /// from the back (above the hips) and from each foot to the solid surface behind the body, and from the underside
        /// of the hips to the seat under them. A fit can be checked with numbers before a picture is taken. For a fitted
        /// clip only the numbers of its contact are given (a bench is not a wall; a floor is not a seat).
        /// </summary>
        public static string Check(Transform root, Animator animator, string? contact)
        {
            bool walls = contact is null or "wall", seats = contact is null or "seat";
            Pose pose = Pose.Read(animator);
            Vector3 back = -root.forward;
            List<string> parts = new();
            string[] names = { "left_foot", "right_foot" };
            for (int i = 0; i < 2; i++)
            {
                if (pose.FootVertices[i].Count == 0) continue;
                Vector3 sole = pose.FootVertices[i].OrderBy(v => v.y).First();
                parts.Add(Ground(sole, sole.y + 0.5f) is float g ? Text("{0}_above_ground={1:F3}", names[i], sole.y - g) : names[i] + "_above_ground=none");
                if (walls && WallGap(pose.FootVertices[i], back) is float footGap) parts.Add(Text("{0}_wall_gap={1:F3}", names[i], footGap));
            }
            if (walls) parts.Add(WallGap(pose.All.Where(v => v.y > pose.Hips.y), back) is float backGap ? Text("back_wall_gap={0:F3}", backGap) : "back_wall_gap=none");
            float under = pose.Body.Where(v => v.y <= pose.Hips.y && v.y >= pose.Hips.y - 0.4f && new Vector2(v.x - pose.Hips.x, v.z - pose.Hips.z).magnitude <= 0.25f)
                .Select(v => v.y).DefaultIfEmpty(float.NaN).Min();
            if (seats && !float.IsNaN(under) && Physics.Raycast(pose.Hips, Vector3.down, out RaycastHit seat, 1.5f, SolidMask, QueryTriggerInteraction.Ignore))
                parts.Add(Text("seat_gap={0:F3} seat={1}", under - seat.point.y, Name(seat.collider)));
            return string.Join(" ", parts);
        }

        /// <summary>The smallest gap, checked in bands of height, between the points and the solid surface behind them.</summary>
        private static float? WallGap(IEnumerable<Vector3> points, Vector3 back)
        {
            float gap = float.MaxValue;
            foreach (IGrouping<int, Vector3> band in points.GroupBy(v => Mathf.FloorToInt(v.y / Band)))
            {
                Vector3 v = band.OrderBy(p => Vector3.Dot(p, back)).Last();
                if (Physics.Raycast(v - back * 0.8f, back, out RaycastHit hit, 2f, SolidMask, QueryTriggerInteraction.Ignore))
                    gap = Mathf.Min(gap, Vector3.Dot(hit.point - v, back));
            }
            return gap < float.MaxValue ? gap : null;
        }

        /// <summary>How far to raise the body so the lowest sole of the lowest pose is on the ground under it.</summary>
        private static float GroundLift(Transform root, List<Pose> poses)
        {
            float lift = float.MinValue;
            foreach (Pose pose in poses)
            {
                Vector3 sole = pose.All.OrderBy(v => v.y).First();
                float ground = Ground(sole, root.position.y + 1f) ?? root.position.y;
                lift = Mathf.Max(lift, ground - sole.y);
            }
            return lift == float.MinValue ? 0f : lift;
        }

        private static RaycastHit? FindWall(Vector3 near, Vector3? facing)
        {
            Vector3[] directions = Flat(facing) is Vector3 f
                ? new[] { -f }
                : Enumerable.Range(0, 36).Select(i => Quaternion.Euler(0f, i * 10f, 0f) * Vector3.forward).ToArray();
            RaycastHit? best = null;
            foreach (float height in WallProbeHeights)
            foreach (Vector3 direction in directions)
                if (Physics.Raycast(near + Vector3.up * height, direction, out RaycastHit hit, WallSearch, SolidMask, QueryTriggerInteraction.Ignore)
                    && Mathf.Abs(hit.normal.y) < 0.7f && (best == null || hit.distance < best.Value.distance))
                    best = hit;
            return best;
        }

        /// <summary>The seat top: the highest surface of the chair's own colliders under its sit point.</summary>
        private static float SeatTop(Chair chair, Vector3 point)
        {
            Transform piece = chair.transform.root;
            float top = float.MinValue;
            foreach (RaycastHit hit in Physics.RaycastAll(point + Vector3.up * 1f, Vector3.down, 2.5f, SolidMask, QueryTriggerInteraction.Ignore))
                if (hit.collider.transform.IsChildOf(piece)) top = Mathf.Max(top, hit.point.y);
            return top == float.MinValue ? point.y : top;
        }

        internal static float? Ground(Vector3 point, float top) =>
            Physics.Raycast(new Vector3(point.x, top, point.z), Vector3.down, out RaycastHit hit, 4f, GroundMask, QueryTriggerInteraction.Ignore) ? hit.point.y : null;

        private static Vector3? Flat(Vector3? direction)
        {
            if (direction is not Vector3 d) return null;
            d.y = 0f;
            return d.sqrMagnitude < 0.0001f ? null : d.normalized;
        }

        private static float Heading(Vector3 d) => (Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg + 360f) % 360f;

        private static string Name(Collider collider) => Utils.GetPrefabName(collider.transform.root.gameObject);

        private static string Point(Vector3 p) => Text("{0:F2},{1:F2},{2:F2}", p.x, p.y, p.z);

        private static string Text(string format, params object[] values) => string.Format(CultureInfo.InvariantCulture, format, values);
    }

    /// <summary>
    /// What the foot IK of a fitted clip needs, measured on the posed mesh when the clip is placed: how far each sole and
    /// each foot's back are from its ankle, and the wall a lean rests on.
    /// </summary>
    internal sealed class FootFit
    {
        /// <summary>From the ankle down to the lowest point of the foot (boot sole), per foot.</summary>
        public float[] Sole = new float[2];
        /// <summary>From the ankle back to the point of the foot nearest the wall, per foot.</summary>
        public float[] Back = new float[2];
        /// <summary>The wall's outward direction, for a lean.</summary>
        public Vector3? WallNormal;

        public static FootFit Measure(Pose pose, Vector3? wallNormal)
        {
            FootFit feet = new() { WallNormal = wallNormal };
            for (int i = 0; i < 2; i++)
            {
                if (pose.FootVertices[i].Count == 0) continue;
                Vector3 ankle = pose.Foot[i];
                feet.Sole[i] = ankle.y - pose.FootVertices[i].Min(v => v.y);
                if (wallNormal is Vector3 n) feet.Back[i] = pose.FootVertices[i].Max(v => Vector3.Dot(ankle - v, n));
            }
            return feet;
        }
    }

    /// <summary>One posed body read from its skinned meshes, in world space.</summary>
    internal sealed class Pose
    {
        public Vector3 Hips;
        /// <summary>The left and right foot bones (ankles).</summary>
        public Vector3[] Foot = new Vector3[2];
        /// <summary>The mesh of each foot (boots included): the points within 0.3 m of that ankle and nearer to it than to the other.</summary>
        public List<Vector3>[] FootVertices = { new(), new() };
        /// <summary>The bare body mesh (it takes the weight on a seat).</summary>
        public List<Vector3> Body = new();
        /// <summary>The body and every worn mesh except cloth (capes and other simulated cloth bend out of the way).</summary>
        public List<Vector3> All = new();

        private static Mesh? _baked;

        public static Pose Read(Animator animator)
        {
            Pose pose = new() { Hips = animator.GetBoneTransform(HumanBodyBones.Hips).position };
            SkinnedMeshRenderer? body = animator.GetComponentInParent<VisEquipment>()?.m_bodyModel;
            _baked ??= new Mesh();
            foreach (SkinnedMeshRenderer renderer in animator.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                if (!renderer.enabled || renderer.sharedMesh == null || IsCloth(renderer)) continue;
                // Baked without the renderer's scale flag, the vertices already carry its scale (the player model's
                // renderers are scaled 95 to 103): only the position and rotation are left to apply.
                renderer.BakeMesh(_baked, false);
                Matrix4x4 world = Matrix4x4.TRS(renderer.transform.position, renderer.transform.rotation, Vector3.one);
                foreach (Vector3 vertex in _baked.vertices)
                {
                    Vector3 point = world.MultiplyPoint3x4(vertex);
                    pose.All.Add(point);
                    if (renderer == body) pose.Body.Add(point);
                }
            }
            if (pose.Body.Count == 0) pose.Body = pose.All;
            pose.Foot[0] = animator.GetBoneTransform(HumanBodyBones.LeftFoot).position;
            pose.Foot[1] = animator.GetBoneTransform(HumanBodyBones.RightFoot).position;
            foreach (Vector3 point in pose.All)
            {
                float left = (point - pose.Foot[0]).magnitude, right = (point - pose.Foot[1]).magnitude;
                if (Mathf.Min(left, right) < 0.3f) pose.FootVertices[left <= right ? 0 : 1].Add(point);
            }
            return pose;
        }

        /// <summary>A mesh moved by a cloth simulation (MagicaCloth capes, Unity Cloth).</summary>
        private static bool IsCloth(Component renderer) =>
            renderer.GetComponents<Component>().Concat(renderer.transform.parent != null ? renderer.transform.parent.GetComponents<Component>() : Array.Empty<Component>())
                .Any(c => c != null && (c.GetType().Name == "Cloth" || c.GetType().Name.StartsWith("MagicaCloth", StringComparison.Ordinal)));
    }
}
