using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Replay.Shots
{
    /// <summary>The light of one shot. It exists only while the shot runs.</summary>
    public sealed class LightingSpec
    {
        public List<LightSpec> lights = new();
        /// <summary>Fog density in place of the environment's; 0 is clear air.</summary>
        public float? fog;
        /// <summary>[r, g, b] colour of the fog in place of the environment's.</summary>
        public JToken? fogColor;
        /// <summary>[r, g, b] ambient light in place of the environment's.</summary>
        public JToken? ambient;
        /// <summary>False turns off every light that is not in <see cref="lights"/>: lamps, held items and effects.</summary>
        public bool otherLights = true;
    }

    public sealed class LightSpec
    {
        /// <summary>A world point or an actor offset, as the position of a camera key.</summary>
        public JToken? position;
        /// <summary>Name of a transform of the position's actor, for example RightHand: the light sits there, moved by the position's offset in world axes.</summary>
        public string? bone;
        /// <summary>With spot: the point the light aims at, as the lookAt of a camera key.</summary>
        public JToken? lookAt;
        /// <summary>[r, g, b], 0 to 1.</summary>
        public JToken? color;
        public float intensity = 1.5f;
        public float range = 8f;
        /// <summary>Cone angle in degrees; without it the light shines in every direction.</summary>
        public float? spot;
        public bool shadows = true;
        /// <summary>Replay seconds the light is on; the whole shot when not set.</summary>
        public float? from;
        public float? to;
        /// <summary>Replay seconds the light takes to fade out before <see cref="to"/>; it starts at full strength.</summary>
        public float fade;
        /// <summary>Diameter in metres of a visible bright ball at the light, for a flare or a spark.</summary>
        public float? ball;
    }

    /// <summary>The lights of one running shot: built when the shot starts, set every frame, removed when it stops.</summary>
    internal sealed class ShotLights : IDisposable
    {
        private readonly LightingSpec _spec;
        private readonly ShotEvaluator _evaluator;
        private readonly List<(LightSpec Spec, Light Light, GameObject? Ball)> _lights = new();
        private readonly Dictionary<Light, bool> _others = new();
        private readonly bool _fog = RenderSettings.fog;
        private readonly float _fogDensity = RenderSettings.fogDensity;
        private readonly Color _fogColor = RenderSettings.fogColor;
        private readonly Color _ambient = RenderSettings.ambientLight;

        internal ShotLights(LightingSpec spec, ShotEvaluator evaluator)
        {
            _spec = spec;
            _evaluator = evaluator;
            foreach (LightSpec entry in spec.lights)
            {
                Light light = new GameObject("cameraTools_shot_light").AddComponent<Light>();
                light.type = entry.spot.HasValue ? LightType.Spot : LightType.Point;
                light.spotAngle = entry.spot ?? 0f;
                light.color = Tint(entry.color);
                light.range = entry.range;
                light.shadows = entry.shadows ? LightShadows.Soft : LightShadows.None;
                light.renderMode = LightRenderMode.ForcePixel;
                light.enabled = false;
                _lights.Add((entry, light, entry.ball is float size ? Ball(light, size) : null));
            }
        }

        /// <summary>Checks the numbers. The evaluator checks the points.</summary>
        internal static void Validate(LightingSpec spec)
        {
            if (spec.fog is float fog && (fog < 0f || fog > 1f)) throw new ArgumentException($"lighting.fog {fog} must be from 0 to 1");
            Tint(spec.ambient);
            Tint(spec.fogColor);
            foreach (LightSpec light in spec.lights)
            {
                if (light.position == null) throw new ArgumentException("A light needs \"position\"");
                Tint(light.color);
                if (light.bone != null && (light.position is not JObject on || on["actor"] == null)) throw new ArgumentException("A light with \"bone\" needs a position with \"actor\"");
                if (light.intensity < 0f || light.range <= 0f) throw new ArgumentException("A light needs an intensity of 0 or more and a range of more than 0");
                if (light.spot is float angle && (angle < 1f || angle > 179f)) throw new ArgumentException($"Light spot angle {angle} must be from 1 to 179");
                if (light.spot.HasValue && light.lookAt == null) throw new ArgumentException("A light with \"spot\" needs \"lookAt\"");
                if (light.from is float from && light.to is float to && to <= from) throw new ArgumentException($"Light: \"to\" ({to}) must be after \"from\" ({from})");
                if (light.fade < 0f || light.fade > 0f && !light.to.HasValue) throw new ArgumentException("A light with \"fade\" needs \"to\"");
            }
        }

        private static Color Tint(JToken? token)
        {
            Vector3 value = ShotEvaluator.Vector(token, Vector3.one);
            return new Color(value.x, value.y, value.z);
        }

        private static GameObject Ball(Light light, float size)
        {
            GameObject ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            UnityEngine.Object.Destroy(ball.GetComponent<Collider>());
            ball.transform.SetParent(light.transform, false);
            ball.transform.localScale = Vector3.one * size;
            MeshRenderer renderer = ball.GetComponent<MeshRenderer>();
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            // Brighter than white, so the game's bloom gives it a glow.
            renderer.material = new Material(Shader.Find("Hidden/Internal-Colored"));
            renderer.material.SetColor("_Color", Color.Lerp(light.color, Color.white, 0.6f) * 4f);
            renderer.material.SetInt("_ZWrite", 1);
            return ball;
        }

        /// <summary>The light's bone on its actor's object now, or null: a light with no bone, or an actor that is not shown.</summary>
        private Transform? Bone(LightSpec spec)
        {
            if (spec.bone == null || !ReplayPlayer.IsPlaying) return null;
            ActorTrack track = _evaluator.Tracks.Get((string)spec.position!["actor"]!);
            GameObject? actor = ReplayPlayer.Instance.FindTarget(track.User, track.Id);
            return actor == null ? null : Utils.FindChild(actor.transform, spec.bone);
        }

        internal void Update(float time)
        {
            if (!_spec.otherLights)
                foreach (Light other in UnityEngine.Object.FindObjectsOfType<Light>())
                {
                    if (other.name == "cameraTools_shot_light") continue;
                    if (!_others.ContainsKey(other)) _others[other] = other.enabled;
                    other.enabled = false;
                }
            if (_spec.fog is float fog)
            {
                RenderSettings.fog = fog > 0f;
                RenderSettings.fogDensity = fog;
            }
            if (_spec.fogColor != null) RenderSettings.fogColor = Tint(_spec.fogColor);
            if (_spec.ambient != null) RenderSettings.ambientLight = Tint(_spec.ambient);
            foreach ((LightSpec spec, Light light, GameObject? ball) in _lights)
            {
                if (light == null) continue;
                bool on = (spec.from is not float from || time >= from - 0.0001f) && (spec.to is not float to || time < to);
                light.enabled = on;
                if (ball != null) ball.SetActive(on);
                if (!on) continue;
                light.transform.position = Bone(spec) is Transform bone
                    ? bone.position + ShotEvaluator.Vector(spec.position!["offset"], Vector3.zero) : _evaluator.Position(spec.position!, time);
                if (spec.lookAt != null) light.transform.LookAt(_evaluator.Look(spec.lookAt, time));
                light.intensity = spec.intensity * (spec.fade > 0f ? Mathf.Clamp01((spec.to!.Value - time) / spec.fade) : 1f);
            }
        }

        public void Dispose()
        {
            foreach ((LightSpec _, Light light, GameObject? ball) in _lights)
            {
                if (ball != null) UnityEngine.Object.Destroy(ball.GetComponent<MeshRenderer>().material);
                if (light != null) UnityEngine.Object.Destroy(light.gameObject);
            }
            _lights.Clear();
            foreach (KeyValuePair<Light, bool> entry in _others) if (entry.Key != null) entry.Key.enabled = entry.Value;
            _others.Clear();
            RenderSettings.fog = _fog;
            RenderSettings.fogDensity = _fogDensity;
            RenderSettings.fogColor = _fogColor;
            RenderSettings.ambientLight = _ambient;
        }
    }
}
