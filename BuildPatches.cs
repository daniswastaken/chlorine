using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SFS;
using SFS.Builds;
using SFS.Parts;
using UnityEngine;

namespace Chlorine
{
    /// <summary>
    /// Adds AABB broadphase culling and zero-LINQ intersection checks to Build Mode part placement.
    /// </summary>
    [HarmonyPatch]
    internal static class BuildPatches
    {
        private struct Aabb2D
        {
            public float MinX;
            public float MinY;
            public float MaxX;
            public float MaxY;
        }

        private struct AddedPartEntry
        {
            public Part Part;
            public ConvexPolygon[] Polygons;
            public Aabb2D[] PolyAabbs;
            public Aabb2D PartBounds;
        }

        private static readonly MethodInfo MovePartsMethod =
            AccessTools.Method(typeof(BuildGrid), "MoveParts",
                new[] { typeof(bool), typeof(bool), typeof(bool), typeof(Part[]) });

        private static Aabb2D[] _aabbScratchA = new Aabb2D[16];
        private static Aabb2D[] _aabbScratchB = new Aabb2D[16];

        [HarmonyPatch(typeof(Polygon), nameof(Polygon.Intersect), new[] { typeof(ConvexPolygon[]), typeof(ConvexPolygon[]), typeof(float) })]
        [HarmonyPrefix]
        private static bool Polygon_Intersect_Prefix(
            ConvexPolygon[] A,
            ConvexPolygon[] B,
            float overlapThreshold,
            ref bool __result)
        {
            if (Main.Settings == null || !Main.Settings.EnableBuildGridOptimization)
            {
                return true;
            }

            if (A == null || B == null || A.Length == 0 || B.Length == 0)
            {
                __result = false;
                return false;
            }

            float margin = overlapThreshold > 0f ? overlapThreshold : 0f;

            if (A.Length == 1 && B.Length == 1)
            {
                ConvexPolygon pa = A[0];
                ConvexPolygon pb = B[0];
                if (pa.points.Length == 0 || pb.points.Length == 0)
                {
                    __result = false;
                    return false;
                }

                Aabb2D ba = ComputePolyAabb(pa);
                Aabb2D bb = ComputePolyAabb(pb);
                __result = AabbsOverlap(ba, bb, margin) && ConvexPolygon.Intersect(pa, pb, overlapThreshold);
                return false;
            }

            if (_aabbScratchA.Length < A.Length) _aabbScratchA = new Aabb2D[A.Length];
            if (_aabbScratchB.Length < B.Length) _aabbScratchB = new Aabb2D[B.Length];

            for (int i = 0; i < A.Length; i++)
            {
                if (A[i].points.Length > 0)
                {
                    _aabbScratchA[i] = ComputePolyAabb(A[i]);
                }
            }

            for (int j = 0; j < B.Length; j++)
            {
                if (B[j].points.Length > 0)
                {
                    _aabbScratchB[j] = ComputePolyAabb(B[j]);
                }
            }

            for (int i = 0; i < A.Length; i++)
            {
                ConvexPolygon pa = A[i];
                if (pa.points.Length == 0)
                {
                    continue;
                }

                Aabb2D ba = _aabbScratchA[i];
                for (int j = 0; j < B.Length; j++)
                {
                    ConvexPolygon pb = B[j];
                    if (pb.points.Length == 0)
                    {
                        continue;
                    }

                    if (!AabbsOverlap(ba, _aabbScratchB[j], margin))
                    {
                        continue;
                    }

                    if (ConvexPolygon.Intersect(pa, pb, overlapThreshold))
                    {
                        __result = true;
                        return false;
                    }
                }
            }

            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(BuildGrid), "DisableIntersecting", new[] { typeof(bool), typeof(bool), typeof(Part[]) })]
        [HarmonyPrefix]
        private static bool BuildGrid_DisableIntersecting_Prefix(
            BuildGrid __instance,
            bool checkAddedPartsForCollisions,
            bool applyUndo,
            Part[] addedParts)
        {
            if (Main.Settings == null || !Main.Settings.EnableBuildGridOptimization || MovePartsMethod == null)
            {
                return true;
            }

            if (addedParts == null || addedParts.Length == 0)
            {
                return false;
            }

            List<AddedPartEntry> frontAdded = new List<AddedPartEntry>(addedParts.Length);
            List<AddedPartEntry> backAdded = new List<AddedPartEntry>(addedParts.Length);
            HashSet<Part> addedSet = checkAddedPartsForCollisions ? null : new HashSet<Part>();

            for (int i = 0; i < addedParts.Length; i++)
            {
                Part added = addedParts[i];
                if (added == null)
                {
                    continue;
                }

                if (addedSet != null)
                {
                    addedSet.Add(added);
                }

                var polyInfo = added.GetBuildColliderPolygons(false);
                ConvexPolygon[] polys = polyInfo.Item1;
                if (polys == null || polys.Length == 0)
                {
                    continue;
                }

                Aabb2D[] polyAabbs = new Aabb2D[polys.Length];
                Aabb2D partBounds = BuildPartBounds(polys, polyAabbs);

                AddedPartEntry entry = new AddedPartEntry
                {
                    Part = added,
                    Polygons = polys,
                    PolyAabbs = polyAabbs,
                    PartBounds = partBounds
                };

                if (polyInfo.Item2)
                {
                    frontAdded.Add(entry);
                }
                else
                {
                    backAdded.Add(entry);
                }
            }

            List<Part> activeParts = __instance.activeGrid.partsHolder.parts;
            List<Part> toDisable = new List<Part>();

            for (int i = 0; i < activeParts.Count; i++)
            {
                Part activePart = activeParts[i];
                if (activePart == null)
                {
                    continue;
                }

                if (addedSet != null && addedSet.Contains(activePart))
                {
                    continue;
                }

                List<AddedPartEntry> candidates = activePart.IsFront() ? frontAdded : backAdded;
                if (candidates.Count == 0)
                {
                    continue;
                }

                ConvexPolygon[] activePolys = activePart.GetBuildColliderPolygons(true).Item1;
                if (activePolys == null || activePolys.Length == 0)
                {
                    continue;
                }

                if (_aabbScratchA.Length < activePolys.Length)
                {
                    _aabbScratchA = new Aabb2D[activePolys.Length];
                }
                Aabb2D activeBounds = BuildPartBounds(activePolys, _aabbScratchA);

                bool intersects = false;
                for (int c = 0; c < candidates.Count && !intersects; c++)
                {
                    AddedPartEntry cand = candidates[c];
                    if (cand.Part == activePart || !AabbsOverlap(activeBounds, cand.PartBounds, 0f))
                    {
                        continue;
                    }

                    for (int a = 0; a < activePolys.Length && !intersects; a++)
                    {
                        ConvexPolygon pa = activePolys[a];
                        if (pa.points.Length == 0)
                        {
                            continue;
                        }

                        Aabb2D ba = _aabbScratchA[a];
                        for (int b = 0; b < cand.Polygons.Length; b++)
                        {
                            ConvexPolygon pb = cand.Polygons[b];
                            if (pb.points.Length == 0 || !AabbsOverlap(ba, cand.PolyAabbs[b], 0f))
                            {
                                continue;
                            }

                            if (ConvexPolygon.Intersect(pa, pb, -0.08f))
                            {
                                intersects = true;
                                break;
                            }
                        }
                    }
                }

                if (intersects)
                {
                    toDisable.Add(activePart);
                }
            }

            if (toDisable.Count > 0)
            {
                MovePartsMethod.Invoke(__instance, new object[] { false, false, applyUndo, toDisable.ToArray() });
            }

            return false;
        }

