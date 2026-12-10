using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.IO;
using BepInEx;
using cameraTools.Markers;
using HarmonyLib;
using UnityEngine;

namespace cameraTools
{
    public class CreativeZoneCameraController : MonoBehaviour
    {
        private const string DefaultOriginText = "0 0 0";
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static bool _commandsRegistered;
        private static CreativeZoneCameraController? _instance;

        // Live rigs (ct_rig): each runs for its seconds from its start, timed from when the run began.
        private readonly List<RigSpec> _rigs = new();
        private float _rigClock;
        private int _rigIndex = -1;
        private LiveRun? _run;
        /// <summary>The rig before the current one, still moving while the current rig blends in from it.</summary>
        private LiveRun? _blendFrom;

        // ct_rig trace: one row per rendered frame with the subject and the final camera, to measure shake.
        private StreamWriter? _trace;
        private float _traceEnd;
        private int _fixedSteps;

        public enum MoveEase
        {
            Linear,
            EaseInOut,
            EaseIn,
            EaseOut
        }

        /// <summary>True while ct_rig moves the camera.</summary>
        public static bool IsRigRunning => _instance != null && _instance._rigs.Count > 0;

        private void Awake()
        {
            _instance = this;
        }

        private void OnDestroy()
        {
            if (_instance == this)
            {
                _instance = null;
            }
        }

        private void FixedUpdate() => _fixedSteps++;

        private void LateUpdate()
        {
            if (_rigs.Count > 0) UpdateRig();
        }

        /// <summary>Writes a row per frame for <paramref name="seconds"/> to a TSV file and returns its path.</summary>
        internal static string StartTrace(float seconds)
        {
            if (_instance == null) throw new InvalidOperationException("CreativeZoneCameraController is not ready.");
            if (_instance._trace != null) throw new InvalidOperationException("A trace is already running");
            string directory = Path.Combine(Paths.ConfigPath, "cameraTools", "traces");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"rig-{DateTime.UtcNow:yyyyMMdd-HHmmss}.tsv");
            _instance._trace = new StreamWriter(path);
            _instance._trace.WriteLine("frame\ttime\tdt\tfixed_steps\tinterpolation\tfeet_x\tfeet_y\tfeet_z\tbody_y\tcenter_y\theight_transform\theight_body\tcam_x\tcam_y\tcam_z\tcam_pitch\tcam_yaw");
            _instance._traceEnd = Time.time + seconds;
            _instance._fixedSteps = 0;
            _instance.StartCoroutine(_instance.TraceFrames());
            return path;
        }

        private System.Collections.IEnumerator TraceFrames()
        {
            WaitForEndOfFrame end = new();
            while (_trace != null && Time.time < _traceEnd)
            {
                yield return end;
                Character? character = (_rigs.Count > 0 ? Staging.StageRunner.FindActorCharacter(_rigs[Mathf.Max(0, _rigIndex)].Target) : null) ?? Player.m_localPlayer;
                Transform? camera = GameCamera.instance != null ? GameCamera.instance.transform : null;
                if (character == null || camera == null) continue;
                Vector3 feet = character.transform.position;
                float body = character.m_body != null ? character.m_body.position.y : float.NaN;
                float center = character.GetCenterPoint().y;
                Vector3 cam = camera.position;
                string F(float value) => value.ToString("F5", Invariant);
                _trace.WriteLine(string.Join("\t", Time.frameCount.ToString(Invariant), F(Time.time), F(Time.deltaTime), _fixedSteps.ToString(Invariant),
                    character.m_body != null ? character.m_body.interpolation.ToString() : "none", F(feet.x), F(feet.y), F(feet.z), F(body), F(center),
                    F(2f * (center - feet.y)), F(2f * (center - body)), F(cam.x), F(cam.y), F(cam.z),
                    F(NormalizeSignedAngle(camera.eulerAngles.x)), F(camera.eulerAngles.y)));
                _fixedSteps = 0;
            }
            _trace?.Dispose();
            _trace = null;
        }

