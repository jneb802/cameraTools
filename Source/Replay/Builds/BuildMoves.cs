using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BepInEx;
using Newtonsoft.Json;
using UnityEngine;

namespace cameraTools.Replay.Builds
{
    /// <summary>
    /// The builds that move in the playing replay. ReplayPlayer updates them with the replay time after it placed the
    /// recorded objects and before the camera moves, so play, scrub, preview, check and render all show the same pose.
    /// </summary>
    internal sealed class BuildMoves
    {
        private const string Usage = "ct_build_move load <file> | unload [name] | status | path <name> [seconds between lines]";
        private static readonly JsonSerializerSettings Strict = new() { MissingMemberHandling = MissingMemberHandling.Error };

        private readonly ReplayPlayer _player;
        private readonly List<BuildMove> _moves = new();
        private uint _nextId = 1;

        internal BuildMoves(ReplayPlayer player) => _player = player;

        internal IEnumerable<BuildMove> All => _moves;

        internal static void Register()
        {
            new Terminal.ConsoleCommand("ct_build_move", "Move a whole build along a path in the playing replay: " + Usage, args =>
            {
                try
                {
                    if (!ReplayPlayer.IsPlaying) throw new InvalidOperationException("Open a replay first");
                    foreach (string line in ReplayPlayer.Instance.Builds!.Run(args)) args.Context.AddString(line);
                }
                catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
            }, isCheat: false);
        }

        private IEnumerable<string> Run(Terminal.ConsoleEventArgs args)
        {
            switch (args.Length > 1 ? args[1].ToLowerInvariant() : "status")
            {
                case "load": return new[] { Load(CommandText.Arg(args, 2, Usage)) };
                case "unload": return new[] { Unload(args.Length > 2 ? args[2] : null) };
                case "status": return new[] { $"OK: moves={_moves.Count}" }.Concat(_moves.Select(Describe));
                case "path":
                {
                    BuildMove move = Get(CommandText.Arg(args, 2, Usage));
                    return PathLines(move, args.Length > 3 ? CommandText.Number(args[3], 0.05f, 60f, "Seconds between lines") : 1f);
                }
                default: throw new ArgumentException("Usage: " + Usage);
            }
        }

        private string Load(string name)
        {
            RequireIdle();
            string path = Path.IsPathRooted(name) ? name : Path.Combine(Paths.ConfigPath, "cameraTools", "moves", name);
            if (!File.Exists(path)) path += ".json";
            if (!File.Exists(path)) throw new ArgumentException($"Move file not found: {path}");
            MoveFile file;
            try { file = JsonConvert.DeserializeObject<MoveFile>(File.ReadAllText(path), Strict) ?? throw new ArgumentException("The move file is empty"); }
            catch (JsonException error) { throw new ArgumentException($"{Path.GetFileName(path)} is not a valid move file: {error.Message}"); }
            if (file.name.Length == 0) file.name = Path.GetFileNameWithoutExtension(path);
            // Loading a file again replaces its move. Show the pieces first, so the selection finds them.
            Remove(_moves.FirstOrDefault(move => move.Name == file.name));
            if (_player.Tracks.Names.ContainsKey(file.name) || file.name.Contains(':')) throw new ArgumentException($"The name '{file.name}' is taken or has a ':'; set another \"name\"");
            List<BuildPart> parts = BuildSelection.Find(file.select, Path.GetDirectoryName(path)!);
            HashSet<(long, uint)> taken = new(_moves.SelectMany(move => move.Parts));
            if (parts.Any(part => taken.Contains((part.User, part.Id)))) throw new InvalidOperationException("A loaded move already has some of these pieces");
            BuildMove added = new(file, parts, _nextId++, _player.Duration);
            _moves.Add(added);
            _player.Tracks.Add(added.Track, added.Name);
            _player.CameraRig?.Add((added.Track.User, added.Track.Id), $"Build: {added.Name}", 0f);
            float gap, at;
            float? unloaded;
            try
            {
                added.Update(_player.PlaybackTime);
                (gap, at, unloaded) = added.Clearance();
            }
            catch
            {
                Remove(added);
                throw;
            }
            string warning = unloaded is float missing ? $" WARNING: no loaded terrain under the build at {F(missing)} s" : gap < 0f ? $" WARNING: the build is in the terrain at {F(at)} s" : "";
            cameraToolsPlugin.TemplateLogger.LogInfo($"[BuildMoves] Loaded {Describe(added)}");
            return $"OK: {Describe(added)} terrainClearance={F(gap)} at={F(at)}{warning}";
        }

        private string Unload(string? name)
        {
            RequireIdle();
            List<BuildMove> chosen = name != null ? new List<BuildMove> { Get(name) } : _moves.ToList();
            foreach (BuildMove move in chosen) Remove(move);
            return $"OK: unloaded={chosen.Count} moves={_moves.Count}";
        }

