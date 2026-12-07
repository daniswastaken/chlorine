using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace Chlorine
{
    /// <summary>
    /// Persistent runtime configuration for Chlorine optimization subsystems.
    /// </summary>
    public class ChlorineSettings
    {
        private const string SettingsFileName = "settings.json";

        public bool EnableWorldMeshBatching { get; set; } = true;
        public bool EnableBuildMeshBatching { get; set; } = true;
        public bool EnablePhysicsOptimization { get; set; } = true;
        public bool EnableMassAndFuelOptimization { get; set; } = true;
        public bool EnableAeroOptimization { get; set; } = true;
        public bool EnableReentryMeshThrottle { get; set; } = true;
        public bool EnablePartModuleOptimization { get; set; } = true;
        public bool EnableBuildGridOptimization { get; set; } = true;
        public bool EnableBurnMarkLeakFix { get; set; } = true;
        public bool EnableFlameThrottle { get; set; } = true;
        public bool EnableRcsCoalescing { get; set; } = true;
        public bool EnableAirborneColliderSleep { get; set; } = false;
        public bool EnableUiOptimization { get; set; } = true;
        public bool EnableGpuOptimization { get; set; } = true;
        public bool EnableFastPostProcess { get; set; } = false;
        public bool DisableFxaa { get; set; } = false;
        public int MsaaSamples { get; set; } = 4;
        public bool EnableProfiler { get; set; } = false;
        public bool EnableAutoProfileLog { get; set; } = false;
        public bool ShowStatsOverlay { get; set; } = false;

        /// <summary>
        /// Loads settings from the mod folder or writes defaults if missing.
        /// </summary>
        public static ChlorineSettings Load(string modFolder)
        {
            ChlorineSettings settings = new ChlorineSettings();
            if (string.IsNullOrEmpty(modFolder))
            {
                return settings;
            }

            string path = Path.Combine(modFolder, SettingsFileName);
            if (!File.Exists(path))
            {
                settings.Save(modFolder);
                return settings;
            }

            try
            {
                string json = File.ReadAllText(path);
                ChlorineSettings loaded = JsonConvert.DeserializeObject<ChlorineSettings>(json);
                if (loaded != null)
                {
                    settings = loaded;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Chlorine] Failed to load settings from '{path}': {ex.Message}");
            }

            return settings;
        }

        /// <summary>
        /// Saves current settings to settings.json in the mod folder.
        /// </summary>
        public void Save(string modFolder)
        {
            if (string.IsNullOrEmpty(modFolder))
            {
                return;
            }

            string path = Path.Combine(modFolder, SettingsFileName);
            try
            {
                Directory.CreateDirectory(modFolder);
                string json = JsonConvert.SerializeObject(this, Formatting.Indented);
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Chlorine] Failed to save settings to '{path}': {ex.Message}");
            }
        }
    }
}
