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
            "ct_anim play <clip> [target=player|<fake player id>|<object name>] [speed=1] [fade=0.3] [root=on|off] [ik=on|off] [prop=<prefab>|none] - play a clip on the character (this client only; replays record it). root=on moves the character by the clip's own root motion (walks); ik=on keeps the game's foot and look IK; prop puts that object in the hands instead of the clip's own prop (fits.json).",
            "ct_anim stop [target] [fade=0.3] - give the character back to its own animations. ct_anim status - what plays where.",
            "ct_anim fit <clip> [contact=seat|wall|none] [forward=m] [side=m] [sink=m] [gap=m] [feet=on|off] [foot_reach=m] - show or change how the clip touches the world (animations/fits.json).",
            "  A fitted clip plays on a fake player with ct_stage do <id> anim clip=<clip> [at=<near point>] [facing=deg]: seat sits on the nearest free chair or bench's sit point, wall leans on the wall behind, and the feet stay on the ground.",
            "ct_anim fit <clip> prop=<prefab>|none [prop_hand=both|right|left] [prop_from=s] [prop_to=s] [prop_size=m] [prop_forward=m] [prop_up=m] [prop_side=m] [prop_turn=deg] [prop_tilt=deg] - the object the hands hold. both: between the palms, as wide as the gap they leave (or prop_size); right/left: in that hand, where the game holds an item that has an attach model (game size), else on the palm; prop_size is its largest side (0.25 m on the palm).",
            "  Before prop_from and after prop_to (seconds of the clip; 0 is its end) the prop rests on the surface under the hands, so the clip picks it up or puts it down; with no surface within 0.6 m the hands keep it.",
            "ct_anim check [target] - the posed body against the world now: each sole's height above the ground, the gap to the wall behind (wall clips), to the seat under the hips (seat clips) and from each palm to a prop in both hands (metres; below 0 is inside)."
        };

        private static readonly Dictionary<string, AnimationClip> Clips = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
        /// <summary>The bundle files loaded, by full path: Unity refuses to load one file twice.</summary>
        private static readonly Dictionary<string, AssetBundle> Loaded = new(StringComparer.Ordinal);

        internal static string Folder => Path.Combine(BepInEx.Paths.ConfigPath, "cameraTools", "animations");

        internal static void Register()
        {
            new Terminal.ConsoleCommand("ct_anim", "Outside animation clips: ct_anim load <bundle> | list | play <clip> [target=] [speed=] [fade=] [root=] [ik=] [prop=] | stop [target] | status | fit <clip> [key=value] | check [target]", args =>
            {
                try { args.Context.AddString("OK: " + Run(args)); }
                catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
            });
        }

        private static string Run(Terminal.ConsoleEventArgs args)
        {
            string action = CommandText.Arg(args, 1, "ct_anim load <bundle> | list | play <clip> | stop [target] | status | fit <clip> | check [target]").ToLowerInvariant();
            Dictionary<string, string> keys = Keys(args, 2);
            switch (action)
            {
                case "load": return Load(CommandText.Arg(args, 2, "ct_anim load <bundle>"));
                case "fit":
                {
                    string name = CommandText.Arg(args, 2, "ct_anim fit <clip> [contact=seat|wall|none] [forward=] [side=] [sink=] [gap=] [feet=] [foot_reach=]");
                    if (keys.Count == 0) return $"fit {name}: " + (ClipFit.Find(name)?.ToString() ?? "none (the clip plays where the actor stands)");
                    return $"fit {name}: {ClipFit.Save(name, keys)} file={ClipFit.FilePath}";
                }
                case "check":
                {
                    string target = args.Length > 2 && !args[2].Contains("=") ? args[2] : Get(keys, "target", "player");
                    Animator animator = Target(target);
                    CustomAnimation? playing = animator.GetComponent<CustomAnimation>();
                    string prop = playing?.Prop != null ? " " + playing.Prop.Check() : "";
                    return $"check {animator.transform.root.name}: " + AnimFitter.Check(animator.transform.root, animator, playing?.Fit?.Contact) + prop;
                }
                case "list":
                    return Clips.Count == 0 ? "clips=0" : $"clips={Clips.Count} " + string.Join(" ", Clips.Values.Select(c =>
                        string.Format(CultureInfo.InvariantCulture, "{0}(length={1:F2} human={2} loop={3})", c.name, c.length, c.humanMotion, c.isLooping)));
                case "play":
                {
                    string name = CommandText.Arg(args, 2, "ct_anim play <clip> [target=] [speed=] [fade=] [root=] [ik=]");
                    AnimationClip clip = Clip(name);
                    Animator animator = Target(Get(keys, "target", "player"));
                    float speed = keys.ContainsKey("speed") ? CommandText.Number(keys["speed"], 0f, 10f, "speed") : 1f;
                    float fade = keys.ContainsKey("fade") ? CommandText.Number(keys["fade"], 0f, 5f, "fade") : 0.3f;
                    bool root = CommandText.Switch(Get(keys, "root", "off"), false);
                    bool ik = CommandText.Switch(Get(keys, "ik", "on"), true);
                    PropFit? prop = PropFit.Choose(ClipFit.Find(clip.name), keys.TryGetValue("prop", out string asked) ? asked : "");
                    CustomAnimation player = animator.GetComponent<CustomAnimation>() ?? animator.gameObject.AddComponent<CustomAnimation>();
                    player.Play(clip, speed, fade, root, ik, null, prop);
                    return $"playing={clip.name} on={animator.transform.root.name} speed={speed.ToString(CultureInfo.InvariantCulture)} root={root} ik={ik}" +
                           (player.Prop != null ? " " + player.Prop.Result : "");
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
                default: throw new ArgumentException("Use load, list, play, stop, status, fit or check");
            }
        }

        /// <summary>A loaded clip; when none has the name, every bundle in the animations folder not yet loaded is loaded first.</summary>
        internal static AnimationClip Clip(string name)
        {
            if (Clips.TryGetValue(name, out AnimationClip clip)) return clip;
            if (Directory.Exists(Folder))
                foreach (string file in Directory.GetFiles(Folder).Where(f => !f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !Loaded.ContainsKey(Path.GetFullPath(f))))
                {
                    try { Load(file); }
                    catch (Exception error) { cameraToolsPlugin.TemplateLogger.LogWarning($"ct_anim: skipped {Path.GetFileName(file)}: {error.Message}"); }
                }
            return Clips.TryGetValue(name, out clip) ? clip : throw new ArgumentException($"No clip '{name}' in the loaded bundles or in {Folder}: ct_anim list");
        }

        private static string Load(string file)
        {
            string path = Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(Folder, file));
            if (!File.Exists(path)) throw new ArgumentException("No bundle file at " + path);
            AssetBundle bundle = AssetBundle.LoadFromFile(path) ?? throw new InvalidOperationException("Unity could not load " + path + " (already loaded, or built for another Unity version or platform)");
            Loaded[path] = bundle;
            AnimationClip[] clips = bundle.LoadAllAssets<AnimationClip>();
            foreach (AnimationClip clip in clips) Clips[clip.name] = clip;
            return $"loaded={clips.Length} from={Path.GetFileName(path)} clips=" + string.Join(",", clips.Select(c => c.name));
        }

        /// <summary>
        /// The Animator of the local player, of the fake player (ct_stage) with that id, or of the nearest character or
        /// fake player whose object name starts with the name.
        /// </summary>
        internal static Animator Target(string name)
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
        private HandProp? _prop;
        private float _weight;
        private float _target;
        private float _fadeSpeed;
        private bool _root;

        internal AnimationClip? Clip { get; private set; }
        /// <summary>The object the hands hold while the clip plays.</summary>
        internal HandProp? Prop => _prop;
        /// <summary>The time in the clip now: a looping clip starts again at 0, a one-shot clip stays at its end.</summary>
        internal double ClipTime => !_graph.IsValid() || Clip == null || Clip.length <= 0f ? 0.0
            : Clip.isLooping ? _playable.GetTime() % Clip.length : Math.Min(_playable.GetTime(), Clip.length);
        /// <summary>The clip's contact entry (fits.json) while it plays fitted: its feet are held on the ground.</summary>
        internal ClipFit? Fit { get; private set; }
        /// <summary>What the fit measured and moved, for the log and ct_anim status.</summary>
        internal string FitResult = "";
        /// <summary>The fitted clip's foot measurements, set when it is placed; the foot IK waits for them.</summary>
        internal FootFit? Feet;
        /// <summary>While the fit reads poses, the foot IK stays off, so it does not bend the pose being measured.</summary>
        private bool _sampling;

        private void Awake()
        {
            _animator = GetComponent<Animator>();
            Character character = GetComponentInParent<Character>();
            _body = character != null ? character.GetComponent<Rigidbody>() : null;
            _view = character != null ? character.GetComponent<ZNetView>() : null;
            _figure = GetComponentInParent<Staging.StagedFigure>()?.transform;
        }

        internal void Play(AnimationClip clip, float speed, float fade, bool root, bool ik, ClipFit? fit = null, PropFit? prop = null)
        {
            DestroyGraph();
            Clip = clip;
            _root = root;
            Fit = fit;
            FitResult = "";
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
            if (prop == null) return;
            try { _prop = HandProp.Attach(this, _animator, prop); }
            catch
            {
                DestroyGraph();
                throw;
            }
        }

        internal void Stop(float fade)
        {
            _target = 0f;
            _fadeSpeed = fade > 0f ? 1f / fade : float.MaxValue;
            if (fade <= 0f) DestroyGraph();
        }

        internal string Describe() => string.Format(CultureInfo.InvariantCulture, "{0}:{1}@{2:F2}s(weight={3:F2} root={4}{5}{6})",
            transform.root.name, Clip != null ? Clip.name : "-", _graph.IsValid() ? _playable.GetTime() : 0.0, _weight, _root,
            Fit != null ? " contact=" + Fit.Contact + (FitResult.Length > 0 ? " " + FitResult : "") : "",
            _prop != null ? $" {_prop.Result} held_now={_prop.Held}" : "");

        /// <summary>
        /// The body posed at <paramref name="count"/> times spread over the clip (one: the current time), each read from
        /// the skinned meshes. The clip's time and weight are put back afterwards.
        /// </summary>
        internal List<Pose> SamplePoses(int count)
        {
            if (!_graph.IsValid() || Clip == null) throw new InvalidOperationException("No clip plays");
            double time = _playable.GetTime();
            float length = Clip.length;
            return Sample(Enumerable.Range(0, count).Select(i => count == 1 ? time : (double)length * i / count), () => Pose.Read(_animator));
        }

        /// <summary>Poses the body at each clip time and reads it; the clip's time and weight are put back afterwards.</summary>
        internal List<T> Sample<T>(IEnumerable<double> times, Func<T> read)
        {
            if (!_graph.IsValid() || Clip == null) throw new InvalidOperationException("No clip plays");
            double time = _playable.GetTime();
            List<T> results = new();
            _sampling = true;
            try
            {
                foreach (double at in times)
                {
                    _playable.SetTime(at);
                    _output.SetWeight(1f);
                    _graph.Evaluate(0f);
                    results.Add(read());
                }
            }
            finally
            {
                _playable.SetTime(time);
                _output.SetWeight(_weight);
                _sampling = false;
            }
            return results;
        }

        /// <summary>
        /// Foot IK for a fitted clip: a foot whose sole is within the fit's reach of the ground under it is set on the ground,
        /// and in a lean a raised foot within reach of the wall is set against the wall, both keeping the foot's turn, so
        /// feet neither float nor sink on a seat of another height, on sloped ground or at a wall. Unity calls this because
        /// the clip's playable asks for IK (SetApplyPlayableIK); the IK goal of a foot is its ankle.
        /// </summary>
        private void OnAnimatorIK(int layer)
        {
            if (Feet == null || Fit == null || !Fit.Feet || _sampling || !_graph.IsValid() || _weight <= 0f) return;
            Foot(AvatarIKGoal.LeftFoot, 0);
            Foot(AvatarIKGoal.RightFoot, 1);
        }

        private void Foot(AvatarIKGoal goal, int index)
        {
            FootFit feet = Feet!;
            ClipFit fit = Fit!;
            float reach = fit.FootReach;
            Vector3 ankle = _animator.GetIKPosition(goal);
            Vector3 target;
            float sole = ankle.y - feet.Sole[index];
            if (AnimFitter.Ground(ankle, ankle.y + 0.5f) is float ground && Mathf.Abs(ground - sole) <= reach)
                target = ankle + Vector3.up * (ground - sole);
            else if (feet.WallNormal is Vector3 n
                     && Physics.Raycast(ankle + n * 0.6f, -n, out RaycastHit wall, 0.6f + reach + 0.3f, AnimFitter.SolidMask, QueryTriggerInteraction.Ignore)
                     && Mathf.Abs(Vector3.Dot(ankle - wall.point, n) - feet.Back[index] - fit.Gap) <= reach)
                target = ankle - n * (Vector3.Dot(ankle - wall.point, n) - feet.Back[index] - fit.Gap);
            else return;
            _animator.SetIKPositionWeight(goal, _weight);
            _animator.SetIKRotationWeight(goal, _weight);
            _animator.SetIKPosition(goal, target);
            _animator.SetIKRotation(goal, _animator.GetIKRotation(goal));
        }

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
            _prop?.Discard();
            _prop = null;
            Clip = null;
            Fit = null;
            Feet = null;
            FitResult = "";
            _weight = 0f;
        }

        private void OnDestroy() => DestroyGraph();
    }
}
