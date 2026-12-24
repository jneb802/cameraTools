using System;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using cameraTools.Markers;
using cameraTools.Replay;
using cameraTools.Staging;
using HarmonyLib;
using UnityEngine;

namespace cameraTools
{
    [BepInPlugin(ModGUID, ModName, ModVersion)]
    public class cameraToolsPlugin : BaseUnityPlugin
    {
        private const string ModName = "cameraTools";
        private const string ModVersion = "1.2.1";
        private const string Author = "modAuthorName";
        private const string ModGUID = Author + "." + ModName;
        private static string ConfigFileName = ModGUID + ".cfg";
        private static string ConfigFileFullPath = BepInEx.Paths.ConfigPath + Path.DirectorySeparatorChar + ConfigFileName;

        private readonly Harmony HarmonyInstance = new(ModGUID);

        public static readonly ManualLogSource TemplateLogger = BepInEx.Logging.Logger.CreateLogSource(ModName);
        internal static cameraToolsPlugin Instance = null!;

        /// <summary>The version and DLL build time, logged at the start of each render and preview so a render from an old build is visible.</summary>
        internal static string BuildLabel => $"cameraTools {ModVersion} built {File.GetLastWriteTimeUtc(typeof(cameraToolsPlugin).Assembly.Location):yyyy-MM-dd HH:mm} UTC";

        public static ConfigEntry<KeyboardShortcut> PanelToggleKey = null!;
        public static ConfigEntry<float> DefaultSmoothness = null!;
        public static ConfigEntry<int> ReplayMemoryBudgetMiB = null!;
        public static ConfigEntry<int> ReplaySampleRate = null!;
        public static ConfigEntry<KeyboardShortcut> HighlightKey = null!;
        public static ConfigEntry<string> ReplayHiddenEffects = null!;
        public static ConfigEntry<float> ReplayDeathBlend = null!;

        public void Awake()
        {
            Instance = this;
            PanelToggleKey = Config.Bind("UI", "PanelToggleKey", new KeyboardShortcut(KeyCode.F6),
                "Hotkey to toggle the camera tools panel");
            DefaultSmoothness = Config.Bind("Camera", "DefaultSmoothness", 0.5f,
                new ConfigDescription("Default free fly smoothness", new AcceptableValueRange<float>(0f, 1f)));
            ReplayMemoryBudgetMiB = Config.Bind("Replay", "MemoryBudgetMiB", 2048,
                new ConfigDescription("Estimated recording sample memory budget in MiB. The take saves automatically at this budget or 10 minutes. Lower this on machines with limited free memory; effects increase memory use.",
                    new AcceptableValueRange<int>(128, 8192)));
            ReplaySampleRate = Config.Bind("Recording", "SampleRate", 60,
                new ConfigDescription("Samples per second for new takes. 60 keeps fast attacks smooth in deep slow motion; 30 halves the character samples in memory and on disk.",
                    new AcceptableValueList<int>(30, 60)));
            HighlightKey = Config.Bind("Replay", "HighlightKey", new KeyboardShortcut(KeyCode.H),
                "While watching a replay, tags the current moment and camera view as a highlight");
            ReplayHiddenEffects = Config.Bind("Replay", "HiddenEffects", "",
                "Recorded effect prefabs and audio clips that replays, replay sessions, shot previews and renders leave out, comma-separated (for example vfx_Burning). Recordings keep them. Set with ct_replay effects hide/show.");
            ReplayDeathBlend = Config.Bind("Replay", "DeathBlendSeconds", 0f,
                new ConfigDescription("Seconds of game time in which a creature that dies blends from its last pose to its ragdoll. 0 shows the kill as recorded, with the game's jump to the ragdoll's first pose. Use about 0.15 for kills in slow motion. Applies when a replay loads.",
                    new AcceptableValueRange<float>(0f, 0.5f)));

            MarkerMode.BindConfig(Config);

            Assembly assembly = Assembly.GetExecutingAssembly();
            HarmonyInstance.PatchAll(assembly);
            SetupWatcher();

            gameObject.AddComponent<CameraToolsPanel>();
            gameObject.AddComponent<CreativeZoneCameraController>();
            gameObject.AddComponent<ReplayRecorder>();
            gameObject.AddComponent<ReplayPlayer>();
            gameObject.AddComponent<FightOverlay>();
            gameObject.AddComponent<cameraTools.Replay.Shots.ShotPlayer>();
            gameObject.AddComponent<ReplayBrowser>();
            gameObject.AddComponent<MarkerMode>();
            gameObject.AddComponent<MarkerRenderer>();
            gameObject.AddComponent<AreaRulerManager>();
            gameObject.AddComponent<PathPlayer>();
            gameObject.AddComponent<StageRunner>();
            gameObject.AddComponent<StageGuides>();
            CreativeZoneCameraController.RegisterCommands();
            ReplayCommands.Register();
            cameraTools.Replay.Builds.BuildMoves.Register();
            AgentCommands.Register();
            HideCommands.Register();
            cameraTools.Replay.Shots.ShotCommands.Register();
            MarkerCommands.Register();
            StageCommands.Register();
            PieceRender.Register();
            AnimCommands.Register();
        }

        private void OnDestroy()
        {
            CameraPanelStyle.Dispose();
            Config.Save();
        }
        
        private void SetupWatcher()
        {
            _lastReloadTime = DateTime.Now;
            FileSystemWatcher watcher = new(BepInEx.Paths.ConfigPath, ConfigFileName);
            // Due to limitations of technology this can trigger twice in a row
            watcher.Changed += ReadConfigValues;
            watcher.Created += ReadConfigValues;
            watcher.Renamed += ReadConfigValues;
            watcher.IncludeSubdirectories = true;
            watcher.EnableRaisingEvents = true;
        }

        private DateTime _lastReloadTime;
        private const long RELOAD_DELAY = 10000000; // One second

        private void ReadConfigValues(object sender, FileSystemEventArgs e)
        {
            var now = DateTime.Now;
            var time = now.Ticks - _lastReloadTime.Ticks;
            if (!File.Exists(ConfigFileFullPath) || time < RELOAD_DELAY) return;

            try
            {
                TemplateLogger.LogInfo("Attempting to reload configuration...");
                Config.Reload();
                TemplateLogger.LogInfo("Configuration reloaded successfully!");
            }
            catch
            {
                TemplateLogger.LogError($"There was an issue loading {ConfigFileName}");
                return;
            }

            _lastReloadTime = now;

            // Update any runtime configurations here
            if (ZNet.instance != null && !ZNet.instance.IsDedicated())
            {
                TemplateLogger.LogInfo("Updating runtime configurations...");
                // Add your configuration update logic here
            }
        }
    }
}