        private static Aabb2D ComputePolyAabb(ConvexPolygon poly)
        {
            Vector2[] pts = poly.points;
            float minX = pts[0].x;
            float maxX = minX;
            float minY = pts[0].y;
            float maxY = minY;

            for (int i = 1; i < pts.Length; i++)
            {
                Vector2 p = pts[i];
                if (p.x < minX) minX = p.x;
                else if (p.x > maxX) maxX = p.x;
                if (p.y < minY) minY = p.y;
                else if (p.y > maxY) maxY = p.y;
            }

            return new Aabb2D { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY };
        }

        private static Aabb2D BuildPartBounds(ConvexPolygon[] polys, Aabb2D[] outPolyAabbs)
        {
            Aabb2D bounds = new Aabb2D
            {
                MinX = float.PositiveInfinity,
                MinY = float.PositiveInfinity,
                MaxX = float.NegativeInfinity,
                MaxY = float.NegativeInfinity
            };

            for (int i = 0; i < polys.Length; i++)
            {
                if (polys[i].points.Length == 0)
                {
                    continue;
                }

                Aabb2D ab = ComputePolyAabb(polys[i]);
                outPolyAabbs[i] = ab;
                if (ab.MinX < bounds.MinX) bounds.MinX = ab.MinX;
                if (ab.MinY < bounds.MinY) bounds.MinY = ab.MinY;
                if (ab.MaxX > bounds.MaxX) bounds.MaxX = ab.MaxX;
                if (ab.MaxY > bounds.MaxY) bounds.MaxY = ab.MaxY;
            }

            return bounds;
        }

        private static bool AabbsOverlap(Aabb2D a, Aabb2D b, float margin)
        {
            return a.MaxX + margin >= b.MinX &&
                   b.MaxX + margin >= a.MinX &&
                   a.MaxY + margin >= b.MinY &&
                   b.MaxY + margin >= a.MinY;
        }
    }
}
