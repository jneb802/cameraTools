using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace cameraTools.Staging
{
    /// <summary>
    /// What a recorded scene put in the take, saved next to the recording as &lt;name&gt;.stage.json: each stage actor's
    /// user:id, the replay time the scene started at, and the take tag. Shot files can then name actors by their stage id.
    /// </summary>
    internal sealed class StageMap
    {
        public string scene = "";
        public string take = "";
        /// <summary>Replay seconds at which scene time 0 plays.</summary>
        public float sceneStart;
        public Dictionary<string, string> actors = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> props = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Actors => actors;

        public static string PathFor(string replayPath) => Path.ChangeExtension(replayPath, ".stage.json");

        public static StageMap Load(string replayPath)
        {
            string path = PathFor(replayPath);
            if (!File.Exists(path)) return new StageMap();
            try { return JsonConvert.DeserializeObject<StageMap>(File.ReadAllText(path)) ?? new StageMap(); }
            catch (Exception error)
            {
                cameraToolsPlugin.TemplateLogger.LogWarning($"Could not read {path}: {error.Message}");
                return new StageMap();
            }
        }

        public void Save(string replayPath)
        {
            string path = PathFor(replayPath);
            File.WriteAllText(path + ".writing", JsonConvert.SerializeObject(this, Formatting.Indented));
            if (File.Exists(path)) File.Delete(path);
            File.Move(path + ".writing", path);
        }
    }
}
