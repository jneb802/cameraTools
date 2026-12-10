using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace cameraTools
{
    /// <summary>
    /// Plays outside animation clips (for example Mixamo clips imported as Humanoid) on the player or another
    /// character, for shots the game's own animations cannot give. A clip plays through a PlayableGraph whose
    /// output sits on top of the character's Animator Controller; stopping it hands the body back to the controller.
    /// Humanoid clips retarget to any humanoid avatar, so one clip fits every player body.
    /// </summary>
    internal static class AnimCommands
    {
        internal static readonly string[] Reference =
        {
            "ct_anim load <bundle> - load the animation clips in an asset bundle file; a bare name is read from BepInEx/config/cameraTools/animations/.",
            "ct_anim list - loaded clips with length, humanoid flag and loop flag.",
            "ct_anim play <clip> [target=player|<fake player id>|<object name>] [speed=1] [fade=0.3] [root=on|off] [ik=on|off] - play a clip on the character (this client only; replays record it). root=on moves the character by the clip's own root motion (walks); ik=on keeps the game's foot and look IK.",
            "ct_anim stop [target] [fade=0.3] - give the character back to its own animations. ct_anim status - what plays where."
        };

        private static readonly Dictionary<string, AnimationClip> Clips = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<AssetBundle> Bundles = new List<AssetBundle>();

        internal static string Folder => Path.Combine(BepInEx.Paths.ConfigPath, "cameraTools", "animations");

        internal static void Register()
        {
            new Terminal.ConsoleCommand("ct_anim", "Outside animation clips: ct_anim load <bundle> | list | play <clip> [target=] [speed=] [fade=] [root=] [ik=] | stop [target] | status", args =>
            {
                try { args.Context.AddString("OK: " + Run(args)); }
                catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
            });
        }

        private static string Run(Terminal.ConsoleEventArgs args)
        {
            string action = CommandText.Arg(args, 1, "ct_anim load <bundle> | list | play <clip> | stop [target] | status").ToLowerInvariant();
            Dictionary<string, string> keys = Keys(args, 2);
            switch (action)
            {
                case "load": return Load(CommandText.Arg(args, 2, "ct_anim load <bundle>"));
                case "list":
                    return Clips.Count == 0 ? "clips=0" : $"clips={Clips.Count} " + string.Join(" ", Clips.Values.Select(c =>
                        string.Format(CultureInfo.InvariantCulture, "{0}(length={1:F2} human={2} loop={3})", c.name, c.length, c.humanMotion, c.isLooping)));
                case "play":
                {
                    string name = CommandText.Arg(args, 2, "ct_anim play <clip> [target=] [speed=] [fade=] [root=] [ik=]");
                    if (!Clips.TryGetValue(name, out AnimationClip clip)) throw new ArgumentException($"No clip '{name}' loaded: ct_anim list");
                    Animator animator = Target(Get(keys, "target", "player"));
                    float speed = keys.ContainsKey("speed") ? CommandText.Number(keys["speed"], 0f, 10f, "speed") : 1f;
                    float fade = keys.ContainsKey("fade") ? CommandText.Number(keys["fade"], 0f, 5f, "fade") : 0.3f;
                    bool root = CommandText.Switch(Get(keys, "root", "off"), false);
                    bool ik = CommandText.Switch(Get(keys, "ik", "on"), true);
                    CustomAnimation player = animator.GetComponent<CustomAnimation>() ?? animator.gameObject.AddComponent<CustomAnimation>();
                    player.Play(clip, speed, fade, root, ik);
                    return $"playing={clip.name} on={animator.transform.root.name} speed={speed.ToString(CultureInfo.InvariantCulture)} root={root} ik={ik}";
                }
                case "stop":
                {
                    string target = args.Length > 2 && !args[2].Contains("=") ? args[2] : Get(keys, "target", "player");
                    float fade = keys.ContainsKey("fade") ? CommandText.Number(keys["fade"], 0f, 5f, "fade") : 0.3f;
                    CustomAnimation player = Target(target).GetComponent<CustomAnimation>() ?? throw new InvalidOperationException("Nothing plays on " + target);
                    player.Stop(fade);
                    return "stopped=" + target;
                }
                case "status":
                {
                    CustomAnimation[] playing = UnityEngine.Object.FindObjectsOfType<CustomAnimation>().Where(p => p.Clip != null).ToArray();
                    return $"clips={Clips.Count} playing={playing.Length} " + string.Join(" ", playing.Select(p => p.Describe()));
                }
                default: throw new ArgumentException("Use load, list, play, stop or status");
            }
        }

        private static string Load(string file)
        {
            string path = Path.IsPathRooted(file) ? file : Path.Combine(Folder, file);
            if (!File.Exists(path)) throw new ArgumentException("No bundle file at " + path);
            AssetBundle bundle = AssetBundle.LoadFromFile(path) ?? throw new InvalidOperationException("Unity could not load " + path + " (already loaded, or built for another Unity version or platform)");
            Bundles.Add(bundle);
            AnimationClip[] clips = bundle.LoadAllAssets<AnimationClip>();
            foreach (AnimationClip clip in clips) Clips[clip.name] = clip;
            return $"loaded={clips.Length} from={Path.GetFileName(path)} clips=" + string.Join(",", clips.Select(c => c.name));
        }

        /// <summary>
        /// The Animator of the local player, of the fake player (ct_stage) with that id, or of the nearest character or
        /// fake player whose object name starts with the name.
        /// </summary>
        private static Animator Target(string name)
        {
            GameObject body;
            if (name.Equals("player", StringComparison.OrdinalIgnoreCase))
                body = (Player.m_localPlayer ?? throw new InvalidOperationException("No local player")).gameObject;
            else
            {
                Vector3 from = Utils.GetMainCamera()?.transform.position ?? Vector3.zero;
                body = Staging.StagedFigure.Live.FirstOrDefault(f => f != null && f.Id.Equals(name, StringComparison.OrdinalIgnoreCase))?.gameObject
                    ?? Character.GetAllCharacters().Where(c => c != null).Select(c => c.gameObject)
                        .Concat(Staging.StagedFigure.Live.Where(f => f != null).Select(f => f.gameObject))
                        .Where(o => o.name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(o => Vector3.Distance(o.transform.position, from)).FirstOrDefault()
                    ?? throw new ArgumentException($"No character or fake player named {name}*");
            }
            Animator animator = body.GetComponentInChildren<Animator>() ?? throw new InvalidOperationException(body.name + " has no Animator");
            if (!animator.isHuman) throw new InvalidOperationException(body.name + " has a Generic rig: Humanoid clips need a humanoid avatar");
            return animator;
        }

        private static Dictionary<string, string> Keys(Terminal.ConsoleEventArgs args, int from)
        {
            Dictionary<string, string> keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = from; i < args.Length; i++)
            {
                int split = args[i].IndexOf('=');
                if (split > 0) keys[args[i].Substring(0, split)] = args[i].Substring(split + 1);
            }
            return keys;
        }

        private static string Get(Dictionary<string, string> keys, string key, string fallback) => keys.TryGetValue(key, out string value) ? value : fallback;
    }

    /// <summary>
    /// One character's outside clip: a PlayableGraph with an output on the character's Animator. The output's weight
    /// blends the clip over the Animator Controller, so fade in and out need no controller states. With root=on the clip's
    /// root motion moves the character's body (the game uses root motion only in attacks, dodges and emotes), or a fake
    /// player's object. The replay recorder samples the bones after the Animator ran, so a recording keeps the clip.
    /// </summary>
    internal sealed class CustomAnimation : MonoBehaviour
    {
        private Animator _animator = null!;
        private Rigidbody? _body;
        private ZNetView? _view;
        /// <summary>A fake player (ct_stage) has no Character or physics: root motion moves its object along the floor.</summary>
        private Transform? _figure;
        private PlayableGraph _graph;
        private AnimationPlayableOutput _output;
        private AnimationClipPlayable _playable;
        private float _weight;
        private float _target;
        private float _fadeSpeed;
        private bool _root;

        internal AnimationClip? Clip { get; private set; }

        private void Awake()
        {
            _animator = GetComponent<Animator>();
            Character character = GetComponentInParent<Character>();
            _body = character != null ? character.GetComponent<Rigidbody>() : null;
            _view = character != null ? character.GetComponent<ZNetView>() : null;
            _figure = GetComponentInParent<Staging.StagedFigure>()?.transform;
        }

        internal void Play(AnimationClip clip, float speed, float fade, bool root, bool ik)
        {
            DestroyGraph();
            Clip = clip;
            _root = root;
            _graph = PlayableGraph.Create("ct_anim " + clip.name);
            _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
            _output = AnimationPlayableOutput.Create(_graph, "ct_anim", _animator);
            _playable = AnimationClipPlayable.Create(_graph, clip);
            _playable.SetApplyFootIK(ik);
            _playable.SetApplyPlayableIK(ik);
            _playable.SetSpeed(speed);
            _output.SetSourcePlayable(_playable);
            _weight = fade > 0f ? 0f : 1f;
            _target = 1f;
            _fadeSpeed = fade > 0f ? 1f / fade : float.MaxValue;
            _output.SetWeight(_weight);
            _graph.Play();
        }

        internal void Stop(float fade)
        {
            _target = 0f;
            _fadeSpeed = fade > 0f ? 1f / fade : float.MaxValue;
            if (fade <= 0f) DestroyGraph();
        }

        internal string Describe() => string.Format(CultureInfo.InvariantCulture, "{0}:{1}@{2:F2}s(weight={3:F2} root={4})",
            transform.root.name, Clip != null ? Clip.name : "-", _graph.IsValid() ? _playable.GetTime() : 0.0, _weight, _root);

        private void Update()
        {
            if (!_graph.IsValid()) return;
            _weight = Mathf.MoveTowards(_weight, _target, _fadeSpeed * Time.deltaTime);
            _output.SetWeight(_weight);
            if (_target == 0f && _weight <= 0f) DestroyGraph();
        }

        /// <summary>
        /// Unity calls this on every script of the Animator's object after each animation step (the game's
        /// CharacterAnimEvent takes root motion here too, so the Animator never applies it by itself).
        /// </summary>
        private void OnAnimatorMove()
        {
            if (!_root || !_graph.IsValid() || (_view != null && _view.IsValid() && !_view.IsOwner())) return;
            Vector3 delta = _animator.deltaPosition;
            delta.y = 0f;
            if (_body != null) _body.position += delta;
            else if (_figure != null) _figure.position = Staging.StagedFigure.Settle(_figure.position + delta);
        }

        private void DestroyGraph()
        {
            if (_graph.IsValid()) _graph.Destroy();
            Clip = null;
            _weight = 0f;
        }

        private void OnDestroy() => DestroyGraph();
    }
}
