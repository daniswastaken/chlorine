using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SFS;
using SFS.Cameras;
using SFS.World;
using TranslucentImage;
using UnityEngine;
using _Game.Drawers;
using UnityObject = UnityEngine.Object;

namespace Chlorine
{
    /// <summary>
    /// Eliminates integrated-GPU full-screen blit bottlenecks and per-frame UI churn:
    /// 1) Pulses TranslucentImageSource downsampled blur at 2 Hz instead of continuous RT blits every frame.
    /// 2) Generation-skips TranslucentImage.LateUpdate when the blurred screen texture has not changed.
    /// 3) Configures hardware MSAA and decoupled FXAA respecting SFS video settings (plus optional SFS.PostProcessing bypass).
    /// 4) Throttles LocationDrawer / WorldView.UpdatePostProcessing and sleeps idle FuelTransferDrawer / GameSelector / StageUI.
    /// 5) Caps WorldParticle maxParticles to avoid massive transparent smoke overdraw.
    /// </summary>
    [HarmonyPatch]
    public static class UiPatches
    {
        private sealed class StageUiState
        {
            public float LastHolderY;
            public int LastPartCount;
            public bool Initialized;
        }

        private sealed class TranslucentGenState
        {
            public int LastGen = -1;
        }

        private sealed class FuelDrawerState
        {
            public bool WasEmpty;
        }

        private struct BlurOrigSettings
        {
            public float MaxUpdateRate;
            public int Downsample;
            public int Iteration;
        }

        private static readonly AccessTools.FieldRef<TranslucentImageSource, int> BlurDownsampleRef =
            AccessTools.FieldRefAccess<TranslucentImageSource, int>("downsample");

        private static readonly AccessTools.FieldRef<TranslucentImageSource, int> BlurIterationRef =
            AccessTools.FieldRefAccess<TranslucentImageSource, int>("iteration");

        private static readonly AccessTools.FieldRef<TranslucentImageSource, float> BlurLastUpdateRef =
            AccessTools.FieldRefAccess<TranslucentImageSource, float>("lastUpdate");

        private static readonly AccessTools.FieldRef<FuelTransferDrawer, Local_Resources> FuelResourcesRef =
            AccessTools.FieldRefAccess<FuelTransferDrawer, Local_Resources>("resources");

        private static readonly ConditionalWeakTable<StageUI, StageUiState> StageStates =
            new ConditionalWeakTable<StageUI, StageUiState>();

        private static readonly ConditionalWeakTable<TranslucentImage.TranslucentImage, TranslucentGenState> TranslucentGenStates =
            new ConditionalWeakTable<TranslucentImage.TranslucentImage, TranslucentGenState>();

        private static readonly ConditionalWeakTable<FuelTransferDrawer, FuelDrawerState> FuelDrawerStates =
            new ConditionalWeakTable<FuelTransferDrawer, FuelDrawerState>();

        private static readonly Dictionary<TranslucentImageSource, BlurOrigSettings> BlurOrigins =
            new Dictionary<TranslucentImageSource, BlurOrigSettings>();

        private static readonly List<TranslucentImageSource> TrackedBlurSources = new List<TranslucentImageSource>();

        private static float _nextFlightInfoUpdate;
        private static float _nextLocationUpdate;
        private static float _nextPostProcessEval;
        private static float _nextBlurPulseTime;
        private static bool _blurPulseActive;
        private static int _blurGeneration;
        private static bool _capturedOrigAntiAliasing;
        private static int _origAntiAliasing;

        public static int NormalizeMsaaSamples(int value)
        {
            if (value <= 0)
            {
                return 0;
            }
            if (value <= 2)
            {
                return 2;
            }
            if (value <= 4)
            {
                return 4;
            }
            return 8;
        }

        public static bool IsFxaaWanted()
        {
            if (Main.Settings != null && Main.Settings.DisableFxaa)
            {
                return false;
            }

            if (VideoSettingsPC.main != null &&
                VideoSettingsPC.main.settings != null &&
                !VideoSettingsPC.main.settings.FXAA)
            {
                return false;
            }

            return true;
        }

        public static string GetAaSummary()
        {
            int msaa = Main.Settings != null ? NormalizeMsaaSamples(Main.Settings.MsaaSamples) : 0;
            bool fxaa = IsFxaaWanted();
            if (msaa > 0 && fxaa)
            {
                return $"MSAA{msaa}+FXAA";
            }
            if (msaa > 0)
            {
                return $"MSAA{msaa}";
            }
            return fxaa ? "FXAA" : "OFF";
        }

