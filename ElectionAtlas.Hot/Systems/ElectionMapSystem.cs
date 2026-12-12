using System;
using System.Collections.Generic;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;
using Game;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Colossal.Mathematics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using AreaTriangle = ElectionAtlas.Systems.ResultMapRenderer.AreaTriangle;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// The results map. Fills every district with the color of the party that won it, tinted by how safe the seat is
    /// (the snapshot's precomputed map color), using its own copy of the game's district overlay: the same per-triangle
    /// layout, prism mesh and material the Areas tool uses, so the fill hugs the terrain the same way. With the precinct
    /// layer on, precincts are filled instead and districts keep only their outlines on top.
    /// Shown only in the panel's map view; closing the panel or the legend turns it off.
    /// Drawn from OnUpdate every frame (the documented way to submit Graphics.RenderMeshIndirect), not from a
    /// render-pipeline callback, where a draw can miss the frame and flicker.
    /// </summary>
    public partial class ElectionMapSystem : GameSystemBase
    {
        private struct DistrictTriangles
        {
            public Entity Entity;
            public int Start;
            public int Count;
            public Vector4 Fill, Edge;
        }

        private const float kFillAlpha = 0.5f;
        private const float kEdgeAlpha = 0.95f;

        // Precinct layer: each precinct filled like a district, with a wider outline in a darker shade of its winner's
        // color, so neighbours won by the same party stay apart; district outlines drawn over them in dark.
        private const uint kOutlineOnly = 0x1E1E1E;
        private const float kPrecinctOutlineScale = 1.75f; // 3.5 m against the districts' 2 m
        private const float kPrecinctEdgeShade = 0.65f;   // the edge's brightness against the fill color

        // How far above and below the ground under a precinct triangle its prism reaches. 8 m held on New Roxbury's hills
        // (in-game test 2026-12-01); the ground is sampled across each triangle, since a precinct is a few big triangles.
        private const float kPrecinctPrismMargin = 8f;
        private const float kGroundSampleSpacing = 48f;

        // The precinct the info panel shows (the player selected something in it): brighter, with a light outline.
        private const float kSelectedFillAlpha = 0.75f;
        private const uint kSelectedEdge = 0xF4F4F4;

        private static readonly Color kNoResultFill = new Color(0.55f, 0.55f, 0.55f, 0.12f);
        private static readonly Color kNoResultEdge = new Color(0.75f, 0.75f, 0.75f, 0.5f);

        private AreaBufferSystem m_AreaBuffers;
        private AreaRenderSystem m_AreaRender;
        private RenderingSystem m_Rendering;
        private TerrainSystem m_Terrain;
        private ElectionsUISystem m_UI;
        private ToolSystem m_Tool;
        private EntityQuery m_DistrictQuery; // never filtered: Unity caches queries by description, so a filter would leak into every user of it

        private readonly ResultMapRenderer m_Districts = new ResultMapRenderer("Election Atlas district results", 1f);
        private readonly ResultMapRenderer m_Precincts = new ResultMapRenderer("Election Atlas precinct results", kPrecinctOutlineScale);

        private bool m_Disabled;
        private bool m_Visible;
        private bool m_Built;                  // district geometry is current (for m_BuiltSignature)
        private ElectionSnapshot m_ColoredFor; // the election the district colors show
        private ElectionNightPlayback m_ShownReplay;
        private int m_ReportFrame;
        private bool m_ShownPrecincts;
        private uint m_BuiltSignature; // district chunks' versions at the last build (see GeometrySignature)
        private readonly List<DistrictTriangles> m_Ranges = new List<DistrictTriangles>();
        private readonly Dictionary<Entity, uint> m_Colors = new Dictionary<Entity, uint>();

        private PrecinctMapPreview m_PrecinctPreview;
        private PrecinctMapPreview m_PrecinctsBuiltFor;
        private int[] m_PrecinctStart; // each precinct's first triangle, and the end at [precincts]; null if not grouped
        private int m_HighlightWanted = -1, m_Highlighted = -1;
        private Entity m_HighlightFor;

        /// <summary>The precinct map the precinct layer shows, or null (the legend offers the layer only when there is one).</summary>
        internal PrecinctMapPreview PrecinctPreview => m_PrecinctPreview;

        internal void SetPrecinctPreview(PrecinctMapPreview preview)
        {
            m_PrecinctPreview = preview;
            m_PrecinctsBuiltFor = null;
        }

        /// <summary>The info panel's precinct section names the precinct a selection is in (-1 for none); it's drawn
        /// highlighted while that entity stays selected.</summary>
        internal void HighlightPrecinct(int precinct, Entity selection)
        {
            m_HighlightWanted = precinct;
            m_HighlightFor = selection;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_AreaBuffers = World.GetOrCreateSystemManaged<AreaBufferSystem>();
            m_AreaRender = World.GetOrCreateSystemManaged<AreaRenderSystem>();
            m_Rendering = World.GetOrCreateSystemManaged<RenderingSystem>();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_UI = World.GetOrCreateSystemManaged<ElectionsUISystem>();
            m_Tool = World.GetOrCreateSystemManaged<ToolSystem>();

            m_DistrictQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<District>(),
                    ComponentType.ReadOnly<Area>(),
                    ComponentType.ReadOnly<Node>(),
                    ComponentType.ReadOnly<Triangle>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Hidden>(),
                },
            });

            string problem = ResultMapRenderer.LayoutProblem();
            if (problem != null)
            {
                m_Disabled = true;
                Mod.Log.Warn($"District map colors are off: {problem}");
            }
        }

        protected override void OnDestroy()
        {
            m_Districts.Dispose();
            m_Precincts.Dispose();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            SetPrecinctPreview(null); // a preview belongs to the city it was drawn on
            m_Precincts.Clear();
        }

        protected override void OnUpdate()
        {
            var replay = m_UI.MapReplay;
            var election = !m_Disabled && m_UI.MapView ? replay?.Night.Snapshot ?? m_UI.ShownElection : null;
            bool precincts = !m_Disabled && m_UI.VisiblePrecincts != null;
            m_Visible = election != null || precincts;
            if (!m_Visible)
            {
                m_Built = false; // rebuild fresh next time it shows
                m_ColoredFor = null;
                m_ShownReplay = null;
                return;
            }

            // Geometry and color have separate lifetimes. A reporting wave only changes existing triangles' colors.
            uint signature = GeometrySignature();
            int frame = replay?.MapFrame ?? int.MaxValue; // a change key only; which districts show is replay.IsRegionShown
            bool rebuild = !m_Built || signature != m_BuiltSignature;
            bool newReport = replay != m_ShownReplay || frame != m_ReportFrame;
            bool layerChanged = precincts != m_ShownPrecincts;
            bool recolor = election != m_ColoredFor || newReport || layerChanged;
#if DEV_TOOLS
            long started = rebuild || recolor ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            if (rebuild || recolor || (precincts && m_PrecinctsBuiltFor != m_PrecinctPreview))
            {
                try
                {
                    if (m_Districts.EnsureResources(m_AreaBuffers, m_AreaRender) && m_Precincts.EnsureResources(m_AreaBuffers, m_AreaRender))
                    {
                        if (rebuild || recolor)
                        {
                            // The layer decides the district colors (fills, or outlines over precincts), so set it first.
                            bool refreshAll = election != m_ColoredFor || precincts != m_ShownPrecincts || (long)frame - m_ReportFrame > 1;
                            m_ShownPrecincts = precincts;
                            CollectColors(election, replay);
                            if (rebuild) BuildGeometry(signature);
                            else ApplyColors(refreshAll);
                            m_ColoredFor = election;
                            m_ShownReplay = replay;
                            m_ReportFrame = frame;
                        }
                        if (precincts && m_PrecinctsBuiltFor != m_PrecinctPreview) BuildPrecincts(m_PrecinctPreview);
                        else if (precincts && (newReport || layerChanged)) RecolorPrecincts();
                    }
                }
                catch (Exception e)
                {
                    m_Disabled = true;
                    m_Visible = false;
                    Mod.Log.Error(e, "District map colors failed and are switched off until the game restarts");
                }
            }
            if (precincts && !m_Disabled && m_PrecinctsBuiltFor == m_PrecinctPreview) UpdateHighlight();

#if DEV_TOOLS
            DevTick(rebuild, recolor, started);
#endif
            Draw(precincts);
        }

        // ---------------------------------------------------------------- districts

        /// <summary>
        /// A cheap fingerprint of the district chunks (there are only a few): how many there are, their order
        /// versions (entities added or removed) and the change versions of their node and triangle buffers
        /// (reshaped). Read from the chunks themselves, so unrelated changes elsewhere in the world don't count.
        /// </summary>
        private uint GeometrySignature()
        {
            var nodes = EntityManager.GetBufferTypeHandle<Node>(true);
            var triangles = EntityManager.GetBufferTypeHandle<Triangle>(true);
            using (var chunks = m_DistrictQuery.ToArchetypeChunkArray(Allocator.Temp))
            {
                uint h = 2166136261u;
                h = (h ^ (uint)chunks.Length) * 16777619u;
                for (int i = 0; i < chunks.Length; i++)
                {
                    var c = chunks[i];
                    h = (h ^ (uint)c.Count) * 16777619u;
                    h = (h ^ c.GetOrderVersion()) * 16777619u;
                    h = (h ^ c.GetChangeVersion(ref nodes)) * 16777619u;
                    h = (h ^ c.GetChangeVersion(ref triangles)) * 16777619u;
                }
                return h;
            }
        }

        private void CollectColors(ElectionSnapshot election, ElectionNightPlayback replay)
        {
            m_Colors.Clear();
            if (election == null) return;
            bool revealing = replay != null && replay.Night.Snapshot == election;
            for (int i = 0; i < election.Districts.Length; i++)
            {
                var d = election.Districts[i];
                if (!d.IsSeat || d.Votes <= 0 || d.WinnerIndex < 0) continue;
                if (revealing && !replay.IsRegionShown(i)) continue;
                var entity = DistrictKey.ToEntity(d.DistrictId);
                m_Colors[entity] = d.MapColor;
            }
        }

        private void BuildGeometry(uint signature)
        {
            m_BuiltSignature = signature;
            m_Built = true;
            m_Districts.Triangles.Clear();
            m_Ranges.Clear();
            var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            using (var entities = m_DistrictQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (var entity in entities)
                {
                    var nodes = EntityManager.GetBuffer<Node>(entity, true);
                    var triangles = EntityManager.GetBuffer<Triangle>(entity, true);
                    if (nodes.Length < 3 || triangles.Length == 0) continue;

                    var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                    float snap = EntityManager.HasComponent<AreaGeometryData>(prefab)
                        ? EntityManager.GetComponentData<AreaGeometryData>(prefab).m_SnapDistance
                        : 0f;

                    int start = m_Districts.Triangles.Count;
                    DistrictColors(ColorFor(entity), out var fill, out var edge);
                    AddTriangles(nodes, triangles, snap, fill, edge, ref min, ref max);
                    m_Ranges.Add(new DistrictTriangles
                    {
                        Entity = entity,
                        Start = start,
                        Count = m_Districts.Triangles.Count - start,
                        Fill = fill,
                        Edge = edge,
                    });
                }
            }

            m_Districts.Upload(min, max);
        }

        private uint? ColorFor(Entity entity) => m_Colors.TryGetValue(entity, out uint rgb) ? rgb : (uint?)null;

        /// <summary>A district's fill and outline: its result color, the no-result grey, or (under the precinct layer) an
        /// outline only.</summary>
        private void DistrictColors(uint? rgb, out Vector4 fill, out Vector4 edge) => DistrictColorsFor(rgb, m_ShownPrecincts, out fill, out edge);

        private static void DistrictColorsFor(uint? rgb, bool underPrecincts, out Vector4 fill, out Vector4 edge)
        {
            if (underPrecincts)
            {
                fill = Vector4.zero;
                edge = ResultMapRenderer.Linear(kOutlineOnly, kEdgeAlpha);
                return;
            }
            fill = rgb.HasValue ? ResultMapRenderer.Linear(rgb.Value, kFillAlpha) : (Vector4)kNoResultFill.linear;
            edge = rgb.HasValue ? ResultMapRenderer.Linear(rgb.Value, kEdgeAlpha) : (Vector4)kNoResultEdge.linear;
        }

        private void ApplyColors(bool uploadAll)
        {
            bool changed = false;
            var triangles = m_Districts.Triangles;
            for (int r = 0; r < m_Ranges.Count; r++)
            {
                var range = m_Ranges[r];
                DistrictColors(ColorFor(range.Entity), out var fill, out var edge);
                if (range.Fill == fill && range.Edge == edge) continue;
                for (int i = range.Start; i < range.Start + range.Count; i++)
                {
                    var triangle = triangles[i];
                    triangle.FillColor = fill;
                    triangle.EdgeColor = edge;
                    triangles[i] = triangle;
                }
                if (!uploadAll) m_Districts.UploadRange(range.Start, range.Count);
                changed = true;
                range.Fill = fill;
                range.Edge = edge;
                m_Ranges[r] = range;
            }
            if (uploadAll && changed) m_Districts.UploadAll();
        }

        /// <summary>Mirrors AreaBufferSystem.FillMeshDataJob.AddTriangles (same helpers, same padding), with our colors.</summary>
        private void AddTriangles(DynamicBuffer<Node> nodes, DynamicBuffer<Triangle> triangles, float snap, Vector4 fill, Vector4 edge,
            ref Vector3 min, ref Vector3 max)
        {
            int last = nodes.Length - 1;
            for (int i = 0; i < triangles.Length; i++)
            {
                var t = triangles[i];
                var tri = AreaUtils.GetTriangle3(nodes, t);
                var bounds = MathUtils.Bounds(tri);
                bounds.min.y += t.m_HeightRange.min - snap * 2f;
                bounds.max.y += t.m_HeightRange.max + snap * 2f;

                int ia = t.m_Indices.x, ib = t.m_Indices.y, ic = t.m_Indices.z;
                m_Districts.Triangles.Add(new AreaTriangle
                {
                    APos = tri.a,
                    BPos = tri.b,
                    CPos = tri.c,
                    APrevXZ = XZ(nodes[ia == 0 ? last : ia - 1]),
                    BPrevXZ = XZ(nodes[ib == 0 ? last : ib - 1]),
                    CPrevXZ = XZ(nodes[ic == 0 ? last : ic - 1]),
                    ANextXZ = XZ(nodes[ia == last ? 0 : ia + 1]),
                    BNextXZ = XZ(nodes[ib == last ? 0 : ib + 1]),
                    CNextXZ = XZ(nodes[ic == last ? 0 : ic + 1]),
                    YMinMax = new Vector2(bounds.min.y, bounds.max.y),
                    FillColor = fill,
                    EdgeColor = edge,
                });

                min = Vector3.Min(min, bounds.min);
                max = Vector3.Max(max, bounds.max);
            }
        }

        private static Vector2 XZ(Node node) => new Vector2(node.m_Position.x, node.m_Position.z);

        // ---------------------------------------------------------------- precincts

        /// <summary>
        /// The precinct layer's triangles from the Model's map geometry: each precinct one shape, filled and outlined in its
        /// result color the way districts are. Every corner carries its neighbours along the precinct's outline (as the
        /// game's district triangles do), so the area shader outlines the precinct, not each triangle.
        /// </summary>
        private void BuildPrecincts(PrecinctMapPreview preview)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            m_PrecinctsBuiltFor = preview;
            m_Precincts.Triangles.Clear();
            m_Highlighted = -1; // fresh colors; UpdateHighlight paints the selection again
            m_PrecinctStart = PrecinctStarts(preview);
            var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            var heights = m_Terrain.GetHeightData(true);
            var fills = new Vector4[preview.PrecinctColors.Length];
            var edges = new Vector4[preview.PrecinctColors.Length];
            for (int i = 0; i < fills.Length; i++)
            {
                PrecinctColors(i, false, out fills[i], out edges[i]);
            }

            foreach (var t in preview.Geometry.Triangles)
            {
                var a = Ground(ref heights, t.AX, t.AZ);
                var b = Ground(ref heights, t.BX, t.BZ);
                var c = Ground(ref heights, t.CX, t.CZ);
                GroundRange(ref heights, a, b, c, out float low, out float high);
                low -= kPrecinctPrismMargin;
                high += kPrecinctPrismMargin;
                m_Precincts.Triangles.Add(new AreaTriangle
                {
                    APos = a, BPos = b, CPos = c,
                    APrevXZ = XZ(t.APrevX, t.APrevZ), BPrevXZ = XZ(t.BPrevX, t.BPrevZ), CPrevXZ = XZ(t.CPrevX, t.CPrevZ),
                    ANextXZ = XZ(t.ANextX, t.ANextZ), BNextXZ = XZ(t.BNextX, t.BNextZ), CNextXZ = XZ(t.CNextX, t.CNextZ),
                    YMinMax = new Vector2(low, high),
                    FillColor = fills[t.Precinct],
                    EdgeColor = edges[t.Precinct],
                });
                min = Vector3.Min(min, new Vector3(Mathf.Min(a.x, Mathf.Min(b.x, c.x)), low, Mathf.Min(a.z, Mathf.Min(b.z, c.z))));
                max = Vector3.Max(max, new Vector3(Mathf.Max(a.x, Mathf.Max(b.x, c.x)), high, Mathf.Max(a.z, Mathf.Max(b.z, c.z))));
            }
            m_Precincts.Upload(min, max);
            var geometry = preview.Geometry;
            Mod.DevLog($"[precinct map] {m_Precincts.Count} triangles for {preview.Precincts} precincts ({geometry.Polygons} shapes, " +
                $"{geometry.FailedPolygons} not fully triangulated) built in {started.Elapsed.TotalMilliseconds:0.0} ms; prism margin {kPrecinctPrismMargin} m");
        }

        /// <summary>Each precinct's first triangle (the geometry lists them precinct by precinct), or null if it doesn't.</summary>
        private static int[] PrecinctStarts(PrecinctMapPreview preview)
        {
            var triangles = preview.Geometry.Triangles;
            var start = new int[preview.Precincts + 1];
            int next = 0;
            for (int i = 0; i < triangles.Count; i++)
            {
                int q = triangles[i].Precinct;
                if (q < next - 1) return null;
                while (next <= q) start[next++] = i;
            }
            while (next <= preview.Precincts) start[next++] = triangles.Count;
            return start;
        }

        /// <summary>Repaints the selected precinct (and the one it replaces) when the selection changes; a few hundred
        /// triangles at most, uploaded as a range.</summary>
        private void UpdateHighlight()
        {
            int wanted = m_HighlightWanted >= 0 && m_Tool.selected == m_HighlightFor ? m_HighlightWanted : -1;
            if (wanted == m_Highlighted || m_PrecinctStart == null) return;
            Paint(m_Highlighted, false);
            Paint(wanted, true);
            m_Highlighted = wanted;
        }

        /// <summary>A precinct's outline: its winner's color, darker.</summary>
        private static Vector4 PrecinctEdge(uint rgb)
        {
            uint Channel(int shift) => (uint)(((rgb >> shift) & 0xff) * kPrecinctEdgeShade) << shift;
            return ResultMapRenderer.Linear(Channel(16) | Channel(8) | Channel(0), kEdgeAlpha);
        }

        private void PrecinctColors(int precinct, bool selected, out Vector4 fill, out Vector4 edge)
        {
            if (!m_PrecinctPreview.IsReported(precinct, m_ShownReplay))
            {
                fill = (Vector4)kNoResultFill.linear;
                edge = (Vector4)kNoResultEdge.linear;
                return;
            }
            uint rgb = m_PrecinctPreview.PrecinctColors[precinct];
            fill = ResultMapRenderer.Linear(rgb, selected ? kSelectedFillAlpha : kFillAlpha);
            edge = selected ? ResultMapRenderer.Linear(kSelectedEdge, 1f) : PrecinctEdge(rgb);
        }

        private void RecolorPrecincts()
        {
            if (m_PrecinctStart == null) return;
            for (int q = 0; q < m_PrecinctPreview.Precincts; q++) Paint(q, q == m_Highlighted, upload: false);
            if (m_Precincts.Count > 0) m_Precincts.UploadRange(0, m_Precincts.Count);
        }

        private void Paint(int precinct, bool selected, bool upload = true)
        {
            if (precinct < 0 || precinct + 1 >= m_PrecinctStart.Length) return;
            PrecinctColors(precinct, selected, out var fill, out var edge);
            int first = m_PrecinctStart[precinct], end = m_PrecinctStart[precinct + 1];
            var list = m_Precincts.Triangles;
            for (int i = first; i < end; i++)
            {
                var t = list[i];
                t.FillColor = fill;
                t.EdgeColor = edge;
                list[i] = t;
            }
            if (upload && end > first) m_Precincts.UploadRange(first, end - first);
        }

        private static Vector2 XZ(int xCm, int zCm) => new Vector2(xCm / 100f, zCm / 100f);

        private static Vector3 Ground(ref TerrainHeightData heights, int xCm, int zCm)
        {
            var p = new float3(xCm / 100f, 0f, zCm / 100f);
            p.y = TerrainUtils.SampleHeight(ref heights, p);
            return new Vector3(p.x, p.y, p.z);
        }

        /// <summary>The lowest and highest ground under a triangle: its corners and a lattice inside it about
        /// <see cref="kGroundSampleSpacing"/> apart (a hill between far corners would otherwise poke through the prism).</summary>
        private static void GroundRange(ref TerrainHeightData heights, Vector3 a, Vector3 b, Vector3 c, out float low, out float high)
        {
            low = Mathf.Min(a.y, Mathf.Min(b.y, c.y));
            high = Mathf.Max(a.y, Mathf.Max(b.y, c.y));
            float longest = Mathf.Max(Vector3.Distance(a, b), Mathf.Max(Vector3.Distance(b, c), Vector3.Distance(c, a)));
            int steps = Mathf.Clamp(Mathf.CeilToInt(longest / kGroundSampleSpacing), 1, 32);
            for (int i = 0; i <= steps; i++)
                for (int j = 0; i + j <= steps; j++)
                {
                    if ((i == 0 && j == 0) || i == steps || j == steps) continue; // corners are done
                    float u = (float)i / steps, v = (float)j / steps;
                    var p = new float3(a.x + u * (b.x - a.x) + v * (c.x - a.x), 0f, a.z + u * (b.z - a.z) + v * (c.z - a.z));
                    float h = TerrainUtils.SampleHeight(ref heights, p);
                    if (h < low) low = h;
                    if (h > high) high = h;
                }
        }

        // ---------------------------------------------------------------- drawing

        /// <summary>Submits this frame's draws while visible: precincts first, then the district layer (fills, or outlines
        /// over the precincts).</summary>
        private void Draw(bool precincts)
        {
            if (m_Rendering.hideOverlay) return;
            try
            {
#if DEV_TOOLS
                if (precincts && m_Precincts.Draw()) m_DevPrecinctDraws++;
                if (m_Districts.Draw())
                {
                    m_DevDraws++;
                    m_DevDrawsTotal++;
                }
#else
                if (precincts) m_Precincts.Draw();
                m_Districts.Draw();
#endif
            }
            catch (Exception e)
            {
                m_Disabled = true;
                m_Visible = false;
                Mod.Log.Error(e, "Drawing district map colors failed; they are switched off until the game restarts");
            }
        }

