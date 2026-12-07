using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.World;
using UnityEngine;

namespace Chlorine
{
    /// <summary>
    /// Optimizes per-FixedUpdate mass recalculation, throttles redundant Rigidbody2D mass/CoM writes
    /// during smooth fuel burn, and fast-paths empty fuel pipe flows.
    /// </summary>
    [HarmonyPatch]
    internal static class MassAndFuelPatches
    {
        private sealed class MassCache
        {
            public bool StructureDirty = true;
            public int LastPartCount = -1;
            public float StaticMass;
            public Vector2 StaticWeightedPos;
            public Part[] DynamicParts = Array.Empty<Part>();
        }

        private sealed class LastRbMassState
        {
            public float LastMass;
            public Vector2 LastCom;
            public bool ForceNext = true;
        }

        private static readonly ConditionalWeakTable<Mass_Calculator, MassCache> MassCaches =
            new ConditionalWeakTable<Mass_Calculator, MassCache>();

        private static readonly ConditionalWeakTable<Rocket, LastRbMassState> RbMassStates =
            new ConditionalWeakTable<Rocket, LastRbMassState>();

        private static readonly AccessTools.FieldRef<Mass_Calculator, bool> MassDirtyRef =
            AccessTools.FieldRefAccess<Mass_Calculator, bool>("dirty");

        private static readonly AccessTools.FieldRef<Mass_Calculator, float> MassValueRef =
            AccessTools.FieldRefAccess<Mass_Calculator, float>("mass");

        private static readonly AccessTools.FieldRef<Mass_Calculator, Vector2> MassComRef =
            AccessTools.FieldRefAccess<Mass_Calculator, Vector2>("centerOfMass");

        [HarmonyPatch(typeof(Mass_Calculator), "Calculate")]
        [HarmonyPrefix]
        private static bool Mass_Calculator_Calculate_Prefix(Mass_Calculator __instance, out long __state)
        {
            if (!MassDirtyRef(__instance))
            {
                __state = 0L;
                return false;
            }

            __state = ChlorineProfiler.BeginSample();

            if (Main.Settings == null || !Main.Settings.EnableMassAndFuelOptimization || __instance.partHolder == null)
            {
                return true;
            }

            List<Part> parts = __instance.partHolder.parts;
            MassCache cache = MassCaches.GetOrCreateValue(__instance);

            if (cache.StructureDirty || cache.LastPartCount != parts.Count)
            {
                RebuildMassCache(parts, cache);
            }

            float totalMass = cache.StaticMass;
            Vector2 weightedPos = cache.StaticWeightedPos;

            Part[] dyn = cache.DynamicParts;
            for (int i = 0; i < dyn.Length; i++)
            {
                Part part = dyn[i];
                if (part == null)
                {
                    continue;
                }

                float m = part.mass.Value;
                Vector2 pos = part.Position + part.centerOfMass.Value * part.orientation.orientation.Value;
                totalMass += m;
                weightedPos += pos * m;
            }

            MassValueRef(__instance) = totalMass;
            MassComRef(__instance) = totalMass > 0f ? weightedPos / totalMass : Vector2.zero;
            MassDirtyRef(__instance) = false;
            return false;
        }

        [HarmonyPatch(typeof(Mass_Calculator), "Calculate")]
        [HarmonyPostfix]
        private static void Mass_Calculator_Calculate_Postfix(long __state)
        {
            ChlorineProfiler.EndMass(__state);
        }

