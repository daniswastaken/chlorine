using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using InterplanetaryModule;
using SFS;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.World;
using UnityEngine;
using UnityEngine.Rendering;
using UnityMesh = UnityEngine.Mesh;
using UnityObject = UnityEngine.Object;

namespace Chlorine
{
    /// <summary>
    /// Combines static rocket and build-grid BaseMesh submeshes into shared-state GPU meshes,
    /// deduplicates exact stacked duplicate renderers on clipped blueprints, batches dormant
    /// animated parts until activated, and unbatches on demand with zero visual lag.
    /// </summary>
    public static class MeshBatcher
    {
        private static readonly int ColorTextureId = Shader.PropertyToID("_ColorTexture");
        private static readonly int ShapeTextureId = Shader.PropertyToID("_ShapeTexture");
        private static readonly int ShadowTextureId = Shader.PropertyToID("_ShadowTexture");
        private static readonly int BaseDepthId = Shader.PropertyToID("_BaseDepth");
        private static readonly int DepthMultiplierId = Shader.PropertyToID("_DepthMultiplier");
        private static readonly int BurnOpacityId = Shader.PropertyToID("_Opacity");
        private static readonly int BurnOffsetId = Shader.PropertyToID("_Offset");

        private static readonly AccessTools.FieldRef<BurnMark, Texture2D> BurnOffsetTexRef =
            AccessTools.FieldRefAccess<BurnMark, Texture2D>("offsetTexture");

        private static readonly List<HolderBatchState> TrackedHolders = new List<HolderBatchState>();
        private static readonly Dictionary<PartHolder, HolderBatchState> HolderLookup =
            new Dictionary<PartHolder, HolderBatchState>();

        private static readonly HashSet<Transform> DynamicExclusions = new HashSet<Transform>();
        private static readonly HashSet<Transform> BurnExclusions = new HashSet<Transform>();
        private static readonly HashSet<MeshInstanceKey> SeenMeshInstances = new HashSet<MeshInstanceKey>(512);
        private static readonly MaterialPropertyBlock ScratchMpb = new MaterialPropertyBlock();
        private static readonly List<Vector3> ScratchVerts = new List<Vector3>(128);
        private static readonly List<Color> ScratchColors = new List<Color>(128);
        private static readonly List<int> ScratchIndices = new List<int>(256);
        private static readonly List<Vector3>[] ScratchUvs =
        {
            new List<Vector3>(128),
            new List<Vector3>(128),
            new List<Vector3>(128),
            new List<Vector3>(128),
            new List<Vector3>(128),
            new List<Vector3>(128)
        };

        public static int TotalSourceRenderers { get; private set; }
        public static int TotalBatchedRenderers { get; private set; }
        public static int TotalCombinedMeshes { get; private set; }
        public static int TotalExcludedDynamic { get; private set; }
        public static int TotalExcludedBurn { get; private set; }
        public static int TotalExcludedUnsupported { get; private set; }
        public static int TotalDeduplicatedRenderers { get; private set; }

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatIntUnion
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public int I;
        }

        private struct BatchKey : IEquatable<BatchKey>
        {
            public Material Material;
            public Texture ColorTex;
            public Texture ShapeTex;
            public Texture ShadowTex;
            public int BaseDepthBits;
            public int DepthMulBits;
            public Texture BurnOffsetTex;
            public int BurnOpacityBits;
            public int SortingLayerID;
            public int SortingOrder;
            public int Layer;

            public bool Equals(BatchKey other)
            {
                return ReferenceEquals(Material, other.Material) &&
                       ReferenceEquals(ColorTex, other.ColorTex) &&
                       ReferenceEquals(ShapeTex, other.ShapeTex) &&
                       ReferenceEquals(ShadowTex, other.ShadowTex) &&
                       BaseDepthBits == other.BaseDepthBits &&
                       DepthMulBits == other.DepthMulBits &&
                       ReferenceEquals(BurnOffsetTex, other.BurnOffsetTex) &&
                       BurnOpacityBits == other.BurnOpacityBits &&
                       SortingLayerID == other.SortingLayerID &&
                       SortingOrder == other.SortingOrder &&
                       Layer == other.Layer;
            }

