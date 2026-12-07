using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using InterplanetaryModule;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.World;
using SFS.World.Drag;
using UnityEngine;

namespace Chlorine
{
    /// <summary>
    /// Eliminates per-frame aerodynamic surface allocations, duplicates on clipped parts,
    /// LINQ overhead, O(N^2) GetExposedSurfaces sweeps when airflow angle barely changes,
    /// and redundant reentry mesh rebuilds.
    /// </summary>
    [HarmonyPatch]
    public static class AeroPatches
    {
        [StructLayout(LayoutKind.Explicit)]
        private struct FloatUIntUnion
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public uint U;
        }

        private struct StaticDragSegment
        {
            public float Ax;
            public float Ay;
            public float Bx;
            public float By;
            public HeatModuleBase Heat;
        }

        private struct SegmentKey : IEquatable<SegmentKey>
        {
            public int Ax;
            public int Ay;
            public int Bx;
            public int By;

            public bool Equals(SegmentKey other) => Ax == other.Ax && Ay == other.Ay && Bx == other.Bx && By == other.By;
            public override bool Equals(object obj) => obj is SegmentKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Ax;
                    h = (h * 397) ^ Ay;
                    h = (h * 397) ^ Bx;
                    h = (h * 397) ^ By;
                    return h;
                }
            }
        }

        private sealed class AeroAngleSlot
        {
            public bool Valid;
            public float RelAngleRad;
            public Vector2 OriginInAirflow;
            public float CachedFixedTime;
            public readonly List<Surface> Surfaces = new List<Surface>(64);
        }

        private sealed class RocketAeroCache
        {
            public Transform Root;
            public StaticDragSegment[] StaticSegments;
            public SurfaceData[] DynamicSurfaces;
            public MoveModule[] DynamicMoves;
            public ParachuteModule[] DynamicParachutes;
            public readonly AeroAngleSlot[] Slots = { new AeroAngleSlot(), new AeroAngleSlot() };
            public int NextSlotWrite;
            public bool Dirty = true;
        }

        private sealed class MeshThrottleState
        {
            public float LastAngle;
            public int LastSurfaceCount;
            public bool SkipNext;
            public bool Initialized;
        }

        private static readonly ConditionalWeakTable<PartHolder, RocketAeroCache> AeroCacheTable =
            new ConditionalWeakTable<PartHolder, RocketAeroCache>();

        private static readonly ConditionalWeakTable<AeroMesh, MeshThrottleState> ReentryThrottleTable =
            new ConditionalWeakTable<AeroMesh, MeshThrottleState>();

        private static readonly Dictionary<int, Surface[]> SortOutputPool = new Dictionary<int, Surface[]>(32);
        private static readonly int[] RadixCounts = new int[256];
        private static uint[] _radixKeys = new uint[256];
        private static uint[] _radixTempKeys = new uint[256];
        private static Surface[] _radixTempSurfaces = new Surface[256];

        private static readonly List<Surface> SlopeFilterBuffer = new List<Surface>(256);
        private static readonly List<Surface> DragOutputBuffer = new List<Surface>(512);
        private static readonly List<Surface> SentinelDragList = new List<Surface>(0);
        private static readonly List<Surface>[] ExposedOutBuffers =
        {
            new List<Surface>(128),
            new List<Surface>(128)
        };
        private static int _exposedBufToggle;
        private static Vector2[] _pointScratch = new Vector2[64];
        private static readonly HashSet<Transform> DynamicAeroExclusions = new HashSet<Transform>();
        private static readonly HashSet<Transform> DynamicDragAncestors = new HashSet<Transform>();

        private static PartHolder _pendingCaptureHolder;
        private static float _pendingCaptureRelAngle;
        private static Vector2 _pendingCaptureOrigin;
        private static List<Surface> _pendingCachedExposedList;
        private static bool _pendingCacheHit;

        public static void InvalidateAeroCache(PartHolder holder)
        {
            if (holder != null && AeroCacheTable.TryGetValue(holder, out RocketAeroCache cache))
            {
                cache.Dirty = true;
                cache.Slots[0].Valid = false;
                cache.Slots[1].Valid = false;
            }
        }

        public static void InvalidateAeroByComponent(Component comp)
        {
            if (comp == null)
            {
                return;
            }

            PartHolder holder = comp.GetComponentInParent<PartHolder>();
            if (holder != null)
            {
                InvalidateAeroCache(holder);
            }
        }

        [HarmonyPatch(typeof(AeroModule), "FixedUpdate")]
        [HarmonyPrefix]
        private static void AeroModule_FixedUpdate_Prefix(out long __state)
        {
            _pendingCacheHit = false;
            _pendingCaptureHolder = null;
            _pendingCachedExposedList = null;
            __state = ChlorineProfiler.BeginSample();
        }

        [HarmonyPatch(typeof(AeroModule), "FixedUpdate")]
        [HarmonyPostfix]
        private static void AeroModule_FixedUpdate_Postfix(long __state)
        {
            _pendingCacheHit = false;
            _pendingCaptureHolder = null;
            _pendingCachedExposedList = null;
            ChlorineProfiler.EndAero(__state);
        }

        [HarmonyPatch(typeof(AeroModule), nameof(AeroModule.Sort), new[] { typeof(List<Surface>) })]
        [HarmonyPrefix]
        private static bool AeroModule_Sort_Prefix(List<Surface> list, ref Surface[] __result)
        {
            if (Main.Settings == null || !Main.Settings.EnableAeroOptimization)
            {
                return true;
            }

            int count = list.Count;
            Surface[] output = GetOrCreateOutputArray(count);
            if (count == 0)
            {
                __result = output;
                return false;
            }

            EnsureSortCapacity(count);

            for (int i = 0; i < count; i++)
            {
                Surface s = list[i];
                output[i] = s;
                FloatUIntUnion conv = default;
                conv.F = s.line.end.x;
                uint bits = conv.U;
                _radixKeys[i] = (bits & 0x80000000u) != 0 ? ~bits : (bits ^ 0x80000000u);
            }

            // 4-pass 8-bit LSB radix sort matching vanilla IEEE-754 float order with zero allocations.
            for (int pass = 0; pass < 4; pass++)
            {
                int shift = pass * 8;
                Array.Clear(RadixCounts, 0, 256);

                for (int i = 0; i < count; i++)
                {
                    RadixCounts[(_radixKeys[i] >> shift) & 0xFF]++;
                }

                int running = 0;
                for (int b = 0; b < 256; b++)
                {
                    int c = RadixCounts[b];
                    RadixCounts[b] = running;
                    running += c;
                }

                for (int i = 0; i < count; i++)
                {
                    uint key = _radixKeys[i];
                    int bucket = (int)((key >> shift) & 0xFF);
                    int dest = RadixCounts[bucket]++;
                    _radixTempKeys[dest] = key;
                    _radixTempSurfaces[dest] = output[i];
                }

                Array.Copy(_radixTempKeys, _radixKeys, count);
                Array.Copy(_radixTempSurfaces, output, count);
            }

            __result = output;
            return false;
        }

        [HarmonyPatch(typeof(AeroModule), "RemoveHighSlopeSurfaces", new[] { typeof(List<Surface>), typeof(float) })]
        [HarmonyPrefix]
        private static bool AeroModule_RemoveHighSlopeSurfaces_Prefix(
            List<Surface> surfaces,
            float maxSlope,
            ref List<Surface> __result)
        {
            if (Main.Settings == null || !Main.Settings.EnableAeroOptimization)
            {
                return true;
            }

            SlopeFilterBuffer.Clear();
            int count = surfaces.Count;
            if (SlopeFilterBuffer.Capacity < count)
            {
                SlopeFilterBuffer.Capacity = count;
            }

            for (int i = 0; i < count; i++)
            {
                Surface s = surfaces[i];
                float sx = s.line.SizeX;
                if (sx > 0.1f && Mathf.Abs(s.line.SizeY / sx) < maxSlope)
                {
                    SlopeFilterBuffer.Add(s);
                }
            }

            __result = SlopeFilterBuffer;
            return false;
        }

        [HarmonyPatch(typeof(Aero_Rocket), nameof(Aero_Rocket.GetDragSurfaces), new[] { typeof(PartHolder), typeof(Matrix2x2) })]
        [HarmonyPrefix]
        private static bool Aero_Rocket_GetDragSurfaces_Prefix(
            PartHolder partsHolder,
            Matrix2x2 rotate,
            ref List<Surface> __result)
        {
            if (Main.Settings == null || !Main.Settings.EnableAeroOptimization || partsHolder == null)
            {
                _pendingCacheHit = false;
                _pendingCaptureHolder = null;
                return true;
            }

            RocketAeroCache cache = AeroCacheTable.GetOrCreateValue(partsHolder);
            if (cache.Dirty || cache.Root != partsHolder.transform)
            {
                BuildRocketAeroCache(partsHolder, cache);
            }

            Matrix4x4 rMat = cache.Root.localToWorldMatrix;

            // Transform rocket basis vectors (X, Y, origin) into airflow-aligned local space once per tick.
            Vector2 rx = new Vector2(rMat.m00, rMat.m10) * rotate;
            Vector2 ry = new Vector2(rMat.m01, rMat.m11) * rotate;
            Vector2 rt = new Vector2(rMat.m03, rMat.m13) * rotate;
            float relAngle = Mathf.Atan2(rx.y, rx.x);
            float now = Time.fixedTime;

            if (!HasActiveDynamicAero(cache))
            {
                for (int s = 0; s < cache.Slots.Length; s++)
                {
                    AeroAngleSlot slot = cache.Slots[s];
                    if (slot.Valid &&
                        (now - slot.CachedFixedTime) < 0.085f &&
                        Mathf.Abs(Mathf.DeltaAngle(relAngle * Mathf.Rad2Deg, slot.RelAngleRad * Mathf.Rad2Deg)) < 1.0f)
                    {
                        List<Surface> cachedList = slot.Surfaces;
                        bool anyDeadOwner = false;
                        for (int i = 0; i < cachedList.Count; i++)
                        {
                            if (cachedList[i].owner == null)
                            {
                                anyDeadOwner = true;
                                break;
                            }
                        }

                        if (anyDeadOwner)
                        {
                            slot.Valid = false;
                            cache.Dirty = true;
                            BuildRocketAeroCache(partsHolder, cache);
                            rMat = cache.Root.localToWorldMatrix;
                            rx = new Vector2(rMat.m00, rMat.m10) * rotate;
                            ry = new Vector2(rMat.m01, rMat.m11) * rotate;
                            rt = new Vector2(rMat.m03, rMat.m13) * rotate;
                            relAngle = Mathf.Atan2(rx.y, rx.x);
                            break;
                        }

                        Vector2 delta = rt - slot.OriginInAirflow;
                        List<Surface> outBuf = NextExposedBuffer();
                        if (outBuf.Capacity < cachedList.Count)
                        {
                            outBuf.Capacity = cachedList.Count;
                        }

                        for (int i = 0; i < cachedList.Count; i++)
                        {
                            Surface cs = cachedList[i];
                            outBuf.Add(new Surface(
                                cs.owner,
                                cs.valid,
                                new Line2(cs.line.start + delta, cs.line.end + delta)));
                        }

                        _pendingCacheHit = true;
                        _pendingCachedExposedList = outBuf;
                        _pendingCaptureHolder = null;
                        __result = SentinelDragList;
                        return false;
                    }
                }
            }

            DragOutputBuffer.Clear();

            StaticDragSegment[] segs = cache.StaticSegments;
            for (int i = 0; i < segs.Length; i++)
            {
                StaticDragSegment seg = segs[i];
                if (seg.Heat == null)
                {
                    cache.Dirty = true;
                    continue;
                }

                float ax = rx.x * seg.Ax + ry.x * seg.Ay + rt.x;
                float bx = rx.x * seg.Bx + ry.x * seg.By + rt.x;
                if (ax >= bx)
                {
                    continue;
                }

                float ay = rx.y * seg.Ax + ry.y * seg.Ay + rt.y;
                float by = rx.y * seg.Bx + ry.y * seg.By + rt.y;
                DragOutputBuffer.Add(new Surface(seg.Heat, seg.Heat.valid, new Line2(new Vector2(ax, ay), new Vector2(bx, by))));
            }

            SurfaceData[] dynamics = cache.DynamicSurfaces;
            for (int i = 0; i < dynamics.Length; i++)
            {
                SurfaceData sd = dynamics[i];
                if (sd == null || sd.heatModule == null || !sd.Drag)
                {
                    continue;
                }

                Vector3 lossy = sd.transform.lossyScale;
                bool flip = (lossy.x > 0f) != (lossy.y > 0f);
                HeatModuleBase heat = sd.heatModule;

                List<Surfaces> fast = sd.surfacesFast;
                for (int j = 0; j < fast.Count; j++)
                {
                    Surfaces surf = fast[j];
                    Vector2[] pts = surf.points;
                    int len = pts.Length;
                    if (len < 2 || surf.owner == null)
                    {
                        continue;
                    }

                    if (_pointScratch.Length < len)
                    {
                        _pointScratch = new Vector2[Mathf.NextPowerOfTwo(len)];
                    }

                    Transform ownerTf = surf.owner;
                    for (int p = 0; p < len; p++)
                    {
                        Vector2 worldPt = ownerTf.TransformPoint(pts[p]);
                        _pointScratch[p] = worldPt * rotate;
                    }

                    for (int p = 0; p < len - 1; p++)
                    {
                        AddDynamicLine(_pointScratch[p], _pointScratch[p + 1], flip, heat);
                    }

                    if (surf.loop)
                    {
                        AddDynamicLine(_pointScratch[len - 1], _pointScratch[0], flip, heat);
                    }
                }
            }

            _pendingCacheHit = false;
            _pendingCaptureHolder = !HasActiveDynamicAero(cache) ? partsHolder : null;
            _pendingCaptureRelAngle = relAngle;
            _pendingCaptureOrigin = rt;
            __result = DragOutputBuffer;
            return false;
        }

        [HarmonyPatch(typeof(AeroModule), nameof(AeroModule.GetExposedSurfaces), new[] { typeof(List<Surface>) })]
        [HarmonyPrefix]
        private static bool AeroModule_GetExposedSurfaces_Prefix(List<Surface> surfacesList, ref List<Surface> __result)
        {
            if (_pendingCacheHit && ReferenceEquals(surfacesList, SentinelDragList))
            {
                _pendingCacheHit = false;
                _pendingCaptureHolder = null;
                __result = _pendingCachedExposedList;
                return false;
            }

            _pendingCacheHit = false;
            _pendingCachedExposedList = null;

            if (Main.Settings == null || !Main.Settings.EnableAeroOptimization)
            {
                return true;
            }

            List<Surface> output = NextExposedBuffer();
            if (surfacesList == null || surfacesList.Count == 0)
            {
                __result = output;
                return false;
            }

            Surface[] sorted = AeroModule.Sort(surfacesList);
            output.Add(sorted[0]);

            for (int i = 1; i < sorted.Length; i++)
            {
                Surface surface = sorted[i];
                int startIndex = output.Count - 1;
                Surface last = output[startIndex];
                bool prevHigher = surface.line.end.x > last.line.end.x + 0.001f;
                if (prevHigher)
                {
                    Vector2 newEndStart = surface.line.GetPositionAtX_Unclamped(Mathf.Max(last.line.end.x, surface.line.start.x));
                    output.Add(new Surface(surface.owner, surface.valid, new Line2(newEndStart, surface.line.end)));
                }

                for (int index = startIndex; index >= 0; index--)
                {
                    Surface section = output[index];
                    Surface originalSection = section;

                    if (surface.line.start.x > section.line.end.x - 0.001f)
                    {
                        break;
                    }

                    Vector2 surfAtSecEnd = surface.line.GetPositionAtX_Unclamped(originalSection.line.end.x);
                    float endDiff = surfAtSecEnd.y - originalSection.line.end.y;
                    int endSign = Mathf.Abs(endDiff) > 0.001f ? (int)Mathf.Sign(endDiff) : 0;

                    if (endSign == 1)
                    {
                        if (prevHigher)
                        {
                            Surface nextSec = output[index + 1];
                            section.owner = nextSec.owner;
                            section.line.end = nextSec.line.end;
                            output[index] = section;
                            output.RemoveAt(index + 1);
                        }
                        else
                        {
                            section.owner = surface.owner;
                            section.line.end = surfAtSecEnd;
                            output[index] = section;
                        }
                    }

                    bool startBefore = surface.line.start.x < section.line.start.x + 0.001f;
                    Vector2 pSurfStart = startBefore
                        ? surface.line.GetPositionAtX_Unclamped(originalSection.line.start.x)
                        : surface.line.start;
                    Vector2 pSecStart = startBefore
                        ? originalSection.line.start
                        : originalSection.line.GetPositionAtX_Unclamped(surface.line.start.x);

                    float startDiff = pSurfStart.y - pSecStart.y;
                    int startSign = Mathf.Abs(startDiff) > 0.001f ? (int)Mathf.Sign(startDiff) : 0;

                    if (endSign != startSign && Line2.FindIntersection_Unclamped(surface.line, originalSection.line, out Vector2 intersection))
                    {
                        output.Insert(index + 1, new Surface(section.owner, section.owner.valid, new Line2(intersection, section.line.end)));
                        section.line.end = intersection;
                        output[index] = section;
                    }

                    if (startBefore)
                    {
                        if (startSign >= 0)
                        {
                            Vector2 newStart;
                            if (index > 0 && surface.line.start.x < output[index - 1].line.end.x + 0.001f)
                            {
                                newStart = surface.line.GetPositionAtX_Unclamped(output[index - 1].line.end.x);
                            }
                            else if (surface.line.start.x < section.line.start.x - 0.001f)
                            {
                                newStart = surface.line.start;
                            }
                            else
                            {
                                newStart = surface.line.GetPositionAtX_Unclamped(section.line.start.x);
                            }

                            section.owner = surface.owner;
                            section.line.start = newStart;
                            output[index] = section;
                        }
                        else
                        {
                            bool hasGap = (index == 0 || output[index - 1].line.end.x + 0.001f < section.line.start.x) &&
                                          surface.line.start.x < section.line.start.x - 0.001f;
                            float gapX = Mathf.Max(surface.line.start.x, index > 0 ? output[index - 1].line.end.x : float.NegativeInfinity);
                            if (hasGap && !float.IsNaN(gapX))
                            {
                                output.Insert(index, new Surface(
                                    surface.owner,
                                    surface.owner.valid,
                                    new Line2(
                                        surface.line.GetPositionAtX_Unclamped(gapX),
                                        surface.line.GetPositionAtX_Unclamped(section.line.start.x))));
                                startSign = 1;
                            }
                        }
                    }
                    else if (startSign >= 0)
                    {
                        output.Insert(index + 1, new Surface(section.owner, section.owner.valid, new Line2(surface.line.start, section.line.end)));
                        section.owner = originalSection.owner;
                        section.line.end = originalSection.line.GetPositionAtX_Unclamped(surface.line.start.x);
                        output[index] = section;
                    }

                    prevHigher = startSign == 1;
                }
            }

            __result = output;
            return false;
        }

        [HarmonyPatch(typeof(AeroModule), nameof(AeroModule.GetExposedSurfaces), new[] { typeof(List<Surface>) })]
        [HarmonyPostfix]
        private static void AeroModule_GetExposedSurfaces_Postfix(List<Surface> __result)
        {
            PartHolder holder = _pendingCaptureHolder;
            _pendingCaptureHolder = null;

            if (holder == null || __result == null || ReferenceEquals(__result, _pendingCachedExposedList))
            {
                _pendingCachedExposedList = null;
                return;
            }
            _pendingCachedExposedList = null;

            if (!AeroCacheTable.TryGetValue(holder, out RocketAeroCache cache) || cache.Dirty)
            {
                return;
            }

            int bestIdx = -1;
            for (int i = 0; i < cache.Slots.Length; i++)
            {
                if (cache.Slots[i].Valid &&
                    Mathf.Abs(Mathf.DeltaAngle(_pendingCaptureRelAngle * Mathf.Rad2Deg, cache.Slots[i].RelAngleRad * Mathf.Rad2Deg)) < 3f)
                {
                    bestIdx = i;
                    break;
                }
            }

            if (bestIdx < 0)
            {
                bestIdx = cache.NextSlotWrite;
                cache.NextSlotWrite = (cache.NextSlotWrite + 1) % cache.Slots.Length;
            }

            AeroAngleSlot slot = cache.Slots[bestIdx];
            slot.Valid = true;
            slot.RelAngleRad = _pendingCaptureRelAngle;
            slot.OriginInAirflow = _pendingCaptureOrigin;
            slot.CachedFixedTime = Time.fixedTime;
            slot.Surfaces.Clear();
            if (slot.Surfaces.Capacity < __result.Count)
            {
                slot.Surfaces.Capacity = __result.Count;
            }
            for (int i = 0; i < __result.Count; i++)
            {
                slot.Surfaces.Add(__result[i]);
            }
        }

        [HarmonyPatch(typeof(AeroMesh), nameof(AeroMesh.GenerateMesh), new[] { typeof(AeroMesh.Data), typeof(List<Surface>) })]
        [HarmonyPrefix]
        private static bool AeroMesh_GenerateMesh_Prefix(
            AeroMesh __instance,
            AeroMesh.Data A,
            List<Surface> exposedSurfaces)
        {
            if (Main.Settings == null || !Main.Settings.EnableReentryMeshThrottle || __instance == null)
            {
                return true;
            }

            MeshThrottleState state = ReentryThrottleTable.GetOrCreateValue(__instance);
            int count = exposedSurfaces != null ? exposedSurfaces.Count : 0;

            if (!state.Initialized)
            {
                state.Initialized = true;
                state.LastAngle = A.velocityAngle_Rad;
                state.LastSurfaceCount = count;
                state.SkipNext = true;
                return true;
            }

            float angleDelta = Mathf.Abs(A.velocityAngle_Rad - state.LastAngle);
            int countDelta = Math.Abs(count - state.LastSurfaceCount);
            if (angleDelta > 0.04f || countDelta > 4)
            {
                state.LastAngle = A.velocityAngle_Rad;
                state.LastSurfaceCount = count;
                state.SkipNext = true;
                return true;
            }

            if (state.SkipNext)
            {
                state.SkipNext = false;
                return false;
            }

            state.LastAngle = A.velocityAngle_Rad;
            state.LastSurfaceCount = count;
            state.SkipNext = true;
            return true;
        }

        [HarmonyPatch(typeof(Rocket), nameof(Rocket.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void InvalidateOnRocketSetParts(Rocket __instance)
        {
            if (__instance != null)
            {
                InvalidateAeroCache(__instance.partHolder);
            }
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.AddParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void InvalidateOnAddParts(PartHolder __instance) => InvalidateAeroCache(__instance);

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.RemoveParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void InvalidateOnRemoveParts(PartHolder __instance) => InvalidateAeroCache(__instance);

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void InvalidateOnSetParts(PartHolder __instance) => InvalidateAeroCache(__instance);

        [HarmonyPatch(typeof(Part), nameof(Part.DestroyPart), new[] { typeof(bool), typeof(bool), typeof(DestructionReason) })]
        [HarmonyPrefix]
        private static void InvalidateOnDestroyPart(Part __instance) => InvalidateAeroByComponent(__instance);

        private static bool HasActiveDynamicAero(RocketAeroCache cache)
        {
            if (cache.DynamicMoves != null)
            {
                for (int i = 0; i < cache.DynamicMoves.Length; i++)
                {
                    MoveModule mm = cache.DynamicMoves[i];
                    if (mm != null && (mm.enabled || (mm.time != null && mm.targetTime != null && Mathf.Abs(mm.time.Value - mm.targetTime.Value) > 0.0001f)))
                    {
                        return true;
                    }
                }
            }

            if (cache.DynamicParachutes != null)
            {
                for (int i = 0; i < cache.DynamicParachutes.Length; i++)
                {
                    ParachuteModule pm = cache.DynamicParachutes[i];
                    if (pm != null && ((pm.targetState != null && pm.targetState.Value > 0f) || (pm.state != null && pm.state.Value > 0f)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void BuildRocketAeroCache(PartHolder holder, RocketAeroCache cache)
        {
            Transform root = holder.transform;
            cache.Root = root;
            cache.Slots[0].Valid = false;
            cache.Slots[1].Valid = false;

            DynamicAeroExclusions.Clear();
            DynamicDragAncestors.Clear();
            MoveModule[] moves = holder.GetModules<MoveModule>();

            for (int i = 0; i < moves.Length; i++)
            {
                MoveModule mm = moves[i];
                if (mm == null || mm.animationElements == null)
                {
                    continue;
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
                        DynamicAeroExclusions.Add(md.transform);
                    }
                }
            }

            ParachuteModule[] parachutes = holder.GetModules<ParachuteModule>();
            AddTransformExclusions(parachutes);
            AddTransformExclusions(holder.GetModules<FlapModule>());
            AddTransformExclusions(holder.GetModules<WheelModule>());
            AddTransformExclusions(holder.GetModules<BalloonModule>());
            AddTransformExclusions(holder.GetModules<RepeatMoveModule>());

            SurfaceData[] allSd = holder.GetModules<SurfaceData>();
            List<StaticDragSegment> staticSegs = new List<StaticDragSegment>(allSd.Length * 2);
            Dictionary<SegmentKey, int> dedupMap = new Dictionary<SegmentKey, int>(allSd.Length * 2);
            List<SurfaceData> dynamicSds = new List<SurfaceData>();

            for (int i = 0; i < allSd.Length; i++)
            {
                SurfaceData sd = allSd[i];
                if (sd == null || !sd.Drag)
                {
                    continue;
                }

                if (IsTransformExcluded(sd.transform, root))
                {
                    dynamicSds.Add(sd);
                    for (Transform cur = sd.transform; cur != null && cur != root; cur = cur.parent)
                    {
                        DynamicDragAncestors.Add(cur);
                    }
                    continue;
                }

                Vector3 lossy = sd.transform.lossyScale;
                bool flip = (lossy.x > 0f) != (lossy.y > 0f);
                HeatModuleBase heat = sd.heatModule;

                List<Surfaces> fast = sd.surfacesFast;
                for (int j = 0; j < fast.Count; j++)
                {
                    Surfaces surf = fast[j];
                    Vector2[] pts = surf.points;
                    int len = pts.Length;
                    if (len < 2 || surf.owner == null)
                    {
                        continue;
                    }

                    Matrix4x4 toRoot = root.worldToLocalMatrix * surf.owner.localToWorldMatrix;

                    Vector2 prev = toRoot.MultiplyPoint3x4(pts[0]);
                    Vector2 first = prev;
                    for (int p = 1; p < len; p++)
                    {
                        Vector2 cur = toRoot.MultiplyPoint3x4(pts[p]);
                        AddDeduplicatedStaticSegment(staticSegs, dedupMap, prev, cur, flip, heat);
                        prev = cur;
                    }

                    if (surf.loop)
                    {
                        AddDeduplicatedStaticSegment(staticSegs, dedupMap, prev, first, flip, heat);
                    }
                }
            }

            // Track only MoveModules whose animation elements actually control a drag-bearing SurfaceData.
            List<MoveModule> activeMoveTrack = new List<MoveModule>(8);
            for (int i = 0; i < moves.Length; i++)
            {
                MoveModule mm = moves[i];
                if (mm == null || mm.animationElements == null)
                {
                    continue;
                }

                for (int j = 0; j < mm.animationElements.Length; j++)
                {
                    MoveData md = mm.animationElements[j];
                    if (md != null && md.transform != null && DynamicDragAncestors.Contains(md.transform))
                    {
                        activeMoveTrack.Add(mm);
                        break;
                    }
                }
            }

            cache.StaticSegments = staticSegs.ToArray();
            cache.DynamicSurfaces = dynamicSds.ToArray();
            cache.DynamicMoves = activeMoveTrack.ToArray();
            cache.DynamicParachutes = parachutes;
            cache.Dirty = false;
        }

        private static List<Surface> NextExposedBuffer()
        {
            List<Surface> buf = ExposedOutBuffers[_exposedBufToggle];
            _exposedBufToggle ^= 1;
            buf.Clear();
            return buf;
        }

        private static void AddDeduplicatedStaticSegment(
            List<StaticDragSegment> segs,
            Dictionary<SegmentKey, int> dedupMap,
            Vector2 a,
            Vector2 b,
            bool flip,
            HeatModuleBase heat)
        {
            if (flip)
            {
                Vector2 tmp = a;
                a = b;
                b = tmp;
            }

            SegmentKey key = new SegmentKey
            {
                Ax = Mathf.RoundToInt(a.x * 200f),
                Ay = Mathf.RoundToInt(a.y * 200f),
                Bx = Mathf.RoundToInt(b.x * 200f),
                By = Mathf.RoundToInt(b.y * 200f)
            };

            if (key.Ax == key.Bx && key.Ay == key.By)
            {
                return;
            }

            StaticDragSegment seg = new StaticDragSegment
            {
                Ax = a.x,
                Ay = a.y,
                Bx = b.x,
                By = b.y,
                Heat = heat
            };

            if (dedupMap.TryGetValue(key, out int existingIdx))
            {
                HeatModuleBase prevHeat = segs[existingIdx].Heat;
                float newTol = heat != null ? heat.HeatTolerance : 0f;
                float oldTol = prevHeat != null ? prevHeat.HeatTolerance : 0f;
                if (newTol > oldTol)
                {
                    segs[existingIdx] = seg;
                }
                return;
            }

            dedupMap.Add(key, segs.Count);
            segs.Add(seg);
        }

        private static void AddDynamicLine(Vector2 a, Vector2 b, bool flip, HeatModuleBase heat)
        {
            if (flip)
            {
                Vector2 tmp = a;
                a = b;
                b = tmp;
            }

            if (a.x < b.x)
            {
                DragOutputBuffer.Add(new Surface(heat, heat.valid, new Line2(a, b)));
            }
        }

        private static void AddTransformExclusions<T>(T[] modules) where T : Component
        {
            if (modules == null)
            {
                return;
            }

            for (int i = 0; i < modules.Length; i++)
            {
                if (modules[i] != null)
                {
                    DynamicAeroExclusions.Add(modules[i].transform);
                }
            }
        }

        private static bool IsTransformExcluded(Transform tf, Transform root)
        {
            if (DynamicAeroExclusions.Count == 0)
            {
                return false;
            }

            for (Transform cur = tf; cur != null && cur != root; cur = cur.parent)
            {
                if (DynamicAeroExclusions.Contains(cur))
                {
                    return true;
                }
            }

            return false;
        }

        private static Surface[] GetOrCreateOutputArray(int length)
        {
            if (SortOutputPool.TryGetValue(length, out Surface[] cached))
            {
                return cached;
            }

            Surface[] arr = new Surface[length];
            if (SortOutputPool.Count < 64)
            {
                SortOutputPool[length] = arr;
            }
            return arr;
        }

        private static void EnsureSortCapacity(int count)
        {
            if (_radixKeys.Length >= count)
            {
                return;
            }

            int cap = Mathf.NextPowerOfTwo(count);
            _radixKeys = new uint[cap];
            _radixTempKeys = new uint[cap];
            _radixTempSurfaces = new Surface[cap];
        }
    }
}
