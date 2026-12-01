using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Replay.Shots
{
    /// <summary>
    /// A prefab's model shown on a recorded actor's bone while the shot is inside a replay time window, for example a nocked
    /// arrow on a bow that has none. Only the model's meshes are copied: the prop has no colliders or behaviours.
    /// </summary>
    public sealed class PropSpec
    {
        /// <summary>Prefab name, for example ArrowCarapace.</summary>
        public string prefab = "";
        /// <summary>The actor (user:id) the prop is placed on.</summary>
        public string actor = "";
        /// <summary>Replay seconds the prop is shown, inclusive.</summary>
        public float from;
        public float to;
        /// <summary>Name of a transform in the actor's hierarchy, for example RightHand.</summary>
        public string bone = "";
        /// <summary>Name of a second transform; the prop's forward axis points at it.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string? toward;
        /// <summary>[x, y, z] metres from the bone, in the bone's frame.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public JToken? offset;
        /// <summary>[x, y, z] metres from the toward transform, in its frame.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public JToken? towardOffset;
        /// <summary>Metres along the forward axis the model is scaled to; its own size when not set.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public float? length;
        /// <summary>x, y, z, -x, -y or -z of the model; its longest bounds axis (positive) when not set.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string? forwardAxis;
        /// <summary>The model point placed on the bone: back (default), center, front or pivot.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string? anchor;
        /// <summary>Degrees turned around the forward axis.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public float? roll;
        /// <summary>Without toward: [x, y, z] degrees from the bone's rotation to the prop's forward axis frame.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public JToken? rotation;
    }

    /// <summary>The props of one running shot: built when the shot starts, placed every frame, destroyed when it stops.</summary>
    internal sealed class ShotProps : IDisposable
    {
        private static readonly string[] Anchors = { "back", "center", "front", "pivot" };

        private sealed class Prop
        {
            public PropSpec Spec = null!;
            public ActorTrack Track = null!;
            public GameObject Root = null!;
            public Quaternion ModelRotation;
            public Vector3 Anchor;
            public float Scale;
            public Vector3 Offset, TowardOffset, Rotation;
            public GameObject? Actor;
            public Transform? Bone, Toward;
            public bool Warned;
        }

        private readonly List<Prop> _props = new();

        internal ShotProps(ShotFile shot, ReplayTracks tracks)
        {
            try
            {
                foreach (PropSpec spec in shot.props) _props.Add(Build(spec, tracks));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>Checks the fields that need no game objects. Throws with the problem.</summary>
        internal static void Validate(PropSpec spec, ReplayTracks tracks)
        {
            string name = spec.prefab.Length > 0 ? spec.prefab : "(no prefab)";
            if (spec.prefab.Length == 0) throw new ArgumentException("A prop needs \"prefab\"");
            if (spec.actor.Length == 0) throw new ArgumentException($"Prop {name} needs \"actor\"");
            tracks.Get(spec.actor);
            if (spec.bone.Length == 0) throw new ArgumentException($"Prop {name} needs \"bone\"");
            if (spec.to <= spec.from) throw new ArgumentException($"Prop {name}: \"to\" ({spec.to}) must be after \"from\" ({spec.from})");
            if (spec.length is float length && length <= 0f) throw new ArgumentException($"Prop {name}: length must be more than 0");
            if (spec.forwardAxis != null) Axis(spec.forwardAxis);
            if (spec.anchor != null && Array.IndexOf(Anchors, spec.anchor.ToLowerInvariant()) < 0)
                throw new ArgumentException($"Prop {name}: anchor is {string.Join(", ", Anchors)}, not {spec.anchor}");
            ShotEvaluator.Vector(spec.offset, Vector3.zero);
            ShotEvaluator.Vector(spec.towardOffset, Vector3.zero);
            ShotEvaluator.Vector(spec.rotation, Vector3.zero);
        }

        internal static GameObject FindPrefab(string name)
        {
            GameObject? prefab = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(name) : null;
            if (prefab == null && ObjectDB.instance != null) prefab = ObjectDB.instance.GetItemPrefab(name);
            return prefab != null ? prefab : throw new ArgumentException($"Prop prefab {name} is not loaded");
        }

        private static Vector3 Axis(string axis) => axis.Trim().ToLowerInvariant() switch
        {
            "x" or "+x" => Vector3.right,
            "-x" => Vector3.left,
            "y" or "+y" => Vector3.up,
            "-y" => Vector3.down,
            "z" or "+z" => Vector3.forward,
            "-z" => Vector3.back,
            _ => throw new ArgumentException($"forwardAxis is x, y, z, -x, -y or -z, not {axis}")
        };

        /// <summary>True when the transform and every parent up to the prefab root are active.</summary>
        private static bool Active(Transform transform, Transform root)
        {
            for (Transform? at = transform; at != null; at = at.parent)
            {
                if (!at.gameObject.activeSelf) return false;
                if (at == root) return true;
            }
            return true;
        }

        private static Prop Build(PropSpec spec, ReplayTracks tracks)
        {
            Validate(spec, tracks);
            GameObject prefab = FindPrefab(spec.prefab);
            GameObject root = new($"cameraTools_prop_{spec.prefab}");
            Prop prop = new() { Spec = spec, Track = tracks.Get(spec.actor), Root = root };
            Matrix4x4 toRoot = prefab.transform.worldToLocalMatrix;
            Bounds bounds = default;
            bool hasBounds = false;
            foreach (Renderer source in prefab.GetComponentsInChildren<Renderer>(true))
            {
                if (!source.enabled || !Active(source.transform, prefab.transform)) continue;
                Mesh? mesh = source switch
                {
                    MeshRenderer => source.GetComponent<MeshFilter>()?.sharedMesh,
                    SkinnedMeshRenderer skinned => skinned.sharedMesh,
                    _ => null
                };
                if (mesh == null) continue;
                Matrix4x4 local = toRoot * source.transform.localToWorldMatrix;
                GameObject part = new(source.name);
                part.transform.SetParent(root.transform, false);
                part.transform.localPosition = local.GetColumn(3);
                part.transform.localRotation = local.rotation;
                part.transform.localScale = local.lossyScale;
                part.AddComponent<MeshFilter>().sharedMesh = mesh;
                MeshRenderer renderer = part.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = source.sharedMaterials;
                renderer.shadowCastingMode = source.shadowCastingMode;
                renderer.receiveShadows = source.receiveShadows;
                Bounds meshBounds = mesh.bounds;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = local.MultiplyPoint3x4(meshBounds.center + Vector3.Scale(meshBounds.extents,
                        new Vector3((corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1)));
                    if (hasBounds) bounds.Encapsulate(point);
                    else { bounds = new Bounds(point, Vector3.zero); hasBounds = true; }
                }
            }
            if (!hasBounds)
            {
                UnityEngine.Object.Destroy(root);
                throw new ArgumentException($"Prop prefab {spec.prefab} has no mesh to show");
            }
            Vector3 size = bounds.size;
            Vector3 forward = spec.forwardAxis != null ? Axis(spec.forwardAxis)
                : size.x >= size.y && size.x >= size.z ? Vector3.right : size.y >= size.z ? Vector3.up : Vector3.forward;
            float extent = Mathf.Abs(Vector3.Dot(size, forward));
            prop.Scale = spec.length is float length && extent > 0.0001f ? length / extent : 1f;
            prop.Anchor = (spec.anchor ?? "back").ToLowerInvariant() switch
            {
                "pivot" => Vector3.zero,
                "center" => bounds.center,
                "front" => bounds.center + forward * (extent * 0.5f),
                _ => bounds.center - forward * (extent * 0.5f)
            };
            // Turns the model so its forward axis is +Z and a second bounds axis is +Y.
            Vector3 up = Mathf.Abs(forward.y) > 0.5f ? Vector3.forward : Vector3.up;
            prop.ModelRotation = Quaternion.Inverse(Quaternion.LookRotation(forward, up));
            prop.Offset = ShotEvaluator.Vector(spec.offset, Vector3.zero);
            prop.TowardOffset = ShotEvaluator.Vector(spec.towardOffset, Vector3.zero);
            prop.Rotation = ShotEvaluator.Vector(spec.rotation, Vector3.zero);
            root.transform.localScale = Vector3.one * prop.Scale;
            root.SetActive(false);
            return prop;
        }

        private static Transform? Find(GameObject actor, string name)
        {
            foreach (Transform child in actor.GetComponentsInChildren<Transform>(true)) if (child.name == name) return child;
            return null;
        }

        /// <summary>Places every prop for a replay time and hides those outside their window.</summary>
        internal void Update(float time)
        {
            ReplayPlayer? player = ReplayPlayer.IsPlaying ? ReplayPlayer.Instance : null;
            foreach (Prop prop in _props)
            {
                if (prop.Root == null) continue;
                PropSpec spec = prop.Spec;
                bool show = player != null && time >= spec.from - 0.0001f && time <= spec.to + 0.0001f && Place(prop, player);
                if (prop.Root.activeSelf != show) prop.Root.SetActive(show);
            }
        }

        private static bool Place(Prop prop, ReplayPlayer player)
        {
            PropSpec spec = prop.Spec;
            GameObject? actor = player.FindTarget(prop.Track.User, prop.Track.Id);
            if (actor == null || !actor.activeInHierarchy) return false;
            // A seek can replace the actor's object; find the bones again on the new one.
            if (actor != prop.Actor || prop.Bone == null || (spec.toward != null && prop.Toward == null))
            {
                prop.Actor = actor;
                prop.Bone = Find(actor, spec.bone);
                prop.Toward = spec.toward != null ? Find(actor, spec.toward) : null;
                if (prop.Bone == null || (spec.toward != null && prop.Toward == null))
                {
                    if (!prop.Warned)
                        cameraToolsPlugin.TemplateLogger.LogWarning($"[Shots] Prop {spec.prefab}: actor {spec.actor} ({actor.name}) has no transform named " +
                            $"'{(prop.Bone == null ? spec.bone : spec.toward)}'");
                    prop.Warned = true;
                    return false;
                }
            }
            Transform bone = prop.Bone!;
            Vector3 anchor = bone.position + bone.rotation * prop.Offset;
            Quaternion facing;
            if (prop.Toward != null)
            {
                Vector3 direction = prop.Toward.position + prop.Toward.rotation * prop.TowardOffset - anchor;
                if (direction.sqrMagnitude < 0.000001f) direction = bone.forward;
                Vector3 up = Mathf.Abs(Vector3.Dot(direction.normalized, Vector3.up)) > 0.98f ? bone.forward : Vector3.up;
                facing = Quaternion.LookRotation(direction, up);
            }
            else facing = bone.rotation * Quaternion.Euler(prop.Rotation);
            facing *= Quaternion.Euler(0f, 0f, spec.roll ?? 0f);
            Quaternion rotation = facing * prop.ModelRotation;
            Transform root = prop.Root.transform;
            root.SetPositionAndRotation(anchor - rotation * (prop.Anchor * prop.Scale), rotation);
            int layer = bone.gameObject.layer;
            if (prop.Root.layer != layer)
                foreach (Transform part in root.GetComponentsInChildren<Transform>(true)) part.gameObject.layer = layer;
            return true;
        }

        public void Dispose()
        {
            foreach (Prop prop in _props) if (prop.Root != null) UnityEngine.Object.Destroy(prop.Root);
            _props.Clear();
        }
    }
}
