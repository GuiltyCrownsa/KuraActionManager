using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;

namespace Kura.ActionInstaller
{
    public sealed partial class ActionInstallerBuilder
    {
        Transform avatarRoot, objects;
        readonly List<string> presetWarnings = new List<string>();
        readonly Dictionary<string, float> objectDefaults = new Dictionary<string, float>();
        readonly HashSet<string> missingObjects = new HashSet<string>();

        void PrepareObjects(GameObject avatar)
        {
            avatarRoot = avatar.transform;
            if (profile.objectPrefab != null && profile.objectSwitches)
            {
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(profile.objectPrefab, root.transform);
                instance.name = "Objects";
                objects = instance.transform;
            }
        }
        public static bool IsObjectSwitch(EditorCurveBinding b) { return b.type == typeof(GameObject) && b.propertyName == "m_IsActive"; }
        string ResolveObject(string path, bool recordSwitch = true)
        {
            string relative = path;
            string prefix = (profile.objectSourcePrefix ?? "").Trim('/');
            bool oldPrefix = prefix.Length > 0 && path.StartsWith(prefix + "/", StringComparison.Ordinal);
            if (oldPrefix) relative = path.Substring(prefix.Length + 1);
            Transform target = objects == null || relative.Length == 0 ? null : objects.Find(relative);
            if (target == null && profile.adaptPresetBindings && profile.ignoredPresetSwitches.Contains(path)) return null;
            // Never fall back to an old installation for an explicitly migrated prop.
            if (target == null && !oldPrefix && path.Length > 0) target = avatarRoot.Find(path);
            if (target == null || target == avatarRoot || target == root.transform || root.transform.IsChildOf(target))
            {
                missingObjects.Add(path); return null;
            }
            string resolved = AnimationUtility.CalculateTransformPath(target, avatarRoot);
            if (recordSwitch && !objectDefaults.ContainsKey(resolved)) objectDefaults[resolved] = target.gameObject.activeSelf ? 1 : 0;
            return resolved;
        }
        AnimationClip BodyClip(AnimationClip source, string name, ActionLoopMode loopMode = ActionLoopMode.FollowClip)
        {
            if (source == null) return null;
            var switches = AnimationUtility.GetCurveBindings(source).Where(IsObjectSwitch).ToArray();
            var prefix = (profile.objectSourcePrefix ?? "").Trim('/') + "/";
            bool remap = objects != null && AnimationUtility.GetCurveBindings(source).Any(b => b.path.StartsWith(prefix, StringComparison.Ordinal));
            if (switches.Length == 0 && !remap && loopMode == ActionLoopMode.FollowClip) return source;
            var copy = UnityEngine.Object.Instantiate(source); copy.name = name;
            foreach (var binding in AnimationUtility.GetCurveBindings(copy))
            {
                if (IsObjectSwitch(binding)) { AnimationUtility.SetEditorCurve(copy, binding, null); continue; }
                if (objects != null && binding.path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    var target = objects.Find(binding.path.Substring(prefix.Length));
                    var curve = AnimationUtility.GetEditorCurve(copy, binding);
                    AnimationUtility.SetEditorCurve(copy, binding, null);
                    if (target != null)
                    {
                        var mapped = binding; mapped.path = AnimationUtility.CalculateTransformPath(target, avatarRoot);
                        AnimationUtility.SetEditorCurve(copy, mapped, curve);
                    }
                }
            }
            ApplyLoop(copy, loopMode);
            return copy; // GenerateBody owns this temporary copy until it is saved or discarded.
        }
        static void ApplyLoop(AnimationClip clip, ActionLoopMode mode)
        {
            if (mode == ActionLoopMode.FollowClip) return;
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = mode == ActionLoopMode.Loop;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
        }
        void RememberAction(AnimatorState state, string parameter, int value)
        {
            var d = state.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
            // Controller-only parameters are not expression/network parameters; each client tracks its own state.
            d.localOnly = false;
            d.parameters.Add(new VRC_AvatarParameterDriver.Parameter { name = P(parameter), type = VRC_AvatarParameterDriver.ChangeType.Set, value = value });
        }
        void EnterAction(AnimatorStateMachine sm, AnimatorState state, string parameter, int id)
        {
            var t = Any(sm, state); MatchActive(t, id);
            t.AddCondition(AnimatorConditionMode.NotEqual, id, P(parameter));
        }
        void ConfigureSpeed(AnimatorState state, float speed)
        {
            state.speed = speed * (profile.speed ? 2 : 1);
            if (profile.speed) { state.speedParameterActive = true; state.speedParameter = P("Speed"); }
        }
        void ContinueAction(AnimatorState previous, AnimatorState next, ActionContinuation part, int id)
        {
            var t = previous.AddTransition(next); t.hasExitTime = true; t.exitTime = part.exitTime;
            t.duration = part.duration; t.hasFixedDuration = part.fixedDuration; t.offset = part.offset;
            t.interruptionSource = TransitionInterruptionSource.SourceThenDestination;
            MatchActive(t, id);
        }
        Dictionary<string, AnimationCurve> SwitchCurves(params AnimationClip[] clips)
        {
            var result = new Dictionary<string, AnimationCurve>();
            foreach (var source in clips.Where(c => c != null))
                foreach (var b in AnimationUtility.GetCurveBindings(source).Where(IsObjectSwitch))
                {
                    var path = ResolveObject(b.path);
                    switchBindings[b.path] = SwitchKey(b.path, path);
                    if (path != null) result[path] = AnimationUtility.GetEditorCurve(source, b);
                }
            return result;
        }
        AnimationClip EffectClip(string name, AnimationClip body, Dictionary<string, AnimationCurve> curves, Dictionary<string, float> carry)
        {
            var clip = Clip(name); float length = body == null ? 1f / 60 : Mathf.Max(body.length, 1f / 60);
            foreach (var baseline in objectDefaults)
            {
                AnimationCurve curve;
                if (!curves.TryGetValue(baseline.Key, out curve)) curve = AnimationCurve.Constant(0, length, carry.ContainsKey(baseline.Key) ? carry[baseline.Key] : baseline.Value);
                curve = new AnimationCurve(curve.keys) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode };
                if (curve.length > 0 && curve.keys[curve.length - 1].time < length) curve.AddKey(new Keyframe(length, curve.Evaluate(length), float.PositiveInfinity, float.PositiveInfinity));
                // m_IsActive must use Unity's float binding. DiscreteCurve samples in
                // the editor but does not drive GameObject activation in a playable.
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(baseline.Key, typeof(GameObject), "m_IsActive"), curve);
                carry[baseline.Key] = curve.Evaluate(length);
            }
            if (body != null)
            {
                var settings = AnimationUtility.GetAnimationClipSettings(body);
                settings.startTime = 0; settings.stopTime = length;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
            }
            return clip;
        }
        // Prop movement can outlast the body intro. Give it its own clock and explicit reset,
        // without writing m_IsActive again or taking ownership of any avatar bones.
        void AddPropMotion(AnimatorController controller, ActionEntry entry, int id)
        {
            var source = entry.objectAnimation;
            var bindings = AnimationUtility.GetCurveBindings(source);
            var roots = bindings.Where(IsObjectSwitch).Select(b => b.path).Where(x => x.Length > 0).ToArray();
            var curves = bindings.Where(b => b.type == typeof(Transform) &&
                roots.Any(path => b.path == path || b.path.StartsWith(path + "/", StringComparison.Ordinal))).ToArray();
            if (curves.Length == 0) throw new InvalidOperationException(entry.name + " 的物件开关下没有变换曲线。");
            var motion = new AnimationClip { name = "PropMotion" + id, frameRate = source.frameRate };
            var rest = new AnimationClip { name = "PropReset" + id, frameRate = source.frameRate };
            AssetDatabase.AddObjectToAsset(motion, controller);
            AssetDatabase.AddObjectToAsset(rest, controller);
            foreach (var original in curves)
            {
                var binding = original;
                binding.path = ResolveObject(original.path, false);
                if (binding.path == null) throw new InvalidOperationException("找不到物件动画目标 " + original.path);
                var curve = AnimationUtility.GetEditorCurve(source, original);
                AnimationUtility.SetEditorCurve(motion, binding, curve);
                AnimationUtility.SetEditorCurve(rest, binding, AnimationCurve.Constant(0, 1f / source.frameRate, curve.Evaluate(0)));
            }
            AnimationUtility.SetAnimationClipSettings(motion, AnimationUtility.GetAnimationClipSettings(source));
            var sm = Layer(controller, "物件变换 " + id);
            var idle = State(sm, "复位", rest);
            var active = State(sm, id + " " + entry.name, motion);
            ConfigureSpeed(active, entry.baseSpeed);
            MatchActive(Any(sm, active), id);
            ExcludeActive(Any(sm, idle), id);
        }

        // A portable preset keeps the original expression clip. Only the
        // per-avatar FX subasset is retargeted, and only for unambiguous names.
        AnimationClip PresetFace(AnimatorController c, ActionEntry entry)
        {
            var source = entry.expressionAnimation;
            var bindings = AnimationUtility.GetCurveBindings(source);
            if (bindings.Length == 0 || bindings.Any(b => b.type != typeof(SkinnedMeshRenderer) ||
                !b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal)) ||
                AnimationUtility.GetObjectReferenceCurveBindings(source).Length > 0 || source.events.Length > 0)
                throw new InvalidOperationException(entry.name + " 的表情动画仅支持形态键曲线。");
            var targets = avatarRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(r => r.sharedMesh && !r.transform.IsChildOf(root.transform)).ToArray();
            var mapped = new Dictionary<EditorCurveBinding, EditorCurveBinding>();
            foreach (var b in bindings)
            {
                string shape = b.propertyName.Substring("blendShape.".Length);
                var candidates = targets.Where(r => r.sharedMesh.GetBlendShapeIndex(shape) >= 0).ToArray();
                var direct = candidates.FirstOrDefault(r => AnimationUtility.CalculateTransformPath(r.transform, avatarRoot) == b.path);
                var match = direct ? direct : candidates.Length == 1 ? candidates[0] : null;
                if (!match) continue;
                var dest = b;
                dest.path = AnimationUtility.CalculateTransformPath(match.transform, avatarRoot);
                if (!mapped.ContainsKey(dest)) mapped.Add(dest, b);
            }
            if (mapped.Count < bindings.Length)
                presetWarnings.Add($"动作 {entry.name} 有 {bindings.Length - mapped.Count} 条表情曲线未匹配，已跳过。");
            if (mapped.Count == 0) return null;
            if (mapped.Count == bindings.Length && mapped.All(pair => pair.Key.path == pair.Value.path)) return source;
            var copy = UnityEngine.Object.Instantiate(source);
            copy.ClearCurves();
            foreach (var pair in mapped)
                AnimationUtility.SetEditorCurve(copy, pair.Key, AnimationUtility.GetEditorCurve(source, pair.Value));
            AnimationUtility.SetAnimationClipSettings(copy, AnimationUtility.GetAnimationClipSettings(source));
            AssetDatabase.AddObjectToAsset(copy, c);
            return copy;
        }

        // Blend shapes belong in FX. Use the same resolved ID and speed as the body
        // for both manual playback and synchronized playback, without cloning the dance.
        void ExpressionEffects(AnimatorController c)
        {
            var sm = Layer(c, "动作表情");
            var neutral = new AnimationClip { name = "ExpressionReset", frameRate = 60 };
            AssetDatabase.AddObjectToAsset(neutral, c);
            var idle = State(sm, "表情复位", neutral);
            var reset = Any(sm, idle);
            var seen = new HashSet<EditorCurveBinding>();
            for (int i = 0; i < entries.Count; ++i)
            {
                var entry = entries[i];
                var face = entry.expressionAnimation;
                if (!face) continue;
                if (profile.adaptPresetBindings) face = PresetFace(c, entry);
                if (!face) continue;
                var bindings = AnimationUtility.GetCurveBindings(face);
                if (bindings.Length == 0 || AnimationUtility.GetObjectReferenceCurveBindings(face).Length != 0 || face.events.Length != 0)
                    throw new InvalidOperationException(entry.name + " 的表情动画仅支持形态键曲线。");
                foreach (var b in bindings)
                {
                    var target = string.IsNullOrEmpty(b.path) ? avatarRoot : avatarRoot.Find(b.path);
                    var skin = target ? target.GetComponent<SkinnedMeshRenderer>() : null;
                    if (b.type != typeof(SkinnedMeshRenderer) || !b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal) ||
                        !skin || !skin.sharedMesh || skin.sharedMesh.GetBlendShapeIndex(b.propertyName.Substring("blendShape.".Length)) < 0)
                        throw new InvalidOperationException(entry.name + " 的表情没有匹配到形态键 " + b.path + "/" + b.propertyName);
                    if (seen.Add(b))
                        AnimationUtility.SetEditorCurve(neutral, b, AnimationCurve.Constant(0, 1f / 60, 0));
                }
                bool loop = entry.loopMode == ActionLoopMode.FollowClip ? entry.animation.isLooping : entry.loopMode == ActionLoopMode.Loop;
                if (face.isLooping != loop)
                {
                    face = UnityEngine.Object.Instantiate(face);
                    ApplyLoop(face, loop ? ActionLoopMode.Loop : ActionLoopMode.Once);
                    AssetDatabase.AddObjectToAsset(face, c);
                }
                var state = State(sm, (i + 1) + " " + entry.name, face);
                ConfigureSpeed(state, entry.baseSpeed);
                MatchActive(Any(sm, state), i + 1);
                ExcludeActive(reset, i + 1);
            }
            if (seen.Count == 0) MatchActive(reset, 0);
        }

        void ObjectEffects()
        {
            bool hasExpressions = entries.Any(e => e.expressionAnimation);
            if (!profile.objectSwitches && !hasExpressions) return;
            var phases = entries.Select((e, i) => !profile.objectSwitches || !current.rows[i].switches
                ? Array.Empty<Dictionary<string, AnimationCurve>>()
                : new[] { SwitchCurves(e.objectAnimation, e.animation) }
                    .Concat(e.continuations.Select(p => SwitchCurves(p.animation))).ToArray()).ToArray();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (!profile.objectSwitches || !e.playObjectMotion) continue;
                if (!e.objectAnimation || phases[i].Length == 0 || phases[i][0].Count == 0 ||
                    AnimationUtility.GetCurveBindings(e.objectAnimation).Any(b => IsObjectSwitch(b) && missingObjects.Contains(b.path)))
                    throw new InvalidOperationException(e.name + " 的物件开关未绑定，已取消安装。");
            }
            if (missingObjects.Count > 0)
                System.IO.File.WriteAllText(folder + "/未匹配物件.txt", "以下动画物件路径不存在，未生成这些开关：\n" + string.Join("\n", missingObjects.OrderBy(x => x).ToArray()));
            if (objectDefaults.Count == 0 && !hasExpressions) return;
            var c = Controller("物件开关", VRCAvatarDescriptor.AnimLayerType.FX, true);
            if (profile.speed) Param(c, P("Speed"), AnimatorControllerParameterType.Float, .5f);
            if (objectDefaults.Count == 0) { ExpressionEffects(c); return; }
            Param(c, P("ObjectCurrent"), AnimatorControllerParameterType.Int);
            var sm = Layer(c, "动作物件开关");
            var idle = State(sm, "停止", EffectClip("ObjectsReset", null, new Dictionary<string, AnimationCurve>(), new Dictionary<string, float>()));
            RememberAction(idle, "ObjectCurrent", 0);
            // All actions without prop curves share the reset state. A single
            // AND transition excludes only the action IDs which own prop curves.
            var affected = Enumerable.Range(0, entries.Count).Where(i => phases[i].Any(p => p.Count > 0)).ToArray();
            var reset = Any(sm, idle);
            foreach (int i in affected) ExcludeActive(reset, i + 1);
            for (int i = 0; i < entries.Count; i++)
            {
                if (!affected.Contains(i)) continue;
                var entry = entries[i]; var carry = new Dictionary<string, float>();
                if (entry.playObjectMotion) AddPropMotion(c, entry, i + 1);
                var first = State(sm, (i + 1) + " " + entry.name, EffectClip("Objects" + (i + 1), entry.animation, phases[i][0], carry));
                ApplyLoop((AnimationClip)first.motion, entry.loopMode);
                ConfigureSpeed(first, entry.baseSpeed); RememberAction(first, "ObjectCurrent", i + 1); EnterAction(sm, first, "ObjectCurrent", i + 1);
                var previous = first;
                for (int phase = 0; phase < entry.continuations.Count; phase++)
                {
                    var part = entry.continuations[phase];
                    var next = State(sm, (i + 1) + " / " + (phase + 1), EffectClip("Objects" + (i + 1) + "_" + (phase + 1), part.animation, phases[i][phase + 1], carry));
                    ApplyLoop((AnimationClip)next.motion, part.loopMode);
                    ConfigureSpeed(next, part.speed); ContinueAction(previous, next, part, i + 1); previous = next;
                }
            }
            if (hasExpressions) ExpressionEffects(c);
        }
    }
}