        private void UpdateRig()
        {
            GameCamera camera = GameCamera.instance;
            if (camera == null) { StopRig(); return; }
            _rigClock += Time.deltaTime;
            int index = _rigs.FindLastIndex(r => r.At <= _rigClock);
            if (index < 0) return;
            RigSpec rig = _rigs[index];
            float end = rig.Seconds is float seconds ? rig.At + seconds : index + 1 < _rigs.Count ? _rigs[index + 1].At : rig.At + 10f;
            if (_rigClock > end && index == _rigs.Count - 1) { StopRig(); return; }
            if (index != _rigIndex || _run == null)
            {
                _rigIndex = index;
                _blendFrom = rig.Blend > 0f ? _run : null;
                _run = new LiveRun(rig, end);
            }
            (Vector3 position, Vector3 look, float roll) = _run.Pose(_rigClock, Time.deltaTime);
            float? fov = rig.Fov;
            if (_blendFrom != null && _rigClock < rig.At + rig.Blend)
            {
                float w = (_rigClock - rig.At) / rig.Blend;
                (position, look, roll) = RigSpec.Mix(_blendFrom.Pose(_rigClock, Time.deltaTime), (position, look, roll), w);
                if (_blendFrom.Rig.Fov is float from && fov is float to) fov = Mathf.Lerp(from, to, w);
                else fov ??= _blendFrom.Rig.Fov;
            }
            else _blendFrom = null;
            if (fov is float value) camera.m_fov = value;
            Vector3 direction = look - position;
            Quaternion rotation = Quaternion.LookRotation(direction.sqrMagnitude > 1e-4f ? direction.normalized : camera.transform.forward, Vector3.up) * Quaternion.Euler(0f, 0f, roll);
            ApplyFreeFlyTransform(camera, position, rotation);
        }

        /// <summary>One live rig from its start: the subject's place and facing when it started, and the trail state.</summary>
        private sealed class LiveRun
        {
            private readonly Vector3 _startPosition;
            private readonly float _startYaw;
            private readonly TrailFollower? _trail;
            private (Vector3 Position, Vector3 Look, float Roll) _last;
            public readonly RigSpec Rig;
            public readonly float End;

            public LiveRun(RigSpec rig, float end)
            {
                Rig = rig;
                End = end;
                (_startPosition, _startYaw, _) = LiveSubject(rig);
                _trail = rig.Kind == "trail" ? new TrailFollower(rig) : null;
            }

            /// <summary>The camera at live clock time <paramref name="clock"/>, held where it ended after <see cref="End"/>.</summary>
            public (Vector3 Position, Vector3 Look, float Roll) Pose(float clock, float dt)
            {
                if (clock > End) return _last;
                (Vector3 subject, float yaw, float height) = LiveSubject(Rig);
                if (_trail != null)
                {
                    (Vector3 position, Vector3 look) = _trail.Step(dt, subject, yaw, height);
                    return _last = (position, look, 0f);
                }
                return _last = Rig.Pose((clock - Rig.At) / (End - Rig.At), subject, height, _startPosition, _startYaw, yaw);
            }
        }

        /// <summary>The live subject of a rig: "player", a ct_stage actor id or a point.</summary>
        private static (Vector3 Position, float Yaw, float Height) LiveSubject(RigSpec rig)
        {
            if (rig.TargetPoint is Vector3 point) return (point, 0f, 0f);
            Character character = Staging.StageRunner.FindActorCharacter(rig.Target)
                                  ?? throw new InvalidOperationException($"No live actor '{rig.Target}'; use player or a ct_stage actor id");
            Vector3 feet = character.transform.position;
            return (feet, character.transform.eulerAngles.y, BodyHeight(character));
        }

        /// <summary>
        /// The character's height, from two values of the same physics step: the collider centre and the body position.
        /// The transform is interpolated between physics steps for each rendered frame and the collider is not, so a height
        /// from the collider centre and the transform rises and falls each frame while the character moves up or down.
        /// The look point then moves against the camera and the picture shakes up and down.
        /// </summary>
        internal static float BodyHeight(Character character)
        {
            float feet = character.m_body != null ? character.m_body.position.y : character.transform.position.y;
            return Mathf.Max(0.5f, 2f * (character.GetCenterPoint().y - feet));
        }

