using System.Collections.Generic;
using UnityEngine;

namespace cameraTools.Replay.Builds
{
    /// <summary>
    /// The piece shader puts snow and rain only on surfaces with open sky above them. It reads that from a height map which the
    /// game draws once per second around the player. A moving build leaves that map, and is somewhere else between two updates,
    /// so its snow would come and go. This draws the same map above the build in every frame, for the build's materials only.
    /// </summary>
    internal sealed class SkyCover
    {
        private static readonly int Texture = Shader.PropertyToID("_SkyAlphaTexture"), Position = Shader.PropertyToID("_SkyAlphaPosition");
        /// <summary>
        /// Metres by which the map counts as lower than it is. The map is coarse, so on a steep face a surface would cover
        /// itself in spots, and the spots would change in every frame.
        /// </summary>
        private const float Slack = 0.5f;
        private readonly List<Material> _materials;
        private DepthCamera? _source;
        private RenderTexture? _map;

        internal SkyCover(List<Material> materials) => _materials = materials;

        /// <summary>Call it after the build is at its place for the frame.</summary>
        internal void Draw(Vector3 pivot)
        {
            if (_source == null) _source = Object.FindObjectOfType<DepthCamera>();
            if (_source == null || _source.m_camera == null || _source.m_texture == null) return;
            if (_map == null)
            {
                _map = new RenderTexture(_source.m_texture.descriptor) { filterMode = _source.m_texture.filterMode, wrapMode = _source.m_texture.wrapMode };
                foreach (Material material in _materials) material.SetTexture(Texture, _map);
            }
            Camera camera = _source.m_camera;
            Vector3 place = camera.transform.position, above = pivot + Vector3.up * _source.m_offset;
            RenderTexture target = camera.targetTexture;
            float lodBias = QualitySettings.lodBias;
            try
            {
                camera.transform.position = above;
                camera.targetTexture = _map;
                QualitySettings.lodBias = 10f;
                camera.RenderWithShader(_source.m_depthShader, "RenderType");
            }
            finally
            {
                camera.transform.position = place;
                camera.targetTexture = target;
                QualitySettings.lodBias = lodBias;
            }
            foreach (Material material in _materials) material.SetVector(Position, above + Vector3.down * Slack);
        }

        internal void Dispose()
        {
            if (_map != null) { _map.Release(); Object.Destroy(_map); }
            _map = null;
        }
    }
}
