using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kura.ActionInstaller
{
    public static class ActionPresetPackage
    {
        const string Title = "通用动作配置";
        const string Output = KuraPaths.Root + "/Generated/";
        const string Screenshots = KuraPaths.Root + "/Thumbnails/";
        static readonly string[] CodeExtensions = { ".cs", ".dll", ".asmdef", ".asmref", ".js", ".exe", ".bat", ".ps1", ".unity", ".unitypackage" };

        static bool Under(string path, string root) => path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        static string SafeName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':' }))
                name = name.Replace(c, '_');
            return name.Trim().TrimEnd('.');
        }

        static void CheckReferences(ActionInstallProfile p)
        {
            var so = new SerializedObject(p);
            var it = so.GetIterator();
            while (it.Next(true))
                if (it.propertyType == SerializedPropertyType.ObjectReference &&
                    it.objectReferenceValue == null && it.objectReferenceInstanceIDValue != 0)
                    throw new InvalidOperationException("配置有丢失的资源，请检查 " + it.propertyPath);
        }

        static void Collect(Object asset, HashSet<string> roots)
        {
            if (!asset) return;
            var path = AssetDatabase.GetAssetPath(asset);
            if (!Under(path, "Assets/") || !File.Exists(path))
                throw new InvalidOperationException("请将源资源保存到 Assets 下再导出：" + asset.name);
            if (EditorUtility.IsDirty(asset))
                throw new InvalidOperationException("请先保存已修改的源资源：" + path);
            roots.Add(path);
        }

        internal static string VerifyPackage(ActionInstallProfile preset)
        {
            if (!preset || !preset.isActionPreset) return "请拖入通用动作配置。";
            try { CheckReferences(preset); }
            catch (Exception e) { return e.Message; }
            var entries = preset.groups.SelectMany(g => g.actions).ToArray();
            if (preset.presetInputs != Fingerprint(preset, entries))
                return "预设的动画、物件、音乐或图标引用不完整，请重新导入整个动作包。";
            return ActionInstallerBuilder.ValidateProfile(preset);
        }

        // Track optional slots too. Unity can deserialize a missing clip as an ordinary null.
        static string Fingerprint(ActionInstallProfile p, IEnumerable<ActionEntry> entries)
        {
            var bits = new StringBuilder(p.objectPrefab ? "1" : "0");
            foreach (var e in entries)
            {
                bits.Append('|').Append(e.animation ? '1' : '0').Append(e.music ? '1' : '0')
                    .Append(e.introMusic ? '1' : '0').Append(e.expressionAnimation ? '1' : '0')
                    .Append(e.objectAnimation ? '1' : '0').Append(e.thumbnail ? '1' : '0');
                foreach (var part in e.continuations) bits.Append(part.animation ? '1' : '0');
            }
            return Hash128.Compute(bits.ToString()).ToString();
        }

        static void Progress(bool interactive, string label, float progress)
        {
            if (interactive && EditorUtility.DisplayCancelableProgressBar("导出动作预设", label, progress))
                throw new OperationCanceledException();
        }

        // Explicit source roots only. Never export by traversing the avatar, installed
        // controllers, model associations or the whole project.
        public static string Export(ActionInstallProfile source, string destination, bool interactive = false)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling)
                throw new InvalidOperationException("请在编辑器空闲且未播放时导出。");
            var error = ActionInstallerBuilder.ValidateProfile(source);
            if (error != null) throw new InvalidOperationException(error);
            CheckReferences(source);
            string file = Path.GetFullPath(destination);
            if (!file.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择 .unitypackage 文件。");
            if (Under(file.Replace('\\', '/'), Application.dataPath + "/"))
                throw new ArgumentException("请将动作包保存在 Assets 目录外。");
            var stem = SafeName(Path.GetFileNameWithoutExtension(file));
            if (stem.Length > 48) stem = stem.Substring(0, 48);
            var temp = Path.Combine(Path.GetDirectoryName(file), ".Kura-" + Guid.NewGuid().ToString("N") + ".unitypackage");
            var copy = Object.Instantiate(source);
            string folder = null, folderGuid = null;
            try
            {
                copy.name = Title;
                copy.isActionPreset = true;
                copy.adaptPresetBindings = true;
                ActionSyncIds.FreezeLegacy(copy);
                var entries = copy.groups.SelectMany(g => g.actions).ToArray();
                var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var clips = new HashSet<AnimationClip>();
                var audio = new HashSet<AudioClip>();
                var icons = new HashSet<Texture2D>();
                Progress(interactive, "检查原始动画、配乐和物件", .08f);
                foreach (var e in entries)
                {
                    clips.Add(e.animation);
                    if (e.expressionAnimation) clips.Add(e.expressionAnimation);
                    if (e.objectAnimation) clips.Add(e.objectAnimation);
                    foreach (var part in e.continuations) clips.Add(part.animation);
                    if (e.music) audio.Add(e.music);
                    if (e.introMusic) audio.Add(e.introMusic);
                    if (e.thumbnail && Under(AssetDatabase.GetAssetPath(e.thumbnail), Screenshots))
                    {
                        e.thumbnail = null;
                        e.captureOnImport = true;
                    }
                    if (e.thumbnail) icons.Add(e.thumbnail);
                }
                foreach (var clip in clips) Collect(clip, roots);
                foreach (var track in audio) Collect(track, roots);
                foreach (var icon in icons) Collect(icon, roots);
                Collect(copy.objectPrefab, roots);
                copy.presetInputs = Fingerprint(copy, entries);
                Progress(interactive, "检查物件依赖和外部插件", .25f);
                var paths = new SortedSet<string>(StringComparer.Ordinal);
                var packages = new SortedSet<string>(StringComparer.Ordinal) { "com.kura.actionmanager", "com.vrchat.avatars", "nadena.dev.modular-avatar" };
                foreach (var path in AssetDatabase.GetDependencies(roots.ToArray(), true))
                {
                    if (Under(path, "Packages/")) { packages.Add(path.Split('/')[1]); continue; }
                    if (!Under(path, "Assets/")) continue;
                    if (Under(path, Output) || Under(path, Screenshots) || Under(path, KuraPaths.Root + "/Profiles/") ||
                        CodeExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ||
                        AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(ActionInstallProfile))
                        throw new InvalidOperationException("源资源依赖生成文件、场景、配置或代码，已停止导出以免漏件或误打包。请检查 " + path);
                    if (!File.Exists(path)) throw new FileNotFoundException("依赖资源不存在：" + path);
                    paths.Add(path);
                }
                if (!roots.IsSubsetOf(paths)) throw new InvalidOperationException("存在没有收集到的源资源。");
                var note = new StringBuilder();
                note.AppendLine("动作管理器 · 通用动作预设").AppendLine();
                note.AppendLine("请先安装与导出端兼容的动作管理器和依赖包。");
                foreach (string package in packages) note.AppendLine("• " + package);
                note.AppendLine("在「王冠Kura / 动作管理器」中选好 Humanoid 角色，在「导入的动作预设」下拉栏中选择本包，也可把同目录的「通用动作配置」拖到配置栏，再点击「应用动作预设」。");
                note.AppendLine("本包仅包含源资源与配置。角色专用缩略图和控制器会在目标工程中重新生成。");
                note.AppendLine("动作同步需要双方使用相同的同步前缀和动作 ID。模型没有的表情形态键将跳过。");
                note.AppendLine("动作期间临时参数仅在角色中有对应功能时生效。");
                foreach (var item in copy.parameterOverrides) note.AppendLine("• " + item.parameter);
                CheckObjects(copy, clips, note);
                string summary = $"{copy.groups.Count} 个分组、{entries.Length} 个动作、{clips.Count} 段动画、{audio.Count} 段音频、{icons.Count} 张图标";
                note.AppendLine(summary);
                Progress(interactive, "生成独立的通用动作配置", .42f);
                folder = AssetDatabase.GenerateUniqueAssetPath("Assets/动作预设_" + stem);
                folderGuid = AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
                if (string.IsNullOrEmpty(folderGuid) || AssetDatabase.GUIDToAssetPath(folderGuid) != folder)
                    throw new IOException("无法创建导出用的独立目录。");
                string asset = folder + "/" + Title + ".asset", readme = folder + "/使用说明.txt";
                AssetDatabase.CreateAsset(copy, asset);
                AssetDatabase.SaveAssetIfDirty(copy);
                File.WriteAllText(readme, note.ToString(), new UTF8Encoding(true));
                AssetDatabase.ImportAsset(readme, ImportAssetOptions.ForceSynchronousImport);
                if (!File.Exists(asset) || VerifyPackage(copy) != null) throw new IOException("通用动作配置校验失败。");
                paths.Add(asset);
                paths.Add(readme);
                Progress(interactive, $"正在打包 {paths.Count} 个文件", .62f);
                AssetDatabase.ExportPackage(paths.ToArray(), temp, ExportPackageOptions.Default);
                if (!File.Exists(temp) || new FileInfo(temp).Length < 100) throw new IOException("Unity 未能生成完整的动作包。");
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
                return $"导出成功，{summary}。\n{file}";
            }
            finally
            {
                if (interactive) EditorUtility.ClearProgressBar();
                if (copy && !EditorUtility.IsPersistent(copy)) Object.DestroyImmediate(copy);
                if (!string.IsNullOrEmpty(folderGuid) && AssetDatabase.GUIDToAssetPath(folderGuid) == folder)
                    AssetDatabase.DeleteAsset(folder);
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        // Keep scene-only switches out of unrelated avatars. A missing "off only"
        // track is inert on the source and must not disable the recipient's objects.
        static void CheckObjects(ActionInstallProfile p, IEnumerable<AnimationClip> clips, StringBuilder note)
        {
            if (!p.objectSwitches) return;
            string prefix = (p.objectSourcePrefix ?? "").Trim('/') + "/";
            foreach (var clip in clips)
            foreach (var binding in AnimationUtility.GetCurveBindings(clip).Where(ActionInstallerBuilder.IsObjectSwitch))
            {
                string raw = binding.path;
                var path = raw.StartsWith(prefix, StringComparison.Ordinal) ? raw.Substring(prefix.Length) : raw;
                if (p.objectPrefab && p.objectPrefab.transform.Find(path)) continue;
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                if (curve.keys.Any(k => k.value > .5f))
                    throw new InvalidOperationException($"「{clip.name}」需要物件「{raw}」，请先把它放入配置的物件 Prefab。");
                if (!p.ignoredPresetSwitches.Contains(raw))
                {
                    p.ignoredPresetSwitches.Add(raw);
                    note.AppendLine("忽略仅关闭且不在物件预制件中的路径 " + raw);
                }
            }
        }

        internal static string InstallPrefix(ActionInstallProfile p, GameObject avatar)
        {
            if (avatar == null) return p.parameterPrefix;
            var old = ActionModelMemory.Recall(avatar);
            if (old != null && !old.isActionPreset && avatar.transform.Find("KuraActions_" + old.parameterPrefix))
                return old.parameterPrefix;
            return p.parameterPrefix;
        }

        public static ActionInstallProfile ApplyPreset(ActionInstallProfile preset, GameObject avatar, Transform heightRoot,
            out string report)
        {
            var error = VerifyPackage(preset);
            if (error != null) throw new InvalidOperationException(error);
            var local = Object.Instantiate(preset);
            bool installed = false;
            try
            {
                local.isActionPreset = false;
                local.presetInputs = "";
                local.parameterPrefix = InstallPrefix(preset, avatar);
                error = ActionInstallerBuilder.Validate(local, avatar, heightRoot);
                if (error != null) throw new InvalidOperationException(error);
                local.name = SafeName(avatar.name) + "_动作配置";
                var path = AssetDatabase.GenerateUniqueAssetPath(KuraPaths.Ensure("Profiles") + "/" + local.name + ".asset");
                AssetDatabase.CreateAsset(local, path);
                if (!EditorUtility.IsPersistent(local)) throw new IOException("不能创建角色专用配置。");
                var entries = local.groups.SelectMany(g => g.actions).ToArray();
                var capture = entries.Where(e => !e.thumbnail && (e.captureOnImport || e.autoThumbnail)).ToArray();
                ActionThumbnails.Generate(local, avatar, capture, true, false);
                foreach (var e in capture) e.captureOnImport = false;
                EditorUtility.SetDirty(local);
                ActionInstallerBuilder.Apply(local, avatar, heightRoot, false, out report);
                installed = true;
                ActionModelMemory.Remember(avatar, local);
                report += "\n已创建独立配置 " + path;
                return local;
            }
            finally
            {
                if (!installed && local && !EditorUtility.IsPersistent(local)) Object.DestroyImmediate(local);
            }
        }
    }

    // Index only exported templates, never avatar profiles, installed controllers or prefabs.
    // The initial query uses Unity's type index. Subsequent imports touch changed paths only.
    internal sealed class ActionPresetCatalog : AssetPostprocessor
    {
        static readonly Dictionary<string, (string guid, string title, int count)> Items =
            new Dictionary<string, (string, string, int)>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> Changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static bool loaded;
        static string[] guids;
        static GUIContent[] labels;

        static bool Read(string path)
        {
            bool removed = Items.Remove(path);
            if (AssetDatabase.GetMainAssetTypeAtPath(path) != typeof(ActionInstallProfile)) return removed;
            var profile = AssetDatabase.LoadAssetAtPath<ActionInstallProfile>(path);
            if (!profile || !profile.isActionPreset || string.IsNullOrEmpty(profile.presetInputs)) return removed;
            var name = Path.GetFileNameWithoutExtension(path);
            if (name == "通用动作配置")
            {
                var folder = Path.GetFileName(Path.GetDirectoryName(path));
                const string prefix = "动作预设_";
                name = folder.StartsWith(prefix, StringComparison.Ordinal) ? folder.Substring(prefix.Length) : folder;
            }
            int count = profile.groups?.Sum(g => g?.actions?.Count ?? 0) ?? 0;
            Items[path] = (AssetDatabase.AssetPathToGUID(path), name, count);
            return true;
        }

        static void RebuildLabels()
        {
            var entries = Items.OrderBy(e => e.Value.title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Key, StringComparer.Ordinal).ToArray();
            var duplicate = new HashSet<string>(entries.GroupBy(e => e.Value.title)
                .Where(g => g.Count() > 1).Select(g => g.Key));
            guids = new string[entries.Length + 1];
            labels = new GUIContent[guids.Length];
            labels[0] = new GUIContent(entries.Length == 0 ? "不使用（暂无已导入预设）" : "不使用（当前角色配置）");
            for (int i = 0; i < entries.Length; i++)
            {
                var item = entries[i].Value;
                guids[i + 1] = item.guid;
                var title = duplicate.Contains(item.title) ? entries[i].Key.Replace('/', '／') : item.title;
                labels[i + 1] = new GUIContent($"{title}（{item.count} 个动作）", entries[i].Key);
            }
            foreach (var w in Resources.FindObjectsOfTypeAll<ActionInstallerWindow>()) w.Repaint();
        }

        internal static void Refresh()
        {
            Items.Clear();
            Changed.Clear();
            foreach (string guid in AssetDatabase.FindAssets("t:ActionInstallProfile", new[] { "Assets" }))
                Read(AssetDatabase.GUIDToAssetPath(guid));
            loaded = true;
            RebuildLabels();
        }

        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] oldPaths)
        {
            if (!loaded) return;
            foreach (var path in deleted.Concat(oldPaths))
            {
                if (Items.ContainsKey(path)) Changed.Add(path);
                if (!Path.HasExtension(path))
                    foreach (var old in Items.Keys)
                        if (old.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)) Changed.Add(old);
            }
            foreach (var path in imported.Concat(moved))
                if (path.StartsWith("Assets/", StringComparison.Ordinal) && path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                    Changed.Add(path);
            if (Changed.Count == 0) return;
            EditorApplication.delayCall -= Flush;
            EditorApplication.delayCall += Flush;
        }

        internal static void Flush()
        {
            if (Changed.Count == 0) return;
            bool updated = false;
            var paths = Changed.ToArray();
            Changed.Clear();
            foreach (var path in paths)
                updated |= File.Exists(path) ? Read(path) : Items.Remove(path);
            if (updated) RebuildLabels();
        }

        internal static ActionInstallProfile Draw(ActionInstallProfile selected)
        {
            if (!loaded) Refresh();
            int current = selected ? Array.IndexOf(guids, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(selected))) : 0;
            using (new EditorGUILayout.HorizontalScope())
            {
                int next = EditorGUILayout.Popup(new GUIContent("导入的动作预设", "导入本插件导出的 unitypackage 后自动显示。仅点击应用时安装。"),
                    current, labels);
                if (GUILayout.Button(new GUIContent("刷新", "重新查找工程中的通用动作配置"), GUILayout.Width(52))) Refresh();
                else if (next != current)
                {
                    if (next == 0) return null;
                    if (next > 0 && next < guids.Length)
                    {
                        var candidate = AssetDatabase.LoadAssetAtPath<ActionInstallProfile>(AssetDatabase.GUIDToAssetPath(guids[next]));
                        if (candidate && candidate.isActionPreset) return candidate;
                    }
                    Refresh();
                }
            }
            return selected;
        }
    }
}