        /// <summary>Starts rigs on the live camera; their "at" times count from now.</summary>
        internal static void StartRigs(IEnumerable<RigSpec> rigs)
        {
            if (GameCamera.instance == null) throw new InvalidOperationException("GameCamera is not ready.");
            if (_instance == null) throw new InvalidOperationException("CreativeZoneCameraController is not ready.");
            List<RigSpec> list = rigs.OrderBy(r => r.At).ToList();
            if (list.Count == 0) throw new ArgumentException("No rigs to run");
            if (list[0].Blend > 0f) throw new ArgumentException($"Rig {list[0].Kind} at {list[0].At} blends, but no rig comes before it");
            foreach (RigSpec rig in list) LiveSubject(rig);
            PathPlayer.Stop();
            SetFreeFly(true);
            _instance._rigs.Clear();
            _instance._rigs.AddRange(list);
            _instance._rigClock = 0f;
            _instance._rigIndex = -1;
            _instance._run = null;
            _instance._blendFrom = null;
        }

        public static void StopRig()
        {
            if (_instance == null) return;
            _instance._rigs.Clear();
            _instance._rigIndex = -1;
            _instance._run = null;
            _instance._blendFrom = null;
        }

        public static string RigStatus()
        {
            if (!IsRigRunning) return "rig=none";
            RigSpec current = _instance!._rigs[Mathf.Max(0, _instance._rigIndex)];
            return $"{current.Describe()} clock={_instance._rigClock.ToString("F2", Invariant)} rigs={_instance._rigs.Count}";
        }

        private static Vector3 Horizontal(Vector3 value) => new(value.x, 0f, value.z);

        internal static float ApplyEasePublic(float t, MoveEase ease) => ApplyEase(t, ease);

        private static float ApplyEase(float t, MoveEase ease)
        {
            return ease switch
            {
                MoveEase.EaseInOut => t * t * (3f - 2f * t),
                MoveEase.EaseIn => t * t,
                MoveEase.EaseOut => 1f - (1f - t) * (1f - t),
                _ => t
            };
        }

        public static void SetFreeFly(bool enabled)
        {
            if (GameCamera.instance == null)
            {
                throw new InvalidOperationException("GameCamera is not ready.");
            }

            if (GameCamera.InFreeFly() != enabled)
            {
                GameCamera.instance.ToggleFreeFly();
            }
        }

        // Valheim draws its Esc menu inside the HUD, so a hidden HUD also hides the menu.
        // Show the HUD while the menu is open and hide it again when the menu closes.
        private static bool _hudHiddenUnderMenu;

        [HarmonyLib.HarmonyPatch(typeof(Menu), nameof(Menu.Show))]
        private static class MenuShowPatch
        {
            private static void Postfix()
            {
                if (Hud.instance == null || !Hud.instance.m_userHidden) return;
                _hudHiddenUnderMenu = true;
                Hud.instance.m_userHidden = false;
            }
        }

        [HarmonyLib.HarmonyPatch(typeof(Menu), nameof(Menu.Hide))]
        private static class MenuHidePatch
        {
            private static void Postfix()
            {
                if (!_hudHiddenUnderMenu) return;
                _hudHiddenUnderMenu = false;
                if (Hud.instance != null) Hud.instance.m_userHidden = true;
            }
        }

        public static void SetHudVisible(bool visible)
        {
            if (Hud.instance == null)
            {
                throw new InvalidOperationException("Hud is not ready.");
            }

            Hud.instance.m_userHidden = !visible;
        }

