using System.Collections;
using System.Collections.Generic;
using ModLoader.Helpers;
using SFS.Builds;
using SFS.World;
using UnityEngine;

namespace Chlorine
{
    [DefaultExecutionOrder(-10000)]
    internal sealed class ChlorinePhaseStart : MonoBehaviour
    {
        private void FixedUpdate() => ChlorineProfiler.OnFixedStart();
        private void Update() => ChlorineProfiler.OnUpdateStart();
        private void LateUpdate() => ChlorineProfiler.OnLateStart();
    }

    [DefaultExecutionOrder(10000)]
    internal sealed class ChlorinePhaseEnd : MonoBehaviour
    {
        private void FixedUpdate() => ChlorineProfiler.OnFixedEnd();
        private void Update() => ChlorineProfiler.OnUpdateEnd();
        private void LateUpdate() => ChlorineProfiler.OnLateEnd();
    }

    /// <summary>
    /// Persistent runtime coordinator for frame-phase telemetry, Box2D solver tuning,
    /// batch rebuilds, RCS coalescing, iGPU optimization, anti-aliasing, and F8 debug HUD.
    /// </summary>
    public class ChlorineManager : MonoBehaviour
    {
        private const float DefaultMaxDeltaTime = 0.3333333f;
        private const float ClampedMaxDeltaTime = 0.06f;
        private const int DefaultVelocityIterations = 8;
        private const int DefaultPositionIterations = 3;

        private readonly WaitForEndOfFrame _waitEndOfFrame = new WaitForEndOfFrame();

        private string _modFolder;
        private float _emaFrameTime = 1f / 60f;
        private GUIStyle _hudStyle;
        private Texture2D _hudBgTex;
        private GUIContent _cachedHudContent;
        private float _nextHudRefreshTime;
        private float _nextAutoLogTime;
        private bool _inWorldScene;

        public float SmoothedFps => _emaFrameTime > 0.0001f ? 1f / _emaFrameTime : 0f;
        public float SmoothedFrameMs => _emaFrameTime * 1000f;

        public void Initialize(string modFolder)
        {
            _modFolder = modFolder;

            gameObject.AddComponent<ChlorinePhaseStart>();
            gameObject.AddComponent<ChlorinePhaseEnd>();

            ApplyPhysicsSettings();
            UiPatches.ApplyAllGpuOptimizations();
            StartCoroutine(EndOfFrameLoop());

            SceneHelper.OnWorldSceneLoaded += OnWorldLoaded;
            SceneHelper.OnWorldSceneUnloaded += OnWorldUnloaded;
            SceneHelper.OnBuildSceneLoaded += OnBuildLoaded;
            SceneHelper.OnBuildSceneUnloaded += OnBuildUnloaded;
        }

        public void ApplyPhysicsSettings()
        {
            bool opt = Main.Settings != null && Main.Settings.EnablePhysicsOptimization;
            Time.maximumDeltaTime = opt ? ClampedMaxDeltaTime : DefaultMaxDeltaTime;
            Physics2D.velocityIterations = DefaultVelocityIterations;
            Physics2D.positionIterations = DefaultPositionIterations;
        }

        private void OnDestroy()
        {
            SceneHelper.OnWorldSceneLoaded -= OnWorldLoaded;
            SceneHelper.OnWorldSceneUnloaded -= OnWorldUnloaded;
            SceneHelper.OnBuildSceneLoaded -= OnBuildLoaded;
            SceneHelper.OnBuildSceneUnloaded -= OnBuildUnloaded;

            Time.maximumDeltaTime = DefaultMaxDeltaTime;
            Physics2D.velocityIterations = DefaultVelocityIterations;
            Physics2D.positionIterations = DefaultPositionIterations;

            RcsOptimizer.ClearAll();
            Physics2DOptimizer.ClearAll();
            MeshBatcher.ClearAll();
            UiPatches.RestoreGpuOnDestroy();

            if (_hudBgTex != null)
            {
                Destroy(_hudBgTex);
                _hudBgTex = null;
            }
        }

        private IEnumerator EndOfFrameLoop()
        {
            while (true)
            {
                yield return _waitEndOfFrame;
                ChlorineProfiler.OnEndOfFrame();
                UiPatches.EndOfFrameGpuPulse();
            }
        }

        private void FixedUpdate()
        {
            Physics2DOptimizer.TickDynamicPhysics();
        }

        private void Update()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt > 0f && dt < 1f)
            {
                _emaFrameTime = Mathf.Lerp(_emaFrameTime, dt, 0.08f);
            }

            if (Input.GetKeyDown(KeyCode.F8) && Main.Settings != null)
            {
                Main.Settings.ShowStatsOverlay = !Main.Settings.ShowStatsOverlay;
                Main.Settings.Save(_modFolder);
            }