        public static void ApplyAntiAliasingSettings()
        {
            if (!_capturedOrigAntiAliasing)
            {
                _origAntiAliasing = QualitySettings.antiAliasing;
                _capturedOrigAntiAliasing = true;
            }

            int msaa = Main.Settings != null ? NormalizeMsaaSamples(Main.Settings.MsaaSamples) : 0;
            QualitySettings.antiAliasing = msaa;

            Camera[] cameras = UnityObject.FindObjectsByType<Camera>(FindObjectsSortMode.None);
            for (int i = 0; i < cameras.Length; i++)
            {
                if (cameras[i] != null)
                {
                    cameras[i].allowMSAA = msaa > 0;
                }
            }

            bool wantFxaa = IsFxaaWanted();
            FXAA[] fxaas = UnityObject.FindObjectsByType<FXAA>(FindObjectsSortMode.None);
            for (int i = 0; i < fxaas.Length; i++)
            {
                if (fxaas[i] != null)
                {
                    fxaas[i].enabled = wantFxaa;
                }
            }
        }

        public static void OnSceneChanged()
        {
            _nextBlurPulseTime = 0f;
            _blurPulseActive = true;
            _blurGeneration++;
            ApplyAllGpuOptimizations();
        }

        public static void ApplyAllGpuOptimizations()
        {
            ChlorineSettings settings = Main.Settings;
            bool gpuOpt = settings != null && settings.EnableGpuOptimization;
            bool fastPost = settings != null && settings.EnableFastPostProcess;

            TrackedBlurSources.Clear();
            TranslucentImageSource[] sources = UnityObject.FindObjectsByType<TranslucentImageSource>(FindObjectsSortMode.None);
            for (int i = 0; i < sources.Length; i++)
            {
                ApplyToSource(sources[i], gpuOpt);
            }

            ApplyAntiAliasingSettings();

            PostProcessing[] pps = UnityObject.FindObjectsByType<PostProcessing>(FindObjectsSortMode.None);
            for (int i = 0; i < pps.Length; i++)
            {
                if (pps[i] != null)
                {
                    pps[i].enabled = !fastPost;
                }
            }
        }

        public static void RestoreGpuOnDestroy()
        {
            if (_capturedOrigAntiAliasing)
            {
                QualitySettings.antiAliasing = _origAntiAliasing;
            }

            TranslucentImageSource[] sources = UnityObject.FindObjectsByType<TranslucentImageSource>(FindObjectsSortMode.None);
            for (int i = 0; i < sources.Length; i++)
            {
                ApplyToSource(sources[i], enable: false);
                if (sources[i] != null)
                {
                    sources[i].enabled = true;
                }
            }

            FXAA[] fxaas = UnityObject.FindObjectsByType<FXAA>(FindObjectsSortMode.None);
            for (int i = 0; i < fxaas.Length; i++)
            {
                if (fxaas[i] != null)
                {
                    fxaas[i].enabled = true;
                }
            }

            PostProcessing[] pps = UnityObject.FindObjectsByType<PostProcessing>(FindObjectsSortMode.None);
            for (int i = 0; i < pps.Length; i++)
            {
                if (pps[i] != null)
                {
                    pps[i].enabled = true;
                }
            }
        }

        public static void LateUpdateGpuPulse()
        {
            bool gpuOpt = Main.Settings != null && Main.Settings.EnableGpuOptimization;
            if (!gpuOpt)
            {
                for (int i = TrackedBlurSources.Count - 1; i >= 0; i--)
                {
                    TranslucentImageSource src = TrackedBlurSources[i];
                    if (src == null)
                    {
                        TrackedBlurSources.RemoveAt(i);
                        continue;
                    }
                    if (!src.enabled)
                    {
                        src.enabled = true;
                    }
                }
                _blurPulseActive = false;
                return;
            }

            float now = Time.unscaledTime;
            if (now < _nextBlurPulseTime)
            {
                return;
            }

            _nextBlurPulseTime = now + 0.5f;
            _blurPulseActive = true;

            for (int i = TrackedBlurSources.Count - 1; i >= 0; i--)
            {
                TranslucentImageSource src = TrackedBlurSources[i];
                if (src == null)
                {
                    TrackedBlurSources.RemoveAt(i);
                    continue;
                }

                BlurLastUpdateRef(src) = -10f;
                if (!src.enabled)
                {
                    src.enabled = true;
                }
            }
        }

