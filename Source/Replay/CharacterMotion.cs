using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace cameraTools.Replay
{
    /// <summary>
    /// Corrects the times of recorded character and ragdoll motion when a replay is read. The game moves many of them in
    /// physics steps (50 a second), but the recorder samples them once per rendered frame and saves the time of that frame,
    /// so a sample can be up to one step older than its time. Played back in slow motion, the character speeds up and slows
    /// down many times a second. The steps of one recording all have the same phase, which is found from the samples: with
    /// the right phase the speeds of neighbouring samples agree. Each stepped track is then read at the frame times again.
    /// Some tracks (a body with Rigidbody interpolation, an Animator that runs per frame) really follow the frame times.
    /// Their speeds agree better with the saved times, and they stay as they are. The body and the bones are judged apart.
    /// </summary>
    internal static class CharacterMotion
    {
        private const double Step = 0.02;
        /// <summary>Moving samples that a track needs before its clock can be judged.</summary>
        private const int MinMoves = 20;
        /// <summary>A track is stepped when the unevenness of its speed falls below this part of the saved one.</summary>
        private const double Better = 0.6;

        private sealed class Channel
        {
            internal readonly List<(int Frame, int Entity)> Path;
            internal readonly bool Bones;
            /// <summary>The start and end time of each move, and its size (metres, or degrees of all bones together).</summary>
            internal readonly List<(double From, double To, double Size)> Moves = new();
            internal double Saved;

            internal Channel(List<(int, int)> path, bool bones) { Path = path; Bones = bones; }
        }

        internal static void Correct(ReplayFile replay)
        {
            Dictionary<(long, uint), List<(int, int)>> paths = new();
            for (int f = 0; f < replay.Frames.Count; f++)
                for (int e = 0; e < replay.Frames[f].Entities.Count; e++)
                {
                    EntitySnapshot entity = replay.Frames[f].Entities[e];
                    if (entity.IsProjectile || entity.Kind == 3) continue;
                    (long, uint) key = (entity.ZdoUserID, entity.ZdoID);
                    if (!paths.TryGetValue(key, out List<(int, int)> path)) paths[key] = path = new List<(int, int)>();
                    path.Add((f, e));
                }
            List<Channel> channels = new();
            foreach (List<(int, int)> path in paths.Values)
                foreach (bool bones in new[] { false, true })
                {
                    Channel channel = new(path, bones);
                    Measure(replay, channel);
                    if (channel.Moves.Count < MinMoves) continue;
                    channel.Saved = Unevenness(channel, time => time);
                    channels.Add(channel);
                }
            if (channels.Count == 0) return;
            double phase = 0, best = double.MaxValue;
            for (double candidate = 0; candidate < Step; candidate += 0.0005)
            {
                double sum = channels.Sum(channel => channel.Moves.Count * Math.Min(channel.Saved, Unevenness(channel, time => StepTime(time, candidate))));
                if (sum < best) { best = sum; phase = candidate; }
            }
            int corrected = 0;
            foreach (Channel channel in channels)
            {
                if (Unevenness(channel, time => StepTime(time, phase)) > Better * channel.Saved) continue;
                Resample(replay, channel, phase);
                corrected++;
            }
            if (corrected > 0) cameraToolsPlugin.TemplateLogger.LogInfo($"[CharacterMotion] {corrected} of {channels.Count} tracks follow the physics steps (phase {phase * 1000:F1} ms); their times are corrected");
        }

        /// <summary>The middle of the physics step whose result was on screen at this time.</summary>
        private static double StepTime(double time, double phase) => (Math.Floor((time - phase) / Step + 1e-6) + 0.5) * Step + phase;

        /// <summary>A character's bones, or a ragdoll's nodes.</summary>
        private static List<BonePose>? Bones(EntitySnapshot entity) => entity.Kind == 2 ? entity.Visual?.Nodes : entity.Pose;

        private static bool Same(List<BonePose>? a, List<BonePose>? b)
        {
            if (a == null || b == null || a.Count == 0 || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i].Path != b[i].Path) return false;
            return true;
        }

        private static EntitySnapshot At(ReplayFile replay, (int Frame, int Entity) sample) => replay.Frames[sample.Frame].Entities[sample.Entity];

        /// <summary>True when the second sample directly follows the first, so motion between them is known.</summary>
        private static bool Joined(ReplayFile replay, Channel channel, int second)
        {
            (int Frame, int Entity) a = channel.Path[second - 1], b = channel.Path[second];
            return b.Frame == a.Frame + 1 && replay.Frames[b.Frame].Time - replay.Frames[a.Frame].Time < MotionCurve.MaxGap
                && (!channel.Bones || Same(Bones(At(replay, a)), Bones(At(replay, b))));
        }

        private static void Measure(ReplayFile replay, Channel channel)
        {
            double[] sizes = new double[channel.Path.Count];
            for (int i = 1; i < sizes.Length; i++)
            {
                if (!Joined(replay, channel, i)) { sizes[i] = -1; continue; }
                EntitySnapshot a = At(replay, channel.Path[i - 1]), b = At(replay, channel.Path[i]);
                if (!channel.Bones) { sizes[i] = Vector3.Distance(a.Position, b.Position); continue; }
                List<BonePose> first = Bones(a)!, second = Bones(b)!;
                for (int n = 0; n < first.Count; n++) sizes[i] += Quaternion.Angle(first[n].Rotation, second[n].Rotation);
            }
            double least = channel.Bones ? 5 : 0.01;
            for (int i = 1; i < sizes.Length; i++)
            {
                if (sizes[i] < 0) continue;
                // A sample without motion inside a move is a repeated step, so judge the motion over five samples.
                double around = 0;
                for (int n = Math.Max(1, i - 2); n <= Math.Min(sizes.Length - 1, i + 2); n++) around += Math.Max(0, sizes[n]);
                if (around / 5 > least)
                    channel.Moves.Add((replay.Frames[channel.Path[i - 1].Frame].Time, replay.Frames[channel.Path[i].Frame].Time, sizes[i]));
            }
        }

        /// <summary>The median relative change of speed between neighbouring moves. Motion in no time makes it larger.</summary>
        private static double Unevenness(Channel channel, Func<double, double> clock)
        {
            List<double> speeds = new(), changes = new();
            int impossible = 0;
            double middle = Median(channel.Moves.Select(move => move.Size).ToList());
            foreach ((double from, double to, double size) in channel.Moves)
            {
                double span = clock(to) - clock(from);
                if (span > 1e-6) speeds.Add(size / span);
                else if (size > 0.05 * middle) impossible++;
            }
            for (int i = 1; i < speeds.Count; i++) changes.Add(2 * Math.Abs(speeds[i] - speeds[i - 1]) / (speeds[i] + speeds[i - 1] + 1e-9));
            return changes.Count == 0 ? double.MaxValue : Median(changes) + impossible / (double)channel.Moves.Count;
        }

        private static double Median(List<double> values) { values.Sort(); return values[values.Count / 2]; }

        private static void Resample(ReplayFile replay, Channel channel, double phase)
        {
            for (int start = 0; start < channel.Path.Count;)
            {
                int end = start + 1;
                while (end < channel.Path.Count && Joined(replay, channel, end)) end++;
                Resample(replay, channel, phase, start, end);
                start = end;
            }
        }

        private static void Resample(ReplayFile replay, Channel channel, double phase, int start, int end)
        {
            // One sample for each physics step; a second sample of the same step repeats the first.
            List<double> times = new();
            List<EntitySnapshot> samples = new();
            for (int i = start; i < end; i++)
            {
                double time = StepTime(replay.Frames[channel.Path[i].Frame].Time, phase);
                if (times.Count > 0 && time - times[times.Count - 1] < Step / 2) continue;
                times.Add(time); samples.Add(At(replay, channel.Path[i]));
            }
            if (times.Count < 3) return;
            List<(int Frame, int Entity, EntitySnapshot Value)> results = new();
            int at = 0;
            for (int i = start; i < end; i++)
            {
                double time = replay.Frames[channel.Path[i].Frame].Time;
                while (at < times.Count - 2 && times[at + 1] <= time) at++;
                double span = times[at + 1] - times[at];
                int before = Math.Max(0, at - 1), after = Math.Min(times.Count - 1, at + 2);
                MotionCurve curve = new(Mathf.Clamp01((float)((time - times[at]) / span)), (float)(times[at] - times[before]), (float)span, (float)(times[after] - times[at + 1]));
                EntitySnapshot p0 = samples[before], p1 = samples[at], p2 = samples[at + 1], p3 = samples[after];
                EntitySnapshot value = At(replay, channel.Path[i]);
                if (!channel.Bones)
                {
                    value.Position = curve.At(p0.Position, p1.Position, p2.Position, p3.Position);
                    value.Rotation = curve.At(p0.Rotation, p1.Rotation, p2.Rotation, p3.Rotation);
                }
                else
                {
                    List<BonePose> b0 = Bones(p0)!, b1 = Bones(p1)!, b2 = Bones(p2)!, b3 = Bones(p3)!, pose = new(b1.Count);
                    for (int n = 0; n < b1.Count; n++)
                        pose.Add(new BonePose
                        {
                            Path = b1[n].Path,
                            Position = curve.At(b0[n].Position, b1[n].Position, b2[n].Position, b3[n].Position),
                            Rotation = curve.At(b0[n].Rotation, b1[n].Rotation, b2[n].Rotation, b3[n].Rotation),
                            Scale = curve.At(b0[n].Scale, b1[n].Scale, b2[n].Scale, b3[n].Scale)
                        });
                    if (value.Kind == 2) value.Visual = value.Visual!.WithNodes(pose); else value.Pose = pose;
                }
                results.Add((channel.Path[i].Frame, channel.Path[i].Entity, value));
            }
            // Written after all reads: every result needs the recorded samples around it.
            foreach ((int frame, int entity, EntitySnapshot value) in results) replay.Frames[frame].Entities[entity] = value;
        }
    }
}
