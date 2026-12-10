using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Editor script for build_anim_bundle.sh. Imports every FBX in Assets/Source as Humanoid with an avatar made
// from the file itself (Mixamo FBX files carry their own skeleton), copies each clip to a looping .anim with
// root rotation and height baked into the pose, and builds the clips into one asset bundle that
// `ct_anim load <bundle>` reads. Root motion along the ground is kept: `ct_anim play <clip> root=on` uses it.
public static class BuildAnimBundle
{
    private const string Source = "Assets/Source";
    private const string Clips = "Assets/Clips";

    public static void Build()
    {
        string bundle = Argument("-bundleName") ?? "animations";
        string output = Argument("-bundleOutput") ?? Path.GetFullPath("bundle");
        Directory.CreateDirectory(Clips);
        List<string> anims = new List<string>();
        foreach (string fbx in Directory.GetFiles(Source, "*.fbx"))
        {
            string name = Path.GetFileNameWithoutExtension(fbx);
            ModelImporter importer = (ModelImporter)AssetImporter.GetAtPath(fbx);
            importer.animationType = ModelImporterAnimationType.Human;
            importer.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
            importer.importAnimation = true;
            importer.SaveAndReimport();

            ModelImporterClipAnimation[] takes = importer.defaultClipAnimations;
            foreach (ModelImporterClipAnimation take in takes)
            {
                take.name = name;
                take.loopTime = true;
                take.lockRootRotation = true;
                take.keepOriginalOrientation = true;
                take.lockRootHeightY = true;
                take.keepOriginalPositionY = true;
                take.lockRootPositionXZ = false;
            }
            importer.clipAnimations = takes;
            importer.SaveAndReimport();

            Avatar avatar = AssetDatabase.LoadAllAssetsAtPath(fbx).OfType<Avatar>().FirstOrDefault();
            if (avatar == null || !avatar.isHuman || !avatar.isValid)
                throw new InvalidOperationException(fbx + ": Unity could not make a humanoid avatar from this file");
            AnimationClip clip = AssetDatabase.LoadAllAssetsAtPath(fbx).OfType<AnimationClip>().First(a => !a.name.StartsWith("__preview__"));
            AnimationClip copy = UnityEngine.Object.Instantiate(clip);
            copy.name = name;
            string path = Clips + "/" + name + ".anim";
            AssetDatabase.CreateAsset(copy, path);
            anims.Add(path);
            Debug.Log($"BuildAnimBundle clip {name}: length={copy.length:F2}s human={copy.humanMotion}");
        }
        if (anims.Count == 0) throw new InvalidOperationException("No FBX files in " + Source);
        AssetDatabase.SaveAssets();

        Directory.CreateDirectory(output);
        AssetBundleBuild build = new AssetBundleBuild { assetBundleName = bundle, assetNames = anims.ToArray() };
        BuildPipeline.BuildAssetBundles(output, new[] { build }, BuildAssetBundleOptions.ChunkBasedCompression, BuildTarget.StandaloneWindows64);
        Debug.Log("BuildAnimBundle done: " + Path.Combine(output, bundle));
    }

    private static string Argument(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