        public static void EndOfFrameGpuPulse()
        {
            if (!_blurPulseActive || Main.Settings == null || !Main.Settings.EnableGpuOptimization)
            {
                return;
            }

            _blurPulseActive = false;
            for (int i = TrackedBlurSources.Count - 1; i >= 0; i--)
            {
                TranslucentImageSource src = TrackedBlurSources[i];
                if (src == null)
                {
                    TrackedBlurSources.RemoveAt(i);
                    continue;
                }

                if (src.BlurredScreen != null && src.enabled)
                {
                    src.enabled = false;
                }
            }
        }

        private static void ApplyToSource(TranslucentImageSource src, bool enable)
        {
            if (src == null)
            {
                return;
            }

            if (!TrackedBlurSources.Contains(src))
            {
                TrackedBlurSources.Add(src);
            }

            if (!BlurOrigins.TryGetValue(src, out BlurOrigSettings orig))
            {
                orig = new BlurOrigSettings
                {
                    MaxUpdateRate = src.maxUpdateRate,
                    Downsample = BlurDownsampleRef(src),
                    Iteration = BlurIterationRef(src)
                };
                BlurOrigins[src] = orig;
            }

            if (enable)
            {
                BlurDownsampleRef(src) = Mathf.Max(orig.Downsample, 2);
                BlurIterationRef(src) = Mathf.Min(orig.Iteration, 2);
                src.maxUpdateRate = orig.MaxUpdateRate > 0f && orig.MaxUpdateRate < 2f ? orig.MaxUpdateRate : 2f;
                src.enabled = true;
                _nextBlurPulseTime = 0f;
                _blurPulseActive = true;
            }
            else
            {
                BlurDownsampleRef(src) = orig.Downsample;
                BlurIterationRef(src) = orig.Iteration;
                src.maxUpdateRate = orig.MaxUpdateRate;
                src.enabled = true;
            }
        }

        [HarmonyPatch(typeof(TranslucentImageSource), "Start")]
        [HarmonyPostfix]
        private static void TranslucentImageSource_Start_Postfix(TranslucentImageSource __instance)
        {
            if (Main.Settings != null)
            {
                ApplyToSource(__instance, Main.Settings.EnableGpuOptimization);
            }
        }

