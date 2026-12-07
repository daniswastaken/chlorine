using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SFS;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.World;
using UnityEngine;

namespace Chlorine
{
    /// <summary>
    /// Coalesces duplicate/overlapping RcsModules on the same Rocket into a single active leader per cluster
    /// and puts all RcsModules into true Unity Behaviour sleep (enabled = false) whenever RCS is off or idle.
    /// </summary>
    public static class RcsOptimizer
    {
        private struct RcsClusterKey : IEquatable<RcsClusterKey>
        {
            public int PosX;
            public int PosY;
            public int RxX;
            public int RxY;
            public int RyX;
            public int RyY;
            public int ThrustCenti;
            public int IspCenti;
            public int ThrusterCount;
            public int PrimarySourceId;

            public bool Equals(RcsClusterKey other)
            {
                return PosX == other.PosX &&
                       PosY == other.PosY &&
                       RxX == other.RxX &&
                       RxY == other.RxY &&
                       RyX == other.RyX &&
                       RyY == other.RyY &&
                       ThrustCenti == other.ThrustCenti &&
                       IspCenti == other.IspCenti &&
                       ThrusterCount == other.ThrusterCount &&
                       PrimarySourceId == other.PrimarySourceId;
            }

            public override bool Equals(object obj) => obj is RcsClusterKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = PosX;
                    h = (h * 397) ^ PosY;
                    h = (h * 397) ^ RxX;
                    h = (h * 397) ^ RxY;
                    h = (h * 397) ^ RyX;
                    h = (h * 397) ^ RyY;
                    h = (h * 397) ^ ThrustCenti;
                    h = (h * 397) ^ IspCenti;
                    h = (h * 397) ^ ThrusterCount;
                    h = (h * 397) ^ PrimarySourceId;
                    return h;
                }
            }
        }

        internal sealed class LeaderEntry
        {
            public RcsModule Module;
            public int Multiplier;
        }

        private sealed class RocketRcsState
        {
            public Rocket Rocket;
            public bool Dirty = true;
            public bool Subscribed;
            public bool LastShouldRun;
            public Action WakeCallback;
            public readonly List<LeaderEntry> Leaders = new List<LeaderEntry>();
            public readonly List<RcsModule> Followers = new List<RcsModule>();
        }

        private static readonly List<RocketRcsState> TrackedRockets = new List<RocketRcsState>();
        private static readonly Dictionary<Rocket, RocketRcsState> RocketLookup =
            new Dictionary<Rocket, RocketRcsState>();
        private static readonly Dictionary<RcsModule, LeaderEntry> LeaderLookup =
            new Dictionary<RcsModule, LeaderEntry>();
        private static readonly HashSet<RcsModule> FollowerSet = new HashSet<RcsModule>();

        public static void RegisterRocket(Rocket rocket)
        {
            if (rocket == null || rocket.partHolder == null)
            {
                return;
            }

            if (RocketLookup.TryGetValue(rocket, out RocketRcsState existing))
            {
                existing.Dirty = true;
                return;
            }

            RocketRcsState state = new RocketRcsState
            {
                Rocket = rocket,
                Dirty = true
            };
            state.WakeCallback = () => OnRocketRcsInputChanged(state);
            TrackedRockets.Add(state);
            RocketLookup.Add(rocket, state);
        }

        public static void MarkDirty(Rocket rocket)
        {
            if (rocket == null)
            {
                return;
            }

            if (RocketLookup.TryGetValue(rocket, out RocketRcsState state))
            {
                state.Dirty = true;
            }
            else
            {
                RegisterRocket(rocket);
            }
        }

        public static void MarkDirtyByComponent(Component comp)
        {
            if (comp == null)
            {
                return;
            }

            Rocket r = comp.GetComponentInParent<Rocket>();
            if (r != null)
            {
                MarkDirty(r);
            }
        }

        public static void MarkAllDirty()
        {
            for (int i = 0; i < TrackedRockets.Count; i++)
            {
                TrackedRockets[i].Dirty = true;
            }
        }

        public static void ClearAll()
        {
            for (int i = TrackedRockets.Count - 1; i >= 0; i--)
            {
                RocketRcsState st = TrackedRockets[i];
                Unsubscribe(st);
                RestoreModules(st);
            }

            TrackedRockets.Clear();
            RocketLookup.Clear();
            LeaderLookup.Clear();
            FollowerSet.Clear();
            ChlorineProfiler.UpdateRcsStats(0, 0);
        }

        public static bool IsFollower(RcsModule rcs) => FollowerSet.Contains(rcs);

        public static bool IsTrackedLeader(RcsModule rcs) => LeaderLookup.ContainsKey(rcs);

        public static bool TryGetLeaderMultiplier(RcsModule rcs, out int multiplier)
        {
            if (LeaderLookup.TryGetValue(rcs, out LeaderEntry entry))
            {
                multiplier = entry.Multiplier;
                return true;
            }

            multiplier = 1;
            return false;
        }

        public static void LateUpdateRebuild()
        {
            bool updatedAny = false;
            for (int i = TrackedRockets.Count - 1; i >= 0; i--)
            {
                RocketRcsState state = TrackedRockets[i];
                if (state.Rocket == null || state.Rocket.partHolder == null)
                {
                    Unsubscribe(state);
                    RestoreModules(state);
                    RocketLookup.Remove(state.Rocket);
                    TrackedRockets.RemoveAt(i);
                    updatedAny = true;
                    continue;
                }

                if (state.Dirty)
                {
                    state.Dirty = false;
                    RebuildRocket(state);
                    updatedAny = true;
                }
            }

            if (updatedAny)
            {
                int total = 0;
                int leaders = 0;
                for (int i = 0; i < TrackedRockets.Count; i++)
                {
                    RocketRcsState st = TrackedRockets[i];
                    total += st.Leaders.Count + st.Followers.Count;
                    leaders += st.Leaders.Count;
                }
                ChlorineProfiler.UpdateRcsStats(total, leaders);
            }
        }

        private static void RebuildRocket(RocketRcsState state)
        {
            RestoreModules(state);

            Rocket rocket = state.Rocket;
            RcsModule[] modules = rocket.partHolder.GetModules<RcsModule>();
            bool coalesce = Main.Settings != null && Main.Settings.EnableRcsCoalescing;

            if (!coalesce || modules == null || modules.Length == 0)
            {
                Unsubscribe(state);
                if (modules != null)
                {
                    for (int i = 0; i < modules.Length; i++)
                    {
                        if (modules[i] != null)
                        {
                            modules[i].enabled = true;
                            LeaderEntry entry = new LeaderEntry { Module = modules[i], Multiplier = 1 };
                            state.Leaders.Add(entry);
                            LeaderLookup[modules[i]] = entry;
                        }
                    }
                }
                return;
            }

            Matrix4x4 invRoot = rocket.transform.worldToLocalMatrix;
            Dictionary<RcsClusterKey, LeaderEntry> clusters = new Dictionary<RcsClusterKey, LeaderEntry>(16);

            for (int i = 0; i < modules.Length; i++)
            {
                RcsModule rcs = modules[i];
                if (rcs == null)
                {
                    continue;
                }

                Matrix4x4 rel = invRoot * rcs.transform.localToWorldMatrix;
                Vector3 localPos = rel.MultiplyPoint3x4((Vector3)rcs.thrustPosition);
                Vector3 rx = rel.MultiplyVector(Vector3.right);
                Vector3 ry = rel.MultiplyVector(Vector3.up);

                int primarySourceId =
                    rcs.source != null &&
                    rcs.source.sources != null &&
                    rcs.source.sources.Length > 0 &&
                    rcs.source.sources[0] != null &&
                    rcs.source.sources[0].sources != null &&
                    rcs.source.sources[0].sources.Length > 0 &&
                    rcs.source.sources[0].sources[0] != null
                        ? rcs.source.sources[0].sources[0].GetInstanceID()
                        : 0;

                RcsClusterKey key = new RcsClusterKey
                {
                    PosX = Mathf.RoundToInt(localPos.x * 20f),
                    PosY = Mathf.RoundToInt(localPos.y * 20f),
                    RxX = Mathf.RoundToInt(rx.x * 20f),
                    RxY = Mathf.RoundToInt(rx.y * 20f),
                    RyX = Mathf.RoundToInt(ry.x * 20f),
                    RyY = Mathf.RoundToInt(ry.y * 20f),
                    ThrustCenti = Mathf.RoundToInt(rcs.thrust * 100f),
                    IspCenti = Mathf.RoundToInt(rcs.ISP * 100f),
                    ThrusterCount = rcs.thrusters != null ? rcs.thrusters.Count : 0,
                    PrimarySourceId = primarySourceId
                };

                if (clusters.TryGetValue(key, out LeaderEntry leader))
                {
                    leader.Multiplier++;
                    SilenceRcsModule(rcs);
                    rcs.enabled = false;
                    state.Followers.Add(rcs);
                    FollowerSet.Add(rcs);
                }
                else
                {
                    LeaderEntry entry = new LeaderEntry { Module = rcs, Multiplier = 1 };
                    clusters.Add(key, entry);
                    state.Leaders.Add(entry);
                    LeaderLookup[rcs] = entry;
                }
            }

            Subscribe(state);
            SyncWakeState(state);
        }

        private static void Subscribe(RocketRcsState state)
        {
            if (state.Subscribed || state.Rocket == null || state.Rocket.arrowkeys == null)
            {
                return;
            }

            Rocket r = state.Rocket;
            state.Subscribed = true;

            // Note: SFS Obs<T>.OnChange += invokes immediately during each subscription.
            if (!(r.arrowkeys.rcs is null)) r.arrowkeys.rcs.OnChange += state.WakeCallback;
            if (!(r.output_TurnAxisTorque is null)) r.output_TurnAxisTorque.OnChange += state.WakeCallback;
            if (!(r.output_DirectionalAxis is null)) r.output_DirectionalAxis.OnChange += state.WakeCallback;
            if (!(r.arrowkeys.turnAxis is null)) r.arrowkeys.turnAxis.OnChange += state.WakeCallback;
            if (!(r.arrowkeys.horizontalAxis is null)) r.arrowkeys.horizontalAxis.OnChange += state.WakeCallback;
            if (!(r.arrowkeys.verticalAxis is null)) r.arrowkeys.verticalAxis.OnChange += state.WakeCallback;
        }

        private static void Unsubscribe(RocketRcsState state)
        {
            if (!state.Subscribed || state.Rocket == null)
            {
                state.Subscribed = false;
                return;
            }

            Rocket r = state.Rocket;
            if (r.arrowkeys != null)
            {
                if (!(r.arrowkeys.rcs is null)) r.arrowkeys.rcs.OnChange -= state.WakeCallback;
                if (!(r.arrowkeys.turnAxis is null)) r.arrowkeys.turnAxis.OnChange -= state.WakeCallback;
                if (!(r.arrowkeys.horizontalAxis is null)) r.arrowkeys.horizontalAxis.OnChange -= state.WakeCallback;
                if (!(r.arrowkeys.verticalAxis is null)) r.arrowkeys.verticalAxis.OnChange -= state.WakeCallback;
            }

            if (!(r.output_TurnAxisTorque is null)) r.output_TurnAxisTorque.OnChange -= state.WakeCallback;
            if (!(r.output_DirectionalAxis is null)) r.output_DirectionalAxis.OnChange -= state.WakeCallback;
            state.Subscribed = false;
        }

        private static void OnRocketRcsInputChanged(RocketRcsState state)
        {
            if (state == null || state.Rocket == null || Main.Settings == null || !Main.Settings.EnableRcsCoalescing)
            {
                return;
            }

            SyncWakeState(state);
        }

        private static void SyncWakeState(RocketRcsState state)
        {
            Rocket r = state.Rocket;
            if (r == null || r.arrowkeys == null)
            {
                return;
            }

            bool rcsOn = !(r.arrowkeys.rcs is null) && r.arrowkeys.rcs.Value;
            bool hasInput = rcsOn &&
                ((!(r.output_TurnAxisTorque is null) && Mathf.Abs(r.output_TurnAxisTorque.Value) >= 0.01f) ||
                 (!(r.arrowkeys.turnAxis is null) && Mathf.Abs(r.arrowkeys.turnAxis.Value) >= 0.01f) ||
                 (!(r.output_DirectionalAxis is null) && r.output_DirectionalAxis.Value.sqrMagnitude >= 0.01f) ||
                 (!(r.arrowkeys.horizontalAxis is null) && r.arrowkeys.horizontalAxis.Value.sqrMagnitude >= 0.01f) ||
                 (!(r.arrowkeys.verticalAxis is null) && r.arrowkeys.verticalAxis.Value.sqrMagnitude >= 0.01f));

            if (hasInput)
            {
                for (int i = 0; i < state.Leaders.Count; i++)
                {
                    RcsModule m = state.Leaders[i].Module;
                    if (m != null && !m.enabled)
                    {
                        m.enabled = true;
                    }
                }
                state.LastShouldRun = true;
            }
            else if (state.LastShouldRun)
            {
                // Wake one cleanup tick so FixedUpdate zeroes plumes & fuel flow cleanly before sleeping.
                state.LastShouldRun = false;
                for (int i = 0; i < state.Leaders.Count; i++)
                {
                    RcsModule m = state.Leaders[i].Module;
                    if (m != null && !m.enabled)
                    {
                        m.enabled = true;
                    }
                }
            }
            else
            {
                for (int i = 0; i < state.Leaders.Count; i++)
                {
                    RcsModule m = state.Leaders[i].Module;
                    if (m != null)
                    {
                        SilenceRcsModule(m);
                        if (m.enabled)
                        {
                            m.enabled = false;
                        }
                    }
                }
            }
        }

        private static void RestoreModules(RocketRcsState state)
        {
            for (int i = 0; i < state.Leaders.Count; i++)
            {
                RcsModule m = state.Leaders[i].Module;
                if (m != null)
                {
                    LeaderLookup.Remove(m);
                    m.enabled = true;
                }
            }
            state.Leaders.Clear();

            for (int i = 0; i < state.Followers.Count; i++)
            {
                RcsModule m = state.Followers[i];
                if (m != null)
                {
                    FollowerSet.Remove(m);
                    m.enabled = true;
                }
            }
            state.Followers.Clear();
        }

        public static void SilenceRcsModule(RcsModule rcs)
        {
            if (rcs == null)
            {
                return;
            }

            if (rcs.thrusters != null)
            {
                for (int i = 0; i < rcs.thrusters.Count; i++)
                {
                    RcsModule.Thruster t = rcs.thrusters[i];
                    if (t != null && t.effect != null && t.effect.targetTime != null)
                    {
                        t.effect.targetTime.Value = 0f;
                    }
                }
            }

            if (rcs.source != null)
            {
                rcs.source.SetMassFlow(0.0);
            }
        }
    }

    /// <summary>
    /// Eliminates idle per-part FixedUpdate/Update storms (RCS coalescing + sleep, DockingPort/DisableOnNoFlow/Wheel sleep),
    /// LINQ allocations in fuel flow, Water_Rocket GetSizeRadius closures, BurnMark material cloning & LogError storms,
    /// redundant reentry BurnManager checks, and staggered FlameModule/FlameRandomizer updates.
    /// </summary>
    [HarmonyPatch]
    internal static class PartModulePatches
    {
        private sealed class FlameThrottleState
        {
            public float NextUpdateTime;
            public float LastThrottle;
            public float LastVacuum;
            public bool Initialized;
        }

        private sealed class RandomizerThrottleState
        {
            public float NextUpdateTime;
            public bool Initialized;
        }

        private sealed class SubscriptionFlag
        {
            public bool Subscribed;
        }

        private static readonly Func<RcsModule, Vector2, Vector2, bool> RcsTorqueThrust =
            AccessTools.MethodDelegate<Func<RcsModule, Vector2, Vector2, bool>>(
                AccessTools.Method(typeof(RcsModule), "TorqueThrust", new[] { typeof(Vector2), typeof(Vector2) }));

        private static readonly Func<RcsModule, Vector2, bool> RcsDirectionThrust =
            AccessTools.MethodDelegate<Func<RcsModule, Vector2, bool>>(
                AccessTools.Method(typeof(RcsModule), "DirectionThrust", new[] { typeof(Vector2) }));

        private static readonly AccessTools.FieldRef<DockingPortModule, List<DockingPortModule>> PortsInRangeRef =
            AccessTools.FieldRefAccess<DockingPortModule, List<DockingPortModule>>("portsInRange");

        private static readonly AccessTools.FieldRef<DisableOnNoFlow, bool> PreviousFrameWasOnRef =
            AccessTools.FieldRefAccess<DisableOnNoFlow, bool>("previousFrameWasOn");

        private static readonly AccessTools.FieldRef<Rocket, float> RocketSizeRadiusRef =
            AccessTools.FieldRefAccess<Rocket, float>("sizeRadius");

        private static readonly AccessTools.FieldRef<Rocket, float> RocketLastUpdateTimeRef =
            AccessTools.FieldRefAccess<Rocket, float>("lastUpdateTime");

        private static readonly AccessTools.FieldRef<BurnMark, Texture2D> BurnMarkOffsetTextureRef =
            AccessTools.FieldRefAccess<BurnMark, Texture2D>("offsetTexture");

        private static readonly FieldInfo BurnMarkMeshRefsField =
            AccessTools.Field(typeof(BurnMark), "meshReferences");

        private static readonly FieldInfo MeshRefRendererField =
            AccessTools.Field(typeof(BurnMark).GetNestedType("MeshReference", BindingFlags.NonPublic | BindingFlags.Public), "renderer");

        private static readonly Type BurnMarkBoundsType =
            typeof(BurnMark).GetNestedType("Bounds", BindingFlags.NonPublic);

        private static readonly FieldInfo BoundsXMinField =
            BurnMarkBoundsType != null ? AccessTools.Field(BurnMarkBoundsType, "xMin") : null;

        private static readonly FieldInfo BoundsXMaxField =
            BurnMarkBoundsType != null ? AccessTools.Field(BurnMarkBoundsType, "xMax") : null;

        private static readonly ConditionalWeakTable<FlameModule, FlameThrottleState> FlameStates =
            new ConditionalWeakTable<FlameModule, FlameThrottleState>();

        private static readonly ConditionalWeakTable<FlameRandomizer, RandomizerThrottleState> RandomizerStates =
            new ConditionalWeakTable<FlameRandomizer, RandomizerThrottleState>();

        private static readonly ConditionalWeakTable<DisableOnNoFlow, SubscriptionFlag> NoFlowSubs =
            new ConditionalWeakTable<DisableOnNoFlow, SubscriptionFlag>();

        private static readonly ConditionalWeakTable<WheelModule, SubscriptionFlag> WheelSubs =
            new ConditionalWeakTable<WheelModule, SubscriptionFlag>();

        private static readonly MaterialPropertyBlock SharedBurnMpb = new MaterialPropertyBlock();

        [HarmonyPatch(typeof(Rocket), nameof(Rocket.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void Rocket_SetParts_Rcs_Postfix(Rocket __instance)
        {
            RcsOptimizer.RegisterRocket(__instance);
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.AddParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_AddParts_Rcs_Postfix(PartHolder __instance) => RcsOptimizer.MarkDirtyByComponent(__instance);

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.RemoveParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_RemoveParts_Rcs_Postfix(PartHolder __instance) => RcsOptimizer.MarkDirtyByComponent(__instance);

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_SetParts_Rcs_Postfix(PartHolder __instance) => RcsOptimizer.MarkDirtyByComponent(__instance);

        [HarmonyPatch(typeof(Part), nameof(Part.DestroyPart), new[] { typeof(bool), typeof(bool), typeof(DestructionReason) })]
        [HarmonyPrefix]
        private static void Part_DestroyPart_Rcs_Prefix(Part __instance)
        {
            if (__instance != null && __instance.Rocket != null)
            {
                RcsOptimizer.MarkDirty(__instance.Rocket);
            }
        }

        [HarmonyPatch(typeof(RcsModule), "FixedUpdate")]
        [HarmonyPrefix]
        private static bool RcsModule_FixedUpdate_Prefix(RcsModule __instance)
        {
            bool partOpt = Main.Settings != null && Main.Settings.EnablePartModuleOptimization;
            bool coalesce = Main.Settings != null && Main.Settings.EnableRcsCoalescing;
            if (!partOpt && !coalesce)
            {
                return true;
            }

            if (coalesce && RcsOptimizer.IsFollower(__instance))
            {
                RcsOptimizer.SilenceRcsModule(__instance);
                __instance.enabled = false;
                return false;
            }

            bool rcsOn = __instance.Rocket != null &&
                         __instance.Rocket.arrowkeys != null &&
                         !(__instance.Rocket.arrowkeys.rcs is null) &&
                         __instance.Rocket.arrowkeys.rcs.Value;
            bool idle = !rcsOn ||
                        (Mathf.Abs(__instance.TurnAxis) < 0.01f && __instance.DirectionalAxis.sqrMagnitude < 0.01f);

            if (idle)
            {
                RcsOptimizer.SilenceRcsModule(__instance);
                if (coalesce && RcsOptimizer.IsTrackedLeader(__instance))
                {
                    __instance.enabled = false;
                }
                return false;
            }

            if (!coalesce || !RcsOptimizer.TryGetLeaderMultiplier(__instance, out int mult) || mult <= 1)
            {
                return true;
            }

            if (__instance.Rocket.rb2d == null || __instance.thrusters == null)
            {
                return true;
            }

            Transform tf = __instance.transform;
            Vector3 worldThrustPos3 = tf.TransformPoint(__instance.thrustPosition);
            Vector2 worldThrustPos = (Vector2)worldThrustPos3;
            Vector2 relPos = __instance.Rocket.rb2d.worldCenterOfMass - worldThrustPos;

            float firingCount = 0f;
            Vector2 totalDir = Vector2.zero;
            List<RcsModule.Thruster> thrusters = __instance.thrusters;

            for (int i = 0; i < thrusters.Count; i++)
            {
                RcsModule.Thruster t = thrusters[i];
                Vector2 worldNormal = Transform_Utility.TransformVectorUnscaled(tf, t.thrustNormal);
                bool firing = RcsTorqueThrust(__instance, worldNormal, relPos) | RcsDirectionThrust(__instance, worldNormal);
                if (firing)
                {
                    totalDir += worldNormal;
                    firingCount += 1f;
                    if (t.effect != null && t.effect.targetTime != null)
                    {
                        t.effect.targetTime.Value = 1f;
                    }
                }
                else if (t.effect != null && t.effect.targetTime != null)
                {
                    t.effect.targetTime.Value = 0f;
                }
            }

            if (totalDir != Vector2.zero)
            {
                __instance.Rocket.rb2d.AddForceAtPosition(
                    totalDir * (__instance.thrust * firingCount * 9.8f * mult),
                    worldThrustPos);
            }

            if (__instance.source != null && __instance.ISP > 0f)
            {
                __instance.source.SetMassFlow((double)(__instance.thrust * firingCount * mult / __instance.ISP));
            }

            return false;
        }

        [HarmonyPatch(typeof(DockingPortModule), "Start")]
        [HarmonyPostfix]
        private static void DockingPortModule_Start_Postfix(DockingPortModule __instance)
        {
            UpdateDockingPortEnabled(__instance);
        }

        [HarmonyPatch(typeof(DockingPortModule), "OnIsDockableChange", new[] { typeof(bool) })]
        [HarmonyPostfix]
        private static void DockingPortModule_OnIsDockableChange_Postfix(DockingPortModule __instance)
        {
            UpdateDockingPortEnabled(__instance);
        }

        [HarmonyPatch(typeof(DockingPortModule), "AddPort", new[] { typeof(DockingPortModule) })]
        [HarmonyPostfix]
        private static void DockingPortModule_AddPort_Postfix(DockingPortModule __instance)
        {
            UpdateDockingPortEnabled(__instance);
        }

        [HarmonyPatch(typeof(DockingPortModule), "RemovePort", new[] { typeof(DockingPortModule) })]
        [HarmonyPostfix]
        private static void DockingPortModule_RemovePort_Postfix(DockingPortModule __instance)
        {
            UpdateDockingPortEnabled(__instance);
        }

        private static void UpdateDockingPortEnabled(DockingPortModule port)
        {
            if (port == null || Main.Settings == null || !Main.Settings.EnablePartModuleOptimization)
            {
                return;
            }

            List<DockingPortModule> inRange = PortsInRangeRef(port);
            bool shouldRun = inRange != null && inRange.Count > 0;
            if (port.enabled != shouldRun)
            {
                port.enabled = shouldRun;
            }
        }

        [HarmonyPatch(typeof(DisableOnNoFlow), "Update")]
        [HarmonyPrefix]
        private static bool DisableOnNoFlow_Update_Prefix(DisableOnNoFlow __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnablePartModuleOptimization || __instance == null)
            {
                return true;
            }

            SubscriptionFlag flag = NoFlowSubs.GetOrCreateValue(__instance);
            if (!flag.Subscribed)
            {
                flag.Subscribed = true;
                Action wake = () =>
                {
                    if (__instance != null)
                    {
                        __instance.enabled = true;
                    }
                };

                if (__instance.on != null)
                {
                    __instance.on.OnChange += wake;
                }

                if (__instance.flowModule != null && __instance.flowModule.sources != null)
                {
                    FlowModule.Flow[] flows = __instance.flowModule.sources;
                    for (int i = 0; i < flows.Length; i++)
                    {
                        if (flows[i] != null && !(flows[i].state is null))
                        {
                            flows[i].state.OnChange += wake;
                        }
                    }
                }
            }

            if (GameManager.main == null || __instance.on == null || !__instance.on.Value)
            {
                PreviousFrameWasOnRef(__instance) = __instance.on != null && __instance.on.Value;
                __instance.enabled = false;
                return false;
            }

            if (__instance.flowModule != null && __instance.flowModule.sources != null)
            {
                FlowModule.Flow[] flows = __instance.flowModule.sources;
                bool allCanFlow = true;
                for (int i = 0; i < flows.Length; i++)
                {
                    FlowModule.Flow f = flows[i];
                    if (f == null || f.state is null)
                    {
                        continue;
                    }

                    FlowModule.FlowState st = f.state.Value;
                    if (st != FlowModule.FlowState.IsFlowing && st != FlowModule.FlowState.CanFlow)
                    {
                        allCanFlow = false;
                        break;
                    }
                }

                if (allCanFlow)
                {
                    PreviousFrameWasOnRef(__instance) = true;
                    __instance.enabled = false;
                    return false;
                }
            }

            return true;
        }

        [HarmonyPatch(typeof(WheelModule), "Update")]
        [HarmonyPrefix]
        private static bool WheelModule_Update_Prefix(WheelModule __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnablePartModuleOptimization || __instance == null)
            {
                return true;
            }

            SubscriptionFlag flag = WheelSubs.GetOrCreateValue(__instance);
            if (!flag.Subscribed)
            {
                flag.Subscribed = true;
                if (__instance.on != null)
                {
                    __instance.on.OnChange += () =>
                    {
                        if (__instance != null && __instance.on != null && __instance.on.Value)
                        {
                            __instance.enabled = true;
                        }
                    };
                }
            }

            if ((__instance.on == null || !__instance.on.Value) && Mathf.Abs(__instance.angularVelocity) < 0.0001f)
            {
                __instance.enabled = false;
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(WheelModule), "OnCollisionStay2D", new[] { typeof(Collision2D) })]
        [HarmonyPrefix]
        private static void WheelModule_OnCollisionStay2D_Prefix(WheelModule __instance)
        {
            if (__instance != null && !__instance.enabled)
            {
                __instance.enabled = true;
            }
        }

        [HarmonyPatch(typeof(FlowModule.Flow), "GetSourcesResourceAmount")]
        [HarmonyPrefix]
        private static bool Flow_GetSourcesResourceAmount_Prefix(FlowModule.Flow __instance, ref double __result)
        {
            if (Main.Settings == null || !Main.Settings.EnablePartModuleOptimization)
            {
                return true;
            }

            ResourceModule[] sources = __instance.sources;
            double sum = 0.0;
            for (int i = 0; i < sources.Length; i++)
            {
                sum += sources[i].ResourceAmount;
            }
            __result = sum;
            return false;
        }

        [HarmonyPatch(typeof(FlowModule.Flow), "GetSourcesResourceSpace")]
        [HarmonyPrefix]
        private static bool Flow_GetSourcesResourceSpace_Prefix(FlowModule.Flow __instance, ref double __result)
        {
            if (Main.Settings == null || !Main.Settings.EnablePartModuleOptimization)
            {
                return true;
            }

            ResourceModule[] sources = __instance.sources;
            double sum = 0.0;
            for (int i = 0; i < sources.Length; i++)
            {
                sum += sources[i].ResourceSpace;
            }
            __result = sum;
            return false;
        }

        [HarmonyPatch(typeof(Rocket), nameof(Rocket.GetSizeRadius))]
        [HarmonyPrefix]
        private static bool Rocket_GetSizeRadius_Prefix(Rocket __instance, ref float __result)
        {
            if (Main.Settings == null || !Main.Settings.EnablePartModuleOptimization)
            {
                return true;
            }

            float now = Time.time;
            if (now - RocketLastUpdateTimeRef(__instance) < 1f)
            {
                __result = RocketSizeRadiusRef(__instance);
                return false;
            }

            Vector2 com = __instance.rb2d.centerOfMass;
            List<Part> parts = __instance.partHolder.parts;
            float maxSqr = 0f;

            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (part == null)
                {
                    continue;
                }

                Vector2 pos = (Vector2)part.transform.localPosition +
                              part.centerOfMass.Value * part.orientation.orientation.Value;
                float sqr = (pos - com).sqrMagnitude;
                if (sqr > maxSqr)
                {
                    maxSqr = sqr;
                }
            }

            float radius = Mathf.Sqrt(maxSqr) + 3f;
            RocketSizeRadiusRef(__instance) = radius;
            RocketLastUpdateTimeRef(__instance) = now;
            __result = radius;
            return false;
        }

        [HarmonyPatch(typeof(BurnMark), "SetPropertyBlock", new[] { typeof(Action<MaterialPropertyBlock>) })]
        [HarmonyPrefix]
        private static bool BurnMark_SetPropertyBlock_Prefix(BurnMark __instance, Action<MaterialPropertyBlock> setData)
        {
            if (Main.Settings == null || !Main.Settings.EnableBurnMarkLeakFix)
            {
                return true;
            }

            if (BurnMarkMeshRefsField == null || MeshRefRendererField == null)
            {
                return true;
            }

            Array refs = BurnMarkMeshRefsField.GetValue(__instance) as Array;
            if (refs == null)
            {
                return false;
            }

            for (int i = 0; i < refs.Length; i++)
            {
                object entry = refs.GetValue(i);
                if (entry == null)
                {
                    continue;
                }

                MeshRenderer mr = MeshRefRendererField.GetValue(entry) as MeshRenderer;
                if (mr == null)
                {
                    continue;
                }

                // Use sharedMaterials.Length instead of Renderer.materials.Length to avoid cloning Material instances.
                int subCount = mr.sharedMaterials.Length;
                for (int s = 0; s < subCount; s++)
                {
                    SharedBurnMpb.Clear();
                    if (mr.HasPropertyBlock())
                    {
                        mr.GetPropertyBlock(SharedBurnMpb, s);
                    }
                    setData?.Invoke(SharedBurnMpb);
                    mr.SetPropertyBlock(SharedBurnMpb, s);
                }
            }

            return false;
        }

        [HarmonyPatch(typeof(BurnMark), "CreateTexture")]
        [HarmonyPrefix]
        private static bool BurnMark_CreateTexture_Prefix(BurnMark __instance, object __0, ref bool __result)
        {
            if (Main.Settings == null || !Main.Settings.EnableBurnMarkLeakFix ||
                __0 == null || BoundsXMinField == null || BoundsXMaxField == null)
            {
                return true;
            }

            float xMin = (float)BoundsXMinField.GetValue(__0);
            float xMax = (float)BoundsXMaxField.GetValue(__0);
            int width = (int)((xMax - xMin) * 6f);
            if (width > 0)
            {
                return true;
            }

            Texture2D existing = BurnMarkOffsetTextureRef(__instance);
            if (existing != null)
            {
                UnityEngine.Object.Destroy(existing);
                BurnMarkOffsetTextureRef(__instance) = null;
            }

            // Suppress vanilla Debug.LogError spam on zero-width clipped parts.
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(BurnManager), nameof(BurnManager.ApplyBurnMarks))]
        [HarmonyPrefix]
        private static bool BurnManager_ApplyBurnMarks_Prefix(int frameIndex)
        {
            if (Main.Settings != null && Main.Settings.EnableAeroOptimization && (frameIndex & 3) != 0)
            {
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(FlameModule), "Update")]
        [HarmonyPrefix]
        private static bool FlameModule_Update_Prefix(FlameModule __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnableFlameThrottle)
            {
                return true;
            }

            const float interval = 0.05f;
            FlameThrottleState state = FlameStates.GetOrCreateValue(__instance);
            float now = Time.unscaledTime;

            if (!state.Initialized)
            {
                state.Initialized = true;
                state.NextUpdateTime = now + ((__instance.GetInstanceID() & 7) * (interval / 8f));
                state.LastThrottle = __instance.throttle;
                state.LastVacuum = __instance.vacuum;
                return true;
            }

            if (now < state.NextUpdateTime &&
                Mathf.Abs(__instance.throttle - state.LastThrottle) < 0.02f &&
                Mathf.Abs(__instance.vacuum - state.LastVacuum) < 0.02f)
            {
                return false;
            }

            state.NextUpdateTime = now + interval;
            state.LastThrottle = __instance.throttle;
            state.LastVacuum = __instance.vacuum;
            return true;
        }

        [HarmonyPatch(typeof(FlameRandomizer), "Update")]
        [HarmonyPrefix]
        private static bool FlameRandomizer_Update_Prefix(FlameRandomizer __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnableFlameThrottle)
            {
                return true;
            }

            const float interval = 0.05f;
            RandomizerThrottleState state = RandomizerStates.GetOrCreateValue(__instance);
            float now = Time.unscaledTime;

            if (!state.Initialized)
            {
                state.Initialized = true;
                state.NextUpdateTime = now + ((__instance.GetInstanceID() & 7) * (interval / 8f));
                return true;
            }

            if (now < state.NextUpdateTime)
            {
                return false;
            }

            state.NextUpdateTime = now + interval;
            return true;
        }
    }
}
