using System;
using HarmonyLib;
using ModLoader;
using UnityEngine;
using ModConsole = ModLoader.IO.Console;
using UnityObject = UnityEngine.Object;

namespace Chlorine
{
    /// <summary>
    /// Entry point for Chlorine Optimizer v1.0.0.
    /// </summary>
    public class Main : Mod
    {
        public static ChlorineSettings Settings { get; private set; }
        public static ChlorineManager Manager { get; private set; }

        private Harmony _harmony;

        public override string ModNameID => "daniswastaken.chlorine";
        public override string DisplayName => "Chlorine";
        public override string Author => "daniswastaken";
        public override string MinimumGameVersionNecessary => "1.6.00.16";
        public override string ModVersion => "1.0.0";
        public override string Description =>
            "High-performance optimization and anti-aliasing mod for Spaceflight Simulator: stacked-RCS coalescing, true Behaviour sleeping, Box2D collider culling with preserved vanilla inertia, mesh deduplication & batching, aero surface caching, iGPU pass reduction, and hardware MSAA + FXAA control.";

        public override void Early_Load()
        {
            Settings = ChlorineSettings.Load(ModFolder);
            _harmony = new Harmony(ModNameID);
            _harmony.PatchAll();
            Debug.Log($"[Chlorine] Harmony patches applied (v{ModVersion}).");
        }

        public override void Load()
        {
            if (Settings == null)
            {
                Settings = ChlorineSettings.Load(ModFolder);
            }

            GameObject go = new GameObject("Chlorine_Manager");
            UnityObject.DontDestroyOnLoad(go);
            Manager = go.AddComponent<ChlorineManager>();
            Manager.Initialize(ModFolder);

            ModConsole.commands.Add(HandleConsoleCommand);
            Debug.Log($"[Chlorine] v{ModVersion} initialized. Press F8 to toggle debug HUD or type 'chlorine help' in F1 console.");
        }