            if (_inWorldScene &&
                Main.Settings != null &&
                Main.Settings.EnableAutoProfileLog &&
                ChlorineProfiler.IsProfiling &&
                Time.unscaledTime >= _nextAutoLogTime)
            {
                _nextAutoLogTime = Time.unscaledTime + 5f;
                Debug.Log(ChlorineProfiler.GetCompactLogLine(SmoothedFps, SmoothedFrameMs));
            }
        }

        private void LateUpdate()
        {
            RcsOptimizer.LateUpdateRebuild();
            Physics2DOptimizer.LateUpdateOptimize();
            MeshBatcher.LateUpdateRebuild();
            UiPatches.LateUpdateGpuPulse();
            ChlorineProfiler.EndFrame();
        }

        private void OnGUI()
        {
            if (Main.Settings == null || !Main.Settings.ShowStatsOverlay)
            {
                return;
            }

            EnsureHudStyle();

            float now = Time.unscaledTime;
            if (_cachedHudContent == null || now >= _nextHudRefreshTime)
            {
                _nextHudRefreshTime = now + 0.2f;
                int src = MeshBatcher.TotalSourceRenderers;
                int batched = MeshBatcher.TotalBatchedRenderers;
                int combined = MeshBatcher.TotalCombinedMeshes;
                int after = (src - batched) + combined;

                string text =
                    $"Chlorine v1.0 | {SmoothedFps:F0} FPS ({SmoothedFrameMs:F1} ms) | Fixed/f:{ChlorineProfiler.EmaFixedStepsPerFrame:F1} | Aero:{ChlorineProfiler.EmaAeroMs:F2} Mass:{ChlorineProfiler.EmaMassMs:F2}\n" +
                    $"Phases(ms): Fix:{ChlorineProfiler.EmaFixScriptMs:F2} Box2D:{ChlorineProfiler.EmaPhysMs:F2} Upd:{ChlorineProfiler.EmaUpdMs:F2} Late:{ChlorineProfiler.EmaLateMs:F2} Rnd:{ChlorineProfiler.EmaRenderMs:F2} Wait:{ChlorineProfiler.EmaWaitMs:F2}\n" +
                    $"Draws:{src}->{after}(dedup:{MeshBatcher.TotalDeduplicatedRenderers}) Reb/s:{ChlorineProfiler.RebuildsThisSecond} | Cols:{ChlorineProfiler.TotalColliders}->{ChlorineProfiler.ActiveColliders} | RCS:{ChlorineProfiler.TotalRcsModules}->{ChlorineProfiler.ActiveRcsLeaders}\n" +
                    $"[F8] Phys:{OnOff(Main.Settings.EnablePhysicsOptimization)} Mesh:{OnOff(Main.Settings.EnableWorldMeshBatching)} Aero:{OnOff(Main.Settings.EnableAeroOptimization)} RCS:{OnOff(Main.Settings.EnableRcsCoalescing)} GPU:{OnOff(Main.Settings.EnableGpuOptimization)} AA:{UiPatches.GetAaSummary()}";

                if (_cachedHudContent == null)
                {
                    _cachedHudContent = new GUIContent(text);
                }
                else
                {
                    _cachedHudContent.text = text;
                }
            }

            Vector2 size = _hudStyle.CalcSize(_cachedHudContent);
            float w = size.x + 16f;
            float h = size.y + 10f;
            Rect rect = new Rect(Screen.width - w - 12f, 12f, w, h);
            GUI.Box(rect, _cachedHudContent, _hudStyle);
        }

        private void OnWorldLoaded()
        {
            _inWorldScene = true;
            _nextAutoLogTime = Time.unscaledTime + 3f;
            ApplyPhysicsSettings();
            UiPatches.OnSceneChanged();
            StartCoroutine(RegisterExistingRocketsNextFrame());
        }

        private void OnWorldUnloaded()
        {
            _inWorldScene = false;
            RcsOptimizer.ClearAll();
            Physics2DOptimizer.ClearAll();
            MeshBatcher.ClearAll();
        }

        private void OnBuildLoaded()
        {
            UiPatches.OnSceneChanged();
            StartCoroutine(RegisterBuildGridNextFrame());
        }

        private void OnBuildUnloaded()
        {
            MeshBatcher.ClearAll();
        }

        private static IEnumerator RegisterExistingRocketsNextFrame()
        {
            yield return null;
            UiPatches.ApplyAllGpuOptimizations();
            if (GameManager.main != null && GameManager.main.rockets != null)
            {
                List<Rocket> rockets = GameManager.main.rockets;
                for (int i = 0; i < rockets.Count; i++)
                {
                    Rocket r = rockets[i];
                    if (r != null && r.partHolder != null)
                    {
                        RcsOptimizer.RegisterRocket(r);
                        Physics2DOptimizer.RegisterRocket(r);
                        MeshBatcher.RegisterHolder(r.partHolder, r.partHolder.transform, isBuildGrid: false);
                    }
                }
            }
        }

        private static IEnumerator RegisterBuildGridNextFrame()
        {
            yield return null;
            UiPatches.ApplyAllGpuOptimizations();
            if (BuildManager.main != null &&
                BuildManager.main.buildGrid != null &&
                BuildManager.main.buildGrid.activeGrid != null &&
                BuildManager.main.buildGrid.activeGrid.partsHolder != null)
            {
                var holder = BuildManager.main.buildGrid.activeGrid.partsHolder;
                MeshBatcher.RegisterHolder(holder, holder.transform, isBuildGrid: true);
            }
        }

        private void EnsureHudStyle()
        {
            if (_hudStyle != null)
            {
                return;
            }

            _hudBgTex = new Texture2D(1, 1);
            _hudBgTex.SetPixel(0, 0, new Color(0.05f, 0.08f, 0.12f, 0.82f));
            _hudBgTex.Apply();

            _hudStyle = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.UpperLeft,
                fontSize = 12,
                padding = new RectOffset(8, 8, 5, 5)
            };
            _hudStyle.normal.background = _hudBgTex;
            _hudStyle.normal.textColor = new Color(0.85f, 0.96f, 0.9f, 1f);
        }

        private static string OnOff(bool v) => v ? "ON" : "OFF";
    }
}