        // A shot hides objects on its own, and a render must not change halfway.
        private static void RequireIdle()
        {
            if (Shots.ShotPlayer.Instance.Busy) throw new InvalidOperationException("A shot is running; use ct_shot stop, or wait for the render");
        }

        private BuildMove Get(string name) => _moves.FirstOrDefault(move => string.Equals(move.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No loaded move '{name}'; loaded: {(_moves.Count > 0 ? string.Join(", ", _moves.Select(move => move.Name)) : "none")}");

        /// <summary>Refuses a shot whose moves are not loaded, because it would show the build standing still.</summary>
        internal void Require(IEnumerable<string> names)
        {
            foreach (string name in names)
                if (!_moves.Any(move => string.Equals(move.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"The shot needs the build move '{name}'; use ct_build_move load {name}");
        }

        private void Remove(BuildMove? move)
        {
            if (move == null) return;
            _moves.Remove(move);
            _player.Tracks.Remove(move.Track, move.Name);
            _player.CameraRig?.Remove((move.Track.User, move.Track.Id));
            move.Dispose();
        }

        internal void Clear()
        {
            foreach (BuildMove move in _moves.ToList()) Remove(move);
        }

        internal void Update(float time)
        {
            foreach (BuildMove move in _moves.ToList())
            {
                try { move.Update(time); }
                catch (Exception error)
                {
                    cameraToolsPlugin.TemplateLogger.LogError($"[BuildMoves] {move.Name} stopped, its pieces are back in place: {error}");
                    Remove(move);
                }
            }
        }

        /// <summary>The object that shows a moving build, for the camera tools.</summary>
        internal GameObject? Root(long user, uint id) => user != BuildMove.User ? null : _moves.FirstOrDefault(move => move.Track.Id == id)?.Root;

        /// <summary>
        /// Turns the colliders of the hidden pieces off until it is disposed, so rays do not hit a build that is somewhere
        /// else. Use it inside one frame only: a physics step or a support check in between would see pieces without colliders.
        /// </summary>
        internal IDisposable WithoutRestColliders() => new ColliderPause(_moves.SelectMany(move => move.RestColliders()).ToList());

        private sealed class ColliderPause : IDisposable
        {
            private readonly List<Collider> _colliders;

            internal ColliderPause(List<Collider> colliders)
            {
                _colliders = colliders;
                foreach (Collider collider in _colliders) collider.enabled = false;
            }

            public void Dispose()
            {
                foreach (Collider collider in _colliders) if (collider != null) collider.enabled = true;
            }
        }

        /// <summary>Position and rotation of every moving build as drawn now, for the render log.</summary>
        internal Dictionary<string, object> Poses() => _moves.ToDictionary(move => move.Name, move => (object)new Dictionary<string, object>
        {
            ["pivot"] = ReplayEvents.Round(move.Root.transform.position), ["rotation"] = Shots.ShotPlayer.Quat(move.Root.transform.rotation)
        });

        private static string Describe(BuildMove move) =>
            $"name={move.Name} actor={move.Track.Key} pieces={move.Count} size={F(move.Rest.size)} pivot={F(move.Pivot)} from={F(move.Path.KeyTimes[0])} to={F(move.Path.KeyTimes[move.Path.KeyTimes.Length - 1])} " +
            $"metres={F(move.Path.Length)} maxSpeed={F(move.Path.MaxSpeed)} maxBank={F(move.Path.MaxBank)}";

        private static IEnumerable<string> PathLines(BuildMove move, float step)
        {
            yield return "OK: " + Describe(move);
            float end = move.Path.KeyTimes[move.Path.KeyTimes.Length - 1];
            for (float time = move.Path.KeyTimes[0]; time < end + step; time += step)
            {
                float at = Mathf.Min(time, end);
                move.Track.Sample(at, out Vector3 feet, out Quaternion rotation);
                Vector3 nose = rotation * Vector3.forward, side = rotation * Vector3.right;
                yield return $"t={F(at)} pivot={F(feet + Vector3.up * move.Track.Height * 0.5f)} yaw={F(Mathf.Atan2(nose.x, nose.z) * Mathf.Rad2Deg)} noseUp={F(Mathf.Asin(Mathf.Clamp(nose.y, -1f, 1f)) * Mathf.Rad2Deg)} rightDown={F(-Mathf.Asin(Mathf.Clamp(side.y, -1f, 1f)) * Mathf.Rad2Deg)}";
            }
        }

        private static string F(float value) => value.ToString("F2", CultureInfo.InvariantCulture);
        private static string F(Vector3 value) => $"{F(value.x)},{F(value.y)},{F(value.z)}";
    }
}
