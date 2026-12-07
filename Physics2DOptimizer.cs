using System;
using System.Collections.Generic;
using HarmonyLib;
using SFS;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.World;
using SFS.World.Drag;
using UnityEngine;

namespace Chlorine
{
    /// <summary>
    /// Optimizes Box2D physics on high-part-count rockets:
    /// 1) Culls interior & duplicate-stacked non-trigger colliders while preserving exact vanilla Rigidbody2D.inertia.
    /// 2) Disables idle engine heatHolder trigger Collider2Ds when engines are off / heat off.
    /// 3) Disables DockingPortTrigger Collider2Ds during solo flight (only 1 rocket active).
    /// 4) Caches EngineModule lookups in ColliderModule.OnTriggerStay2D without Harmony profiler overhead.
    /// </summary>
    public static class Physics2DOptimizer
    {
        private struct Aabb2D
        {
            public float MinX;
            public float MinY;
            public float MaxX;
            public float MaxY;
            public float Area;
        }

        private struct ColliderCandidate
        {
            public Collider2D Collider;
            public Aabb2D Bounds;
        }

        private sealed class RocketColliderState
        {
            public Rocket Rocket;
            public bool Dirty = true;
            public readonly List<Collider2D> CulledColliders = new List<Collider2D>();
            public readonly List<Collider2D> DisabledDockingTriggers = new List<Collider2D>();
            public bool DockingTriggersDisabled;
            public float VanillaInertiaPerMass;
            public bool HasVanillaInertia;
            public int TotalColliders;
            public int ActiveColliders;
        }

        private static readonly List<RocketColliderState> TrackedRockets = new List<RocketColliderState>();
        private static readonly Dictionary<Rocket, RocketColliderState> RocketLookup =
            new Dictionary<Rocket, RocketColliderState>();

        private static readonly Dictionary<Collider2D, EngineModule> TriggerEngineCache =
            new Dictionary<Collider2D, EngineModule>(64);

        private static readonly Dictionary<GameObject, Collider2D> HeatHolderColliderCache =
            new Dictionary<GameObject, Collider2D>(64);

        private static readonly HashSet<Transform> ProtectedMoveTransforms = new HashSet<Transform>();
        private static readonly List<Aabb2D> KeptBoxes = new List<Aabb2D>(128);
        private static readonly List<ColliderCandidate> Candidates = new List<ColliderCandidate>(256);

        private static float _nextDynamicTickTime;
        private static bool _statsDirty;

        public static void RegisterRocket(Rocket rocket)
        {
            if (rocket == null || rocket.partHolder == null)
            {
                return;
            }

            if (RocketLookup.TryGetValue(rocket, out RocketColliderState existing))
            {
                existing.Dirty = true;
                return;
            }

            RocketColliderState state = new RocketColliderState
            {
                Rocket = rocket,
                Dirty = true
            };
            TrackedRockets.Add(state);
            RocketLookup.Add(rocket, state);
        }

        public static void MarkDirty(Rocket rocket)
        {
            if (rocket == null)
            {
                return;
            }

            if (RocketLookup.TryGetValue(rocket, out RocketColliderState state))
            {
                RestoreStateColliders(state);
                state.Dirty = true;
                _statsDirty = true;
            }
            else
            {
                RegisterRocket(rocket);
            }
        }

        public static void MarkDirtyByPart(Part part)
        {
            if (part == null)
            {
                return;
            }

            Rocket rocket = part.Rocket;
            if (rocket != null)
            {
                MarkDirty(rocket);
            }
        }

        public static void MarkAllDirty()
        {
            for (int i = 0; i < TrackedRockets.Count; i++)
            {
                RestoreStateColliders(TrackedRockets[i]);
                TrackedRockets[i].Dirty = true;
            }
            _statsDirty = true;
        }

        public static void ClearAll()
        {
            for (int i = TrackedRockets.Count - 1; i >= 0; i--)
            {
                RestoreStateColliders(TrackedRockets[i]);
            }
            TrackedRockets.Clear();
            RocketLookup.Clear();
            TriggerEngineCache.Clear();
            HeatHolderColliderCache.Clear();
            ChlorineProfiler.UpdateColliderStats(0, 0, 0, 0);
        }

        public static void ClearTriggerCache()
        {
            TriggerEngineCache.Clear();
            HeatHolderColliderCache.Clear();
        }

        public static EngineModule GetCachedEngineForTrigger(Collider2D other)
        {
            if (other == null)
            {
                return null;
            }

            if (TriggerEngineCache.TryGetValue(other, out EngineModule cached))
            {
                return cached;
            }

            EngineModule found = other.GetComponentInParent<EngineModule>();
            if (TriggerEngineCache.Count > 512)
            {
                TriggerEngineCache.Clear();
            }
            TriggerEngineCache[other] = found;
            return found;
        }

