using System.Diagnostics;
using UnityEngine;

namespace Chlorine
{
    /// <summary>
    /// Zero-allocation Stopwatch-backed telemetry for Unity frame phases, Box2D, aero, batch rebuilds, and part counts.
    /// Uses execution-order brackets rather than per-part Harmony hooks so profiling adds negligible overhead.
    /// </summary>
    public static class ChlorineProfiler
    {
        private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

        private static int _fixedStepsThisFrame;

        private static long _fixedStartTs;
        private static long _lastFixedEndTs;
        private static long _updateStartTs;
        private static long _lateStartTs;
        private static long _lateEndTs;
        private static long _lastEndOfFrameTs;
        private static bool _frameBoundaryCaptured;

        private static long _fixScriptTicks;
        private static long _physTicks;
        private static long _updTicks;
        private static long _lateTicks;
        private static long _renderTicks;
        private static long _waitTicks;

        private static long _aeroTicks;
        private static long _massTicks;
        private static long _batchRebuildTicks;

        private static int _rebuildsInCurrentSecond;
        private static float _secondTimerStart;

        public static float EmaFixedStepsPerFrame { get; private set; }
        public static float EmaFixScriptMs { get; private set; }
        public static float EmaPhysMs { get; private set; }
        public static float EmaUpdMs { get; private set; }
        public static float EmaLateMs { get; private set; }
        public static float EmaRenderMs { get; private set; }
        public static float EmaWaitMs { get; private set; }

        public static float EmaAeroMs { get; private set; }
        public static float EmaMassMs { get; private set; }
        public static float EmaBatchMs { get; private set; }

        public static int RebuildsThisSecond { get; private set; }
        public static float LastRebuildMs { get; private set; }

        public static int TotalColliders { get; private set; }
        public static int ActiveColliders { get; private set; }
        public static int CulledColliders { get; private set; }
        public static int SleepingColliders { get; private set; }

        public static int TotalRcsModules { get; private set; }
        public static int ActiveRcsLeaders { get; private set; }

        public static bool IsProfiling => Main.Settings != null && (Main.Settings.EnableProfiler || Main.Settings.ShowStatsOverlay);

