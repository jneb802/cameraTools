using System;
using System.Collections.Generic;
using System.Linq;
using cameraTools.Replay.Builds;
using UnityEngine;

internal static class Tests
{
    private static int _failed;

    private static int Main()
    {
        Run("a constant speed holds between keys and gives the times", ConstantSpeed);
        Run("the path passes every key at its time", PassesKeys);
        Run("the nose follows the path", NoseFollowsPath);
        Run("a right turn lowers the right side, and a left turn the left side", BankSide);
        Run("position, direction and bank have no jumps", NoJumps);
        Run("a hold stands still and keeps its direction", Hold);
        Run("a build that stands on the ground does not bob", LandedStill);
        Run("a vertical climb keeps the nose level", VerticalClimb);
        Run("a takeoff keeps the recorded direction until the build flies off", Takeoff);
        Run("a key yaw is reached the short way", KeyYaw);
        Run("the same input gives the same poses", Repeatable);
        Run("bad files are refused", Refusals);
        Run("undo runs last to first, continues after an error and runs once", Undo);
        Run("a change that fails is still undone", UndoFailedChange);
        Console.WriteLine(_failed == 0 ? "OK" : $"FAILED: {_failed}");
        return _failed;
    }

    private static void Run(string name, Action test)
    {
        try { test(); Console.WriteLine("pass  " + name); }
        catch (Exception error) { _failed++; Console.WriteLine($"FAIL  {name}: {error.Message}"); }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Close(float actual, float expected, float tolerance, string what) =>
        Check(Math.Abs(actual - expected) <= tolerance, $"{what} is {actual}, expected {expected}");

    private static PathKey Key(float? t, float x, float y, float z, float? speed = null) => new() { t = t, offset = new[] { x, y, z }, speed = speed };
    private static PathSpec Still(params PathKey[] keys) => new() { path = keys.ToList(), bob = new BobSpec { height = 0f, roll = 0f, pitch = 0f } };
    private static readonly Vector3 Rest = new(100f, 50f, -200f);
    private static BuildPath Build(PathSpec spec, float duration = 30f) => new(spec, Rest, duration);
    private static int Index(float time) => (int)Math.Round(time * BuildPath.Rate);
    private static Vector3 Nose(BuildPath path, int i) => Turn(path.Rotations[i], new Vector3(0f, 0f, 1f));
    private static Vector3 Right(BuildPath path, int i) => Turn(path.Rotations[i], new Vector3(1f, 0f, 0f));
    private static Vector3 Turn(Quaternion q, Vector3 v)
    {
        Quaternion r = q * new Quaternion(v.x, v.y, v.z, 0f) * new Quaternion(-q.x, -q.y, -q.z, q.w);
        return new Vector3(r.x, r.y, r.z);
    }
    private static PathSpec Curve() => Still(Key(2f, 0, 0, 0, 15f), Key(null, 10, 5, 80), Key(null, 90, 12, 150), Key(null, 200, 0, 140));

    private static void ConstantSpeed()
    {
        BuildPath path = Build(Curve());
        for (int i = Index(path.KeyTimes[0]) + 2; i < Index(path.KeyTimes[3]) - 2; i++)
            Close((path.Positions[i + 1] - path.Positions[i]).magnitude * BuildPath.Rate, 15f, 0.35f, $"speed at {path.Times[i]:F2} s");
        Close(path.KeyTimes[3] - 2f, path.Length / 15f, 0.01f, "duration");
        Close(path.MaxSpeed, 15f, 0.05f, "top speed");
    }

    private static void PassesKeys()
    {
        PathSpec spec = Still(Key(1f, 0, 0, 0), Key(4f, 0, 20, 30), Key(6f, 40, 25, 60), Key(12f, 90, 5, 20));
        BuildPath path = Build(spec);
        foreach (PathKey key in spec.path)
            Check((path.Positions[Index(key.t!.Value)] - Rest - new Vector3(key.offset![0], key.offset[1], key.offset[2])).magnitude < 0.05f, $"key at {key.t} is missed");
        Check((path.Positions[0] - Rest).magnitude < 0.001f, "the build does not wait at the first key");
        Check((path.Positions[^1] - path.Positions[Index(12f)]).magnitude < 0.05f, "the build does not stop at the last key");
    }

    private static void NoseFollowsPath()
    {
        BuildPath path = Build(Still(Key(0f, 0, 0, 0, 10f), Key(null, 100, 0, 0)));
        Vector3 nose = Nose(path, Index(5f));
        Close(nose.x, 1f, 0.001f, "nose x");
        PathSpec spec = Still(Key(0f, 0, 0, 0, 10f), Key(null, 100, 0, 0));
        spec.face = "fixed"; spec.nose = 180f;
        Close(Nose(Build(spec), Index(5f)).z, -1f, 0.001f, "fixed nose z");
    }

    private static void BankSide()
    {
        // North, then a turn to the east (right), or to the west (left).
        foreach (int side in new[] { 1, -1 })
        {
            BuildPath path = Build(Still(Key(0f, 0, 0, 0, 15f), Key(null, 0, 0, 60), Key(null, side * 50, 0, 110), Key(null, side * 110, 0, 110)));
            float right = Right(path, Index(path.KeyTimes[2] - 1f)).y;
            Check(right * side < -0.05f, $"turn {side}: the right side points {right} up");
            Check(path.MaxBank > 5f && path.MaxBank <= 25f, $"bank is {path.MaxBank}");
        }
    }

    private static void NoJumps()
    {
        PathSpec spec = Curve();
        spec.bob = new BobSpec();
        BuildPath path = Build(spec);
        for (int i = Index(2f) + 1; i < Index(path.KeyTimes[3]) - 1; i++)
        {
            Vector3 change = path.Positions[i + 1] - path.Positions[i] * 2f + path.Positions[i - 1];
            Check(change.magnitude * BuildPath.Rate < 0.5f, $"the speed jumps {change.magnitude * BuildPath.Rate} m/s at {path.Times[i]:F2} s");
        }
        for (int i = 1; i < path.Times.Count; i++)
        {
            Check((Nose(path, i) - Nose(path, i - 1)).magnitude < 0.02f, $"the nose jumps at {path.Times[i]:F2} s");
            Check((Right(path, i) - Right(path, i - 1)).magnitude < 0.02f, $"the bank jumps at {path.Times[i]:F2} s");
        }
    }

    private static void Hold()
    {
        BuildPath path = Build(Still(Key(0f, 0, 0, 0), Key(4f, 40, 0, 0), Key(8f, 40, 0, 0), Key(12f, 80, 0, 0)));
        for (int i = Index(4f); i <= Index(8f); i++) Check((path.Positions[i] - Rest - new Vector3(40f, 0f, 0f)).magnitude < 0.01f, "the build moves during the hold");
        Close(Nose(path, Index(6f)).x, 1f, 0.001f, "nose x in the hold");
        Check(path.Positions.Select((p, i) => i == 0 || p.x >= path.Positions[i - 1].x - 0.0005f).All(ok => ok), "the build goes back");
    }

    private static void LandedStill()
    {
        PathSpec spec = new() { path = { Key(0f, 0, 0, 0), Key(3f, 0, 0, 0), Key(8f, 0, 30, 0) } };
        spec.path[0].bob = spec.path[1].bob = 0f;
        BuildPath path = Build(spec);
        for (int i = 0; i <= Index(3f); i++)
        {
            Check((path.Positions[i] - Rest).magnitude < 0.001f, "the landed build moves");
            Close(Math.Abs(path.Rotations[i].w), 1f, 0.0001f, "landed rotation");
        }
        Check(Enumerable.Range(Index(8f), 600).Max(i => path.Positions[i].y) > Rest.y + 30.05f, "the hovering build does not bob");
    }

    private static void VerticalClimb()
    {
        BuildPath path = Build(Still(Key(0f, 0, 0, 0), Key(5f, 0, 30, 0)));
        Check(path.Rotations.All(r => Math.Abs(r.w) > 0.9999f), "the build turns while it climbs straight up");
    }

    private static void Takeoff()
    {
        PathSpec spec = Still(Key(2f, 0, 0, 0), Key(4f, 0, 14, 0), Key(8f, 40, 22, -20, 14f), Key(null, 110, 16, -45));
        spec.nose = 90f;
        BuildPath path = Build(spec);
        for (int i = 0; i < Index(3.4f); i++) Close(path.Rotations[i].y, (float)Math.Sin(Math.PI / 4.0), 0.01f, $"turn at {i / 120f:F2} s");
        Check(path.Rotations.All(r => r.y > 0.6f), "the build turns around during the takeoff");
    }

    private static void KeyYaw()
    {
        PathSpec spec = Still(Key(0f, 0, 0, 0, 10f), Key(null, 0, 0, 50), Key(null, 0, 0, 100));
        spec.path[0].yaw = 350f; spec.path[2].yaw = 20f;
        BuildPath path = Build(spec);
        Close(Nose(path, 0).x, (float)Math.Sin(350.0 * Math.PI / 180.0), 0.001f, "first nose x");
        Close(Nose(path, Index(10f)).x, (float)Math.Sin(20.0 * Math.PI / 180.0), 0.001f, "last nose x");
        Check(Enumerable.Range(0, Index(10f)).All(i => Nose(path, i).z > 0.9f), "the nose turns the long way");
    }

    private static void Repeatable()
    {
        BuildPath a = Build(Curve()), b = Build(Curve());
        for (int i = 0; i < a.Times.Count; i++)
            Check(a.Positions[i].x == b.Positions[i].x && a.Positions[i].y == b.Positions[i].y && a.Rotations[i].w == b.Rotations[i].w, "the poses differ");
    }

    private static void Refusals()
    {
        void Refuse(string what, PathSpec spec)
        {
            try { Build(spec); }
            catch (ArgumentException) { return; }
            throw new Exception(what + " is accepted");
        }
        Refuse("an empty path", Still());
        Refuse("a first key without t", Still(Key(null, 0, 0, 0)));
        Refuse("a key without t and speed", Still(Key(0f, 0, 0, 0), Key(null, 0, 0, 10)));
        Refuse("a time that goes back", Still(Key(5f, 0, 0, 0), Key(3f, 0, 0, 10)));
        Refuse("a speed that does not fit", Still(Key(0f, 0, 0, 0), Key(10f, 0, 0, 10, 50f)));
        Refuse("a path after the replay", Still(Key(0f, 0, 0, 0), Key(31f, 0, 0, 10)));
        Refuse("a key with two places", new PathSpec { path = { new PathKey { t = 0f, offset = new float[3], position = new float[3] } } });
    }

    private static void Undo()
    {
        UndoList list = new();
        List<int> done = new();
        list.Do(() => { }, () => done.Add(1));
        list.Do(() => { }, () => throw new Exception("lost"));
        list.Do(() => { }, () => done.Add(3));
        Check(list.Run().Count == 1, "the error is not reported");
        Check(done.SequenceEqual(new[] { 3, 1 }), "wrong order: " + string.Join(",", done));
        Check(list.Run().Count == 0 && done.Count == 2, "a second run does something");
    }

    private static void UndoFailedChange()
    {
        UndoList list = new();
        bool hidden = false;
        try { list.Do(() => { hidden = true; throw new Exception("halfway"); }, () => hidden = false); } catch { }
        list.Run();
        Check(!hidden, "the change stays");
    }
}