        [HarmonyPatch(typeof(TranslucentImageSource), "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) })]
        [HarmonyPostfix]
        private static void TranslucentImageSource_OnRenderImage_Postfix()
        {
            _blurGeneration++;
        }

        [HarmonyPatch(typeof(TranslucentImage.TranslucentImage), "LateUpdate")]
        [HarmonyPrefix]
        private static bool TranslucentImage_LateUpdate_Prefix(TranslucentImage.TranslucentImage __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnableGpuOptimization)
            {
                return true;
            }

            TranslucentGenState st = TranslucentGenStates.GetOrCreateValue(__instance);
            if (_blurGeneration > 0 && st.LastGen == _blurGeneration)
            {
                return false;
            }

            st.LastGen = _blurGeneration;
            return true;
        }

        [HarmonyPatch(typeof(FXAA), "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) })]
        [HarmonyPrefix]
        private static bool FXAA_OnRenderImage_Prefix(FXAA __instance, RenderTexture source, RenderTexture destination)
        {
            if (!IsFxaaWanted())
            {
                Graphics.Blit(source, destination);
                if (__instance != null)
                {
                    __instance.enabled = false;
                }
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(VideoSettingsPC), "AntiAliasingDropdownChanged", new[] { typeof(int) })]
        [HarmonyPostfix]
        private static void VideoSettingsPC_AntiAliasingDropdownChanged_Postfix()
        {
            ApplyAntiAliasingSettings();
        }

        [HarmonyPatch(typeof(VideoSettingsPC), "Apply")]
        [HarmonyPostfix]
        private static void VideoSettingsPC_Apply_Postfix()
        {
            ApplyAntiAliasingSettings();
        }

        [HarmonyPatch(typeof(CameraManager), "Start")]
        [HarmonyPostfix]
        private static void CameraManager_Start_Postfix()
        {
            ApplyAntiAliasingSettings();
        }

        [HarmonyPatch(typeof(FlightInfoDrawer), "Update")]
        [HarmonyPrefix]
        private static bool FlightInfoDrawer_Update_Prefix()
        {
            if (Main.Settings == null || !Main.Settings.EnableUiOptimization)
            {
                return true;
            }

            float now = Time.unscaledTime;
            if (now < _nextFlightInfoUpdate)
            {
                return false;
            }

            _nextFlightInfoUpdate = now + 0.1f;
            return true;
        }

        [HarmonyPatch(typeof(LocationDrawer), "Update")]
        [HarmonyPrefix]
        private static bool LocationDrawer_Update_Prefix()
        {
            if (Main.Settings == null || !Main.Settings.EnableUiOptimization)
            {
                return true;
            }

            float now = Time.unscaledTime;
            if (now < _nextLocationUpdate)
            {
                return false;
            }

            _nextLocationUpdate = now + 0.066f;
            return true;
        }

        [HarmonyPatch(typeof(FuelTransferDrawer), "LateUpdate")]
        [HarmonyPrefix]
        private static bool FuelTransferDrawer_LateUpdate_Prefix(FuelTransferDrawer __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnableUiOptimization)
            {
                return true;
            }

            Local_Resources localRes = FuelResourcesRef(__instance);
            SFS.World.Resources res = !(localRes is null) ? localRes.Value : null;
            bool isEmpty = res == null || res.transfers == null || res.transfers.Count == 0;

            FuelDrawerState st = FuelDrawerStates.GetOrCreateValue(__instance);
            if (isEmpty && st.WasEmpty)
            {
                return false;
            }

            st.WasEmpty = isEmpty;
            return true;
        }

        [HarmonyPatch(typeof(GameSelector), "LateUpdate")]
        [HarmonyPrefix]
        private static bool GameSelector_LateUpdate_Prefix(GameSelector __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnableUiOptimization)
            {
                return true;
            }

            bool noSelection = __instance.selected is null || __instance.selected.Value == null;
            bool menuClosed = __instance.menuHolder == null || !__instance.menuHolder.gameObject.activeSelf;
            if (noSelection && menuClosed)
            {
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(WorldView), "UpdatePostProcessing")]
        [HarmonyPrefix]
        private static bool WorldView_UpdatePostProcessing_Prefix()
        {
            if (Main.Settings == null || !Main.Settings.EnableUiOptimization)
            {
                return true;
            }

            float now = Time.unscaledTime;
            if (now < _nextPostProcessEval)
            {
                return false;
            }

            _nextPostProcessEval = now + 0.05f;
            return true;
        }

        [HarmonyPatch(typeof(StageUI), "Update")]
        [HarmonyPrefix]
        private static bool StageUI_Update_Prefix(StageUI __instance)
        {
            if (Main.Settings == null || !Main.Settings.EnableUiOptimization || __instance.iconsHolder == null)
            {
                return true;
            }

            StageUiState state = StageStates.GetOrCreateValue(__instance);
            int partCount = __instance.stage != null ? __instance.stage.PartCount : 0;
            float holderY = __instance.iconsHolder.sizeDelta.y;

            if (state.Initialized &&
                partCount == state.LastPartCount &&
                Mathf.Approximately(holderY, state.LastHolderY))
            {
                return false;
            }

            state.Initialized = true;
            state.LastPartCount = partCount;
            state.LastHolderY = holderY;
            return true;
        }

        [HarmonyPatch(typeof(WorldParticle), "OnEnable")]
        [HarmonyPostfix]
        private static void WorldParticle_OnEnable_Postfix(WorldParticle __instance)
        {
            CapParticles(__instance);
        }

        [HarmonyPatch(typeof(WorldParticle), "Start")]
        [HarmonyPostfix]
        private static void WorldParticle_Start_Postfix(WorldParticle __instance)
        {
            CapParticles(__instance);
        }

        private static void CapParticles(WorldParticle wp)
        {
            if (wp == null || wp.effect == null || Main.Settings == null || !Main.Settings.EnableGpuOptimization)
            {
                return;
            }

            ParticleSystem.MainModule main = wp.effect.main;
            if (main.maxParticles > 80)
            {
                main.maxParticles = 80;
            }
        }
    }
}