        public static string BuildStatus(Vector3 origin)
        {
            GameCamera camera = GameCamera.instance;
            if (camera == null)
            {
                return "ERROR: GameCamera is not ready.";
            }

            Vector3 position = camera.transform.position;
            Vector3 toOrigin = origin - position;
            Vector3 horizontal = Horizontal(toOrigin);
            float distance = toOrigin.magnitude;
            float horizontalDistance = horizontal.magnitude;
            float orbitAngle = Mathf.Atan2(position.x - origin.x, position.z - origin.z) * Mathf.Rad2Deg;
            float targetYaw = Mathf.Atan2(toOrigin.x, toOrigin.z) * Mathf.Rad2Deg;
            float targetPitch = Mathf.Atan2(toOrigin.y, horizontalDistance) * Mathf.Rad2Deg;
            float aimError = toOrigin.sqrMagnitude > 0.001f
                ? Vector3.Angle(camera.transform.forward, toOrigin.normalized)
                : 0f;

            // One line: valheimCLI passes on only the first line of a reply.
            return string.Join(" ", new[]
            {
                $"freefly={GameCamera.InFreeFly()} hudVisible={!(Hud.instance != null && Hud.instance.m_userHidden)} rig={IsRigRunning}",
                $"origin={Format(origin)} camera={Format(position)}",
                $"distance={distance:F2} horizontalDistance={horizontalDistance:F2}",
                $"orbitAngle={NormalizeDegrees(orbitAngle):F2} targetYaw={NormalizeDegrees(targetYaw):F2} targetPitch={targetPitch:F2} aimError={aimError:F2}",
                $"fov={camera.m_camera.fieldOfView:F2} roll={NormalizeSignedAngle(camera.transform.eulerAngles.z):F2} yaw={NormalizeDegrees(camera.transform.eulerAngles.y):F2} pitch={NormalizeSignedAngle(camera.transform.eulerAngles.x):F2}"
            });
        }

        public static void PlaceCamera(Vector3 position, Vector3 lookAt)
        {
            GameCamera camera = GameCamera.instance;
            if (camera == null)
            {
                throw new InvalidOperationException("GameCamera is not ready.");
            }

            Vector3 lookDirection = lookAt - position;
            if (lookDirection.sqrMagnitude < 0.001f)
            {
                throw new InvalidOperationException("Camera position and look target must differ.");
            }

            StopRig();
            PathPlayer.Stop();
            SetFreeFly(true);
            Quaternion rotation = Quaternion.LookRotation(lookDirection.normalized, Vector3.up);
            ApplyFreeFlyTransform(camera, position, rotation);
        }

        internal static void ApplyExternalTransform(Vector3 position, Quaternion rotation)
        {
            GameCamera camera = GameCamera.instance;
            if (camera == null)
            {
                return;
            }

            StopRig();
            ApplyFreeFlyTransform(camera, position, rotation);
        }

        private static void ApplyFreeFlyTransform(GameCamera camera, Vector3 position, Quaternion rotation)
        {
            camera.m_freeFlyTarget = null;
            camera.m_freeFlyLockon = null;
            camera.m_freeFlyVel = Vector3.zero;
            camera.m_freeFlyAcc = Vector3.zero;
            camera.m_freeFlySavedVel = Vector3.zero;
            camera.m_freeFlyTurnVel = Vector3.zero;
            camera.m_freeFlyYaw = NormalizeSignedAngle(rotation.eulerAngles.y);
            camera.m_freeFlyPitch = NormalizeSignedAngle(rotation.eulerAngles.x);
            camera.SetFreeFlySmoothness(0f);
            camera.transform.position = position;
            camera.transform.rotation = rotation;
        }

        public static string CaptureScreenshot(string? name)
        {
            string directory = Path.Combine(Paths.ConfigPath, "cameraTools", "screenshots");
            Directory.CreateDirectory(directory);

            string fileName = string.IsNullOrWhiteSpace(name)
                ? $"cameraTools_{DateTime.UtcNow:yyyyMMdd_HHmmss}.png"
                : SanitizeFileName(name ?? "");
            if (!fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                fileName += ".png";
            }

            string path = Path.Combine(directory, fileName);
            ScreenCapture.CaptureScreenshot(path);
            return path;
        }

        private static System.Collections.IEnumerator HideOverlaysForCapture()
        {
            bool hidden = cameraTools.Replay.FightOverlay.Hidden;
            cameraTools.Replay.FightOverlay.Hidden = true;
            yield return new WaitForEndOfFrame();
            yield return null;
            cameraTools.Replay.FightOverlay.Hidden = hidden;
        }