        public static long BeginSample()
        {
            return IsProfiling ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void OnFixedStart()
        {
            _fixedStepsThisFrame++;
            if (!IsProfiling)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            if (!_frameBoundaryCaptured)
            {
                if (_lastEndOfFrameTs != 0L)
                {
                    _waitTicks = now - _lastEndOfFrameTs;
                }
                _frameBoundaryCaptured = true;
            }
            else if (_lastFixedEndTs != 0L)
            {
                _physTicks += now - _lastFixedEndTs;
            }

            _fixedStartTs = now;
        }

        public static void OnFixedEnd()
        {
            if (!IsProfiling || _fixedStartTs == 0L)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            _fixScriptTicks += now - _fixedStartTs;
            _lastFixedEndTs = now;
            _fixedStartTs = 0L;
        }

        public static void OnUpdateStart()
        {
            if (!IsProfiling)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            if (!_frameBoundaryCaptured)
            {
                if (_lastEndOfFrameTs != 0L)
                {
                    _waitTicks = now - _lastEndOfFrameTs;
                }
                _frameBoundaryCaptured = true;
            }
            else if (_lastFixedEndTs != 0L)
            {
                _physTicks += now - _lastFixedEndTs;
            }

            _lastFixedEndTs = 0L;
            _updateStartTs = now;
        }

        public static void OnUpdateEnd()
        {
            if (!IsProfiling || _updateStartTs == 0L)
            {
                return;
            }

            _updTicks += Stopwatch.GetTimestamp() - _updateStartTs;
            _updateStartTs = 0L;
        }

        public static void OnLateStart()
        {
            if (!IsProfiling)
            {
                return;
            }

            _lateStartTs = Stopwatch.GetTimestamp();
        }

        public static void OnLateEnd()
        {
            if (!IsProfiling || _lateStartTs == 0L)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            _lateTicks += now - _lateStartTs;
            _lateEndTs = now;
            _lateStartTs = 0L;
        }

        public static void OnEndOfFrame()
        {
            if (!IsProfiling)
            {
                _lastEndOfFrameTs = 0L;
                _frameBoundaryCaptured = false;
                return;
            }

            long now = Stopwatch.GetTimestamp();
            if (_lateEndTs != 0L)
            {
                _renderTicks = now - _lateEndTs;
                _lateEndTs = 0L;
            }

            _lastEndOfFrameTs = now;
            _frameBoundaryCaptured = false;
        }

        public static void EndAero(long start)
        {
            if (start != 0L) _aeroTicks += Stopwatch.GetTimestamp() - start;
        }

        public static void EndMass(long start)
        {
            if (start != 0L) _massTicks += Stopwatch.GetTimestamp() - start;
        }

        public static void EndBatchRebuild(long start)
        {
            if (start != 0L)
            {
                long dt = Stopwatch.GetTimestamp() - start;
                _batchRebuildTicks += dt;
                LastRebuildMs = (float)(dt * TicksToMs);
            }
        }

        public static void RecordBatchRebuild()
        {
            _rebuildsInCurrentSecond++;
        }

        public static void UpdateColliderStats(int total, int active, int culled, int sleeping)
        {
            TotalColliders = total;
            ActiveColliders = active;
            CulledColliders = culled;
            SleepingColliders = sleeping;
        }

        public static void UpdateRcsStats(int total, int leaders)
        {
            TotalRcsModules = total;
            ActiveRcsLeaders = leaders;
        }

        public static void EndFrame()
        {
            const float alpha = 0.1f;

            EmaFixedStepsPerFrame = Mathf.Lerp(EmaFixedStepsPerFrame, _fixedStepsThisFrame, alpha);
            EmaFixScriptMs = Mathf.Lerp(EmaFixScriptMs, (float)(_fixScriptTicks * TicksToMs), alpha);
            EmaPhysMs = Mathf.Lerp(EmaPhysMs, (float)(_physTicks * TicksToMs), alpha);
            EmaUpdMs = Mathf.Lerp(EmaUpdMs, (float)(_updTicks * TicksToMs), alpha);
            EmaLateMs = Mathf.Lerp(EmaLateMs, (float)(_lateTicks * TicksToMs), alpha);
            EmaRenderMs = Mathf.Lerp(EmaRenderMs, (float)(_renderTicks * TicksToMs), alpha);
            EmaWaitMs = Mathf.Lerp(EmaWaitMs, (float)(_waitTicks * TicksToMs), alpha);

            EmaAeroMs = Mathf.Lerp(EmaAeroMs, (float)(_aeroTicks * TicksToMs), alpha);
            EmaMassMs = Mathf.Lerp(EmaMassMs, (float)(_massTicks * TicksToMs), alpha);
            EmaBatchMs = Mathf.Lerp(EmaBatchMs, (float)(_batchRebuildTicks * TicksToMs), alpha);

            _fixedStepsThisFrame = 0;
            _fixScriptTicks = 0;
            _physTicks = 0;
            _updTicks = 0;
            _lateTicks = 0;
            _renderTicks = 0;
            _waitTicks = 0;
            _aeroTicks = 0;
            _massTicks = 0;
            _batchRebuildTicks = 0;

            float now = Time.unscaledTime;
            if (now - _secondTimerStart >= 1f)
            {
                RebuildsThisSecond = _rebuildsInCurrentSecond;
                _rebuildsInCurrentSecond = 0;
                _secondTimerStart = now;
            }
        }

        public static string GetProfileReport()
        {
            int src = MeshBatcher.TotalSourceRenderers;
            int batched = MeshBatcher.TotalBatchedRenderers;
            int combined = MeshBatcher.TotalCombinedMeshes;
            int after = (src - batched) + combined;
            return $"[Chlorine Profiler] Fix/f={EmaFixedStepsPerFrame:F1} | " +
                   $"Phases(ms): Fix={EmaFixScriptMs:F2} Box2D={EmaPhysMs:F2} Upd={EmaUpdMs:F2} Late={EmaLateMs:F2} Rnd={EmaRenderMs:F2} Wait={EmaWaitMs:F2} | " +
                   $"Hot(ms): Aero={EmaAeroMs:F2} Mass={EmaMassMs:F2} Batch={EmaBatchMs:F2} (Reb/s={RebuildsThisSecond}, Last={LastRebuildMs:F1}ms) | " +
                   $"Draws={src}->{after} (dedup={MeshBatcher.TotalDeduplicatedRenderers}) | Cols={TotalColliders}->{ActiveColliders} (sleep={SleepingColliders}) | RCS={TotalRcsModules}->{ActiveRcsLeaders}";
        }

        public static string GetCompactLogLine(float fps, float frameMs)
        {
            int src = MeshBatcher.TotalSourceRenderers;
            int batched = MeshBatcher.TotalBatchedRenderers;
            int combined = MeshBatcher.TotalCombinedMeshes;
            int after = (src - batched) + combined;
            return $"[Chlorine] {fps:F1} FPS ({frameMs:F2} ms) Fix/f={EmaFixedStepsPerFrame:F1} | " +
                   $"Fix={EmaFixScriptMs:F2} Box2D={EmaPhysMs:F2} Upd={EmaUpdMs:F2} Late={EmaLateMs:F2} Rnd={EmaRenderMs:F2} Wait={EmaWaitMs:F2} | " +
                   $"Aero={EmaAeroMs:F2} Mass={EmaMassMs:F2} Reb/s={RebuildsThisSecond} | Draws={src}->{after}(d:{MeshBatcher.TotalDeduplicatedRenderers}) | Cols={TotalColliders}->{ActiveColliders}(s:{SleepingColliders}) | RCS={TotalRcsModules}->{ActiveRcsLeaders}";
        }
    }
}
