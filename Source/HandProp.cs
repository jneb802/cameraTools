using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using cameraTools.Replay;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools
{
    /// <summary>
    /// The object a clip's hands hold (fits.json "prop"): a game prefab, such as a crate, held between both hands or in
    /// one hand while the clip plays. Before <see cref="From"/> and after <see cref="To"/> it rests on the surface under
    /// the hands, so a clip can pick it up or put it down.
    /// </summary>
    internal sealed class PropFit
    {
        /// <summary>The prefab of a piece, an item or another object; its gameplay scripts and colliders are removed.</summary>
        public string Item = "";
        /// <summary>
        /// both: between the palms, as wide as the gap between them. right or left: in that hand; an item the game can
        /// hold (it has an "attach" model) sits in the hand's equipment joint as the game holds it, any other object lies
        /// on the palm.
        /// </summary>
        public string Hand = "both";
        /// <summary>The clip time the hands take the prop, in seconds.</summary>
        public float From;
        /// <summary>The clip time the hands let go of it, in seconds; 0 is the end of the clip.</summary>
        public float To;
        /// <summary>
        /// both: the prop's width between the palms, 0 to measure the gap. One hand: the prop's largest side, 0 for the
        /// game's own size (an item the game can hold) or 0.25 m. Metres.
        /// </summary>
        public float Size;
        /// <summary>
        /// Moves the prop from where the hands put it, in metres: both hands: forward, up and to the actor's right; one
        /// hand: along the hand's joint (game grip) or along the fingers, out of the palm and to the side (palm).
        /// </summary>
        public float Forward, Up, Side;
        /// <summary>Turns the prop about its up axis and tips it forward, in degrees.</summary>
        public float Turn, Tilt;

        /// <summary>The fits.json keys: "prop" names the prefab, the others are prop_&lt;name&gt;.</summary>
        public static readonly string[] Keys = { "hand", "from", "to", "size", "forward", "up", "side", "turn", "tilt" };

        public static PropFit Parse(JObject json)
        {
            PropFit prop = new()
            {
                Item = json.Value<string>("item") ?? "",
                Hand = (json.Value<string>("hand") ?? "both").ToLowerInvariant(),
                From = json.Value<float?>("from") ?? 0f,
                To = json.Value<float?>("to") ?? 0f,
                Size = json.Value<float?>("size") ?? 0f,
                Forward = json.Value<float?>("forward") ?? 0f,
                Up = json.Value<float?>("up") ?? 0f,
                Side = json.Value<float?>("side") ?? 0f,
                Turn = json.Value<float?>("turn") ?? 0f,
                Tilt = json.Value<float?>("tilt") ?? 0f
            };
            if (prop.Item.Length == 0) throw new ArgumentException("A prop needs the prefab name: prop=<prefab>");
            if (prop.Hand != "both" && prop.Hand != "right" && prop.Hand != "left")
                throw new ArgumentException($"prop_hand is both, right or left, not '{prop.Hand}'");
            if (prop.To > 0f && prop.To <= prop.From) throw new ArgumentException("prop_to is after prop_from, or 0 for the end of the clip");
            return prop;
        }

        public JObject ToJson() => new()
        {
            ["item"] = Item, ["hand"] = Hand, ["from"] = Round(From), ["to"] = Round(To), ["size"] = Round(Size),
            ["forward"] = Round(Forward), ["up"] = Round(Up), ["side"] = Round(Side), ["turn"] = Round(Turn), ["tilt"] = Round(Tilt)
        };

        /// <summary>
        /// The prop for one play of a clip: the clip's own (fits.json) when none is asked for, none for "none", or the
        /// object asked for, held the way the clip's own prop is (in both hands when the clip has none).
        /// </summary>
        public static PropFit? Choose(ClipFit? fit, string asked)
        {
            if (asked.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
            if (asked.Length == 0) return fit?.Prop;
            if (fit?.Prop == null) return Parse(new JObject { ["item"] = asked });
            PropFit copy = (PropFit)fit.Prop.MemberwiseClone();
            copy.Item = asked;
            copy.Size = 0f;
            return copy;
        }

        private static double Round(float value) => Math.Round(value, 3);
    }

    /// <summary>
    /// Holds a <see cref="PropFit"/> prop in a character's hands while its clip plays. The prop follows the palms each
    /// frame after the Animator: between both palms, its width is the gap the palms leave over the held part of the
    /// clip, measured on the posed mesh, so it fits every body; in one hand an item sits where the game holds it, and
    /// another object lies on the palm. It is a presentation
    /// copy with no colliders, recorded through <see cref="ReplayHooks.Visual"/>, so replays and renders show it.
    /// </summary>
    internal sealed class HandProp : MonoBehaviour
    {
        /// <summary>The space between a palm bone line and the palm's skin, for one-hand props and bodies with no hand mesh.</summary>
        private const float PalmDepth = 0.025f;
        /// <summary>Hand mesh points nearer than this to a palm's middle are the palm.</summary>
        private const float PalmRadius = 0.06f;
        /// <summary>A resting prop looks this far down for a surface under it; with none, the hands keep it.</summary>
        private const float RestReach = 0.6f;
        private const float OneHandSize = 0.25f;
        /// <summary>How long a pick-up lifts the prop from its rest into the hands, and a put-down lowers it, in seconds.</summary>
        private const float Ease = 0.25f;

        private CustomAnimation _anim = null!;
        private Animator _animator = null!;
        private PropFit _fit = null!;
        private GameObject _prop = null!;
        /// <summary>The prop's mesh bounds in its own space at scale 1.</summary>
        private Bounds _bounds;
        private float _scale = 1f;
        private float _palmGap;
        private Transform? _leftHand, _rightHand, _leftMiddle, _rightMiddle, _leftIndex, _rightIndex, _leftLittle, _rightLittle, _leftArm, _rightArm;
        /// <summary>Where the hands hold the prop when they take it, from the actor's root.</summary>
        private Vector3 _gripPosition;
        private Quaternion _gripRotation;
        /// <summary>Where the prop rests now (null while held), and where a put-down started.</summary>
        private (Vector3 Position, Quaternion Rotation)? _rest, _letGo;
        /// <summary>Where it rested before the hands took it, for the lift.</summary>
        private (Vector3 Position, Quaternion Rotation)? _pickedFrom;
        private bool _released;
        /// <summary>
        /// The game's grip for an item in one hand: the hand's equipment joint, where the item's "attach" model is in the
        /// prop's space, and the item's "equipoffset" from the joint (as VisEquipment.AttachItem places it).
        /// </summary>
        private Transform? _joint;
        private Vector3 _attachPosition, _equipPosition;
        private Quaternion _attachRotation = Quaternion.identity, _equipRotation = Quaternion.identity;

        public PropFit Fit => _fit;
        public bool Held { get; private set; }
        public string Result { get; private set; } = "";

        public static HandProp Attach(CustomAnimation anim, Animator animator, PropFit fit)
        {
            GameObject prefab = (ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(fit.Item) : null)
                ?? (ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(fit.Item) : null)
                ?? throw new ArgumentException($"No prefab named {fit.Item} for the prop");
            HandProp hand = animator.gameObject.AddComponent<HandProp>();
            hand._anim = anim;
            hand._animator = animator;
            hand._fit = fit;
            hand._prop = GhostManager.CreateVisual(prefab, animator.transform.position, Quaternion.identity);
            hand._prop.name = "ct_prop_" + fit.Item;
            try { hand.Measure(prefab); }
            catch
            {
                hand.Discard();
                throw;
            }
            ReplayHooks.Visual(hand._prop, fit.Item);
            return hand;
        }

        public void Discard()
        {
            if (_prop != null) Destroy(_prop);
            Destroy(this);
        }

        private void OnDestroy()
        {
            if (_prop != null) Destroy(_prop);
        }

        // A fake player hides its body (this component's object) while a replay plays over the world: the prop goes
        // with it, or it would stay where it was, beside the replay's own copy.
        private void OnDisable()
        {
            if (_prop != null) _prop.SetActive(false);
        }

        private void OnEnable()
        {
            if (_prop != null && !ReplayPlayer.IsPlaying) _prop.SetActive(true);
        }

        private void Measure(GameObject prefab)
        {
            _leftHand = _animator.GetBoneTransform(HumanBodyBones.LeftHand);
            _rightHand = _animator.GetBoneTransform(HumanBodyBones.RightHand);
            if (_leftHand == null || _rightHand == null) throw new InvalidOperationException("The body has no hand bones");
            _leftMiddle = _animator.GetBoneTransform(HumanBodyBones.LeftMiddleProximal);
            _rightMiddle = _animator.GetBoneTransform(HumanBodyBones.RightMiddleProximal);
            _leftIndex = _animator.GetBoneTransform(HumanBodyBones.LeftIndexProximal);
            _rightIndex = _animator.GetBoneTransform(HumanBodyBones.RightIndexProximal);
            _leftLittle = _animator.GetBoneTransform(HumanBodyBones.LeftLittleProximal);
            _rightLittle = _animator.GetBoneTransform(HumanBodyBones.RightLittleProximal);
            _leftArm = _animator.GetBoneTransform(HumanBodyBones.LeftLowerArm);
            _rightArm = _animator.GetBoneTransform(HumanBodyBones.RightLowerArm);
            _bounds = LocalBounds(_prop);
            if (_bounds.size.sqrMagnitude < 1e-6f) throw new InvalidOperationException($"{_fit.Item} has no mesh to hold");

            float length = _anim.Clip!.length;
            float from = Mathf.Clamp(_fit.From, 0f, length), to = _fit.To > 0f ? Mathf.Min(_fit.To, length) : length;
            Quaternion turn = Quaternion.Euler(_fit.Tilt, _fit.Turn, 0f);
            if (_fit.Hand == "both")
            {
                // The palms' inner skin, over the held part of the clip: the narrowest gap is the prop's width, so it never
                // goes into a hand.
                double[] times = Enumerable.Range(0, 6).Select(i => (double)(from + (to - from) * i / 5f)).ToArray();
                _palmGap = _anim.Sample(times, PalmGap).Min();
                float width = _fit.Size > 0f ? _fit.Size : _palmGap;
                _scale = width / Extent(turn, _bounds.size, Vector3.right);
            }
            else
            {
                FindGrip(prefab);
                float largest = Mathf.Max(_bounds.size.x, _bounds.size.y, _bounds.size.z);
                _scale = _fit.Size > 0f ? _fit.Size / largest : _joint != null ? _joint.lossyScale.x : OneHandSize / largest;
            }
            _prop.transform.localScale = Vector3.one * _scale;

            Transform root = _animator.transform.root;
            (Vector3 position, Quaternion rotation) = _anim.Sample(new double[] { from }, () => Hold(root)).First();
            _gripPosition = position;
            _gripRotation = rotation;
            Result = Text("prop={0} hand={1} scale={2:F2}{3} held={4:F2}-{5:F2}s", _fit.Item, _fit.Hand, _scale,
                _fit.Hand == "both" ? Text(" palm_gap={0:F3}", _palmGap) : _joint != null ? " grip=game" : " grip=palm", from, to);
        }

        /// <summary>
        /// For an item with an "attach" model, the hand's equipment joint on this body (found by the name of the Player
        /// prefab's VisEquipment hand joint) and the item's layout; with none, the prop lies on the palm.
        /// </summary>
        private void FindGrip(GameObject prefab)
        {
            Transform? attach = null;
            foreach (Transform child in prefab.transform)
                if (child.name == "attach")
                {
                    attach = child;
                    break;
                }
            GameObject? player = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab("Player") : null;
            VisEquipment? equipment = player != null ? player.GetComponent<VisEquipment>() : null;
            Transform? joint = equipment == null ? null : _fit.Hand == "right" ? equipment.m_rightHand : equipment.m_leftHand;
            if (attach == null || joint == null) return;
            _joint = _animator.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == joint.name);
            if (_joint == null) return;
            _attachPosition = attach.localPosition;
            _attachRotation = attach.localRotation;
            Transform? offset = prefab.transform.Find("equipoffset");
            if (offset == null) return;
            _equipPosition = offset.position;
            _equipRotation = offset.rotation;
        }

        /// <summary>The held pose in the root's space, read from the bones as they are now.</summary>
        private (Vector3, Quaternion) Hold(Transform root)
        {
            (Vector3 position, Quaternion rotation) = HeldPose();
            return (root.InverseTransformPoint(position), Quaternion.Inverse(root.rotation) * rotation);
        }

        private void LateUpdate()
        {
            if (_prop == null) return;
            bool hide = ReplayPlayer.IsPlaying;
            if (_prop.activeSelf == hide) _prop.SetActive(!hide);
            if (hide || _anim.Clip == null) return;
            float length = _anim.Clip.length;
            double time = _anim.ClipTime;
            float from = Mathf.Clamp(_fit.From, 0f, length), to = _fit.To > 0f ? Mathf.Min(_fit.To, length) : length;
            bool before = time < from - 1e-4, after = time > to + 1e-4;
            (Vector3 Position, Quaternion Rotation) pose;
            if (before || after)
            {
                if (_rest == null || _released != after)
                {
                    Transform root = _animator.transform.root;
                    // Before the pick-up it rests where the hands will take it; after the put-down where they let go.
                    (Vector3, Quaternion) start = before ? (root.TransformPoint(_gripPosition), root.rotation * _gripRotation) : HeldPose();
                    _letGo = after ? start : null;
                    _rest = Rest(start.Item1, start.Item2);
                    _released = after;
                }
                // With nothing to rest on, the hands keep it.
                pose = _rest ?? HeldPose();
                if (after && _rest != null && _letGo != null && time - to < Ease) pose = Blend(_letGo.Value, _rest.Value, (float)(time - to) / Ease);
                _pickedFrom = before ? _rest : null;
            }
            else
            {
                _rest = null;
                pose = HeldPose();
                if (_pickedFrom != null && time - from < Ease) pose = Blend(_pickedFrom.Value, pose, (float)(time - from) / Ease);
                else _pickedFrom = null;
            }
            Held = _rest == null;
            _prop.transform.SetPositionAndRotation(pose.Position, pose.Rotation);
        }

        /// <summary>The prop's pose in the hands now: the pivot that puts the prop's middle where the hands hold it.</summary>
        private (Vector3, Quaternion) HeldPose()
        {
            Quaternion turn = Quaternion.Euler(_fit.Tilt, _fit.Turn, 0f);
            if (_joint != null)
            {
                // The item's attach model where the game puts it in the hand, then the prop's pivot from it.
                Quaternion attach = _joint.rotation * _equipRotation * turn;
                Vector3 grip = _joint.TransformPoint(_equipPosition) + _joint.rotation * new Vector3(_fit.Side, _fit.Up, _fit.Forward);
                Quaternion pivot = attach * Quaternion.Inverse(_attachRotation);
                return (grip - pivot * (_attachPosition * _scale), pivot);
            }
            Vector3 centre;
            Quaternion frame;
            if (_fit.Hand == "both")
            {
                Vector3 left = Palm(_leftHand!, _leftMiddle), right = Palm(_rightHand!, _rightMiddle);
                Vector3 across = right - left;
                if (across.sqrMagnitude < 1e-6f) across = _animator.transform.right;
                Vector3 up = Vector3.ProjectOnPlane(Vector3.up, across.normalized);
                if (up.sqrMagnitude < 1e-6f) up = _animator.transform.up;
                frame = Quaternion.LookRotation(Vector3.Cross(across, up).normalized, up.normalized);
                centre = (left + right) * 0.5f;
            }
            else
            {
                bool rightHand = _fit.Hand == "right";
                Transform hand = rightHand ? _rightHand! : _leftHand!;
                Vector3 palm = Palm(hand, rightHand ? _rightMiddle : _leftMiddle);
                (Vector3 fingers, Vector3 normal) = PalmAxes(hand, rightHand);
                frame = Quaternion.LookRotation(fingers, normal);
                Quaternion turned = frame * turn;
                // The prop lies on the palm: its middle is half its thickness out from the palm skin.
                float half = Extent(turned, _bounds.size * _scale, Vector3.up, frame) * 0.5f;
                centre = palm + normal * (PalmDepth + half);
            }
            Quaternion rotation = frame * turn;
            centre += frame * new Vector3(_fit.Side, _fit.Up, _fit.Forward);
            return (centre - rotation * (_bounds.center * _scale), rotation);
        }

        /// <summary>
        /// The prop set down from a held pose: level, turned the same way, its bottom on the surface under it. With no
        /// surface within reach the hands keep it (null), so a clip with no table to take it from shows it in the hands.
        /// </summary>
        private (Vector3, Quaternion)? Rest(Vector3 pivot, Quaternion rotation)
        {
            Vector3 forward = Vector3.ProjectOnPlane(rotation * Vector3.forward, Vector3.up);
            Quaternion level = forward.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(forward.normalized, Vector3.up) : Quaternion.identity;
            Vector3 centre = pivot + rotation * (_bounds.center * _scale);
            float half = Extent(level, _bounds.size * _scale, Vector3.up) * 0.5f;
            if (!Physics.Raycast(centre, Vector3.down, out RaycastHit hit, half + RestReach, AnimFitter.GroundMask, QueryTriggerInteraction.Ignore)) return null;
            Vector3 restCentre = new(centre.x, hit.point.y + half, centre.z);
            return (restCentre - level * (_bounds.center * _scale), level);
        }

        private static (Vector3, Quaternion) Blend((Vector3 Position, Quaternion Rotation) a, (Vector3 Position, Quaternion Rotation) b, float t)
        {
            t = Mathf.SmoothStep(0f, 1f, t);
            return (Vector3.Lerp(a.Position, b.Position, t), Quaternion.Slerp(a.Rotation, b.Rotation, t));
        }

        /// <summary>The middle of the palm: halfway from the wrist to the middle finger's base.</summary>
        private static Vector3 Palm(Transform hand, Transform? middle) => middle != null ? (hand.position + middle.position) * 0.5f : hand.position;

        /// <summary>The way the fingers point, and the palm's outward direction.</summary>
        private (Vector3 Fingers, Vector3 Normal) PalmAxes(Transform hand, bool right)
        {
            Transform? middle = right ? _rightMiddle : _leftMiddle, index = right ? _rightIndex : _leftIndex, little = right ? _rightLittle : _leftLittle;
            Transform? arm = right ? _rightArm : _leftArm;
            Vector3 fingers = middle != null ? middle.position - hand.position : arm != null ? hand.position - arm.position : hand.forward;
            fingers.Normalize();
            Vector3 thumb = index != null && little != null ? index.position - little.position : hand.up;
            // Right hand: fingers x thumb side is the palm's outward direction; the left hand is mirrored.
            Vector3 normal = right ? Vector3.Cross(fingers, thumb) : Vector3.Cross(thumb, fingers);
            return (fingers, normal.sqrMagnitude > 1e-6f ? normal.normalized : -hand.up);
        }

        /// <summary>The gap between the inner skin of the two palms, along the line between them (metres).</summary>
        private float PalmGap()
        {
            Vector3 left = Palm(_leftHand!, _leftMiddle), right = Palm(_rightHand!, _rightMiddle);
            Vector3 across = (right - left).normalized;
            List<Vector3> points = Pose.Read(_animator).All;
            float leftInner = points.Where(v => (v - left).magnitude < PalmRadius).Select(v => Vector3.Dot(v - left, across)).DefaultIfEmpty(PalmDepth).Max();
            float rightInner = points.Where(v => (v - right).magnitude < PalmRadius).Select(v => Vector3.Dot(right - v, across)).DefaultIfEmpty(PalmDepth).Max();
            return (right - left).magnitude - leftInner - rightInner;
        }

        /// <summary>
        /// How far a box of the given size, turned by the rotation, reaches along an axis of the frame (the frame's own
        /// axes when none is given).
        /// </summary>
        private static float Extent(Quaternion rotation, Vector3 size, Vector3 axis, Quaternion? frame = null)
        {
            Vector3 along = frame is Quaternion f ? f * axis : axis;
            return Mathf.Abs(Vector3.Dot(rotation * Vector3.right, along)) * size.x
                   + Mathf.Abs(Vector3.Dot(rotation * Vector3.up, along)) * size.y
                   + Mathf.Abs(Vector3.Dot(rotation * Vector3.forward, along)) * size.z;
        }

        /// <summary>The bounds of the object's meshes (the most detailed level only) in its own space, at scale 1.</summary>
        private static Bounds LocalBounds(GameObject prop)
        {
            HashSet<Renderer> skip = new();
            foreach (LODGroup group in prop.GetComponentsInChildren<LODGroup>(true))
            {
                LOD[] lods = group.GetLODs();
                for (int i = 1; i < lods.Length; i++)
                    foreach (Renderer renderer in lods[i].renderers)
                        if (renderer != null) skip.Add(renderer);
            }
            Matrix4x4 toProp = prop.transform.worldToLocalMatrix;
            Bounds? bounds = null;
            foreach (Renderer renderer in prop.GetComponentsInChildren<Renderer>(true))
            {
                if (skip.Contains(renderer) || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                Mesh? mesh = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh
                    : renderer is MeshRenderer ? renderer.GetComponent<MeshFilter>()?.sharedMesh : null;
                if (mesh == null) continue;
                Matrix4x4 toLocal = toProp * renderer.transform.localToWorldMatrix;
                Bounds b = mesh.bounds;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = toLocal.MultiplyPoint3x4(b.center + Vector3.Scale(b.extents, new Vector3(corner & 1, (corner >> 1) & 1, (corner >> 2) & 1) * 2f - Vector3.one));
                    if (bounds is Bounds existing)
                    {
                        existing.Encapsulate(point);
                        bounds = existing;
                    }
                    else bounds = new Bounds(point, Vector3.zero);
                }
            }
            return bounds ?? new Bounds();
        }

        /// <summary>
        /// The held prop against the hands now (metres): the gap left between each palm's skin and the prop's side
        /// (below 0 is inside) for a prop in both hands.
        /// </summary>
        public string Check()
        {
            if (_fit.Hand != "both" || !Held) return Text("prop={0} held={1}", _fit.Item, Held);
            Vector3 left = Palm(_leftHand!, _leftMiddle), right = Palm(_rightHand!, _rightMiddle);
            Vector3 across = (right - left).normalized;
            Quaternion rotation = _prop.transform.rotation;
            float width = Extent(rotation, _bounds.size * _scale, across, Quaternion.identity);
            Vector3 middle = _prop.transform.position + rotation * (_bounds.center * _scale);
            List<Vector3> points = Pose.Read(_animator).All;
            float leftSkin = points.Where(v => (v - left).magnitude < PalmRadius).Select(v => Vector3.Dot(v - middle, across)).DefaultIfEmpty(Vector3.Dot(left - middle, across) + PalmDepth).Max();
            float rightSkin = points.Where(v => (v - right).magnitude < PalmRadius).Select(v => Vector3.Dot(v - middle, across)).DefaultIfEmpty(Vector3.Dot(right - middle, across) - PalmDepth).Min();
            return Text("prop={0} held=True left_palm_gap={1:F3} right_palm_gap={2:F3} prop_width={3:F3}",
                _fit.Item, -width * 0.5f - leftSkin, rightSkin - width * 0.5f, width);
        }

        private static string Text(string format, params object[] values) => string.Format(CultureInfo.InvariantCulture, format, values);
    }
}