        public static void SyncEngineHeatCollider(EngineModule engine)
        {
            if (engine == null || engine.heatHolder == null)
            {
                return;
            }

            GameObject holder = engine.heatHolder;
            if (!HeatHolderColliderCache.TryGetValue(holder, out Collider2D col) || col == null)
            {
                col = holder.GetComponent<Collider2D>();
                if (col == null)
                {
                    return;
                }
                if (HeatHolderColliderCache.Count > 512)
                {
                    HeatHolderColliderCache.Clear();
                }
                HeatHolderColliderCache[holder] = col;
            }

            bool opt = Main.Settings != null && Main.Settings.EnablePhysicsOptimization;
            bool desired = !opt ||
                (engine.throttle_Out != null &&
                 engine.throttle_Out.Value > 0f &&
                 ((engine.heatOn != null && engine.heatOn.Value) ||
                  (Base.worldBase != null && !Base.worldBase.AllowsCheats)));

            if (col.enabled != desired)
            {
                col.enabled = desired;
            }
        }

        /// <summary>
        /// Restores the vanilla rotational moment of inertia scaled by current rocket mass
        /// whenever interior colliders have been culled.
        /// </summary>
        public static void ApplyPreservedInertia(Rocket rocket)
        {
            if (rocket == null || !RocketLookup.TryGetValue(rocket, out RocketColliderState state))
            {
                return;
            }

            ApplyPreservedInertia(state);
        }

        private static void ApplyPreservedInertia(RocketColliderState state)
        {
            if (state == null ||
                !state.HasVanillaInertia ||
                state.CulledColliders.Count == 0 ||
                state.Rocket == null ||
                state.Rocket.rb2d == null)
            {
                return;
            }

            float mass = state.Rocket.rb2d.mass;
            if (mass > 0.001f)
            {
                state.Rocket.rb2d.inertia = Mathf.Max(1f, state.VanillaInertiaPerMass * mass);
            }
        }

        public static void TickDynamicPhysics()
        {
            float now = Time.unscaledTime;
            if (now < _nextDynamicTickTime)
            {
                return;
            }
            _nextDynamicTickTime = now + 0.1f;

            bool physOpt = Main.Settings != null && Main.Settings.EnablePhysicsOptimization;
            bool soloFlight = GameManager.main != null && GameManager.main.rockets != null && GameManager.main.rockets.Count <= 1;

            for (int i = TrackedRockets.Count - 1; i >= 0; i--)
            {
                RocketColliderState state = TrackedRockets[i];
                if (state.Rocket == null || state.Rocket.partHolder == null || state.Dirty)
                {
                    continue;
                }

                // Toggle DockingPortTrigger colliders when solo vs multi-rocket (triggers do not alter rb2d.inertia).
                bool wantDockingDisabled = physOpt && soloFlight;
                if (wantDockingDisabled && !state.DockingTriggersDisabled)
                {
                    DisableRocketDockingTriggers(state);
                }
                else if (!wantDockingDisabled && state.DockingTriggersDisabled)
                {
                    RestoreDockingTriggers(state);
                }
            }

            if (_statsDirty)
            {
                PushProfilerStats();
            }
        }

        public static void LateUpdateOptimize()
        {
            bool updatedAny = false;
            for (int i = TrackedRockets.Count - 1; i >= 0; i--)
            {
                RocketColliderState state = TrackedRockets[i];
                if (state.Rocket == null || state.Rocket.partHolder == null)
                {
                    RestoreStateColliders(state);
                    RocketLookup.Remove(state.Rocket);
                    TrackedRockets.RemoveAt(i);
                    updatedAny = true;
                    continue;
                }

                if (state.Dirty)
                {
                    state.Dirty = false;
                    OptimizeRocketColliders(state);
                    updatedAny = true;
                }
            }

            if (updatedAny || _statsDirty)
            {
                PushProfilerStats();
            }
        }

        private static void PushProfilerStats()
        {
            _statsDirty = false;
            int total = 0;
            int active = 0;
            int culled = 0;
            for (int i = 0; i < TrackedRockets.Count; i++)
            {
                RocketColliderState st = TrackedRockets[i];
                total += st.TotalColliders;
                active += st.ActiveColliders;
                culled += st.CulledColliders.Count;
            }
            ChlorineProfiler.UpdateColliderStats(total, active, culled, 0);
        }