        [HarmonyPatch(typeof(Rocket), "UpdateMass")]
        [HarmonyPrefix]
        private static bool Rocket_UpdateMass_Prefix(Rocket __instance, out long __state)
        {
            __state = ChlorineProfiler.BeginSample();

            if (Main.Settings == null || !Main.Settings.EnableMassAndFuelOptimization ||
                __instance.rb2d == null || __instance.mass == null)
            {
                return true;
            }

            float m = __instance.mass.GetMass();
            Vector2 com = __instance.mass.GetCenterOfMass();

            LastRbMassState state = RbMassStates.GetOrCreateValue(__instance);
            float massEps = Mathf.Max(0.05f, state.LastMass * 0.001f);

            if (!state.ForceNext &&
                Mathf.Abs(m - state.LastMass) < massEps &&
                (com - state.LastCom).sqrMagnitude < 0.000025f)
            {
                return false;
            }

            __instance.rb2d.mass = m;
            __instance.rb2d.centerOfMass = com;
            Physics2DOptimizer.ApplyPreservedInertia(__instance);
            state.LastMass = m;
            state.LastCom = com;
            state.ForceNext = false;
            return false;
        }

        [HarmonyPatch(typeof(Rocket), "UpdateMass")]
        [HarmonyPostfix]
        private static void Rocket_UpdateMass_Postfix(Rocket __instance, long __state)
        {
            if (Main.Settings == null || !Main.Settings.EnableMassAndFuelOptimization)
            {
                Physics2DOptimizer.ApplyPreservedInertia(__instance);
            }
            ChlorineProfiler.EndMass(__state);
        }

        [HarmonyPatch(typeof(Rocket), nameof(Rocket.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void Rocket_SetParts_Postfix(Rocket __instance)
        {
            if (__instance == null)
            {
                return;
            }

            RbMassStates.GetOrCreateValue(__instance).ForceNext = true;
            if (__instance.mass != null)
            {
                MassCaches.GetOrCreateValue(__instance.mass).StructureDirty = true;
            }
        }

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.AddParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_AddParts_Postfix(PartHolder __instance) => MarkHolderMassDirty(__instance);

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.RemoveParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_RemoveParts_Postfix(PartHolder __instance) => MarkHolderMassDirty(__instance);

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void PartHolder_SetParts_Postfix(PartHolder __instance) => MarkHolderMassDirty(__instance);

        [HarmonyPatch(typeof(PartHolder), nameof(PartHolder.ClearParts))]
        [HarmonyPostfix]
        private static void PartHolder_ClearParts_Postfix(PartHolder __instance) => MarkHolderMassDirty(__instance);

        [HarmonyPatch(typeof(FuelPipeModule), nameof(FuelPipeModule.FixedUpdate_FuelPipeFlow), new[] { typeof(List<(ResourceModule[], ResourceModule)>) })]
        [HarmonyPrefix]
        private static bool FuelPipeModule_FixedUpdate_Prefix(List<(ResourceModule[], ResourceModule)> flows)
        {
            if (Main.Settings != null && Main.Settings.EnableMassAndFuelOptimization &&
                (flows == null || flows.Count == 0))
            {
                return false;
            }

            return true;
        }

        private static void MarkHolderMassDirty(PartHolder holder)
        {
            if (holder == null)
            {
                return;
            }

            Mass_Calculator mc = holder.GetComponent<Mass_Calculator>();
            if (mc == null)
            {
                mc = holder.GetComponentInParent<Mass_Calculator>();
            }
            if (mc != null)
            {
                MassCaches.GetOrCreateValue(mc).StructureDirty = true;
            }
        }

        private static void RebuildMassCache(List<Part> parts, MassCache cache)
        {
            float staticMass = 0f;
            Vector2 staticWeightedPos = Vector2.zero;
            List<Part> dynList = new List<Part>(Mathf.Max(8, parts.Count / 4));

            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (part == null)
                {
                    continue;
                }

                if (part.HasModule<ResourceModule>())
                {
                    dynList.Add(part);
                }
                else
                {
                    float m = part.mass.Value;
                    Vector2 pos = part.Position + part.centerOfMass.Value * part.orientation.orientation.Value;
                    staticMass += m;
                    staticWeightedPos += pos * m;
                }
            }

            cache.StaticMass = staticMass;
            cache.StaticWeightedPos = staticWeightedPos;
            cache.DynamicParts = dynList.ToArray();
            cache.LastPartCount = parts.Count;
            cache.StructureDirty = false;
        }
    }
}