#if DEV_TOOLS
        // Dev counters, logged every few seconds while the map view is open: if the overlay ever flickers again,
        // this shows whether draws stopped or rebuilds churned.
        private int m_DevDraws, m_DevPrecinctDraws, m_DevRecolors, m_DevGeometryBuilds, m_DevFrames;
        private double m_DevRecolorMs;
        private float m_DevSince;
        private long m_DevDrawsTotal;

        /// <summary>What the autotest reads back from the map (Dev/DevCommandsSystem.AutoTest.cs).</summary>
        internal struct DevState
        {
            public bool Disabled, Visible, DistrictsBuilt, PrecinctsBuilt;
            public int DistrictTriangles, Districts, PrecinctTriangles;
            public long DistrictDraws;
        }

        internal DevState DevProbe() => new DevState
        {
            Disabled = m_Disabled,
            Visible = m_Visible,
            DistrictsBuilt = m_Built,
            PrecinctsBuilt = m_PrecinctPreview != null && m_PrecinctsBuiltFor == m_PrecinctPreview,
            DistrictTriangles = m_Districts.Count,
            Districts = m_Ranges.Count,
            PrecinctTriangles = m_Precincts.Count,
            DistrictDraws = m_DevDrawsTotal,
        };

        /// <summary>The fill the map gave a district's triangles; false when it has none for that district.</summary>
        internal bool DevTryGetFill(Entity district, out Vector4 fill)
        {
            foreach (var range in m_Ranges)
            {
                if (range.Entity != district) continue;
                fill = range.Fill;
                return true;
            }
            fill = default;
            return false;
        }

        /// <summary>The fill a district shows on the district layer for a result color, or with no result (null).</summary>
        internal static Vector4 DevDistrictFill(uint? rgb)
        {
            DistrictColorsFor(rgb, false, out var fill, out _);
            return fill;
        }

        private void DevTick(bool rebuilt, bool recolored, long started)
        {
            m_DevFrames++;
            if (rebuilt) m_DevGeometryBuilds++;
            else if (recolored)
            {
                m_DevRecolors++;
                m_DevRecolorMs += 1000.0 * (System.Diagnostics.Stopwatch.GetTimestamp() - started)
                    / System.Diagnostics.Stopwatch.Frequency;
            }
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (m_DevSince == 0f) m_DevSince = now;
            if (now - m_DevSince < 5f) return;
            float seconds = now - m_DevSince;
            Mod.Log.Info($"[dev map] {m_DevFrames} frames ({m_DevFrames / seconds:0.0} fps), {m_DevDraws} district draws, {m_DevPrecinctDraws} precinct draws, " +
                $"{m_DevGeometryBuilds} geometry builds, {m_DevRecolors} color refreshes ({m_DevRecolorMs:0.00} ms total); " +
                $"{m_Districts.Count} district and {m_Precincts.Count} precinct triangles in {seconds:0.0}s");
            m_DevDraws = m_DevPrecinctDraws = m_DevGeometryBuilds = m_DevRecolors = m_DevFrames = 0;
            m_DevRecolorMs = 0;
            m_DevSince = now;
        }
#endif
    }
}
