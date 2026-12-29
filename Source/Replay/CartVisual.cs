using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace cameraTools.Replay
{
    /// <summary>
    /// Records and plays back a pulled cart (<see cref="Vagon"/>). Its place, wheels and pulling rope come from the
    /// physics of the player who pulls it, which no replay runs, and the scene recorder samples objects only five
    /// times per second. So a cart is sampled every frame like a character: its pose, every child's pose (the wheels),
    /// how full it looks and where its rope ends.
    /// </summary>
    internal sealed class CartVisual
    {
        /// <summary>The <see cref="EntitySnapshot.Kind"/> of a cart; 4 is a moving build.</summary>
        internal const byte Kind = 5;

        private readonly GameObject _root;
        private readonly VisualPlayer _visual;
        private readonly LineRenderer? _rope;
        private readonly string _ropeStart;
        private readonly string _ropeEnd;
        private readonly List<(string Path, float MinPercentage)> _loads;

        /// <summary>
        /// A cart uses snapshot fields that only animated entities need: StateF is the used share of its slots in
        /// percent, StateI is 1 while it is pulled, and the three speeds are the rope's far end in the cart's space.
        /// </summary>
        internal static void Record(Vagon cart, ref EntitySnapshot snapshot)
        {
            snapshot.Kind = Kind;
            snapshot.StateF = cart.m_container != null ? Mathf.RoundToInt(cart.m_container.GetInventory().SlotsUsedPercentage()) : 0;
            Rigidbody? puller = cart.m_attachJoin != null ? cart.m_attachJoin.connectedBody : null;
            snapshot.StateI = puller != null ? 1 : 0;
            Vector3 end = puller != null ? cart.transform.InverseTransformPoint(puller.transform.position + cart.m_lineAttachOffset) : Vector3.zero;
            snapshot.ForwardSpeed = end.x; snapshot.SidewaySpeed = end.y; snapshot.TurnSpeed = end.z;
        }

        internal CartVisual(GameObject root, GameObject prefab)
        {
            _root = root;
            _visual = new VisualPlayer(root);
            _rope = root.GetComponent<LineRenderer>();
            // The prefab is read because a copy in an overlay replay has no scripts.
            Vagon source = prefab.GetComponent<Vagon>();
            _ropeStart = ReplayVisuals.Path(source.m_lineAttachPoints0, prefab.transform);
            _ropeEnd = ReplayVisuals.Path(source.m_lineAttachPoints1, prefab.transform);
            _loads = source.m_loadVis.Where(load => load.m_gameobject != null)
                .Select(load => (ReplayVisuals.Path(load.m_gameobject.transform, prefab.transform), load.m_minPercentage)).ToList();
            // The recorded poses move the cart: stop the game's own network motion, rope and physics.
            if (root.GetComponent<Vagon>() is Vagon cart && cart != null) { cart.CancelInvoke(); cart.enabled = false; }
            if (root.GetComponent<ZSyncTransform>() is ZSyncTransform sync && sync != null) sync.enabled = false;
            foreach (Rigidbody body in root.GetComponentsInChildren<Rigidbody>(true))
            {
                body.interpolation = RigidbodyInterpolation.None;
                body.isKinematic = true;
            }
        }

        internal bool Shows(GameObject root) => _root != null && _root == root;

        /// <summary>Shows the cart between the samples <paramref name="first"/> and <paramref name="second"/>, on the same curve as the characters.</summary>
        internal void Apply(EntitySnapshot before, EntitySnapshot first, EntitySnapshot second, EntitySnapshot after, float fraction, MotionCurve curve)
        {
            _root.transform.SetPositionAndRotation(curve.At(before.Position, first.Position, second.Position, after.Position),
                curve.At(before.Rotation, first.Rotation, second.Rotation, after.Rotation));
            if (first.Visual != null)
            {
                VisualState next = second.Visual ?? first.Visual;
                _visual.ApplyNodes((before.Visual ?? first.Visual).Nodes, first.Visual.Nodes, next.Nodes, (after.Visual ?? next).Nodes, curve);
                _visual.Apply(first.Visual, next, fraction);
            }
            foreach ((string path, float minimum) in _loads)
                if (ReplayVisuals.Find(_root.transform, path) is Transform load && load.gameObject.activeSelf != first.StateF >= minimum)
                    load.gameObject.SetActive(first.StateF >= minimum);
            if (_rope == null) return;
            Transform? start = ReplayVisuals.Find(_root.transform, _ropeStart);
            Transform? end = ReplayVisuals.Find(_root.transform, _ropeEnd);
            _rope.enabled = first.StateI == 1 && start != null && end != null;
            if (!_rope.enabled) return;
            Vector3 from = RopeEnd(first);
            Vector3 middle = second.StateI == 1 ? Vector3.Lerp(from, RopeEnd(second), fraction) : from;
            _rope.SetPosition(0, start!.position);
            _rope.SetPosition(1, _root.transform.TransformPoint(middle));
            _rope.SetPosition(2, end!.position);
        }

        private static Vector3 RopeEnd(EntitySnapshot snapshot) => new(snapshot.ForwardSpeed, snapshot.SidewaySpeed, snapshot.TurnSpeed);
    }
}