        private bool HandleConsoleCommand(string rawInput)
        {
            if (string.IsNullOrWhiteSpace(rawInput))
            {
                return false;
            }

            string trimmed = rawInput.Trim();
            if (!trimmed.Equals("chlorine", StringComparison.OrdinalIgnoreCase) &&
                !trimmed.StartsWith("chlorine ", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string[] parts = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 || parts[1].Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                ModConsole.main.WriteText(
                    "[Chlorine] Commands: chlorine status | chlorine profile | chlorine hud | chlorine rebuild | chlorine msaa <0|2|4|8> | chlorine toggle <mesh|buildmesh|phys|sleep|mass|aero|reentry|parts|rcs|build|burn|flame|ui|gpu|post|fxaa|prof|autolog>");
                return true;
            }

            string sub = parts[1].ToLowerInvariant();
            switch (sub)
            {
                case "status":
                {
                    int src = MeshBatcher.TotalSourceRenderers;
                    int batched = MeshBatcher.TotalBatchedRenderers;
                    int combined = MeshBatcher.TotalCombinedMeshes;
                    int after = (src - batched) + combined;
                    ModConsole.main.WriteText(
                        $"[Chlorine v{ModVersion}] FPS={Manager.SmoothedFps:F1} ({Manager.SmoothedFrameMs:F2} ms) | Renderers: {src}->{after} ({batched}->{combined}, dedup={MeshBatcher.TotalDeduplicatedRenderers}) | " +
                        $"Cols={ChlorineProfiler.TotalColliders}->{ChlorineProfiler.ActiveColliders}(sleep={ChlorineProfiler.SleepingColliders}) | RCS={ChlorineProfiler.TotalRcsModules}->{ChlorineProfiler.ActiveRcsLeaders} | " +
                        $"Phys={Settings.EnablePhysicsOptimization}, Slp={Settings.EnableAirborneColliderSleep}, Mesh={Settings.EnableWorldMeshBatching}, Aero={Settings.EnableAeroOptimization}, GPU={Settings.EnableGpuOptimization}, AA={UiPatches.GetAaSummary()}");
                    return true;
                }

                case "profile":
                    ModConsole.main.WriteText(ChlorineProfiler.GetProfileReport());
                    return true;

                case "hud":
                    Settings.ShowStatsOverlay = !Settings.ShowStatsOverlay;
                    Settings.Save(ModFolder);
                    ModConsole.main.WriteText($"[Chlorine] HUD={(Settings.ShowStatsOverlay ? "ON" : "OFF")}.");
                    return true;

                case "rebuild":
                    RcsOptimizer.MarkAllDirty();
                    MeshBatcher.MarkAllDirty();
                    Physics2DOptimizer.MarkAllDirty();
                    ModConsole.main.WriteText("[Chlorine] Queued RCS, mesh batch & collider rebuild.");
                    return true;

                case "msaa":
                {
                    if (parts.Length < 3 || !int.TryParse(parts[2], out int requestedMsaa))
                    {
                        ModConsole.main.WriteText($"[Chlorine] Usage: chlorine msaa <0|2|4|8> (current={Settings.MsaaSamples}x, AA={UiPatches.GetAaSummary()})");
                        return true;
                    }

                    Settings.MsaaSamples = UiPatches.NormalizeMsaaSamples(requestedMsaa);
                    Settings.Save(ModFolder);
                    UiPatches.ApplyAllGpuOptimizations();
                    ModConsole.main.WriteText($"[Chlorine] MSAA={Settings.MsaaSamples}x (AA={UiPatches.GetAaSummary()}).");
                    return true;
                }

                case "toggle":
                    if (parts.Length < 3)
                    {
                        ModConsole.main.WriteText("[Chlorine] Usage: chlorine toggle <mesh|buildmesh|phys|sleep|mass|aero|reentry|parts|rcs|build|burn|flame|ui|gpu|post|fxaa|prof|autolog>");
                        return true;
                    }
                    return ToggleOption(parts[2].ToLowerInvariant());

                default:
                    ModConsole.main.WriteText("[Chlorine] Unknown subcommand. Run 'chlorine help'.");
                    return true;
            }
        }

        private bool ToggleOption(string key)
        {
            bool newValue;
            switch (key)
            {
                case "mesh":
                    Settings.EnableWorldMeshBatching = !Settings.EnableWorldMeshBatching;
                    newValue = Settings.EnableWorldMeshBatching;
                    MeshBatcher.MarkAllDirty();
                    break;
                case "buildmesh":
                    Settings.EnableBuildMeshBatching = !Settings.EnableBuildMeshBatching;
                    newValue = Settings.EnableBuildMeshBatching;
                    MeshBatcher.MarkAllDirty();
                    break;
                case "phys":
                    Settings.EnablePhysicsOptimization = !Settings.EnablePhysicsOptimization;
                    newValue = Settings.EnablePhysicsOptimization;
                    Manager.ApplyPhysicsSettings();
                    Physics2DOptimizer.MarkAllDirty();
                    break;
                case "sleep":
                    Settings.EnableAirborneColliderSleep = false;
                    Settings.Save(ModFolder);
                    ModConsole.main.WriteText("[Chlorine] Airborne collider sleep is disabled to preserve vanilla Box2D inertia.");
                    return true;
                case "mass":
                    Settings.EnableMassAndFuelOptimization = !Settings.EnableMassAndFuelOptimization;
                    newValue = Settings.EnableMassAndFuelOptimization;
                    break;
                case "aero":
                    Settings.EnableAeroOptimization = !Settings.EnableAeroOptimization;
                    newValue = Settings.EnableAeroOptimization;
                    break;
                case "reentry":
                    Settings.EnableReentryMeshThrottle = !Settings.EnableReentryMeshThrottle;
                    newValue = Settings.EnableReentryMeshThrottle;
                    break;
                case "parts":
                    Settings.EnablePartModuleOptimization = !Settings.EnablePartModuleOptimization;
                    newValue = Settings.EnablePartModuleOptimization;
                    break;
                case "rcs":
                    Settings.EnableRcsCoalescing = !Settings.EnableRcsCoalescing;
                    newValue = Settings.EnableRcsCoalescing;
                    RcsOptimizer.MarkAllDirty();
                    break;
                case "build":
                    Settings.EnableBuildGridOptimization = !Settings.EnableBuildGridOptimization;
                    newValue = Settings.EnableBuildGridOptimization;
                    break;
                case "burn":
                    Settings.EnableBurnMarkLeakFix = !Settings.EnableBurnMarkLeakFix;
                    newValue = Settings.EnableBurnMarkLeakFix;
                    break;
                case "flame":
                    Settings.EnableFlameThrottle = !Settings.EnableFlameThrottle;
                    newValue = Settings.EnableFlameThrottle;
                    break;
                case "ui":
                    Settings.EnableUiOptimization = !Settings.EnableUiOptimization;
                    newValue = Settings.EnableUiOptimization;
                    break;
                case "gpu":
                    Settings.EnableGpuOptimization = !Settings.EnableGpuOptimization;
                    newValue = Settings.EnableGpuOptimization;
                    UiPatches.ApplyAllGpuOptimizations();
                    break;
                case "post":
                    Settings.EnableFastPostProcess = !Settings.EnableFastPostProcess;
                    newValue = Settings.EnableFastPostProcess;
                    UiPatches.ApplyAllGpuOptimizations();
                    break;
                case "fxaa":
                    Settings.DisableFxaa = !Settings.DisableFxaa;
                    Settings.Save(ModFolder);
                    UiPatches.ApplyAllGpuOptimizations();
                    ModConsole.main.WriteText($"[Chlorine] fxaa={(!Settings.DisableFxaa ? "ON" : "OFF")} (AA={UiPatches.GetAaSummary()}).");
                    return true;
                case "prof":
                    Settings.EnableProfiler = !Settings.EnableProfiler;
                    newValue = Settings.EnableProfiler;
                    break;
                case "autolog":
                    Settings.EnableAutoProfileLog = !Settings.EnableAutoProfileLog;
                    newValue = Settings.EnableAutoProfileLog;
                    break;
                default:
                    ModConsole.main.WriteText("[Chlorine] Unknown toggle key.");
                    return true;
            }

            Settings.Save(ModFolder);
            ModConsole.main.WriteText($"[Chlorine] {key}={(newValue ? "ON" : "OFF")}.");
            return true;
        }
    }
}