        private static void DisableRocketDockingTriggers(RocketColliderState state)
        {
            RestoreDockingTriggers(state);
            DockingPortTrigger[] triggers = state.Rocket.partHolder.GetModules<DockingPortTrigger>();
            if (triggers == null)
            {
                state.DockingTriggersDisabled = true;
                return;
            }

            for (int i = 0; i < triggers.Length; i++)
            {
                DockingPortTrigger tr = triggers[i];
                if (tr == null) continue;
                Collider2D col = tr.GetComponent<Collider2D>();
                if (col != null && col.enabled)
                {
                    col.enabled = false;
                    state.DisabledDockingTriggers.Add(col);
                }
            }
            state.DockingTriggersDisabled = true;
        }

        private static void OptimizeRocketColliders(RocketColliderState state)
        {
            RestoreStateColliders(state);

            // Sample full-collider vanilla rotational inertia before any interior collider culling occurs.
            Rigidbody2D rb = state.Rocket.rb2d;
            if (rb != null && rb.mass > 0.001f && rb.inertia > 0.001f)
            {
                state.VanillaInertiaPerMass = rb.inertia / rb.mass;
                state.HasVanillaInertia = true;
            }

            PartHolder holder = state.Rocket.partHolder;
            List<Part> parts = holder.parts;
            bool enabled = Main.Settings != null && Main.Settings.EnablePhysicsOptimization;

            EngineModule[] engines = holder.GetModules<EngineModule>();
            if (engines != null)
            {
                for (int i = 0; i < engines.Length; i++)
                {
                    SyncEngineHeatCollider(engines[i]);
                }
            }

            if (!enabled || parts.Count < 40)
            {
                int count = CountEnabledSolidColliders(parts);
                state.TotalColliders = count;
                state.ActiveColliders = count;
                return;
            }

            ProtectedMoveTransforms.Clear();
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
                    if (md != null && md.transform != null &&
                        (md.type == MoveData.Type.RotationZ ||
                         md.type == MoveData.Type.Scale ||
                         md.type == MoveData.Type.Position ||
                         md.type == MoveData.Type.Active ||
                         md.type == MoveData.Type.Inactive ||
                         md.type == MoveData.Type.RotationXY))
                    {
                        ProtectedMoveTransforms.Add(md.transform);
                    }
                }
            }

            Matrix4x4 rootWorldToLocal = state.Rocket.transform.worldToLocalMatrix;
            KeptBoxes.Clear();
            Candidates.Clear();
            int totalSolid = 0;
            int keptProtected = 0;

            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (part == null)
                {
                    continue;
                }

                bool protectWholePart =
                    part.HasModule<WheelModule>() ||
                    part.HasModule<DockingPortModule>() ||
                    part.HasModule<EngineModule>() ||
                    part.HasModule<ParachuteModule>();

