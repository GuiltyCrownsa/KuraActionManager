using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kura.ActionInstaller
{
    // Generated data only. Source animations, profiles and thumbnails are never candidates.
    [InitializeOnLoad]
    internal static class ActionGeneratedStorage
    {
        internal const string Generated = KuraPaths.Root + "/Generated";
        internal const string ManifestName = "KuraGeneration.json";

        [Serializable]
        internal sealed class Manifest
        {
            public int version = 1;
            public string prefix;
            public string canonicalFolder;
            public string[] previousGuids;
            public string[] files;
        }

        internal sealed class CleanupResult
        {
            public readonly List<string> deleted = new List<string>();
            public readonly List<string> retained = new List<string>();
            public long bytesFreed;
            public override string ToString()
            {
                return "清理旧生成包 " + deleted.Count + " 份，释放 " +
                    (bytesFreed / (1024.0 * 1024.0)).ToString("F1") + " MB。" +
                    (retained.Count == 0 ? "" : "仍被引用或含其他文件的旧包已保留。");
            }
        }

        static bool queued;
        static bool cleaning;

        static ActionGeneratedStorage()
        {
            EditorSceneManager.sceneSaved += scene => RequestCleanup();
            // Also finishes a pending update after reopening the editor.
            RequestCleanup();
        }

        internal static void RequestCleanup()
        {
            if (queued) return;
            queued = true;
            EditorApplication.delayCall += () =>
            {
                queued = false;
                if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling) return;
                try
                {
                    var result = Cleanup();
                    if (result.deleted.Count > 0) Debug.Log("[动作管理器] " + result);
                }
                catch (Exception e)
                {
                    // A cleanup failure must never turn a successful installation into a failed one.
                    Debug.LogWarning("[动作管理器] 旧生成包暂未清理，下次保存场景时重试：" + e.Message);
                }
            };
        }

        internal static string InstallationFolder(GameObject installation)
        {
            if (installation == null) return null;
            // Only the installation's own component references. Props may contain another
            // controller and must not be mistaken for the pack being replaced.
            foreach (var component in installation.GetComponents<Component>().Where(c => c != null))
                using (var serialized = new SerializedObject(component))
                {
                    var property = serialized.GetIterator();
                    while (property.Next(true))
                    {
                        if (property.propertyType != SerializedPropertyType.ObjectReference) continue;
                        var folder = ContainingFolder(AssetDatabase.GetAssetPath(property.objectReferenceValue));
                        if (folder != null && File.Exists(folder + "/动作选择.controller")) return folder;
                    }
                }
            return null;
        }

        internal static void Register(string folder, string previous, string prefix)
        {
            if (!IsFolderPath(folder, prefix)) throw new InvalidOperationException("生成目录不属于本次动作安装。");
            var older = Read(previous);
            var previousGuids = new HashSet<string>(older == null || older.previousGuids == null
                ? new string[0] : older.previousGuids);
            if (IsFolderPath(previous, prefix)) previousGuids.Add(AssetDatabase.AssetPathToGUID(previous));

            // Adopt orphan output from versions before 1.0.4. Reference checks below also protect
            // other avatars using the same prefix, saved prefabs and input clips from older output.
            if (previous != null)
                foreach (var candidate in Folders())
                    if (candidate != folder && IsFolderPath(candidate, prefix) && OwnsAllFiles(candidate))
                        previousGuids.Add(AssetDatabase.AssetPathToGUID(candidate));
            previousGuids.Remove("");
            previousGuids.Remove(AssetDatabase.AssetPathToGUID(folder));
            var canonical = older == null ? previous : older.canonicalFolder;
            if (!IsFolderPath(canonical, prefix)) canonical = folder;
            var manifest = new Manifest
            {
                prefix = prefix,
                canonicalFolder = canonical,
                previousGuids = previousGuids.OrderBy(s => s).ToArray(),
                files = Directory.GetFiles(folder).Select(Path.GetFileName)
                    .Where(p => !p.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    .Concat(new[] { ManifestName }).Distinct().OrderBy(s => s).ToArray()
            };
            File.WriteAllText(folder + "/" + ManifestName, JsonUtility.ToJson(manifest, true));
            AssetDatabase.ImportAsset(folder + "/" + ManifestName);
        }

        internal static CleanupResult Cleanup()
        {
            var result = new CleanupResult();
            if (cleaning || EditorApplication.isPlayingOrWillChangePlaymode) return result;
            cleaning = true;
            try
            {
                var manifests = Folders().Select(p => new { path = p, data = Read(p) })
                    .Where(p => p.data != null && IsFolderPath(p.path, p.data.prefix)).ToArray();
                var candidates = new HashSet<string>();
                foreach (var item in manifests)
                    foreach (var guid in item.data.previousGuids ?? new string[0])
                    {
                        var candidate = AssetDatabase.GUIDToAssetPath(guid);
                        if (candidate != item.path && IsFolderPath(candidate, item.data.prefix) &&
                            AssetDatabase.IsValidFolder(candidate) && Directory.Exists(candidate))
                            candidates.Add(candidate);
                    }
                foreach (var folder in candidates.ToArray())
                    if (!OwnsAllFiles(folder)) { candidates.Remove(folder); result.retained.Add(folder); }
                if (candidates.Count == 0)
                {
                    foreach (var item in manifests) ReuseFolder(item.path, item.data, candidates);
                    return result;
                }

                // All files outside the candidate set are roots, including *unopened* scenes and
                // prefabs. Recursive dependencies retain chains shared between generations.
                // Files inside candidates are not roots: two unused old packs may reference each other.
                var allPaths = AssetDatabase.GetAllAssetPaths();
                var external = allPaths.Where(p =>
                    (p.StartsWith("Assets/", StringComparison.Ordinal) || p.StartsWith("Packages/", StringComparison.Ordinal)) &&
                    !AssetDatabase.IsValidFolder(p) && !IsInside(p, candidates)).ToArray();
                // Asking GetDependencies for every texture, FBX and script can stall a large
                // avatar project for minutes. Read standard serialized GUID references directly;
                // binary serialized assets and custom importers use Unity's dependency API.
                var references = new ReferenceScan(allPaths, candidates);
                var referenced = references.Scan(external);

                // Include unsaved edits, inactive avatars and preview scenes without saving or
                // changing any user's scene. On-disk scene references remain roots until Save.
                if (!AllReferenced(candidates, referenced)) referenced.UnionWith(LiveReferences());
                var visited = new HashSet<string>();
                while (true)
                {
                    if (AllReferenced(candidates, referenced)) break;
                    var shared = candidates.Where(p => !visited.Contains(p) &&
                        referenced.Any(r => r == p || r.StartsWith(p + "/", StringComparison.Ordinal))).ToArray();
                    if (shared.Length == 0) break;
                    foreach (var folder in shared)
                    {
                        visited.Add(folder);
                        // A retained folder is kept as a unit; preserve any other generation
                        // referenced by files in that folder, even when the referring file is unused.
                        referenced.UnionWith(references.Scan(allPaths.Where(p =>
                            p.StartsWith(folder + "/", StringComparison.Ordinal) && !AssetDatabase.IsValidFolder(p))));
                    }
                }
                foreach (var folder in candidates.OrderBy(p => p))
                {
                    if (referenced.Any(p => p == folder || p.StartsWith(folder + "/", StringComparison.Ordinal)))
                    { result.retained.Add(folder); continue; }
                    // Recheck ownership immediately before the only destructive operation.
                    if (!OwnsAllFiles(folder)) { result.retained.Add(folder); continue; }
                    long bytes = Directory.GetFiles(folder).Sum(p => new FileInfo(p).Length);
                    if (AssetDatabase.DeleteAsset(folder))
                    { result.deleted.Add(folder); result.bytesFreed += bytes; }
                    else result.retained.Add(folder);
                }
                // Reuse the first generation's directory once it is free. GUID references survive
                // MoveAsset, so this does not require rewriting the saved scene or generated assets.
                foreach (var item in manifests) ReuseFolder(item.path, item.data, candidates);
                return result;
            }
            finally { cleaning = false; }
        }

        static bool AllReferenced(HashSet<string> folders, HashSet<string> references)
        {
            return folders.All(folder => references.Any(p => p == folder || p.StartsWith(folder + "/", StringComparison.Ordinal)));
        }

        static HashSet<string> LiveReferences()
        {
            // Explicitly walk native serialized references. CollectDependencies alone does not
            // enumerate every state in an unsaved AnimatorController graph.
            var queue = new Queue<Object>(Resources.FindObjectsOfTypeAll<GameObject>().Where(g =>
                g.scene.IsValid() && g.transform.parent == null && !EditorUtility.IsPersistent(g)).Cast<Object>());
            foreach (var asset in Resources.FindObjectsOfTypeAll<ScriptableObject>())
                if (EditorUtility.IsPersistent(asset) && EditorUtility.IsDirty(asset)) queue.Enqueue(asset);
            var seen = new HashSet<int>();
            var paths = new HashSet<string>();
            while (queue.Count > 0)
            {
                var obj = queue.Dequeue();
                if (obj == null || !seen.Add(obj.GetInstanceID())) continue;
                string path = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(path)) paths.Add(path);
                bool graph = obj is UnityEditor.Animations.AnimatorController || obj is UnityEditor.Animations.AnimatorStateMachine ||
                    obj is UnityEditor.Animations.AnimatorState || obj is UnityEditor.Animations.BlendTree || obj is AnimatorOverrideController;
                if (!string.IsNullOrEmpty(path) && !graph && !EditorUtility.IsDirty(obj)) continue;
                if (obj is Mesh || obj is Texture || obj is Shader || obj is ComputeShader || obj is AudioClip || obj is Avatar || obj is MonoScript) continue;
                var clip = obj as AnimationClip;
                if (clip != null)
                {
                    foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                        foreach (var key in AnimationUtility.GetObjectReferenceCurve(clip, binding)) queue.Enqueue(key.value);
                    foreach (var evt in AnimationUtility.GetAnimationEvents(clip)) queue.Enqueue(evt.objectReferenceParameter);
                    continue;
                }
                using (var serialized = new SerializedObject(obj))
                {
                    var property = serialized.GetIterator();
                    while (property.Next(true))
                        if (property.propertyType == SerializedPropertyType.ObjectReference) queue.Enqueue(property.objectReferenceValue);
                }
            }
            return paths;
        }

        sealed class ReferenceScan
        {
            // Cache only *where* a reference was found, never the decision to retain/delete.
            // Re-read these witnesses first on the next Save; changed/deleted witnesses fall
            // back to the full scan. Repeated saves with a shared prefab then stay inexpensive.
            static readonly Dictionary<string, string> WitnessFiles = new Dictionary<string, string>();
            readonly Dictionary<string, string> guidPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, string> packageRoots = new Dictionary<string, string>();
            readonly HashSet<string> candidateFolders;
            static readonly Regex GuidReference = new Regex(@"(?:guid|m_AssetGUID|m_GUID)[""']?\s*:\s*[""']?([0-9a-f]{32})", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
            static readonly HashSet<string> Serialized = new HashSet<string>(new[]
            {
                ".asset", ".prefab", ".unity", ".controller", ".overridecontroller", ".anim", ".playable",
                ".mat", ".mask", ".guiskin", ".rendertexture", ".cubemap", ".flare", ".preset", ".mixer",
                ".physicmaterial", ".physicsmaterial2d", ".terrainlayer", ".shadervariants", ".lighting"
            }, StringComparer.OrdinalIgnoreCase);
            // Standard raw/source importers cannot serialize a generated controller, clip, menu,
            // blend tree or avatar mask in their source file. Their .meta remaps are still scanned.
            // Unknown extensions are never assumed safe: custom importer dependencies are queried.
            static readonly HashSet<string> Raw = new HashSet<string>((
                ".png .jpg .jpeg .tga .tif .tiff .psd .psb .bmp .gif .exr .hdr .dds .iff .pict .pic .ktx .webp " +
                ".fbx .obj .blend .dae .3ds .dxf .max .ma .mb .abc " +
                ".wav .mp3 .ogg .aif .aiff .flac .mod .it .s3m .xm .mp4 .mov .avi .webm .asf .mpg .mpeg .wmv .ogv " +
                ".cs .dll .pdb .mdb .rsp .asmdef .asmref .shader .compute .cginc .hlsl .hlslinc .glsl .cg " +
                ".txt .md .html .htm .css .js .ts .xml .json .yaml .yml .uss .uxml .ttf .otf .dfont " +
                ".zip .unitypackage .pdf .license .so .dylib .a .lib .jar .aar .bat .cmd .sh .ps1 .py"
            ).Split(' '), StringComparer.OrdinalIgnoreCase);
            static readonly HashSet<string> Text = new HashSet<string>((
                ".cs .rsp .asmdef .asmref .shader .compute .cginc .hlsl .hlslinc .glsl .cg " +
                ".txt .md .html .htm .css .js .ts .xml .json .yaml .yml .uss .uxml .license .bat .cmd .sh .ps1 .py"
            ).Split(' '), StringComparer.OrdinalIgnoreCase);

            internal ReferenceScan(IEnumerable<string> paths, HashSet<string> candidates)
            {
                candidateFolders = candidates;
                foreach (var path in paths.Where(p => IsInside(p, candidates)))
                {
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    if (!string.IsNullOrEmpty(guid)) guidPaths[guid] = path;
                }
            }

            internal HashSet<string> Scan(IEnumerable<string> paths)
            {
                var found = new HashSet<string>();
                var fallback = new List<string>();
                var witnessed = new HashSet<string>();
                var preferred = new HashSet<string>(candidateFolders.Where(WitnessFiles.ContainsKey).Select(p => WitnessFiles[p]));
                foreach (var path in paths.OrderBy(p => preferred.Contains(p) ? -1 : p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ? 0 :
                    p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? 1 : 2))
                {
                    string physical = PhysicalPath(path);
                    if (physical == null || !File.Exists(physical)) { fallback.Add(path); continue; }
                    if (File.Exists(physical + ".meta")) ReadGuids(physical + ".meta", found);
                    string extension = Path.GetExtension(path);
                    if (Serialized.Contains(extension))
                    {
                        // ForceText/YAML is cheap to scan without importing or loading its objects.
                        using (var reader = new StreamReader(physical))
                        {
                            var header = new char[5];
                            if (reader.Read(header, 0, header.Length) == 5 && new string(header) == "%YAML")
                                ReadGuids(reader, found);
                            else fallback.Add(path);
                        }
                    }
                    else if (!Raw.Contains(extension))
                    {
                        // Custom importers may declare a source dependency without serializing
                        // an Object reference. Also protect explicit asset paths in their input.
                        ReadGuids(physical, found);
                        fallback.Add(path);
                    }
                    else if (Text.Contains(extension) && Path.GetFileName(path) != ManifestName) ReadGuids(physical, found);
                    if (!IsInside(path, candidateFolders))
                        foreach (var folder in candidateFolders)
                            if (!witnessed.Contains(folder) && found.Any(p => p == folder || p.StartsWith(folder + "/", StringComparison.Ordinal)))
                            { WitnessFiles[folder] = path; witnessed.Add(folder); }
                    // Once every candidate is proven in use, there is nothing to delete.
                    if (AllReferenced(candidateFolders, found)) return found;
                }
                if (fallback.Count > 0) found.UnionWith(AssetDatabase.GetDependencies(fallback.ToArray(), true));
                return found;
            }

            string PhysicalPath(string path)
            {
                if (File.Exists(path)) return path;
                if (!path.StartsWith("Packages/", StringComparison.Ordinal)) return null;
                int slash = path.IndexOf('/', 9);
                if (slash < 0) return null;
                string key = path.Substring(0, slash), resolved;
                if (!packageRoots.TryGetValue(key, out resolved))
                {
                    var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
                    resolved = package == null ? null : package.resolvedPath;
                    packageRoots[key] = resolved;
                }
                return resolved == null ? null : resolved + path.Substring(slash);
            }

            void ReadGuids(string file, HashSet<string> found)
            {
                using (var reader = new StreamReader(file)) ReadGuids(reader, found);
            }

            void ReadGuids(StreamReader reader, HashSet<string> found)
            {
                var buffer = new char[16384];
                string tail = "";
                int count;
                while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    string text = tail + new string(buffer, 0, count);
                    if (text.IndexOf(Generated + "/", StringComparison.OrdinalIgnoreCase) >= 0)
                        foreach (var folder in candidateFolders)
                            if (text.IndexOf(folder + "/", StringComparison.OrdinalIgnoreCase) >= 0) found.Add(folder);
                    if (text.IndexOf("guid", StringComparison.OrdinalIgnoreCase) >= 0)
                        foreach (Match match in GuidReference.Matches(text))
                        {
                            string path;
                            if (guidPaths.TryGetValue(match.Groups[1].Value, out path)) found.Add(path);
                        }
                    tail = text.Substring(Math.Max(0, text.Length - 128));
                }
            }
        }

        static void ReuseFolder(string path, Manifest data, HashSet<string> candidates)
        {
            if (!AssetDatabase.IsValidFolder(path) || candidates.Contains(path)) return;
            var destination = data.canonicalFolder;
            if (destination == path || !IsFolderPath(destination, data.prefix) ||
                AssetDatabase.IsValidFolder(destination) || Directory.Exists(destination) || File.Exists(destination + ".meta")) return;
            var error = AssetDatabase.MoveAsset(path, destination);
            if (!string.IsNullOrEmpty(error)) Debug.LogWarning("[动作管理器] 生成包已更新，目录暂未复用：" + error);
        }

        internal static Manifest Read(string folder)
        {
            if (string.IsNullOrEmpty(folder) || ContainingFolder(folder) != folder || !File.Exists(folder + "/" + ManifestName)) return null;
            try
            {
                var value = JsonUtility.FromJson<Manifest>(File.ReadAllText(folder + "/" + ManifestName));
                return value != null && value.version == 1 && IsFolderPath(folder, value.prefix) ? value : null;
            }
            catch { return null; }
        }

        internal static bool OwnsAllFiles(string folder)
        {
            if (ContainingFolder(folder) != folder || !AssetDatabase.IsValidFolder(folder) ||
                !Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
                Directory.GetDirectories(folder).Length != 0) return false;
            var files = Directory.GetFiles(folder).Select(Path.GetFileName).ToArray();
            if (!files.Contains("动作选择.controller") || !files.Contains("InstallMenu.asset") || !files.Contains("Settings.asset")) return false;
            if (Directory.GetFiles(folder).Any(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)) return false;
            var manifest = Read(folder);
            // Unknown/corrupt metadata never falls back to legacy deletion rules.
            if (files.Contains(ManifestName) && (manifest == null || manifest.files == null)) return false;
            var owned = manifest == null ? null : new HashSet<string>(manifest.files);
            return files.All(p =>
            {
                var name = p.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ? p.Substring(0, p.Length - 5) : p;
                return owned != null ? owned.Contains(name) : IsLegacyGeneratedFile(name);
            });
        }

        static bool IsLegacyGeneratedFile(string name)
        {
            return Regex.IsMatch(name, @"^(动作选择|动作临时参数|物件开关|动画( [12])?|Sync_FX)\.controller$", RegexOptions.CultureInvariant) ||
                Regex.IsMatch(name, @"^(Settings|InstallMenu|Main_\d+|Group\d+_\d+|HeightBody\d+(_\d+)?)\.asset$", RegexOptions.CultureInvariant) ||
                Regex.IsMatch(name, @"^(Body\d+(_\d+)?|HeightBody\d+(_\d+)?_(Down|Up)|Objects(Reset|\d+(_\d+)?)|Music(Speed|Volume)\d+|Sync(Send|Enabled)\d+)\.anim$", RegexOptions.CultureInvariant) ||
                name == "TrackingOnly.mask" || name == "同步ID对照表.txt" || name == "未匹配物件.txt";
        }

        static bool IsInside(string path, HashSet<string> folders)
        {
            var folder = ContainingFolder(path);
            return folder != null && folders.Contains(folder);
        }

        static bool IsFolderPath(string folder, string prefix)
        {
            return !string.IsNullOrEmpty(prefix) && Regex.IsMatch(prefix, @"^[A-Za-z][A-Za-z0-9_]*$") &&
                ContainingFolder(folder) == folder && folder != null &&
                Regex.IsMatch(folder.Substring(Generated.Length + 1), "^" + Regex.Escape(prefix) + @"_[a-f0-9]{8}$");
        }

        static string ContainingFolder(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Contains("..") || path.Contains('\\') ||
                !path.StartsWith(Generated + "/", StringComparison.Ordinal)) return null;
            int slash = path.IndexOf('/', Generated.Length + 1);
            return slash < 0 ? path : path.Substring(0, slash);
        }

        static IEnumerable<string> Folders()
        {
            if (!Directory.Exists(Generated)) return new string[0];
            return Directory.GetDirectories(Generated).Select(p => p.Replace('\\', '/')).ToArray();
        }
    }
}