            public override bool Equals(object obj) => obj is BatchKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Material != null ? Material.GetInstanceID() : 0;
                    h = (h * 397) ^ (ColorTex != null ? ColorTex.GetInstanceID() : 0);
                    h = (h * 397) ^ (ShapeTex != null ? ShapeTex.GetInstanceID() : 0);
                    h = (h * 397) ^ (ShadowTex != null ? ShadowTex.GetInstanceID() : 0);
                    h = (h * 397) ^ BaseDepthBits;
                    h = (h * 397) ^ DepthMulBits;
                    h = (h * 397) ^ (BurnOffsetTex != null ? BurnOffsetTex.GetInstanceID() : 0);
                    h = (h * 397) ^ BurnOpacityBits;
                    h = (h * 397) ^ SortingLayerID;
                    h = (h * 397) ^ SortingOrder;
                    h = (h * 397) ^ Layer;
                    return h;
                }
            }
        }

        private struct MeshInstanceKey : IEquatable<MeshInstanceKey>
        {
            public BatchKey Batch;
            public int GeomHash;
            public int VertCount;
            public int SubmeshIndex;
            public int M00;
            public int M01;
            public int M10;
            public int M11;
            public int Px;
            public int Py;
            public int Pz;

            public bool Equals(MeshInstanceKey other)
            {
                return GeomHash == other.GeomHash &&
                       VertCount == other.VertCount &&
                       SubmeshIndex == other.SubmeshIndex &&
                       M00 == other.M00 &&
                       M01 == other.M01 &&
                       M10 == other.M10 &&
                       M11 == other.M11 &&
                       Px == other.Px &&
                       Py == other.Py &&
                       Pz == other.Pz &&
                       Batch.Equals(other.Batch);
            }

            public override bool Equals(object obj) => obj is MeshInstanceKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Batch.GetHashCode();
                    h = (h * 397) ^ GeomHash;
                    h = (h * 397) ^ VertCount;
                    h = (h * 397) ^ SubmeshIndex;
                    h = (h * 397) ^ M00;
                    h = (h * 397) ^ M01;
                    h = (h * 397) ^ M10;
                    h = (h * 397) ^ M11;
                    h = (h * 397) ^ Px;
                    h = (h * 397) ^ Py;
                    h = (h * 397) ^ Pz;
                    return h;
                }
            }
        }

        private sealed class MeshBucket
        {
            public readonly List<Vector3> Vertices = new List<Vector3>(256);
            public readonly List<Color> Colors = new List<Color>(256);
            public readonly List<int> Indices = new List<int>(512);
            public readonly List<Vector3>[] Uvs =
            {
                new List<Vector3>(256),
                new List<Vector3>(256),
                new List<Vector3>(256),
                new List<Vector3>(256),
                new List<Vector3>(256),
                new List<Vector3>(256)
            };
            public readonly bool[] HasUv = new bool[6];
            public bool HasColors;
        }

        private sealed class HolderBatchState
        {
            public PartHolder Holder;
            public Transform Root;
            public bool IsBuildGrid;
            public bool Dirty;
            public GameObject BatchRoot;
            public readonly List<MeshRenderer> HiddenRenderers = new List<MeshRenderer>();
            public readonly HashSet<MeshRenderer> HiddenRendererSet = new HashSet<MeshRenderer>();
            public readonly List<UnityMesh> CreatedMeshes = new List<UnityMesh>();
            public int SourceRendererCount;
            public int BatchedRendererCount;
            public int CombinedMeshCount;
            public int ExcludedDynamic;
            public int ExcludedBurn;
            public int ExcludedUnsupported;
            public int DeduplicatedCount;
        }

        public static void RegisterHolder(PartHolder holder, Transform root, bool isBuildGrid)
        {
            if (holder == null || root == null)
            {
                return;
            }

            if (HolderLookup.TryGetValue(holder, out HolderBatchState existing))
            {
                existing.Root = root;
                existing.IsBuildGrid = isBuildGrid;
                existing.Dirty = true;
                return;
            }

            HolderBatchState state = new HolderBatchState
            {
                Holder = holder,
                Root = root,
                IsBuildGrid = isBuildGrid,
                Dirty = true
            };
            TrackedHolders.Add(state);
            HolderLookup.Add(holder, state);
        }

        public static void UnregisterHolder(PartHolder holder)
        {
            if (holder == null || !HolderLookup.TryGetValue(holder, out HolderBatchState state))
            {
                return;
            }

            ClearStateBatches(state, destroyBatchRoot: true);
            TrackedHolders.Remove(state);
            HolderLookup.Remove(holder);
            RecalculateTotals();
        }

        public static void MarkDirtyIfTracked(PartHolder holder)
        {
            if (holder != null && HolderLookup.TryGetValue(holder, out HolderBatchState state))
            {
                state.Dirty = true;
            }
        }

        public static void MarkDirtyByComponent(Component comp)
        {
            if (comp == null)
            {
                return;
            }

            PartHolder holder = comp.GetComponentInParent<PartHolder>();
            if (holder != null)
            {
                MarkDirtyIfTracked(holder);
            }
        }

        public static void MarkDirtyIfRendererBatched(Component comp)
        {
            if (comp == null)
            {
                return;
            }

            PartHolder holder = comp.GetComponentInParent<PartHolder>();
            if (holder == null || !HolderLookup.TryGetValue(holder, out HolderBatchState state))
            {
                return;
            }

            MeshRenderer mr = comp.GetComponent<MeshRenderer>();
            if (mr == null || state.HiddenRendererSet.Contains(mr))
            {
                state.Dirty = true;
            }
        }

        public static void MarkDirtyIfBurnTargetBatched(BurnMark burnMark)
        {
            if (burnMark == null || BurnOffsetTexRef(burnMark) == null)
            {
                return;
            }

            PartHolder holder = burnMark.GetComponentInParent<PartHolder>();
            if (holder == null || !HolderLookup.TryGetValue(holder, out HolderBatchState state))
            {
                return;
            }

            Part ownerPart = burnMark.GetComponentInParent<Part>();
            MeshRenderer[] renderers = (ownerPart != null ? ownerPart : (Component)burnMark).GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null && state.HiddenRendererSet.Contains(renderers[i]))
                {
                    state.Dirty = true;
                    return;
                }
            }
        }

        /// <summary>
        /// Immediately restores any batched renderers affected by an activating MoveModule so
        /// deploying legs, solar panels, parachutes, or wheels stay visible on frame 0 and trigger a clean re-batch.
        /// </summary>
        public static void UnbatchMoveModuleTargetsImmediately(MoveModule mm)
        {
            if (mm == null || mm.animationElements == null)
            {
                return;
            }

            PartHolder holder = mm.GetComponentInParent<PartHolder>();
            if (holder == null || !HolderLookup.TryGetValue(holder, out HolderBatchState state) || state.HiddenRendererSet.Count == 0)
            {
                return;
            }

            bool restoredAny = false;
            for (int i = 0; i < mm.animationElements.Length; i++)
            {
                MoveData md = mm.animationElements[i];
                if (md == null || md.transform == null)
                {
                    continue;
                }

                MeshRenderer[] renderers = md.transform.GetComponentsInChildren<MeshRenderer>(true);
                for (int r = 0; r < renderers.Length; r++)
                {
                    MeshRenderer mr = renderers[r];
                    if (mr != null && state.HiddenRendererSet.Remove(mr))
                    {
                        mr.enabled = true;
                        restoredAny = true;
                    }
                }
            }

            if (restoredAny)
            {
                state.Dirty = true;
            }
        }

        public static void UnbatchComponentSubtreeImmediately(Component comp)
        {
            if (comp == null)
            {
                return;
            }

            PartHolder holder = comp.GetComponentInParent<PartHolder>();
            if (holder == null || !HolderLookup.TryGetValue(holder, out HolderBatchState state) || state.HiddenRendererSet.Count == 0)
            {
                return;
            }

            Part owner = comp.GetComponentInParent<Part>();
            Transform root = owner != null ? owner.transform : comp.transform;
            MeshRenderer[] renderers = root.GetComponentsInChildren<MeshRenderer>(true);
            bool restoredAny = false;
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer mr = renderers[i];
                if (mr != null && state.HiddenRendererSet.Remove(mr))
                {
                    mr.enabled = true;
                    restoredAny = true;
                }
            }

            if (restoredAny)
            {
                state.Dirty = true;
            }
        }

        public static void RestorePartsImmediately(PartHolder holder, Part[] removedParts)
        {
            if (holder == null || !HolderLookup.TryGetValue(holder, out HolderBatchState state))
            {
                return;
            }

            if (removedParts != null)
            {
                for (int i = 0; i < removedParts.Length; i++)
                {
                    Part p = removedParts[i];
                    if (p == null)
                    {
                        continue;
                    }

                    MeshRenderer[] renderers = p.GetComponentsInChildren<MeshRenderer>(true);
                    for (int r = 0; r < renderers.Length; r++)
                    {
                        MeshRenderer mr = renderers[r];
                        if (mr != null)
                        {
                            mr.enabled = true;
                            state.HiddenRendererSet.Remove(mr);
                        }
                    }
                }
            }

            state.Dirty = true;
        }

        public static void MarkAllDirty()
        {
            for (int i = 0; i < TrackedHolders.Count; i++)
            {
                TrackedHolders[i].Dirty = true;
            }
        }

        public static void ClearAll()
        {
            for (int i = TrackedHolders.Count - 1; i >= 0; i--)
            {
                ClearStateBatches(TrackedHolders[i], destroyBatchRoot: true);
            }
            TrackedHolders.Clear();
            HolderLookup.Clear();
            RecalculateTotals();
        }

        public static void LateUpdateRebuild()
        {
            bool rebuiltAny = false;
            for (int i = TrackedHolders.Count - 1; i >= 0; i--)
            {
                HolderBatchState state = TrackedHolders[i];
                if (state.Holder == null || state.Root == null)
                {
                    ClearStateBatches(state, destroyBatchRoot: true);
                    HolderLookup.Remove(state.Holder);
                    TrackedHolders.RemoveAt(i);
                    rebuiltAny = true;
                    continue;
                }

                if (state.Dirty)
                {
                    state.Dirty = false;
                    RebuildHolder(state);
                    rebuiltAny = true;
                }
            }

            if (rebuiltAny)
            {
                RecalculateTotals();
            }
        }

        private static void RebuildHolder(HolderBatchState state)
        {
            long t0 = ChlorineProfiler.BeginSample();
            ChlorineProfiler.RecordBatchRebuild();

            ClearStateBatches(state, destroyBatchRoot: false);

            ChlorineSettings settings = Main.Settings;
            bool enabledForHolder = settings != null &&
                (state.IsBuildGrid ? settings.EnableBuildMeshBatching : settings.EnableWorldMeshBatching);

            if (!enabledForHolder || state.Holder.parts.Count == 0)
            {
                ChlorineProfiler.EndBatchRebuild(t0);
                return;
            }

            EnsureBatchRoot(state);
            HashSet<Transform> burnExclusions = CollectDynamicExclusions(state.Holder, state.Root);
            SeenMeshInstances.Clear();

            Matrix4x4 rootWorldToLocal = state.Root.worldToLocalMatrix;
            Dictionary<BatchKey, MeshBucket> buckets = new Dictionary<BatchKey, MeshBucket>(32);
            List<BatchKey> bucketKeys = new List<BatchKey>(32);

            BaseMesh[] baseMeshes = state.Holder.GetModules<BaseMesh>();
            int sourceCount = 0;
            int batchedCount = 0;
            int exDynamic = 0;
            int exBurn = 0;
            int exUnsupported = 0;
            int dedupCount = 0;

            for (int i = 0; i < baseMeshes.Length; i++)
            {
                BaseMesh bm = baseMeshes[i];
                if (bm == null || !bm.gameObject.activeInHierarchy)
                {
                    continue;
                }

                MeshFilter mf = bm.GetComponent<MeshFilter>();
                MeshRenderer mr = bm.GetComponent<MeshRenderer>();
                if (mf == null || mr == null || !mr.enabled)
                {
                    continue;
                }

                sourceCount++;

                if (IsExcluded(bm.transform, state.Root, DynamicExclusions))
                {
                    exDynamic++;
                    continue;
                }

                if (IsExcluded(bm.transform, state.Root, burnExclusions))
                {
                    exBurn++;
                    continue;
                }

                UnityMesh srcMesh = mf.sharedMesh;
                Material[] sharedMats = mr.sharedMaterials;
                if (srcMesh == null || srcMesh.vertexCount == 0 || sharedMats == null || sharedMats.Length == 0)
                {
                    exUnsupported++;
                    continue;
                }

                int subCount = srcMesh.subMeshCount;
                if (subCount <= 0)
                {
                    exUnsupported++;
                    continue;
                }

                bool supportedTopologies = true;
                for (int s = 0; s < subCount; s++)
                {
                    MeshTopology topo = srcMesh.GetTopology(s);
                    if (topo != MeshTopology.Triangles && topo != MeshTopology.Quads)
                    {
                        supportedTopologies = false;
                        break;
                    }

                    Material m = sharedMats[Mathf.Min(s, sharedMats.Length - 1)];
                    if (m == null)
                    {
                        supportedTopologies = false;
                        break;
                    }
                }

                if (!supportedTopologies)
                {
                    exUnsupported++;
                    continue;
                }

                srcMesh.GetVertices(ScratchVerts);
                int vertCount = ScratchVerts.Count;
                if (vertCount == 0)
                {
                    exUnsupported++;
                    continue;
                }

                srcMesh.GetColors(ScratchColors);
                for (int ch = 0; ch < 6; ch++)
                {
                    srcMesh.GetUVs(ch, ScratchUvs[ch]);
                }

                Matrix4x4 rel = rootWorldToLocal * mr.transform.localToWorldMatrix;
                bool flipWinding = rel.determinant < 0f;
                int geomHash = ComputeMeshGeometryFingerprint(srcMesh, ScratchVerts);
                bool appendedAnySubmesh = false;

                int q00 = Mathf.RoundToInt(rel.m00 * 500f);
                int q01 = Mathf.RoundToInt(rel.m01 * 500f);
                int q10 = Mathf.RoundToInt(rel.m10 * 500f);
                int q11 = Mathf.RoundToInt(rel.m11 * 500f);
                int qpx = Mathf.RoundToInt(rel.m03 * 500f);
                int qpy = Mathf.RoundToInt(rel.m13 * 500f);
                int qpz = Mathf.RoundToInt(rel.m23 * 500f);

                for (int s = 0; s < subCount; s++)
                {
                    Material mat = sharedMats[Mathf.Min(s, sharedMats.Length - 1)];
                    ScratchMpb.Clear();
                    if (mr.HasPropertyBlock())
                    {
                        mr.GetPropertyBlock(ScratchMpb, s);
                    }

                    BatchKey key = new BatchKey
                    {
                        Material = mat,
                        ColorTex = ScratchMpb.GetTexture(ColorTextureId),
                        ShapeTex = ScratchMpb.GetTexture(ShapeTextureId),
                        ShadowTex = ScratchMpb.GetTexture(ShadowTextureId),
                        BaseDepthBits = FloatToBits(ScratchMpb.GetFloat(BaseDepthId)),
                        DepthMulBits = FloatToBits(ScratchMpb.GetFloat(DepthMultiplierId)),
                        BurnOffsetTex = ScratchMpb.GetTexture(BurnOffsetId),
                        BurnOpacityBits = FloatToBits(ScratchMpb.GetFloat(BurnOpacityId)),
                        SortingLayerID = mr.sortingLayerID,
                        SortingOrder = mr.sortingOrder,
                        Layer = mr.gameObject.layer
                    };

                    MeshInstanceKey instKey = new MeshInstanceKey
                    {
                        Batch = key,
                        GeomHash = geomHash,
                        VertCount = vertCount,
                        SubmeshIndex = s,
                        M00 = q00,
                        M01 = q01,
                        M10 = q10,
                        M11 = q11,
                        Px = qpx,
                        Py = qpy,
                        Pz = qpz
                    };

                    if (!SeenMeshInstances.Add(instKey))
                    {
                        continue;
                    }

                    appendedAnySubmesh = true;

                    if (!buckets.TryGetValue(key, out MeshBucket bucket))
                    {
                        bucket = new MeshBucket();
                        buckets.Add(key, bucket);
                        bucketKeys.Add(key);
                    }

                    AppendSubmesh(bucket, srcMesh, s, rel, flipWinding, vertCount);
                }

                if (!appendedAnySubmesh)
                {
                    dedupCount++;
                }

                mr.enabled = false;
                state.HiddenRenderers.Add(mr);
                state.HiddenRendererSet.Add(mr);
                batchedCount++;
            }

            state.SourceRendererCount = sourceCount;
            state.BatchedRendererCount = batchedCount;
            state.ExcludedDynamic = exDynamic;
            state.ExcludedBurn = exBurn;
            state.ExcludedUnsupported = exUnsupported;
            state.DeduplicatedCount = dedupCount;

            int createdMeshes = 0;
            for (int k = 0; k < bucketKeys.Count; k++)
            {
                BatchKey key = bucketKeys[k];
                MeshBucket bucket = buckets[key];
                if (bucket.Indices.Count == 0 || bucket.Vertices.Count == 0)
                {
                    continue;
                }

                UnityMesh combined = new UnityMesh
                {
                    name = "Chlorine_Batch"
                };
                if (bucket.Vertices.Count > 65535)
                {
                    combined.indexFormat = IndexFormat.UInt32;
                }

                combined.SetVertices(bucket.Vertices);
                if (bucket.HasColors)
                {
                    combined.SetColors(bucket.Colors);
                }

                for (int ch = 0; ch < 6; ch++)
                {
                    if (bucket.HasUv[ch])
                    {
                        combined.SetUVs(ch, bucket.Uvs[ch]);
                    }
                }

                combined.SetIndices(bucket.Indices, MeshTopology.Triangles, 0, true);
                combined.UploadMeshData(true);

                state.CreatedMeshes.Add(combined);

                GameObject go = new GameObject("Batch_" + k);
                go.layer = key.Layer;
                go.transform.SetParent(state.BatchRoot.transform, false);

                MeshFilter outMf = go.AddComponent<MeshFilter>();
                outMf.sharedMesh = combined;

                MeshRenderer outMr = go.AddComponent<MeshRenderer>();
                outMr.sharedMaterial = key.Material;
                outMr.sortingLayerID = key.SortingLayerID;
                outMr.sortingOrder = key.SortingOrder;

                ScratchMpb.Clear();
                if (key.ColorTex != null) ScratchMpb.SetTexture(ColorTextureId, key.ColorTex);
                if (key.ShapeTex != null) ScratchMpb.SetTexture(ShapeTextureId, key.ShapeTex);
                if (key.ShadowTex != null) ScratchMpb.SetTexture(ShadowTextureId, key.ShadowTex);
                ScratchMpb.SetFloat(BaseDepthId, BitsToFloat(key.BaseDepthBits));
                ScratchMpb.SetFloat(DepthMultiplierId, BitsToFloat(key.DepthMulBits));
                if (key.BurnOffsetTex != null) ScratchMpb.SetTexture(BurnOffsetId, key.BurnOffsetTex);
                float burnOpacity = BitsToFloat(key.BurnOpacityBits);
                if (burnOpacity != 0f) ScratchMpb.SetFloat(BurnOpacityId, burnOpacity);

                outMr.SetPropertyBlock(ScratchMpb);
                createdMeshes++;
            }

            state.CombinedMeshCount = createdMeshes;
            ChlorineProfiler.EndBatchRebuild(t0);
        }

        private static void AppendSubmesh(
            MeshBucket bucket,
            UnityMesh srcMesh,
            int submeshIndex,
            Matrix4x4 rel,
            bool flipWinding,
            int vertCount)
        {
            int baseVertex = bucket.Vertices.Count;

            for (int v = 0; v < vertCount; v++)
            {
                bucket.Vertices.Add(rel.MultiplyPoint3x4(ScratchVerts[v]));
            }

            bool srcHasColors = ScratchColors.Count == vertCount;
            if (srcHasColors)
            {
                if (!bucket.HasColors && baseVertex > 0)
                {
                    for (int p = 0; p < baseVertex; p++)
                    {
                        bucket.Colors.Add(Color.white);
                    }
                }
                bucket.HasColors = true;
                for (int v = 0; v < vertCount; v++)
                {
                    bucket.Colors.Add(ScratchColors[v]);
                }
            }
            else if (bucket.HasColors)
            {
                for (int v = 0; v < vertCount; v++)
                {
                    bucket.Colors.Add(Color.white);
                }
            }

            for (int ch = 0; ch < 6; ch++)
            {
                List<Vector3> srcUv = ScratchUvs[ch];
                bool srcHasUv = srcUv.Count == vertCount;
                if (srcHasUv)
                {
                    if (!bucket.HasUv[ch] && baseVertex > 0)
                    {
                        for (int p = 0; p < baseVertex; p++)
                        {
                            bucket.Uvs[ch].Add(Vector3.zero);
                        }
                    }
                    bucket.HasUv[ch] = true;
                    for (int v = 0; v < vertCount; v++)
                    {
                        bucket.Uvs[ch].Add(srcUv[v]);
                    }
                }
                else if (bucket.HasUv[ch])
                {
                    for (int v = 0; v < vertCount; v++)
                    {
                        bucket.Uvs[ch].Add(Vector3.zero);
                    }
                }
            }

            ScratchIndices.Clear();
            srcMesh.GetIndices(ScratchIndices, submeshIndex);
            MeshTopology topo = srcMesh.GetTopology(submeshIndex);

            if (topo == MeshTopology.Triangles)
            {
                int count = ScratchIndices.Count;
                for (int i = 0; i + 2 < count; i += 3)
                {
                    int i0 = baseVertex + ScratchIndices[i];
                    int i1 = baseVertex + ScratchIndices[i + 1];
                    int i2 = baseVertex + ScratchIndices[i + 2];
                    bucket.Indices.Add(i0);
                    if (flipWinding)
                    {
                        bucket.Indices.Add(i2);
                        bucket.Indices.Add(i1);
                    }
                    else
                    {
                        bucket.Indices.Add(i1);
                        bucket.Indices.Add(i2);
                    }
                }
            }
            else if (topo == MeshTopology.Quads)
            {
                int count = ScratchIndices.Count;
                for (int i = 0; i + 3 < count; i += 4)
                {
                    int q0 = baseVertex + ScratchIndices[i];
                    int q1 = baseVertex + ScratchIndices[i + 1];
                    int q2 = baseVertex + ScratchIndices[i + 2];
                    int q3 = baseVertex + ScratchIndices[i + 3];

                    if (flipWinding)
                    {
                        bucket.Indices.Add(q0);
                        bucket.Indices.Add(q2);
                        bucket.Indices.Add(q1);

                        bucket.Indices.Add(q0);
                        bucket.Indices.Add(q3);
                        bucket.Indices.Add(q2);
                    }
                    else
                    {
                        bucket.Indices.Add(q0);
                        bucket.Indices.Add(q1);
                        bucket.Indices.Add(q2);

                        bucket.Indices.Add(q0);
                        bucket.Indices.Add(q2);
                        bucket.Indices.Add(q3);
                    }
                }
            }
        }

        private static HashSet<Transform> CollectDynamicExclusions(PartHolder holder, Transform root)
        {
            DynamicExclusions.Clear();
            BurnExclusions.Clear();

            // Always exclude continuous visual effects & nozzle gimbals.
            AddModuleTransforms(holder.GetModules<FlameModule>());
            AddModuleTransforms(holder.GetModules<RepeatMoveModule>());
            AddModuleTransforms(holder.GetModules<FlapModule>());
            AddModuleTransforms(holder.GetModules<GravityRingModule>());
            AddModuleTransforms(holder.GetModules<BalloonModule>());
            AddModuleTransforms(holder.GetModules<WorldSmoke>());

            EngineModule[] engines = holder.GetModules<EngineModule>();
            for (int i = 0; i < engines.Length; i++)
            {
                EngineModule eng = engines[i];
                if (eng != null && eng.hasGimbal && eng.gimbal != null)
                {
                    AddMoveTargetTransforms(eng.gimbal, root);
                }
            }

            RcsModule[] rcsModules = holder.GetModules<RcsModule>();
            for (int i = 0; i < rcsModules.Length; i++)
            {
                RcsModule rcs = rcsModules[i];
                if (rcs != null && rcs.thrusters != null)
                {
                    for (int t = 0; t < rcs.thrusters.Count; t++)
                    {
                        if (rcs.thrusters[t] != null && rcs.thrusters[t].effect != null)
                        {
                            AddMoveTargetTransforms(rcs.thrusters[t].effect, root);
                        }
                    }
                }
            }

            // Exclude only currently active/moving MoveModules, deployed Parachutes, and spinning Wheels.
            MoveModule[] moves = holder.GetModules<MoveModule>();
            for (int i = 0; i < moves.Length; i++)
            {
                MoveModule mm = moves[i];
                if (mm == null)
                {
                    continue;
                }

                bool moving = mm.enabled ||
                    (mm.time != null && mm.targetTime != null && Mathf.Abs(mm.time.Value - mm.targetTime.Value) > 0.0001f);
                if (moving)
                {
                    AddMoveTargetTransforms(mm, root);
                }
            }

            ParachuteModule[] chutes = holder.GetModules<ParachuteModule>();
            for (int i = 0; i < chutes.Length; i++)
            {
                ParachuteModule pm = chutes[i];
                if (pm != null && ((pm.targetState != null && pm.targetState.Value > 0f) || (pm.state != null && pm.state.Value > 0f)))
                {
                    DynamicExclusions.Add(pm.transform);
                }
            }

            WheelModule[] wheels = holder.GetModules<WheelModule>();
            for (int i = 0; i < wheels.Length; i++)
            {
                WheelModule wm = wheels[i];
                if (wm != null && ((wm.on != null && wm.on.Value) || Mathf.Abs(wm.angularVelocity) > 0.01f))
                {
                    DynamicExclusions.Add(wm.transform);
                }
            }

            List<Part> parts = holder.parts;
            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (part != null &&
                    part.burnMark != null &&
                    part.burnMark.burn != null &&
                    BurnOffsetTexRef(part.burnMark) != null)
                {
                    BurnExclusions.Add(part.transform);
                }
            }

            return BurnExclusions;
        }

        private static void AddMoveTargetTransforms(MoveModule mm, Transform root)
        {
            if (mm == null || mm.animationElements == null)
            {
                return;
            }

            for (int j = 0; j < mm.animationElements.Length; j++)
            {
                MoveData md = mm.animationElements[j];
                if (md != null && md.transform != null && md.transform != root &&
                    (md.type == MoveData.Type.RotationZ ||
                     md.type == MoveData.Type.Scale ||
                     md.type == MoveData.Type.Position ||
                     md.type == MoveData.Type.Active ||
                     md.type == MoveData.Type.Inactive ||
                     md.type == MoveData.Type.RotationXY))
                {
                    DynamicExclusions.Add(md.transform);
                }
            }
        }

        private static void AddModuleTransforms<T>(T[] modules) where T : Component
        {
            if (modules == null)
            {
                return;
            }

            for (int i = 0; i < modules.Length; i++)
            {
                if (modules[i] != null)
                {
                    DynamicExclusions.Add(modules[i].transform);
                }
            }
        }

        private static bool IsExcluded(Transform tf, Transform root, HashSet<Transform> set)
        {
            if (set.Count == 0)
            {
                return false;
            }

            for (Transform cur = tf; cur != null && cur != root; cur = cur.parent)
            {
                if (set.Contains(cur))
                {
                    return true;
                }
            }

            return false;
        }

        private static void EnsureBatchRoot(HolderBatchState state)
        {
            if (state.BatchRoot != null)
            {
                return;
            }

            GameObject go = new GameObject("Chlorine_Batches");
            go.transform.SetParent(state.Root, false);
            state.BatchRoot = go;
        }

        private static void ClearStateBatches(HolderBatchState state, bool destroyBatchRoot)
        {
            for (int i = 0; i < state.HiddenRenderers.Count; i++)
            {
                MeshRenderer mr = state.HiddenRenderers[i];
                if (mr != null)
                {
                    mr.enabled = true;
                }
            }
            state.HiddenRenderers.Clear();
            state.HiddenRendererSet.Clear();

            for (int i = 0; i < state.CreatedMeshes.Count; i++)
            {
                UnityMesh mesh = state.CreatedMeshes[i];
                if (mesh != null)
                {
                    UnityObject.Destroy(mesh);
                }
            }
            state.CreatedMeshes.Clear();

            if (state.BatchRoot != null)
            {
                if (destroyBatchRoot)
                {
                    UnityObject.Destroy(state.BatchRoot);
                    state.BatchRoot = null;
                }
                else
                {
                    Transform rootTf = state.BatchRoot.transform;
                    for (int c = rootTf.childCount - 1; c >= 0; c--)
                    {
                        UnityObject.Destroy(rootTf.GetChild(c).gameObject);
                    }
                }
            }

            state.SourceRendererCount = 0;
            state.BatchedRendererCount = 0;
            state.CombinedMeshCount = 0;
            state.ExcludedDynamic = 0;
            state.ExcludedBurn = 0;
            state.ExcludedUnsupported = 0;
            state.DeduplicatedCount = 0;
        }

        private static void RecalculateTotals()
        {
            int src = 0;
            int batched = 0;
            int combined = 0;
            int exDyn = 0;
            int exBurn = 0;
            int exUnsup = 0;
            int dedup = 0;

            for (int i = 0; i < TrackedHolders.Count; i++)
            {
                HolderBatchState st = TrackedHolders[i];
                src += st.SourceRendererCount;
                batched += st.BatchedRendererCount;
                combined += st.CombinedMeshCount;
                exDyn += st.ExcludedDynamic;
                exBurn += st.ExcludedBurn;
                exUnsup += st.ExcludedUnsupported;
                dedup += st.DeduplicatedCount;
            }

            TotalSourceRenderers = src;
            TotalBatchedRenderers = batched;
            TotalCombinedMeshes = combined;
            TotalExcludedDynamic = exDyn;
            TotalExcludedBurn = exBurn;
            TotalExcludedUnsupported = exUnsup;
            TotalDeduplicatedRenderers = dedup;
        }

        private static int ComputeMeshGeometryFingerprint(UnityMesh mesh, List<Vector3> verts)
        {
            Bounds b = mesh.bounds;
            int n = verts.Count;
            Vector3 v0 = verts[0];
            Vector3 vMid = verts[n >> 1];
            Vector3 vLast = verts[n - 1];
            unchecked
            {
                int h = n;
                h = (h * 397) ^ mesh.subMeshCount;
                h = (h * 397) ^ Mathf.RoundToInt(b.min.x * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(b.min.y * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(b.max.x * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(b.max.y * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(v0.x * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(v0.y * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(vMid.x * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(vMid.y * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(vLast.x * 200f);
                h = (h * 397) ^ Mathf.RoundToInt(vLast.y * 200f);
                return h;
            }
        }

        private static int FloatToBits(float f)
        {
            FloatIntUnion u = default;
            u.F = f;
            return u.I;
        }

        private static float BitsToFloat(int bits)
        {
            FloatIntUnion u = default;
            u.I = bits;
            return u.F;
        }
    }

    /// <summary>
    /// Harmony hooks that keep MeshBatcher synchronized with part spawns, edits, destruction, burn marks, and deploying parts.
    /// </summary>
    [HarmonyPatch]
    internal static class MeshBatchPatches
    {
        [HarmonyPatch(typeof(Rocket), nameof(Rocket.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void Rocket_SetParts_Postfix(Rocket __instance)
        {
            if (__instance != null && __instance.partHolder != null)
            {
                MeshBatcher.RegisterHolder(__instance.partHolder, __instance.partHolder.transform, isBuildGrid: false);
            }
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.AddParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_AddParts_Postfix(PartHolder __instance)
        {
            MeshBatcher.MarkDirtyIfTracked(__instance);
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.AddPartAtIndex), new[] { typeof(int), typeof(Part) })]
        [HarmonyPostfix]
        private static void PartHolder_AddPartAtIndex_Postfix(PartHolder __instance)
        {
            MeshBatcher.MarkDirtyIfTracked(__instance);
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_SetParts_Postfix(PartHolder __instance)
        {
            MeshBatcher.MarkDirtyIfTracked(__instance);
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.RemoveParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_RemoveParts_Postfix(PartHolder __instance, Part[] parts)
        {
            MeshBatcher.RestorePartsImmediately(__instance, parts);
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.RemovePartAtIndex), new[] { typeof(int) })]
        [HarmonyPrefix]
        private static void PartHolder_RemovePartAtIndex_Prefix(PartHolder __instance, int index)
        {
            if (__instance != null && __instance.parts != null && index >= 0 && index < __instance.parts.Count)
            {
                MeshBatcher.RestorePartsImmediately(__instance, new[] { __instance.parts[index] });
            }
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.ClearParts))]
        [HarmonyPrefix]
        private static void PartHolder_ClearParts_Prefix(PartHolder __instance)
        {
            if (__instance != null && __instance.parts != null && __instance.parts.Count > 0)
            {
                MeshBatcher.RestorePartsImmediately(__instance, __instance.parts.ToArray());
            }
        }

        [HarmonyPatch(typeof(Part), nameof(Part.DestroyPart), new[] { typeof(bool), typeof(bool), typeof(DestructionReason) })]
        [HarmonyPostfix]
        private static void Part_DestroyPart_Postfix(Part __instance)
        {
            MeshBatcher.MarkDirtyByComponent(__instance);
        }

        [HarmonyPatch(typeof(Part), nameof(Part.SetSortingLayer), new[] { typeof(string) })]
        [HarmonyPostfix]
        private static void Part_SetSortingLayer_Postfix(Part __instance)
        {
            MeshBatcher.MarkDirtyByComponent(__instance);
        }

        [HarmonyPatch(typeof(BaseMesh), "ApplyMeshData")]
        [HarmonyPostfix]
        private static void BaseMesh_ApplyMeshData_Postfix(BaseMesh __instance)
        {
            MeshBatcher.MarkDirtyIfRendererBatched(__instance);
        }

        [HarmonyPatch(typeof(BurnMark), nameof(BurnMark.ApplyEverything))]
        [HarmonyPostfix]
        private static void BurnMark_ApplyEverything_Postfix(BurnMark __instance)
        {
            MeshBatcher.MarkDirtyIfBurnTargetBatched(__instance);
        }

        [HarmonyPatch(typeof(BurnMark), "SetPropertyBlock", new[] { typeof(Action<MaterialPropertyBlock>) })]
        [HarmonyPostfix]
        private static void BurnMark_SetPropertyBlock_Postfix(BurnMark __instance)
        {
            MeshBatcher.MarkDirtyIfBurnTargetBatched(__instance);
        }

        [HarmonyPatch(typeof(InteriorManager), nameof(InteriorManager.ToggleInteriorView))]
        [HarmonyPostfix]
        private static void InteriorManager_ToggleInteriorView_Postfix()
        {
            MeshBatcher.MarkAllDirty();
        }

        [HarmonyPatch(typeof(MoveModule), nameof(MoveModule.SetTargetTime), new[] { typeof(float) })]
        [HarmonyPostfix]
        private static void MoveModule_SetTargetTime_Postfix(MoveModule __instance)
        {
            MeshBatcher.UnbatchMoveModuleTargetsImmediately(__instance);
        }

        [HarmonyPatch(typeof(MoveModule), nameof(MoveModule.SetTime), new[] { typeof(float) })]
        [HarmonyPostfix]
        private static void MoveModule_SetTime_Postfix(MoveModule __instance)
        {
            MeshBatcher.UnbatchMoveModuleTargetsImmediately(__instance);
        }

        [HarmonyPatch(typeof(MoveModule), nameof(MoveModule.Toggle))]
        [HarmonyPostfix]
        private static void MoveModule_Toggle_Postfix(MoveModule __instance)
        {
            MeshBatcher.UnbatchMoveModuleTargetsImmediately(__instance);
        }

        [HarmonyPatch(typeof(MoveModule), nameof(MoveModule.Activate))]
        [HarmonyPostfix]
        private static void MoveModule_Activate_Postfix(MoveModule __instance)
        {
            MeshBatcher.UnbatchMoveModuleTargetsImmediately(__instance);
        }

        [HarmonyPatch(typeof(ParachuteModule), "UpdateEnabled")]
        [HarmonyPostfix]
        private static void ParachuteModule_UpdateEnabled_Postfix(ParachuteModule __instance)
        {
            if (__instance != null &&
                ((__instance.targetState != null && __instance.targetState.Value > 0f) ||
                 (__instance.state != null && __instance.state.Value > 0f)))
            {
                MeshBatcher.UnbatchComponentSubtreeImmediately(__instance);
            }
        }

        [HarmonyPatch(typeof(WheelModule), nameof(WheelModule.ToggleEnabled))]
        [HarmonyPostfix]
        private static void WheelModule_ToggleEnabled_Postfix(WheelModule __instance)
        {
            if (__instance != null && __instance.on != null && __instance.on.Value)
            {
                MeshBatcher.UnbatchComponentSubtreeImmediately(__instance);
            }
        }
    }
}
