using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using nadena.dev.modular_avatar.core;
using VRC.SDK3.Avatars.Components;
using Object = UnityEngine.Object;

namespace Kura.ActionInstaller
{
    public sealed partial class ActionInstallerBuilder
    {
        // Store only stable identifiers. No Unity instance IDs, absolute paths or editor callbacks.
        [Serializable]
        internal sealed class BuildIndex
        {
            public int schema;
            public string configuration, layout, installation;
            public Row[] rows;
            public string[] switches;
        }

        [Serializable]
        internal sealed class Row
        {
            public string name, body, audio, objects;
            public string[] motions;
            public float speed;
            public int wire;
            public bool switches;
        }

        const int IndexSchema = 4; // Shared height follows the resolved action ID.
        const string BodyFile = "动画.controller", MusicFile = "动画 1.controller", SenderFile = "Sync_FX.controller";
        BuildIndex current, prior;
        GameObject previousRoot;
        readonly Dictionary<string, string> hashes = new Dictionary<string, string>();
        readonly Dictionary<string, Dictionary<string, AnimatorState>> layersByFile = new Dictionary<string, Dictionary<string, AnimatorState>>();
        Dictionary<string, Motion> previousMotions;
        int reusedMotions;

        static string Digest(params object[] parts)
        {
            var b = new StringBuilder();
            foreach (object value in parts)
            {
                string t = value is float f ? f.ToString("R", CultureInfo.InvariantCulture) : value?.ToString() ?? "";
                b.Append(t.Length).Append(':').Append(t);
            }
            return Hash128.Compute(b.ToString()).ToString();
        }

