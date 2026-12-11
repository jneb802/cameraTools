using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Editor script for build_anim_bundle.sh. Imports every FBX in Assets/Source as Humanoid with an avatar made
// from the file itself (Mixamo FBX files carry their own skeleton), copies each clip to a .anim with root rotation
// and height baked into the pose, and builds the clips into one asset bundle that `ct_anim load <bundle>` reads.
// Root motion along the ground is kept: `ct_anim play <clip> root=on` uses it.
// Assets/clips.json (from tools/anim-bundle/clips.json) can cut one file into several clips, trim a clip to a time
// range, or make it play once and hold its last pose. A file without an entry gives one looping clip of its own name.
public static class BuildAnimBundle
{
    private const string Source = "Assets/Source";
    private const string Clips = "Assets/Clips";
    private const string Settings = "Assets/clips.json";

    [Serializable]
    private class ClipSetting
    {
        public string name = "";
        /// <summary>The FBX file (its clip name) the clip is cut from; empty means the file of the clip's own name.</summary>
        public string source = "";
        /// <summary>Start and end of the cut in seconds of the source; a negative end means the end of the source.</summary>
        public float start;
        public float end = -1f;
        public bool loop = true;
    }

    [Serializable]
    private class ClipSettings
    {
        public ClipSetting[] clips = Array.Empty<ClipSetting>();
    }

    public static void Build()
    {
        string bundle = Argument("-bundleName") ?? "animations";
        string output = Argument("-bundleOutput") ?? Path.GetFullPath("bundle");
        ClipSetting[] settings = File.Exists(Settings) ? JsonUtility.FromJson<ClipSettings>(File.ReadAllText(Settings)).clips : Array.Empty<ClipSetting>();
        foreach (ClipSetting setting in settings)
            if (string.IsNullOrEmpty(setting.source)) setting.source = setting.name;
        Directory.CreateDirectory(Clips);
        List<string> anims = new List<string>();
        foreach (string fbx in Directory.GetFiles(Source, "*.fbx"))
        {
            string file = Path.GetFileNameWithoutExtension(fbx);
            ModelImporter importer = (ModelImporter)AssetImporter.GetAtPath(fbx);
            importer.animationType = ModelImporterAnimationType.Human;
            importer.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
            importer.importAnimation = true;
            importer.SaveAndReimport();

            ModelImporterClipAnimation take = importer.defaultClipAnimations.FirstOrDefault()
                ?? throw new InvalidOperationException(fbx + ": the file has no animation");
            float rate = AssetDatabase.LoadAllAssetsAtPath(fbx).OfType<AnimationClip>().First(a => !a.name.StartsWith("__preview__")).frameRate;
            ClipSetting[] cuts = settings.Where(s => s.source == file).ToArray();
            if (cuts.Length == 0) cuts = new[] { new ClipSetting { name = file, source = file } };
            importer.clipAnimations = cuts.Select(cut => Cut(take, cut, rate, fbx)).ToArray();
            importer.SaveAndReimport();

            Avatar avatar = AssetDatabase.LoadAllAssetsAtPath(fbx).OfType<Avatar>().FirstOrDefault();
            if (avatar == null || !avatar.isHuman || !avatar.isValid)
                throw new InvalidOperationException(fbx + ": Unity could not make a humanoid avatar from this file");
            foreach (ClipSetting cut in cuts)
            {
                AnimationClip clip = AssetDatabase.LoadAllAssetsAtPath(fbx).OfType<AnimationClip>().First(a => a.name == cut.name);
                AnimationClip copy = UnityEngine.Object.Instantiate(clip);
                copy.name = cut.name;
                string path = Clips + "/" + cut.name + ".anim";
                AssetDatabase.CreateAsset(copy, path);
                anims.Add(path);
                Debug.Log($"BuildAnimBundle clip {cut.name}: from={file} length={copy.length:F2}s loop={copy.isLooping} human={copy.humanMotion}");
            }
        }
        if (anims.Count == 0) throw new InvalidOperationException("No FBX files in " + Source);
        string[] missing = settings.Where(s => anims.All(a => Path.GetFileNameWithoutExtension(a) != s.name)).Select(s => s.name + " (from " + s.source + ")").ToArray();
        if (missing.Length > 0) Debug.Log("BuildAnimBundle skipped clips.json entries whose file was not given: " + string.Join(", ", missing));
        AssetDatabase.SaveAssets();

        Directory.CreateDirectory(output);
        AssetBundleBuild build = new AssetBundleBuild { assetBundleName = bundle, assetNames = anims.ToArray() };
        BuildPipeline.BuildAssetBundles(output, new[] { build }, BuildAssetBundleOptions.ChunkBasedCompression, BuildTarget.StandaloneWindows64);
        Debug.Log("BuildAnimBundle done: " + Path.Combine(output, bundle));
    }

    /// <summary>The take cut to the setting's time range, with root rotation and height baked into the pose.</summary>
    private static ModelImporterClipAnimation Cut(ModelImporterClipAnimation take, ClipSetting setting, float rate, string fbx)
    {
        float first = take.firstFrame + setting.start * rate;
        float last = setting.end < 0f ? take.lastFrame : take.firstFrame + setting.end * rate;
        if (first < take.firstFrame || last > take.lastFrame + 0.5f || last <= first)
            throw new InvalidOperationException($"{fbx}: clip {setting.name} cut {setting.start}-{setting.end}s is outside the take (0-{(take.lastFrame - take.firstFrame) / rate:F2}s)");
        return new ModelImporterClipAnimation
        {
            name = setting.name,
            takeName = take.takeName,
            firstFrame = first,
            lastFrame = Mathf.Min(last, take.lastFrame),
            loopTime = setting.loop,
            lockRootRotation = true,
            keepOriginalOrientation = true,
            lockRootHeightY = true,
            keepOriginalPositionY = true,
            lockRootPositionXZ = false
        };
    }

    private static string Argument(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
