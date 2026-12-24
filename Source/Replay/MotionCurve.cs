using UnityEngine;

namespace cameraTools.Replay
{
    /// <summary>
    /// A smooth curve through recorded samples. A straight line between samples changes the speed at every sample, which
    /// shows as a stutter in slow motion. The slope at each sample is the weighted harmonic mean of the speeds on both
    /// sides (Fritsch and Butland), and 0 where the direction turns, so the curve never passes beyond a sample.
    /// </summary>
    internal readonly struct MotionCurve
    {
        /// <summary>A longer gap means the entity left the recorded area and came back; the curve does not look across it.</summary>
        internal const float MaxGap = 0.5f;

        private readonly float _before, _span, _after, _fraction;

        /// <param name="fraction">Place between the two middle samples, 0 to 1.</param>
        /// <param name="before">Seconds from the sample before to the first middle sample; 0 when there is none.</param>
        /// <param name="span">Seconds between the two middle samples.</param>
        /// <param name="after">Seconds from the second middle sample to the sample after; 0 when there is none.</param>
        internal MotionCurve(float fraction, float before, float span, float after)
        {
            _fraction = fraction;
            _span = Mathf.Max(span, 0.0001f);
            _before = before > MaxGap ? 0f : before;
            _after = after > MaxGap ? 0f : after;
        }

        /// <summary>The same place without the neighbours that an entity does not have.</summary>
        internal MotionCurve With(bool before, bool after) => new(_fraction, before ? _before : 0f, _span, after ? _after : 0f);

        internal Vector3 At(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3) =>
            new(At(p0.x, p1.x, p2.x, p3.x), At(p0.y, p1.y, p2.y, p3.y), At(p0.z, p1.z, p2.z, p3.z));

        internal Quaternion At(Quaternion q0, Quaternion q1, Quaternion q2, Quaternion q3)
        {
            // q and -q are the same rotation; keep all four on one side.
            q0 = Near(q0, q1); q2 = Near(q2, q1); q3 = Near(q3, q2);
            return new Quaternion(At(q0.x, q1.x, q2.x, q3.x), At(q0.y, q1.y, q2.y, q3.y),
                At(q0.z, q1.z, q2.z, q3.z), At(q0.w, q1.w, q2.w, q3.w)).normalized;
        }

        private static Quaternion Near(Quaternion q, Quaternion to) =>
            Quaternion.Dot(q, to) < 0f ? new Quaternion(-q.x, -q.y, -q.z, -q.w) : q;

        private float At(float p0, float p1, float p2, float p3)
        {
            float speed = (p2 - p1) / _span;
            float start = _before > 0f ? Slope((p1 - p0) / _before, _before, speed, _span) : speed;
            float end = _after > 0f ? Slope(speed, _span, (p3 - p2) / _after, _after) : speed;
            float f = _fraction, g = 1f - f;
            return p1 * (1f + 2f * f) * g * g + p2 * f * f * (3f - 2f * f) + _span * f * g * (start * g - end * f);
        }

        private static float Slope(float v0, float h0, float v1, float h1)
        {
            if (v0 * v1 <= 0f) return 0f;
            float w0 = 2f * h1 + h0, w1 = h1 + 2f * h0;
            return (w0 + w1) / (w0 / v0 + w1 / v1);
        }
    }
}