        internal static Vector3 ParseOrigin(Terminal.ConsoleEventArgs args, int startIndex)
        {
            if (args.Length < startIndex + 3)
            {
                return Vector3.zero;
            }

            return new Vector3(
                ParseFloat(args[startIndex]),
                ParseFloat(args[startIndex + 1]),
                ParseFloat(args[startIndex + 2]));
        }

        internal static MoveEase ParseEase(string value)
        {
            return value switch
            {
                "linear" => MoveEase.Linear,
                "ease" => MoveEase.EaseInOut,
                "in" => MoveEase.EaseIn,
                "out" => MoveEase.EaseOut,
                _ => throw new ArgumentException($"Invalid ease: {value}. Use linear, ease, in, or out.")
            };
        }

        internal static float ParseFloat(string value)
        {
            if (!float.TryParse(value, NumberStyles.Float, Invariant, out float parsed) &&
                !float.TryParse(value, out parsed))
            {
                throw new ArgumentException($"Invalid number: {value}");
            }

            return parsed;
        }

        private static string Format(Vector3 value)
        {
            return $"{value.x:F2},{value.y:F2},{value.z:F2}";
        }

        private static float NormalizeDegrees(float value)
        {
            value %= 360f;
            return value < 0f ? value + 360f : value;
        }

        private static float NormalizeSignedAngle(float value)
        {
            value = NormalizeDegrees(value);
            return value > 180f ? value - 360f : value;
        }

        private static string SanitizeFileName(string value)
        {
            string fileName = Path.GetFileName(value.Trim());
            foreach (char invalid in Path.GetInvalidFileNameChars())
            {
                fileName = fileName.Replace(invalid, '_');
            }

            return string.IsNullOrWhiteSpace(fileName) ? "cameraTools.png" : fileName;
        }