                Collider2D[] cols = part.GetComponentsInChildren<Collider2D>(false);
                for (int c = 0; c < cols.Length; c++)
                {
                    Collider2D col = cols[c];
                    if (col == null || !col.enabled || col.isTrigger)
                    {
                        continue;
                    }

                    if (!TryComputeLocalAabb(col, rootWorldToLocal, out Aabb2D bounds))
                    {
                        continue;
                    }

                    totalSolid++;

                    bool isProtected = protectWholePart || IsUnderProtectedTransform(col.transform, part.transform);
                    if (isProtected)
                    {
                        KeptBoxes.Add(bounds);
                        keptProtected++;
                    }
                    else
                    {
                        Candidates.Add(new ColliderCandidate
                        {
                            Collider = col,
                            Bounds = bounds
                        });
                    }
                }
            }

            Candidates.Sort((a, b) => b.Bounds.Area.CompareTo(a.Bounds.Area));

            int activeCount = keptProtected;
            for (int i = 0; i < Candidates.Count; i++)
            {
                ColliderCandidate cand = Candidates[i];
                if (IsRedundant(cand.Bounds))
                {
                    cand.Collider.enabled = false;
                    state.CulledColliders.Add(cand.Collider);
                }
                else
                {
                    KeptBoxes.Add(cand.Bounds);
                    activeCount++;
                }
            }

            state.TotalColliders = totalSolid;
            state.ActiveColliders = activeCount;
            ApplyPreservedInertia(state);
        }

        private static bool IsRedundant(Aabb2D c)
        {
            float cCx = (c.MinX + c.MaxX) * 0.5f;
            float cCy = (c.MinY + c.MaxY) * 0.5f;
            float cW = c.MaxX - c.MinX;
            float cH = c.MaxY - c.MinY;

            for (int i = 0; i < KeptBoxes.Count; i++)
            {
                Aabb2D k = KeptBoxes[i];

                if (c.MinX >= k.MinX - 0.05f && c.MaxX <= k.MaxX + 0.05f &&
                    c.MinY >= k.MinY - 0.05f && c.MaxY <= k.MaxY + 0.05f)
                {
                    return true;
                }

                float kCx = (k.MinX + k.MaxX) * 0.5f;
                float kCy = (k.MinY + k.MaxY) * 0.5f;
                if (Mathf.Abs(cCx - kCx) <= 0.15f && Mathf.Abs(cCy - kCy) <= 0.15f)
                {
                    float kW = k.MaxX - k.MinX;
                    float kH = k.MaxY - k.MinY;
                    if (cW <= kW + 0.15f && cH <= kH + 0.15f)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryComputeLocalAabb(Collider2D col, Matrix4x4 rootWorldToLocal, out Aabb2D bounds)
        {
            Matrix4x4 m = rootWorldToLocal * col.transform.localToWorldMatrix;

            if (col is BoxCollider2D box)
            {
                Vector2 half = box.size * 0.5f;
                Vector2 off = box.offset;
                bounds = InitEmptyBounds();
                Expand(ref bounds, m.MultiplyPoint3x4(new Vector3(off.x - half.x, off.y - half.y, 0f)));
                Expand(ref bounds, m.MultiplyPoint3x4(new Vector3(off.x + half.x, off.y - half.y, 0f)));
                Expand(ref bounds, m.MultiplyPoint3x4(new Vector3(off.x + half.x, off.y + half.y, 0f)));
                Expand(ref bounds, m.MultiplyPoint3x4(new Vector3(off.x - half.x, off.y + half.y, 0f)));
                bounds.Area = Mathf.Max(0f, bounds.MaxX - bounds.MinX) * Mathf.Max(0f, bounds.MaxY - bounds.MinY);
                return true;
            }

            if (col is PolygonCollider2D poly)
            {
                Vector2[] pts = poly.points;
                if (pts == null || pts.Length == 0)
                {
                    bounds = default;
                    return false;
                }

                Vector2 off = poly.offset;
                bounds = InitEmptyBounds();
                for (int i = 0; i < pts.Length; i++)
                {
                    Vector2 p = pts[i] + off;
                    Expand(ref bounds, m.MultiplyPoint3x4(new Vector3(p.x, p.y, 0f)));
                }
                bounds.Area = Mathf.Max(0f, bounds.MaxX - bounds.MinX) * Mathf.Max(0f, bounds.MaxY - bounds.MinY);
                return true;
            }

            bounds = default;
            return false;
        }

        private static Aabb2D InitEmptyBounds()
        {
            return new Aabb2D
            {
                MinX = float.PositiveInfinity,
                MinY = float.PositiveInfinity,
                MaxX = float.NegativeInfinity,
                MaxY = float.NegativeInfinity
            };
        }

        private static void Expand(ref Aabb2D b, Vector3 pt)
        {
            if (pt.x < b.MinX) b.MinX = pt.x;
            if (pt.x > b.MaxX) b.MaxX = pt.x;
            if (pt.y < b.MinY) b.MinY = pt.y;
            if (pt.y > b.MaxY) b.MaxY = pt.y;
        }

        private static bool IsUnderProtectedTransform(Transform colTf, Transform partTf)
        {
            if (ProtectedMoveTransforms.Count == 0)
            {
                return false;
            }

            for (Transform cur = colTf; cur != null; cur = cur.parent)
            {
                if (ProtectedMoveTransforms.Contains(cur))
                {
                    return true;
                }
                if (cur == partTf)
                {
                    break;
                }
            }

            return false;
        }

        private static int CountEnabledSolidColliders(List<Part> parts)
        {
            int count = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p == null) continue;
                Collider2D[] cols = p.GetComponentsInChildren<Collider2D>(false);
                for (int c = 0; c < cols.Length; c++)
                {
                    if (cols[c] != null && cols[c].enabled && !cols[c].isTrigger)
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        private static void RestoreDockingTriggers(RocketColliderState state)
        {
            for (int i = 0; i < state.DisabledDockingTriggers.Count; i++)
            {
                Collider2D col = state.DisabledDockingTriggers[i];
                if (col != null)
                {
                    col.enabled = true;
                }
            }
            state.DisabledDockingTriggers.Clear();
            state.DockingTriggersDisabled = false;
        }

        private static void RestoreStateColliders(RocketColliderState state)
        {
            RestoreDockingTriggers(state);
            for (int i = 0; i < state.CulledColliders.Count; i++)
            {
                Collider2D col = state.CulledColliders[i];
                if (col != null)
                {
                    col.enabled = true;
                }
            }
            state.CulledColliders.Clear();
        }
    }

    [HarmonyPatch]
    internal static class Physics2DPatches
    {
        private static readonly AccessTools.FieldRef<EngineModule, Vector3> OriginalPositionRef =
            AccessTools.FieldRefAccess<EngineModule, Vector3>("originalPosition");

        private static readonly AccessTools.FieldRef<ColliderModule, int> FlameHeatLayerRef =
            AccessTools.FieldRefAccess<ColliderModule, int>("flameHeatLayer");

        private static readonly AccessTools.FieldRef<ColliderModule, HeatModuleBase> HeatModuleRef =
            AccessTools.FieldRefAccess<ColliderModule, HeatModuleBase>("heatModule");

        private static readonly AccessTools.FieldRef<ColliderModule, Rocket> ColliderRocketRef =
            AccessTools.FieldRefAccess<ColliderModule, Rocket>("rocket");

        [HarmonyPatch(typeof(Rocket), nameof(Rocket.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void Rocket_SetParts_Postfix(Rocket __instance)
        {
            Physics2DOptimizer.MarkDirty(__instance);
        }

        [HarmonyPatch(typeof(Part), nameof(Part.DestroyPart), new[] { typeof(bool), typeof(bool), typeof(DestructionReason) })]
        [HarmonyPrefix]
        private static void Part_DestroyPart_Prefix(Part __instance)
        {
            Physics2DOptimizer.MarkDirtyByPart(__instance);
        }

        [HarmonyPatch(typeof(EngineModule), "Start")]
        [HarmonyPostfix]
        private static void EngineModule_Start_Postfix(EngineModule __instance)
        {
            Physics2DOptimizer.SyncEngineHeatCollider(__instance);
        }

        [HarmonyPatch(typeof(EngineModule), "UpdateApplyPhysics")]
        [HarmonyPostfix]
        private static void EngineModule_UpdateApplyPhysics_Postfix(EngineModule __instance)
        {
            Physics2DOptimizer.SyncEngineHeatCollider(__instance);
        }

        [HarmonyPatch(typeof(EngineModule), "PositionFlameHitbox", new Type[0])]
        [HarmonyPrefix]
        private static bool EngineModule_PositionFlameHitbox_Prefix(EngineModule __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnablePhysicsOptimization)
            {
                return true;
            }

            if (Base.sceneLoader != null && Base.sceneLoader.isUnloading)
            {
                return false;
            }

            Physics2DOptimizer.SyncEngineHeatCollider(__instance);

            GameObject holder = __instance.heatHolder;
            if (holder == null || !holder.activeInHierarchy || __instance.heatOn == null || !__instance.heatOn.Value)
            {
                return false;
            }

            Rigidbody2D rb = __instance.Rb2d;
            if (rb == null)
            {
                return false;
            }

            Transform ht = holder.transform;
            Transform parent = ht.parent;
            if (parent == null)
            {
                return false;
            }

            Vector3 target = OriginalPositionRef(__instance) +
                             parent.InverseTransformVector((Vector3)(rb.linearVelocity * Time.fixedDeltaTime));

            // Avoid mutating trigger Collider2D transform inside the rocket Rigidbody2D for sub-5cm deltas.
            if ((target - ht.localPosition).sqrMagnitude > 0.0025f)
            {
                ht.localPosition = target;
            }

            return false;
        }

        [HarmonyPatch(typeof(ColliderModule), "OnTriggerStay2D", new[] { typeof(Collider2D) })]
        [HarmonyPrefix]
        private static bool ColliderModule_OnTriggerStay2D_Prefix(
            ColliderModule __instance,
            Collider2D other)
        {
            if (Main.Settings == null || !Main.Settings.EnablePhysicsOptimization)
            {
                return true;
            }

            if (other == null ||
                other.gameObject.layer != FlameHeatLayerRef(__instance) ||
                other == __instance.ownEngineNozzle)
            {
                return false;
            }

            EngineModule engine = Physics2DOptimizer.GetCachedEngineForTrigger(other);
            if (engine == null)
            {
                return false;
            }

            if ((engine.heatOn != null && engine.heatOn.Value) ||
                (Base.worldBase != null && !Base.worldBase.AllowsCheats))
            {
                Rocket r = ColliderRocketRef(__instance);
                if (r != null && r.aero != null && r.aero.heatManager != null)
                {
                    r.aero.heatManager.HeatPart(HeatModuleRef(__instance));
                }
            }

            return false;
        }
    }
}
