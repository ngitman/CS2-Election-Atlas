using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Game.Areas;
using Game.Rendering;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// Draws a list of the game's area triangles, colored by us, with its own copy of the game's district material and
    /// its prism mesh, so the fill hugs the terrain the way districts do (PRECINCTS.md section 9, phase 1). One instance
    /// per map layer: districts, precincts. Geometry and colors are uploaded separately; drawing is submitted from the
    /// owner's OnUpdate every frame (the documented way for Graphics.RenderMeshIndirect).
    /// </summary>
    internal sealed class ResultMapRenderer : IDisposable
    {
        /// <summary>Same layout as the game's AreaBufferSystem.AreaTriangleData (checked at startup).</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct AreaTriangle
        {
            public Vector3 APos, BPos, CPos;
            public Vector2 APrevXZ, BPrevXZ, CPrevXZ;
            public Vector2 ANextXZ, BNextXZ, CNextXZ;
            public Vector2 YMinMax;
            public Vector4 FillColor;
            public Vector4 EdgeColor;
            public float Highlight; // since 1.7.0; 1 only for a selected service district, so ours stay 0
        }

        private static readonly int s_TriangleBufferId = Shader.PropertyToID("colossal_AreaTriangleBuffer");
        private static readonly int s_AreaParametersId = Shader.PropertyToID("colossal_AreaParameters");

        private readonly string m_Name;
        private readonly float m_OutlineScale;
        private Material m_Material;
        private Mesh m_Mesh;
        private ComputeBuffer m_Buffer;
        private GraphicsBuffer m_Args;
        private Bounds m_Bounds;
        private int m_Count;

        /// <summary>The triangles to draw; fill this, then <see cref="Upload"/>.</summary>
        public readonly List<AreaTriangle> Triangles = new List<AreaTriangle>();

        /// <param name="outlineScale">Outline width as a multiple of the game's district outline (2 m).</param>
        public ResultMapRenderer(string name, float outlineScale)
        {
            m_Name = name;
            m_OutlineScale = outlineScale;
        }

        /// <summary>Triangles uploaded and drawn.</summary>
        public int Count => m_Count;

        /// <summary>Null when our triangle layout matches the game's; otherwise why the overlay must stay off.</summary>
        public static string LayoutProblem()
        {
            var gameType = typeof(AreaBufferSystem).GetNestedType("AreaTriangleData", BindingFlags.Public | BindingFlags.NonPublic);
            int ours = Marshal.SizeOf<AreaTriangle>();
            int theirs = gameType != null ? UnsafeUtility.SizeOf(gameType) : -1;
            return theirs == ours ? null : $"the game's area triangle layout changed ({theirs} bytes, expected {ours})";
        }

        /// <summary>The district material (copied, so our buffer never touches the game's) and the prism mesh.</summary>
        public bool EnsureResources(AreaBufferSystem areaBuffers, AreaRenderSystem areaRender)
        {
            if (m_Material == null)
            {
                areaBuffers.GetAreaBuffer(AreaType.District, out _, out var material, out _);
                if (material == null) return false; // area data not loaded yet; try again on the next rebuild
                m_Material = new Material(material) { name = m_Name };
                // Since 1.7.0 the district material draws outlines only (w = 1 in colossal_AreaParameters: outline width,
                // height falloff). Results need solid fills, so take the parameters the game still gives every other area
                // type (AreaBufferSystem.OnUpdate, from the minimum node distance). y is the outline width and x moves with it
                // (x = y / 8, as in 1.7.0's own outline parameters); z is the height falloff. A layer's outline scale widens y and x.
                float d = AreaUtils.GetMinNodeDistance(AreaType.District);
                float outline = d * 0.25f * m_OutlineScale;
                m_Material.SetVector(s_AreaParametersId, new Vector4(outline * 0.125f, outline, d * 2f, 0f));
            }

            if (m_Mesh == null)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                m_Mesh = typeof(AreaRenderSystem).GetField("m_AreaMesh", flags)?.GetValue(areaRender) as Mesh;
                if (m_Mesh == null)
                    m_Mesh = typeof(AreaRenderSystem).GetMethod("CreateMesh", flags)?.Invoke(areaRender, null) as Mesh;
                if (m_Mesh == null) throw new InvalidOperationException("Could not get the game's area mesh");
            }

            if (m_Args == null)
                m_Args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawIndexedArgs.size);
            return true;
        }

        /// <summary>Uploads all of <see cref="Triangles"/> and sets the draw's bounds.</summary>
        public void Upload(Vector3 min, Vector3 max)
        {
            m_Count = Triangles.Count;
            if (m_Count == 0) return;

            if (m_Buffer == null || m_Buffer.count != m_Count)
            {
                m_Buffer?.Release();
                m_Buffer = new ComputeBuffer(m_Count, Marshal.SizeOf<AreaTriangle>());
            }
            m_Buffer.SetData(Triangles);

            var args = new GraphicsBuffer.IndirectDrawIndexedArgs
            {
                indexCountPerInstance = m_Mesh.GetIndexCount(0),
                instanceCount = (uint)m_Count,
                startIndex = m_Mesh.GetIndexStart(0),
                baseVertexIndex = m_Mesh.GetBaseVertex(0),
            };
            m_Args.SetData(new[] { args });

            var bounds = new Bounds();
            bounds.SetMinMax(min, max);
            m_Bounds = bounds;
        }

        /// <summary>Uploads triangles [start, start + count) again after their colors changed.</summary>
        public void UploadRange(int start, int count)
        {
            if (m_Buffer != null && count > 0) m_Buffer.SetData(Triangles, start, start, count);
        }

        /// <summary>Uploads every triangle again after colors changed.</summary>
        public void UploadAll()
        {
            if (m_Buffer != null && m_Count > 0) m_Buffer.SetData(Triangles);
        }

        /// <summary>Submits this frame's draw (all cameras; no shadows). Exceptions go to the caller, which switches the overlay off.</summary>
        public bool Draw()
        {
            if (m_Count == 0 || m_Material == null || m_Buffer == null) return false;
            m_Material.SetBuffer(s_TriangleBufferId, m_Buffer);
            var rp = new RenderParams(m_Material)
            {
                worldBounds = m_Bounds,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
            };
            Graphics.RenderMeshIndirect(rp, m_Mesh, m_Args, 1, 0);
            return true;
        }

        public void Clear()
        {
            Triangles.Clear();
            m_Count = 0;
        }

        public void Dispose()
        {
            m_Buffer?.Release();
            m_Buffer = null;
            m_Args?.Release();
            m_Args = null;
            if (m_Material != null) UnityEngine.Object.Destroy(m_Material);
            m_Material = null;
        }

        /// <summary>A 0xRRGGBB color in linear space, as the game converts its area colors.</summary>
        public static Vector4 Linear(uint rgb, float alpha)
        {
            var c = new Color(((rgb >> 16) & 0xff) / 255f, ((rgb >> 8) & 0xff) / 255f, (rgb & 0xff) / 255f, alpha);
            return (Vector4)c.linear;
        }
    }
}