        internal static void RegisterCommands()
        {
            if (_commandsRegistered)
            {
                return;
            }

            _commandsRegistered = true;

            _ = new Terminal.ConsoleCommand("ct_freefly", "Set camera freefly: ct_freefly <on|off|toggle|status>", args =>
            {
                try
                {
                    string mode = args.Length >= 2 ? args[1].ToLowerInvariant() : "status";
                    if (mode == "on")
                    {
                        SetFreeFly(true);
                    }
                    else if (mode == "off")
                    {
                        SetFreeFly(false);
                    }
                    else if (mode == "toggle")
                    {
                        if (GameCamera.instance == null)
                        {
                            throw new InvalidOperationException("GameCamera is not ready.");
                        }

                        GameCamera.instance.ToggleFreeFly();
                    }
                    else if (mode != "status")
                    {
                        args.Context.AddString("Usage: ct_freefly <on|off|toggle|status>");
                        return;
                    }

                    args.Context.AddString($"OK: freefly={GameCamera.InFreeFly()}");
                }
                catch (Exception ex)
                {
                    args.Context.AddString(CommandText.Error(ex));
                }
            });

            _ = new Terminal.ConsoleCommand("ct_hud", "Set HUD visibility: ct_hud <show|hide|toggle|status>", args =>
            {
                try
                {
                    string mode = args.Length >= 2 ? args[1].ToLowerInvariant() : "status";
                    bool visible = !(Hud.instance != null && Hud.instance.m_userHidden);
                    if (mode == "show")
                    {
                        SetHudVisible(true);
                    }
                    else if (mode == "hide")
                    {
                        SetHudVisible(false);
                    }
                    else if (mode == "toggle")
                    {
                        SetHudVisible(!visible);
                    }
                    else if (mode != "status")
                    {
                        args.Context.AddString("Usage: ct_hud <show|hide|toggle|status>");
                        return;
                    }

                    args.Context.AddString($"OK: hudVisible={!(Hud.instance != null && Hud.instance.m_userHidden)}");
                }
                catch (Exception ex)
                {
                    args.Context.AddString(CommandText.Error(ex));
                }
            });

            _ = new Terminal.ConsoleCommand("ct_status", $"Report camera position relative to origin. Usage: ct_status [x y z], default {DefaultOriginText}", args =>
            {
                try
                {
                    args.Context.AddString(BuildStatus(ParseOrigin(args, 1)));
                }
                catch (Exception ex)
                {
                    args.Context.AddString(CommandText.Error(ex));
                }
            });

            _ = new Terminal.ConsoleCommand("ct_prepare", "Enable freefly and hide HUD. Usage: ct_prepare [x y z]", args =>
            {
                try
                {
                    SetFreeFly(true);
                    SetHudVisible(false);
                    args.Context.AddString("OK: camera prepared");
                    args.Context.AddString(BuildStatus(ParseOrigin(args, 1)));
                }
                catch (Exception ex)
                {
                    args.Context.AddString(CommandText.Error(ex));
                }
            });

            _ = new Terminal.ConsoleCommand("ct_place", "Place free camera and look at target. Usage: ct_place <cameraX cameraY cameraZ> <lookX lookY lookZ>", args =>
            {
                try
                {
                    if (args.Length < 7)
                    {
                        args.Context.AddString("Usage: ct_place <cameraX cameraY cameraZ> <lookX lookY lookZ>");
                        return;
                    }

                    Vector3 position = ParseOrigin(args, 1);
                    Vector3 lookAt = ParseOrigin(args, 4);
                    PlaceCamera(position, lookAt);
                    args.Context.AddString($"OK: camera={Format(position)} lookAt={Format(lookAt)}");
                    args.Context.AddString(BuildStatus(lookAt));
                }
                catch (Exception ex)
                {
                    args.Context.AddString(CommandText.Error(ex));
                }
            });

            _ = new Terminal.ConsoleCommand("ct_rig", "Live camera moves: ct_rig <" + string.Join("|", RigSpec.Kinds) + "> [key=value ...] | run <file> | stop | status | trace <seconds>", args =>
            {
                try
                {
                    string mode = args.Length >= 2 ? args[1].ToLowerInvariant() : "status";
                    if (mode == "trace")
                    {
                        string path = StartTrace(CommandText.Number(CommandText.Arg(args, 2, "ct_rig trace <seconds>"), 0.1f, 600f, "seconds"));
                        args.Context.AddString($"ACCEPTED: trace={path}");
                        return;
                    }
                    if (mode == "stop") StopRig();
                    else if (mode == "run")
                    {
                        string name = CommandText.Arg(args, 2, "ct_rig run <file>");
                        string path = System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "cameraTools", "rigs", name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name : name + ".json");
                        if (!System.IO.File.Exists(path)) throw new ArgumentException($"No rig file {path}");
                        StartRigs(Newtonsoft.Json.Linq.JArray.Parse(System.IO.File.ReadAllText(path)).OfType<Newtonsoft.Json.Linq.JObject>().Select(RigSpec.Parse));
                    }
                    else if (Array.IndexOf(RigSpec.Kinds, mode) >= 0) StartRigs(new[] { RigSpec.Parse(mode, args.Args.Skip(2)) });
                    else if (mode != "status") throw new ArgumentException("Usage: ct_rig <" + string.Join("|", RigSpec.Kinds) + "> [key=value ...] | run <file> | stop | status");
                    args.Context.AddString("OK: " + RigStatus());
                }
                catch (Exception ex)
                {
                    args.Context.AddString(CommandText.Error(ex));
                }
            });

            _ = new Terminal.ConsoleCommand("ct_screenshot", "Capture a PNG screenshot. Usage: ct_screenshot [filename] [--overlays]", args =>
            {
                try
                {
                    bool overlays = args.Args.Contains("--overlays");
                    string? fileName = args.Args.Skip(1).FirstOrDefault(arg => arg != "--overlays");
                    // The capture happens at the end of this frame; the replay guides stay out of it unless asked for.
                    if (!overlays && _instance != null) _instance.StartCoroutine(HideOverlaysForCapture());
                    args.Context.AddString($"OK: screenshot={CaptureScreenshot(fileName)} overlays={overlays}");
                }
                catch (Exception ex)
                {
                    args.Context.AddString(CommandText.Error(ex));
                }
            });
        }

        [HarmonyPatch(typeof(Terminal), nameof(Terminal.InitTerminal))]
        private static class TerminalInitPatch
        {
            private static void Postfix() => RegisterCommands();
        }
    }
}
