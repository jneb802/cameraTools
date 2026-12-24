using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace cameraTools.Replay
{
    public static class ReplayCommands
    {
        internal const string ReplayUsage = "ct_replay record|state|status|media|structures|targets|where <user:id>|map [time|from-to] [sizeMeters] [pixels]|scene-export [margin]|digest [rate]|tag [label]|tags|untag <id>|events [death|attack|damage|hit] [user:id]|target [user:id]|find [user:id]|view [user:id] <aim|attach|front|third|projectile>|detach|recorded [on|off|status]|follow <user:id> <x> <y> <z> [local]|pause|play|seek <seconds>|speed <0.1-16>|music [index]|volume <0-1>|ui [show|hide|toggle|status]|effects [list|hidden|hide <names>|show <names|all>]|structure add <name> <x> <y> <z> [yaw] [--save]|exit";
        internal const string RecordUsage = "record [name] | record start [name] [--rate 30|60] [--allowfly] | record stop | record status";
        internal const string FileUsage = "replay <file> | replay list | replay info <file> | replay events <file> | replay digest <file> [rate] | replay downsample <file> <new name> | replay folder | replay browser <open|close|status> | replay exit";

        /// <summary>ct_replay effects hidden|hide|show: works in any game state; list needs an open replay.</summary>
        private static string Effects(Terminal.ConsoleEventArgs args)
        {
            string mode = args[2].ToLowerInvariant();
            List<string> names = Enumerable.Range(3, Math.Max(0, args.Length - 3)).SelectMany(i => ReplayEffectFilter.Split(args[i])).ToList();
            switch (mode)
            {
                case "hidden": return ReplayEffectFilter.Describe();
                case "hide":
                    if (names.Count == 0) throw new ArgumentException("ct_replay effects hide <name,name> (effect prefabs or audio clips; ct_replay effects list shows them)");
                    ReplayEffectFilter.Hide(names);
                    return ReplayEffectFilter.Describe();
                case "show":
                    if (names.Count == 0) throw new ArgumentException("ct_replay effects show <name,name|all>");
                    ReplayEffectFilter.Show(names);
                    return ReplayEffectFilter.Describe();
                default: throw new ArgumentException("ct_replay effects [list|hidden|hide <names>|show <names|all>]");
            }
        }

        /// <summary>The recorded effect prefabs and audio clips with how often each occurs, marking the hidden ones.</summary>
        private static string EffectList(ReplayFile file)
        {
            IEnumerable<string> effects = file.Effects.GroupBy(e => e.Prefab).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
                .Select(g => $"effect {g.Key} x{g.Count()}{(ReplayEffectFilter.IsHidden(g.Key) ? " (hidden)" : "")}");
            IEnumerable<string> sounds = file.Sounds.GroupBy(s => s.Clip).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
                .Select(g => $"sound {g.Key} x{g.Count()}{(ReplayEffectFilter.IsHidden(g.Key) ? " (hidden)" : "")}");
            List<string> lines = effects.Concat(sounds).ToList();
            return string.Join("\n", lines) + (lines.Count > 0 ? "\n" : "") + $"OK: {file.Effects.Count} effect tracks, {file.Sounds.Count} sound tracks; {ReplayEffectFilter.Describe()}";
        }

        /// <summary>
        /// ct_replay structure add: puts a mod structure (an encounter room) into the open replay for its whole length,
        /// for a take whose recording missed it; its mod's builder builds it like a recorded one. --save writes it into
        /// the replay file so later sessions, solves and renders have it.
        /// </summary>
        private static string AddStructure(ReplayPlayer player, Terminal.ConsoleEventArgs args)
        {
            const string usage = "ct_replay structure add <name> <x> <y> <z> [yaw] [--save]";
            if (CommandText.Arg(args, 2, usage).ToLowerInvariant() != "add") throw new ArgumentException(usage);
            string name = CommandText.Arg(args, 3, usage);
            Vector3 position = new(CommandText.Number(CommandText.Arg(args, 4, usage), -100000f, 100000f, "x"),
                CommandText.Number(CommandText.Arg(args, 5, usage), -10000f, 20000f, "y"),
                CommandText.Number(CommandText.Arg(args, 6, usage), -100000f, 100000f, "z"));
            bool save = false;
            float yaw = 0f;
            for (int i = 7; i < args.Length; i++)
            {
                if (args[i] == "--save") save = true;
                else yaw = CommandText.Number(args[i], -360f, 360f, "yaw");
            }
            ReplayFile file = player.File;
            if (file.Structures.Any(t => t.Name == name && Vector3.Distance(t.Position, position) < 0.5f))
                return $"{name} is already in this replay; " + (player.Structures?.Status(player.PlaybackTime) ?? "");
            file.Structures.Add(new StructureTrack { Name = name, Position = position, Rotation = Quaternion.Euler(0f, yaw, 0f), Start = 0f, End = float.PositiveInfinity });
            player.Structures?.Update(player.PlaybackTime);
            string saved = "";
            if (save)
            {
                string path = player.FilePath ?? throw new InvalidOperationException("This replay has no file to save into");
                ReplayFileIO.Write(path, file);
                saved = $"; saved into {Path.GetFileName(path)}";
            }
            return $"added {name} at {position.x:F1},{position.y:F1},{position.z:F1}{saved}; " + (player.Structures?.Status(player.PlaybackTime) ?? "rebuilt only in a replay session");
        }

        public static void Register()
        {
            new Terminal.ConsoleCommand("ct_replay", ReplayUsage, args =>
            {
                try
                {
                    string action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
                    // These answer in any game state, so an agent can wait for a session to finish loading.
                    if (action == "record") { RunRecord(args, 2); return; }
                    if (action == "state") { args.Context.AddString("OK: " + State()); return; }
                    if (action == "effects" && args.Length > 2 && args[2].ToLowerInvariant() != "list")
                    {
                        args.Context.AddString("OK: " + Effects(args));
                        return;
                    }
                    if (!ReplayPlayer.IsPlaying) throw new InvalidOperationException("Start a replay first. " + State());
                    ReplayPlayer player = ReplayPlayer.Instance;
                    ReplayCameraRig rig = player.CameraRig!;
                    switch (action)
                    {
                        case "status": args.Context.AddString("OK: " + Status(player)); return;
                        case "recorded":
                            string mode = args.Length > 2 ? args[2].ToLowerInvariant() : "on";
                            if (mode != "status")
                            {
                                if (CommandText.Switch(mode, player.FollowingRecordedCamera)) player.FollowRecordedCamera();
                                else if (player.FollowingRecordedCamera) player.Detach();
                            }
                            args.Context.AddString($"OK: recordedCamera={player.FollowingRecordedCamera} available={player.HasRecordedCamera}");
                            return;
                        case "exit":
                            bool isolated = player.Isolated;
                            if (isolated) ReplaySession.Exit(); else player.StopPlayback();
                            args.Context.AddString(isolated ? "ACCEPTED: returning to the main menu; poll ct_replay state until state=menu" : "OK: replay stopped");
                            return;
                        case "target":
                            if (args.Length > 2) Select(rig, args[2]);
                            args.Context.AddString($"OK: target={rig.SelectedActor} label=\"{(rig.Labels.Count > 0 ? rig.Labels[rig.Selected] : "")}\"");
                            return;
                        case "view":
                            if (args.Length > 3) Select(rig, args[2]);
                            rig.SetView(CommandText.Arg(args, args.Length > 3 ? 3 : 2, "ct_replay view [user:id] <aim|attach|front|third|projectile>").ToLowerInvariant());
                            args.Context.AddString($"OK: target={rig.SelectedActor} camera=\"{rig.Status}\"");
                            return;
                        case "find":
                            if (args.Length > 2) Select(rig, args[2]);
                            rig.SeekToSelected();
                            args.Context.AddString($"OK: target={rig.SelectedActor} time={player.PlaybackTime:F3} paused={player.IsPaused}");
                            return;
                        case "music":
                            ReplayMusic music = player.Music!;
                            if (args.Length > 2)
                            {
                                int index = (int)CommandText.Number(args[2], 0, music.Labels.Count - 1, "Music index");
                                music.Select(index);
                            }
                            args.Context.AddString($"OK: music={music.Selected} label=\"{music.Labels[music.Selected]}\" volume={music.Volume:F2}");
                            args.Context.AddString(string.Join("; ", music.Labels.Select((label, index) => $"{index}: {label}")));
                            return;
                        case "volume":
                            player.Music!.Volume = CommandText.Number(CommandText.Arg(args, 2, "ct_replay volume <0-1>"), 0, 1, "Music volume");
                            args.Context.AddString($"OK: volume={player.Music.Volume:F2}");
                            return;
                        case "ui":
                            if (args.Length <= 2) CameraToolsPanel.Visible = !CameraToolsPanel.Visible;
                            else if (args[2].ToLowerInvariant() != "status") CameraToolsPanel.Visible = CommandText.Switch(args[2], CameraToolsPanel.Visible);
                            if (args.Length <= 2 || args[2].ToLowerInvariant() != "status") CameraToolsPanel.Tab = CameraToolsPanel.PanelTab.Replay;
                            args.Context.AddString($"OK: panel={CameraToolsPanel.Visible} tab={CameraToolsPanel.Tab.ToString().ToLowerInvariant()}");
                            return;
                        case "structure":
                            args.Context.AddString("OK: " + AddStructure(player, args));
                            return;
                        case "structures":
                            args.Context.AddString("OK: " + (player.Structures?.Status(player.PlaybackTime) ?? $"structures={player.File.Structures.Count} shown=0 (rebuilt only in a replay session)"));
                            return;
                        case "targets": args.Context.AddString("OK: " + player.Targets()); return;
                        case "map": args.Context.AddString("OK: " + Shots.ShotCommands.Map(args, 2)); return;
                        case "scene-export":
                            args.Context.AddString("OK: " + FightOverlay.Instance.SceneExport(args.Length > 2 ? CommandText.Number(args[2], 0f, 200f, "Margin") : 30f));
                            return;
                        case "where":
                            args.Context.AddString("OK: " + Where(player, CommandText.Arg(args, 2, "ct_replay where <user:id>")));
                            return;
                        case "digest":
                            args.Context.AddString(SessionDigest(player, args.Length > 2 ? CommandText.Number(args[2], 1, 60, "Track rate") : 10f));
                            return;
                        case "tag":
                            Highlight added = Highlights.Add(args.Length > 2 ? string.Join(" ", args.Args.Skip(2)) : "");
                            args.Context.AddString("OK: " + Highlights.Line(added));
                            return;
                        case "tags":
                            args.Context.AddString($"OK: highlights={player.Highlights.Count} file={(player.FilePath != null ? Highlights.JsonPath(player.FilePath) : "none")}");
                            foreach (Highlight highlight in player.Highlights) args.Context.AddString(Highlights.Line(highlight));
                            return;
                        case "untag":
                            int removeId = (int)CommandText.Number(CommandText.Arg(args, 2, "ct_replay untag <id>"), 1, int.MaxValue, "Highlight id");
                            if (!Highlights.Remove(removeId)) throw new ArgumentException($"No highlight {removeId}; use ct_replay tags");
                            args.Context.AddString($"OK: removed={removeId} highlights={player.Highlights.Count}");
                            return;
                        case "events":
                            foreach (string line in EventLines(player.Events, args)) args.Context.AddString(line);
                            return;
                        case "effects":
                            foreach (string line in EffectList(player.File).Split('\n')) args.Context.AddString(line);
                            return;
                        case "media":
                            foreach (string line in player.Media().Split('\n')) args.Context.AddString(line);
                            args.Context.AddString("OK: media");
                            return;
                        case "pause": player.SetPaused(true); break;
                        case "play": player.SetPaused(false); break;
                        case "detach": player.Detach(); break;
                        case "seek": player.Seek(CommandText.Number(CommandText.Arg(args, 2, "ct_replay seek <seconds>"), 0, player.Duration, "Seek time")); break;
                        case "speed": player.SetSpeed(CommandText.Number(CommandText.Arg(args, 2, "ct_replay speed <0.1-16>"), 0.1f, ReplayPlayer.MaxSpeed, "Speed")); break;
                        case "follow":
                            (long user, uint id) = CommandText.Actor(CommandText.Arg(args, 2, "ct_replay follow <user:id> <x> <y> <z> [local]"));
                            Vector3 offset = new(Coordinate(args, 3), Coordinate(args, 4), Coordinate(args, 5));
                            player.Follow(user, id, offset, args.Length > 6 && args[6].ToLowerInvariant() == "local");
                            break;
                        default: throw new ArgumentException("Unknown replay action. Usage: " + ReplayUsage);
                    }
                    args.Context.AddString($"OK: {action} " + Status(player));
                }
                catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
            });
            new Terminal.ConsoleCommand("record", "Recording: " + RecordUsage, args => RunRecord(args, 1), optionsFetcher: () => new List<string> { "start", "stop", "status" });
            new Terminal.ConsoleCommand(
                "replay",
                "Replay: replay <file> (from the main menu: opens it on its own; in a world: plays it over the world) | replay list | replay info <file> | replay events <file> (writes <file>.events.json) | replay folder | replay browser <open|close|status> | replay exit",
                RunReplay,
                optionsFetcher: GetReplayOptions
            );
        }

        /// <summary>Where the game and cameraTools are, in one line that answers in every game state.</summary>
        internal static string State()
        {
            string state = ReplayPlayer.IsPlaying ? (ReplayPlayer.Instance.Isolated ? "session" : "overlay")
                : ReplaySession.Active || ReplayBrowser.Loading ? "loading"
                : FejdStartup.instance != null ? "menu"
                : Player.m_localPlayer != null ? "world" : "loading";
            return $"state={state} playing={ReplayPlayer.IsPlaying} browser={(ReplayBrowser.Visible ? "open" : "closed")} recording={ReplayRecorder.Instance.State}";
        }

        private static string Status(ReplayPlayer player) =>
            $"time={player.PlaybackTime:F3} {Sun()} duration={player.Duration:F3} paused={player.IsPaused} speed={player.PlaybackSpeed:F2} session={player.Isolated} " +
            $"recordedCamera={player.FollowingRecordedCamera} target={player.CameraRig?.SelectedActor} camera=\"{player.CameraRig?.Status}\" " +
            $"music={player.Music?.Selected} volume={player.Music?.Volume:F2} panel={CameraToolsPanel.Visible} tab={CameraToolsPanel.Tab.ToString().ToLowerInvariant()} scene=\"{player.SceneSummary.Replace('\n', ' ')}\"";

        /// <summary>The game's sun as the light is placed now: the direction toward it and its height above the horizon.</summary>
        internal static string Sun()
        {
            if (EnvMan.instance == null || EnvMan.instance.m_dirLight == null) return "sun=unavailable";
            EnvSetup? env = EnvMan.instance.GetCurrentEnvironment();
            if (env == null) return "sun=unavailable";
            Vector3 sun = ReplayDigest.SunDirection(env.m_sunAngle, EnvMan.instance.m_smoothDayFraction);
            return $"sun={sun.x.ToString("F3", CultureInfo.InvariantCulture)},{sun.y.ToString("F3", CultureInfo.InvariantCulture)},{sun.z.ToString("F3", CultureInfo.InvariantCulture)} " +
                $"sunElevation={(Mathf.Asin(Mathf.Clamp(sun.y, -1f, 1f)) * Mathf.Rad2Deg).ToString("F1", CultureInfo.InvariantCulture)} environment={env.m_name}";
        }

        /// <summary>An actor's position, facing and health at the current replay time, from the recorded track.</summary>
        private static string Where(ReplayPlayer player, string actor)
        {
            ActorTrack track = player.Tracks.Get(actor);
            float time = player.PlaybackTime;
            if (!track.Sample(time, out Vector3 position, out Quaternion rotation))
                return $"actor={actor} present=false time={time:F3} firstSeen={track.Start:F3} lastSeen={track.End:F3}";
            float? health = null;
            foreach (DamageEvent damage in player.File.Damage)
                if (damage.User == track.User && damage.Id == track.Id && damage.Time <= time) health = damage.Health;
            GameObject? shown = player.FindTarget(track.User, track.Id);
            string live = shown != null ? $" shown={F(shown.transform.position.x)},{F(shown.transform.position.y)},{F(shown.transform.position.z)}" : " shown=none";
            return $"actor={actor} present=true time={time:F3} position={F(position.x)},{F(position.y)},{F(position.z)} yaw={F(rotation.eulerAngles.y)} " +
                $"health={(health.HasValue ? F(health.Value) : "unknown")} prefab={track.Label ?? player.File.Info.PrefabName(track.Prefab)}{live}";
        }

        private static string F(float value) => value.ToString("F2", CultureInfo.InvariantCulture);

        private static readonly Dictionary<string, Task> DigestExports = new();

        /// <summary>Writes the digest of the playing replay, with sizes and sun angles from the session's loaded game data.</summary>
        private static string SessionDigest(ReplayPlayer player, float rate)
        {
            string path = player.FilePath ?? throw new InvalidOperationException("This replay was not opened from a file");
            string json = ReplayDigest.JsonPath(path);
            if (DigestExports.TryGetValue(path, out Task running))
            {
                if (!running.IsCompleted) return $"PENDING: writing {json}";
                DigestExports.Remove(path);
                if (running.IsFaulted) throw new InvalidOperationException("Could not write the digest: " + running.Exception?.GetBaseException().Message);
                return $"OK: digest json={json} bytes={new FileInfo(json).Length}";
            }
            DigestContext context = DigestContext.Capture(player.File, path);
            context.Rate = rate;
            ReplayFile replay = player.File;
            DigestExports[path] = Task.Run(() => ReplayDigest.Write(json, replay, context));
            return $"ACCEPTED: writing {json}; run 'ct_replay digest' again until it reports OK";
        }

        /// <summary>Writes the digest of a recording file in the background; from the main menu sizes and sun angles are unavailable.</summary>
        private static void ExportDigest(Terminal terminal, string path, float rate)
        {
            string json = ReplayDigest.JsonPath(path);
            if (DigestExports.TryGetValue(path, out Task export))
            {
                if (!export.IsCompleted) { terminal.AddString($"PENDING: writing {json}"); return; }
                DigestExports.Remove(path);
                if (export.IsFaulted) throw new InvalidOperationException("Could not write the digest: " + export.Exception?.GetBaseException().Message);
                terminal.AddString($"OK: digest json={json} bytes={new FileInfo(json).Length}");
                return;
            }
            ReplayFile header = ReplayFileIO.ReadInfo(path);
            DigestContext context = DigestContext.Capture(header, path);
            context.Rate = rate;
            DigestExports[path] = Task.Run(() => ReplayDigest.Write(json, ReplayFileIO.Read(path), context));
            terminal.AddString($"ACCEPTED: writing {json}; run 'replay digest {Path.GetFileNameWithoutExtension(path)}' again until it reports OK");
        }

        /// <summary>Test helper: copies a recording keeping every other frame, to compare sample rates on the same fight.</summary>
        private static void Downsample(Terminal terminal, string path, string name)
        {
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException($"'{name}' is not a valid file name");
            string target = Path.Combine(ReplayFileIO.GetReplayDirectory(), name + ".valreplay");
            if (DigestExports.TryGetValue(target, out Task running))
            {
                if (!running.IsCompleted) { terminal.AddString($"PENDING: writing {target}"); return; }
                DigestExports.Remove(target);
                if (running.IsFaulted) throw new InvalidOperationException("Could not write the copy: " + running.Exception?.GetBaseException().Message);
                terminal.AddString($"OK: downsampled file={target}");
                return;
            }
            DigestExports[target] = Task.Run(() =>
            {
                ReplayFile replay = ReplayFileIO.Read(path);
                List<ReplayFrame> kept = new();
                for (int index = 0; index < replay.Frames.Count; index += 2) kept.Add(replay.Frames[index]);
                replay.Frames = kept;
                replay.SampleRate /= 2f;
                replay.Info.Name = name;
                ReplayFileIO.Write(target, replay);
            });
            terminal.AddString($"ACCEPTED: writing {target}; repeat the command until it reports OK");
        }

        private static void Select(ReplayCameraRig rig, string actor)
        {
            (long user, uint id) = CommandText.Actor(actor);
            rig.Select(user, id);
        }

        private static float Coordinate(Terminal.ConsoleEventArgs args, int index) =>
            CommandText.Number(CommandText.Arg(args, index, "ct_replay follow <user:id> <x> <y> <z> [local]"), -100000f, 100000f, "Offset");

        private static void RunRecord(Terminal.ConsoleEventArgs args, int firstArgument)
        {
            ReplayRecorder recorder = ReplayRecorder.Instance;
            string action = args.Length > firstArgument ? args[firstArgument].ToLowerInvariant() : "toggle";
            if (action == "status") { args.Context.AddString("OK: " + recorder.StatusLine); return; }
            bool stop = action == "stop" || (action == "toggle" && ReplayRecorder.IsRecording);
            if (stop)
            {
                if (!ReplayRecorder.IsRecording) { args.Context.AddString("ERROR: unavailable: Not recording. " + recorder.StatusLine); return; }
                recorder.StopRecording();
                args.Context.AddString("ACCEPTED: saving; poll 'record status' until state=idle. " + recorder.StatusLine);
                return;
            }
            if (ReplayRecorder.IsRecording) { args.Context.AddString("ERROR: unavailable: Already recording. " + recorder.StatusLine); return; }
            // "record <name>" and "record start [name] [--rate 30|60]" both start a take.
            List<string> words = args.Args.Skip(firstArgument).ToList();
            int? rate = null;
            int rateIndex = words.FindIndex(word => word == "--rate");
            if (rateIndex >= 0)
            {
                if (rateIndex + 1 >= words.Count || (words[rateIndex + 1] != "30" && words[rateIndex + 1] != "60")) { args.Context.AddString("ERROR: invalid-argument: --rate takes 30 or 60"); return; }
                rate = int.Parse(words[rateIndex + 1], CultureInfo.InvariantCulture);
                words.RemoveRange(rateIndex, 2);
            }
            bool allowFly = words.Remove("--allowfly");
            string? name = action == "start" ? (words.Count >= 2 ? words[1] : null) : action == "toggle" ? null : words.Count >= 1 ? words[0] : null;
            if (name != null && name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { args.Context.AddString($"ERROR: invalid-argument: '{name}' is not a valid file name"); return; }
            if (recorder.StartRecording(name, rate, allowFly, out string error)) args.Context.AddString("OK: " + recorder.StatusLine);
            else args.Context.AddString("ERROR: unavailable: " + error);
        }

        private static void RunReplay(Terminal.ConsoleEventArgs args)
        {
            if (args.Length < 2) { args.Context.AddString("ERROR: invalid-argument: Usage: " + FileUsage); return; }
            try
            {
                switch (args[1].ToLowerInvariant())
                {
                    case "list": ListReplays(args.Context); return;
                    case "folder": args.Context.AddString("OK: folder=" + ReplayFileIO.GetReplayDirectory()); return;
                    case "events": ExportEvents(args.Context, Find(CommandText.Arg(args, 2, "replay events <file>"))); return;
                    case "digest":
                        ExportDigest(args.Context, Find(CommandText.Arg(args, 2, "replay digest <file> [rate]")), args.Length > 3 ? CommandText.Number(args[3], 1, 60, "Track rate") : 10f);
                        return;
                    case "downsample":
                        Downsample(args.Context, Find(CommandText.Arg(args, 2, "replay downsample <file> <new name>")), CommandText.Arg(args, 3, "replay downsample <file> <new name>"));
                        return;
                    case "info":
                        foreach (string line in Info(Find(CommandText.Arg(args, 2, "replay info <file>")))) args.Context.AddString(line);
                        return;
                    case "browser":
                        string mode = args.Length > 2 ? args[2].ToLowerInvariant() : "status";
                        if (mode == "open")
                        {
                            if (FejdStartup.instance == null || ReplaySession.Active) throw new InvalidOperationException("The replay browser opens from the main menu");
                            ReplayBrowser.Open();
                        }
                        else if (mode == "close") ReplayBrowser.Close();
                        else if (mode != "status") throw new ArgumentException("Usage: replay browser <open|close|status>");
                        args.Context.AddString($"OK: browser={(ReplayBrowser.Visible ? "open" : "closed")}");
                        return;
                    case "exit":
                        if (!ReplayPlayer.IsPlaying) throw new InvalidOperationException("No replay is playing");
                        bool session = ReplayPlayer.Instance.Isolated;
                        if (session) ReplaySession.Exit(); else ReplayPlayer.Instance.StopPlayback();
                        args.Context.AddString(session ? "ACCEPTED: returning to the main menu; poll ct_replay state until state=menu" : "OK: replay stopped");
                        return;
                    default: PlayReplay(args.Context, args[1]); return;
                }
            }
            catch (Exception error) { args.Context.AddString(CommandText.Error(error)); }
        }

        /// <summary>Finds a recording by file name, with or without the extension and in any letter case.</summary>
        internal static string Find(string name)
        {
            string directory = ReplayFileIO.GetReplayDirectory();
            string wanted = name.EndsWith(".valreplay", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - ".valreplay".Length) : name;
            string exact = Path.Combine(directory, wanted + ".valreplay");
            if (File.Exists(exact)) return exact;
            string[] matches = Directory.GetFiles(directory, "*.valreplay")
                .Where(path => string.Equals(Path.GetFileNameWithoutExtension(path), wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 1) return matches[0];
            if (matches.Length > 1) throw new ArgumentException($"Several recordings match '{name}' when letter case is ignored; use the exact name");
            throw new ArgumentException($"Replay file not found: {name}. Use replay list");
        }

        /// <summary>The summary, then one line per tag, optionally limited to one type and one actor.</summary>
        private static IEnumerable<string> EventLines(ReplayEventList list, Terminal.ConsoleEventArgs args)
        {
            ReplayEventType? type = null;
            string? actor = null;
            for (int index = 2; index < args.Length; index++)
            {
                if (ReplayEvents.TryParse(args[index], out ReplayEventType parsed)) type = parsed;
                else actor = $"{CommandText.Actor(args[index]).User}:{CommandText.Actor(args[index]).Id}";
            }
            yield return "OK: " + string.Join(" | ", ReplayEvents.Summary(list));
            foreach (ReplayEvent tag in list.Events)
                if ((type == null || tag.Type == type) && (actor == null || tag.Actor == actor)) yield return ReplayEvents.Line(tag);
        }

        private static readonly Dictionary<string, Task> EventExports = new();

        // Reading a large recording takes seconds, so the file is read and written in the background.
        private static void ExportEvents(Terminal terminal, string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            string json = ReplayEvents.JsonPath(path);
            if (EventExports.TryGetValue(path, out Task export))
            {
                if (!export.IsCompleted) { terminal.AddString($"PENDING: writing {json}"); return; }
                EventExports.Remove(path);
                if (export.IsFaulted) throw new InvalidOperationException("Could not write the events: " + export.Exception?.GetBaseException().Message);
            }
            if (File.Exists(json) && File.GetLastWriteTimeUtc(json) >= File.GetLastWriteTimeUtc(path))
            {
                terminal.AddString($"OK: events json={json}");
                JObject document = JObject.Parse(File.ReadAllText(json));
                foreach (JProperty type in ((JObject?)document["types"])?.Properties() ?? Enumerable.Empty<JProperty>())
                    terminal.AddString($"type {type.Name} {type.Value.ToString(Newtonsoft.Json.Formatting.None)}");
                return;
            }
            HashSet<string> attacks = ReplayEvents.AttackAnimations();
            EventExports[path] = Task.Run(() => ReplayEvents.WriteJson(json, ReplayEvents.Build(ReplayFileIO.Read(path), attacks)));
            terminal.AddString($"ACCEPTED: writing {json}; run 'replay events {name}' again until it reports OK");
        }

        private static IEnumerable<string> Info(string path)
        {
            ReplayFile header = ReplayFileIO.ReadInfo(path);
            ReplayInfo info = header.Info;
            List<string> missing = new(), changed = new();
            ReplayBrowser.CompareMods(info, missing, changed);
            yield return $"OK: name={Path.GetFileNameWithoutExtension(path)} bytes={new FileInfo(path).Length} duration={info.Duration.ToString("F1", CultureInfo.InvariantCulture)} " +
                $"created={DateTimeOffset.FromUnixTimeSeconds(info.CreatedUnix).UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} opensAlone={info.CanLoadAlone}";
            if (info.AllowFly.HasValue) yield return info.FlyStatus;
            if (!info.CanLoadAlone) { yield return "needsWorld=true: play it with 'replay <file>' inside its own world"; yield break; }
            yield return $"world=\"{info.WorldName}\" seed={info.SeedName} zones={info.Zones} worldObjects={info.SceneObjects} actors={info.Actors}";
            yield return $"gameVersion={info.GameVersion} currentGameVersion={(global::Version.GetVersionString())}";
            yield return $"missingMods={missing.Count}{(missing.Count > 0 ? " " + string.Join(", ", missing) : "")}";
            yield return $"changedMods={changed.Count}{(changed.Count > 0 ? " " + string.Join(", ", changed) : "")}";
        }

        private static void ListReplays(Terminal terminal)
        {
            string[] files = Directory.GetFiles(ReplayFileIO.GetReplayDirectory(), "*.valreplay");
            terminal.AddString($"OK: replays={files.Length}");
            foreach (string file in files.OrderBy(Path.GetFileName))
            {
                string standalone;
                try { standalone = ReplayFileIO.ReadInfo(file).Info.CanLoadAlone ? "opens on its own" : "needs its world"; }
                catch (Exception error) { standalone = "unreadable: " + error.Message; }
                terminal.AddString($"  {Path.GetFileNameWithoutExtension(file)} ({new FileInfo(file).Length / 1024}KB, {standalone})");
            }
        }

        private static void PlayReplay(Terminal terminal, string name)
        {
            if (ReplayRecorder.Instance.IsSaving) throw new InvalidOperationException("Wait for the recording to save. " + ReplayRecorder.Instance.StatusLine);
            if (ReplayPlayer.IsPlaying) throw new InvalidOperationException("A replay is already playing; use replay exit first");
            string path = Find(name);
            string file = Path.GetFileNameWithoutExtension(path);
            if (FejdStartup.instance != null)
            {
                string error = ReplayBrowser.OpenSession(path);
                if (error.Length > 0) throw new InvalidOperationException("Failed to open replay: " + error);
                terminal.AddString($"ACCEPTED: opening replay session {file}; poll ct_replay state until state=session");
                return;
            }
            ReplayFile replay = ReplayFileIO.Read(path);
            ReplayPlayer.Instance.StartPlayback(replay);
            if (!ReplayPlayer.IsPlaying) throw new InvalidOperationException("The replay did not start; see the log");
            terminal.AddString($"OK: playing replay {file} over the loaded world duration={replay.Duration.ToString("F1", CultureInfo.InvariantCulture)}");
        }

        private static List<string> GetReplayOptions()
        {
            List<string> options = new() { "list", "info", "events", "digest", "downsample", "folder", "browser", "exit" };
            string directory = ReplayFileIO.GetReplayDirectory();
            if (Directory.Exists(directory)) options.AddRange(Directory.GetFiles(directory, "*.valreplay").Select(Path.GetFileNameWithoutExtension));
            return options;
        }
    }
}