        // Imported clips within a single FBX have the same GUID, but different local IDs.
        string Input(Object asset, bool content = false)
        {
            if (asset == null) return "";
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long id) ||
                string.IsNullOrEmpty(guid) || (content && EditorUtility.IsDirty(asset)))
                return Guid.NewGuid().ToString("N"); // In-memory edits cannot safely hit a disk cache.
            string key = guid + "/" + id;
            if (!content) return key;
            if (!hashes.TryGetValue(guid, out var hash))
            {
                var dependency = AssetDatabase.GetAssetDependencyHash(AssetDatabase.GetAssetPath(asset));
                hash = dependency.isValid ? dependency.ToString() : Guid.NewGuid().ToString("N");
                hashes.Add(guid, hash);
            }
            return key + "/" + hash;
        }

        static string FileName(ModularAvatarMergeAnimator m) => Path.GetFileName(AssetDatabase.GetAssetPath(m.animator));
        static string Package(ModularAvatarMergeAnimator m) => Path.GetDirectoryName(AssetDatabase.GetAssetPath(m.animator))?.Replace('\\', '/');

        string InstallationKey(GameObject host, Dictionary<ModularAvatarMergeAnimator, AnimatorController> changes = null)
        {
            var menu = host.GetComponent<ModularAvatarMenuInstaller>();
            if (!menu || !menu.menuToAppend) return null;
            var refs = new List<string> { Input(menu.menuToAppend) };
            foreach (var m in host.GetComponents<ModularAvatarMergeAnimator>())
            {
                var controller = changes != null && changes.TryGetValue(m, out var next) ? next : m.animator;
                if (controller == null) return null;
                refs.Add(Digest(Input(controller), m.layerType, m.pathMode, m.enabled));
            }
            return Digest(refs.ToArray());
        }

        void ReadIndex(GameObject host, ref string previousFolder)
        {
            var key = InstallationKey(host);
            if (key == null) return;
            var components = host.GetComponents<ModularAvatarMergeAnimator>();
            // The newest journal is attached to whichever controller was replaced last.
            foreach (string path in components.Where(m => FileName(m) == BodyFile || FileName(m) == MusicFile)
                         .Select(Package).Distinct())
            {
                var manifest = ActionGeneratedStorage.Read(path);
                var saved = manifest?.index;
                if (manifest?.prefix != prefix || saved == null || saved.schema != IndexSchema ||
                    saved.installation != key || saved.rows == null || saved.switches == null ||
                    saved.rows.Any(row => row == null || row.objects == null || row.motions == null || row.motions.Length == 0)) continue;
                previousFolder = path;
                previousRoot = host;
                prior = saved;
                return;
            }
        }

        readonly Dictionary<string, string> switchBindings = new Dictionary<string, string>();
        string SwitchKey(string raw, string resolved)
        {
            return Digest(resolved, resolved == null ? -1f : objectDefaults[resolved]) + raw;
        }

        bool TargetsMatch()
        {
            foreach (var key in prior.switches)
            {
                if (key == null || key.Length < 32) return false;
                string raw = key.Substring(32);
                if (SwitchKey(raw, ResolveObject(raw)) != key) return false;
            }
            return true;
        }

        void CaptureInputs()
        {
            var p = profile;
            var global = Digest(p.parameterPrefix, p.height, p.heightRange, p.speed, p.mirror, p.headLock, p.music,
                p.volume, p.sync, p.syncPrefix, p.legacySyncNames, p.objectSwitches, Input(p.objectPrefab, true),
                p.objectSourcePrefix, heightRig == null ? "" : heightRig.name,
                heightRig == null ? 0 : heightRig.localPosition.y, heightScale,
                Digest(p.parameterOverrides.Select(v => Digest(v.parameter, v.actionValue)).ToArray()));
            if (!p.keepMuscleKeys) global = Digest(global, "muscle-curves-v1");
            if (prior != null && (prior.configuration != global || (p.objectSwitches && p.objectPrefab != null &&
                previousRoot.transform.Find("Objects") == null))) prior = null;

            var layout = new List<string> { p.menuName };
            if (p.adaptPresetBindings)
                layout.Add(Digest("portable", string.Join("\n", p.ignoredPresetSwitches)));
            foreach (var g in p.groups) layout.Add(Digest(g.name, g.actions.Count, g.allowSync));
            current = new BuildIndex { schema = IndexSchema, configuration = global, rows = new Row[entries.Count] };
            var known = prior?.rows.GroupBy(r => r.objects).ToDictionary(g => g.Key, g => g.First().switches);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                int wire = syncIds.TryGetValue(e, out int value) ? value : 0;
                var row = new Row { name = e.name, speed = e.baseSpeed, wire = wire };
                current.rows[i] = row;
                layout.Add(Digest(e.name, Input(e.thumbnail), wire, e.continuations.Count));
                // A phase cue spans the music and body controllers. Regenerate both together.
                if (p.music && e.introMusic)
                    layout.Add(Digest(i, "phaseAudio", Input(e.introMusic), Input(e.music), e.loopMusic));
                if (p.objectSwitches && e.playObjectMotion)
                    layout.Add(Digest(i, "propMotion", Input(e.objectAnimation, true), e.baseSpeed));
                // Facial tracks share the FX controller. Rebuild its routing on a binding,
                // timing or loop change while retaining the cached body motions.
                if (e.expressionAnimation)
                    layout.Add(Digest(i, "face", Input(e.expressionAnimation, true), e.baseSpeed, e.loopMode, e.animation.isLooping));
                row.motions = new[] { Digest(Input(e.animation, true), e.loopMode) }
                    .Concat(e.continuations.Select(c => Digest(Input(c.animation, true), c.loopMode))).ToArray();
                row.body = Digest(Digest(row.motions), e.baseSpeed, Digest(e.continuations.Select(c =>
                    Digest(c.speed, c.duration, c.exitTime, c.fixedDuration, c.offset)).ToArray()));
                row.audio = p.music ? Digest(Input(e.music), e.loopMusic, e.baseSpeed) : "";
                row.objects = Digest(Digest(row.motions), p.objectSwitches ? Input(e.objectAnimation, true) : "");
                if (p.objectSwitches && (known == null || !known.TryGetValue(row.objects, out row.switches)))
                {
                    row.switches = new[] { e.animation, e.objectAnimation }.Concat(e.continuations.Select(c => c.animation))
                        .Any(clip => clip && AnimationUtility.GetCurveBindings(clip).Any(IsObjectSwitch));
                }
            }
            current.layout = Digest(layout.ToArray());
        }

        void FinishIndex()
        {
            current.installation = InstallationKey(root);
            // Unresolved switches must be checked again when the prop becomes available.
            current.switches = switchBindings.Values.ToArray();
        }

        static string Timing(System.Diagnostics.Stopwatch watch) =>
            " 耗时 " + watch.Elapsed.TotalSeconds.ToString("0.00") + " 秒。";

        static string StateName(int i, Row row, int phase = 0) =>
            (i + 1) + " " + row.name + (phase == 0 ? "" : " / " + phase);

        static Dictionary<string, AnimatorState> States(AnimatorController controller)
        {
            return controller.layers[0].stateMachine.states.ToDictionary(s => s.state.name, s => s.state);
        }

        Dictionary<string, AnimatorState> OldStates(string file)
        {
            if (layersByFile.TryGetValue(file, out var states)) return states;
            var merge = previousRoot.GetComponents<ModularAvatarMergeAnimator>().Single(m => FileName(m) == file);
            return layersByFile[file] = States((AnimatorController)merge.animator);
        }

        // When the menu is re-indexed, reuse by source signature rather than by the former slot.
        Motion MotionFor(int index, int phase)
        {
            if (prior != null)
            {
                if (previousMotions == null)
                {
                    previousMotions = new Dictionary<string, Motion>();
                    var states = OldStates(BodyFile);
                    for (int j = 0; j < prior.rows.Length; ++j)
                    {
                        var before = prior.rows[j];
                        for (int k = 0; k < before.motions.Length; ++k)
                            if (states.TryGetValue(StateName(j, before, k), out var state) && state.motion)
                                previousMotions[before.motions[k]] = state.motion;
                    }
                }
                if (previousMotions.TryGetValue(current.rows[index].motions[phase], out var old) &&
                    (!profile.height || (EntryHeightMode(index) != 0
                        ? old is AnimationClip
                        : old is BlendTree tree && tree.children.Length == 2 && tree.children.All(c => c.motion))))
                {
                    reusedMotions++;
                    return old;
                }
            }
            return CreateMotion(index, phase);
        }

        Motion CreateMotion(int index, int phase)
        {
            var e = entries[index];
            var part = phase == 0 ? null : e.continuations[phase - 1];
            string suffix = (index + 1) + (phase == 0 ? "" : "_" + phase);
            return GenerateBody(part == null ? e.animation : part.animation, suffix,
                part == null ? e.loopMode : part.loopMode, profile.height && EntryHeightMode(index) == 0);
        }

        AnimationClip MakePitch(int id, float speed)
        {
            var pitch = Clip("MusicSpeed" + id);
            AnimationUtility.SetEditorCurve(pitch, EditorCurveBinding.FloatCurve("Music", typeof(AudioSource), "m_Pitch"),
                profile.speed ? AnimationCurve.Linear(0, 0, 1, 2 * speed) : AnimationCurve.Constant(0, 1, speed));
            EditorUtility.SetDirty(pitch);
            return pitch;
        }

        bool? sameSyncBanks;
        AnimationClip ReuseAuxiliary(int id, bool music)
        {
            if (prior == null || id == 0 || id > prior.rows.Length) return null;
            var before = prior.rows[id - 1];
            var after = current.rows[id - 1];
            if (music ? before.speed != after.speed : before.wire != after.wire) return null;
            // Every sender clip explicitly clears all other channels, including new ones.
            if (!music && !(sameSyncBanks ??= syncBanks.SequenceEqual(SyncBanks(prior.rows.Select(r => r.wire))))) return null;
            var states = OldStates(music ? MusicFile : SenderFile);
            return states.TryGetValue(music ? StateName(id - 1, before) : id.ToString(), out var state)
                ? state.motion as AnimationClip : null;
        }

        bool TryDelta(GameObject avatar, Transform old, string previousFolder, out string report)
        {
            report = "";
            if (prior == null || prior.layout != current.layout || prior.rows.Length != entries.Count) return false;
            var body = new List<int>();
            var audio = new List<int>();
            for (int i = 0; i < entries.Count; ++i)
            {
                var before = prior.rows[i];
                var after = current.rows[i];
                if (before.motions.Length != after.motions.Length) return false;
                if ((before.switches || after.switches) && (before.body != after.body || before.objects != after.objects))
                    return false; // A prop can affect reset/carry in other actions, not just this one.
                if (before.body != after.body)
                {
                    if (heightRig != null && before.motions.Where((m, k) => m != after.motions[k]).Any())
                    {
                        var main = OldStates(BodyFile)[StateName(i, before)];
                        if (SharedHeightMode(main.motion as AnimationClip, heightRig.name) != EntryHeightMode(i))
                            return false;
                    }
                    body.Add(i);
                }
                if (before.audio != after.audio) audio.Add(i);
            }
            root = old.gameObject;
            avatarRoot = avatar.transform;
            objects = profile.objectSwitches && profile.objectPrefab ? old.Find("Objects") : null;
            bool sameTargets = TargetsMatch();
            objectDefaults.Clear();
            missingObjects.Clear();
            if (!sameTargets) { prior = null; return false; }
            if (body.Count + audio.Count == 0)
            {
                report = "没有动作改动，已跳过生成。";
                return true;
            }

            // Copy-on-write. Other avatars (including unopened scenes/prefabs) and the last
            // saved scene keep their original controller, clips, menus and stable sync IDs.
            var swaps = new Dictionary<ModularAvatarMergeAnimator, AnimatorController>();
            var original = new Dictionary<ModularAvatarMergeAnimator, RuntimeAnimatorController>();
            var output = ActionGeneratedStorage.Generated;
            var guid = AssetDatabase.CreateFolder(output, prefix + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            if (string.IsNullOrEmpty(guid)) throw new IOException("无法创建增量目录。");
            folder = AssetDatabase.GUIDToAssetPath(guid);
            int built = 0;
            try
            {
                if (body.Count != 0)
                {
                    var controller = CopyController(BodyFile, swaps);
                    var states = States(controller);
                    foreach (int i in body)
                    {
                        var e = entries[i];
                        var row = current.rows[i];
                        AnimatorState previous = null;
                        for (int k = 0; k < row.motions.Length; ++k)
                        {
                            var state = states[StateName(i, row, k)];
                            if (row.motions[k] != prior.rows[i].motions[k] || !state.motion)
                            {
                                state.motion = CreateMotion(i, k);
                                ++built;
                            }
                            var part = k == 0 ? null : e.continuations[k - 1];
                            ConfigureSpeed(state, part == null ? e.baseSpeed : part.speed);
                            if (previous)
                            {
                                var t = previous.transitions.Single(x => x.destinationState == state);
                                t.exitTime = part.exitTime;
                                t.duration = part.duration;
                                t.hasFixedDuration = part.fixedDuration;
                                t.offset = part.offset;
                                EditorUtility.SetDirty(t);
                            }
                            EditorUtility.SetDirty(state);
                            previous = state;
                        }
                    }
                }
                if (audio.Count != 0)
                {
                    var controller = CopyController(MusicFile, swaps);
                    var states = States(controller);
                    foreach (int i in audio)
                    {
                        var state = states[StateName(i, current.rows[i])];
                        var play = state.behaviours.OfType<VRCAnimatorPlayAudio>().Single();
                        if (prior.rows[i].speed != current.rows[i].speed)
                            state.motion = MakePitch(i + 1, entries[i].baseSpeed);
                        SetAudio(play, entries[i]);
                        EditorUtility.SetDirty(play);
                        EditorUtility.SetDirty(state);
                    }
                }
                // Persist only the new files. SaveAssetIfDirty on the controller also flushes
                // modified sub-assets (states, transitions, behaviours).
                foreach (var file in Directory.GetFiles(folder))
                {
                    if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                    var asset = AssetDatabase.LoadMainAssetAtPath(file.Replace('\\', '/'));
                    if (!asset) throw new IOException("生成资源未导入：" + file);
                    EditorUtility.SetDirty(asset);
                    AssetDatabase.SaveAssetIfDirty(asset);
                }
                current.installation = InstallationKey(root, swaps);
                current.switches = prior.switches;
                ActionGeneratedStorage.Register(folder, previousFolder, prefix, current, true);
                foreach (var pair in swaps)
                {
                    original.Add(pair.Key, pair.Key.animator);
                    Assign(pair.Key, pair.Value);
                }
                if (InstallationKey(root) != current.installation) throw new InvalidOperationException("增量引用验证失败。");
                EditorSceneManager.MarkSceneDirty(avatar.scene);
                int count = body.Union(audio).Count();
                report = "已增量更新 " + count + " / " + entries.Count + " 个动作，重新生成 " + built +
                    " 个动画片段，配乐设置更新 " + audio.Count + " 项。请保存场景。";
                return true;
            }
            catch
            {
                foreach (var pair in original) Assign(pair.Key, pair.Value);
                if (AssetDatabase.AssetPathToGUID(folder) == guid) AssetDatabase.DeleteAsset(folder);
                throw;
            }
        }

        AnimatorController CopyController(string file, Dictionary<ModularAvatarMergeAnimator, AnimatorController> swaps)
        {
            var merge = root.GetComponents<ModularAvatarMergeAnimator>().Single(m => FileName(m) == file);
            string destination = folder + "/" + file;
            if (!AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(merge.animator), destination))
                throw new IOException("复制控制器失败：" + file);
            var copy = AssetDatabase.LoadAssetAtPath<AnimatorController>(destination);
            if (!copy || copy == merge.animator) throw new IOException("增量控制器无效：" + file);
            swaps.Add(merge, copy);
            return copy;
        }

        static void Assign(ModularAvatarMergeAnimator merge, RuntimeAnimatorController value)
        {
            merge.animator = value;
            EditorUtility.SetDirty(merge);
            if (PrefabUtility.IsPartOfPrefabInstance(merge))
                PrefabUtility.RecordPrefabInstancePropertyModifications(merge);
        }
    }
}
