using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kura.ActionInstaller
{
    public sealed partial class ActionInstallerBuilder
    {
        // A single body clip is enough when the height layer controls the rig.
        // Only serialize a new clip when remapping is required or the optimized
        // copy is actually smaller. Never edit a source clip, including FBX subassets.
        int compactClips, compactKeys;
        long compactBytes;
        readonly Dictionary<(AnimationClip, ActionLoopMode), AnimationClip> generatedBodies =
            new Dictionary<(AnimationClip, ActionLoopMode), AnimationClip>();

        string OptimizationReport()
        {
            return compactClips == 0 ? "" :
                $"\n本次精简 {compactClips} 段，减少 {compactKeys:N0} 个肌肉关键帧。Unity 动画数据估算减少 {compactBytes / 1024.0:N1} KiB。";
        }

        static readonly System.Reflection.MethodInfo GetStats = typeof(AnimationUtility).GetMethod(
            "GetAnimationClipStats", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public, null, new[] { typeof(AnimationClip) }, null);
        static readonly System.Reflection.FieldInfo StatsSize = GetStats?.ReturnType.GetField("size",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        static int ClipSize(AnimationClip clip)
        {
            if (StatsSize == null) return 0;
            try { return Convert.ToInt32(StatsSize.GetValue(GetStats.Invoke(null, new object[] { clip }))); }
            catch (Exception) { return 0; } // No estimate on this editor version: keep the source.
        }

        Motion GenerateBody(AnimationClip source, string suffix, ActionLoopMode loopMode, bool endpoints)
        {
            var key = (source, loopMode);
            if (!endpoints && generatedBodies.TryGetValue(key, out var cached)) return cached;
            string name = "Body" + suffix;
            var body = BodyClip(source, name, loopMode);
            AnimationClip smaller = null;
            try
            {
                if (endpoints) return HeightMotion(body, "HeightBody" + suffix);
                var chosen = body;
                if (!profile.keepMuscleKeys && body.humanMotion && body.length > 0 && StatsSize != null)
                {
                    smaller = Object.Instantiate(body);
                    int removed = OptimizeHeightCurves(smaller);
                    if (removed > 0 && smaller.length == body.length && smaller.frameRate == body.frameRate &&
                        smaller.isLooping == body.isLooping && smaller.humanMotion)
                    {
                        int before = ClipSize(body), after = ClipSize(smaller);
                        if (after > 0 && after < before)
                        {
                            chosen = smaller;
                            compactClips++;
                            compactKeys += removed;
                            compactBytes += before - after;
                        }
                    }
                }
                if (chosen != source)
                {
                    chosen.name = name;
                    AssetDatabase.CreateAsset(chosen, folder + "/" + name + ".anim");
                    if (!EditorUtility.IsPersistent(chosen)) throw new InvalidOperationException("未能生成动作 " + name);
                }
                generatedBodies[key] = chosen;
                return chosen;
            }
            finally
            {
                if (body != source && body && !EditorUtility.IsPersistent(body)) Object.DestroyImmediate(body);
                if (smaller && !EditorUtility.IsPersistent(smaller)) Object.DestroyImmediate(smaller);
            }
        }


        Motion HeightMotion(AnimationClip source, string name)
        {
            if (!profile.height || source == null) return source;
            var tree = new BlendTree { name = name, blendType = BlendTreeType.Simple1D, blendParameter = P("Height"), useAutomaticThresholds = false };
            AssetDatabase.CreateAsset(tree, folder + "/" + name + ".asset");
            var basis = Object.Instantiate(source);
            try
            {
                if (!profile.keepMuscleKeys) OptimizeHeightCurves(basis);
                AddHeightEndpoints(tree, basis, name);
            }
            finally { Object.DestroyImmediate(basis); }
            EditorUtility.SetDirty(tree);
            return tree;
        }

        void AddHeightEndpoints(BlendTree tree, AnimationClip source, string name)
        {
            for (int endpoint = 0; endpoint < 2; endpoint++)
            {
                var clip = Object.Instantiate(source);
                clip.name = name + (endpoint == 0 ? "_Down" : "_Up");
                float offset = (endpoint == 0 ? -1 : 1) * profile.heightRange;
                var motionY = AnimationUtility.GetCurveBindings(clip).Where(b => b.type == typeof(Animator) && b.propertyName == "MotionT.y").ToArray();
                if (motionY.Length > 0)
                {
                    foreach (var binding in motionY)
                    {
                        var curve = AnimationUtility.GetEditorCurve(clip, binding);
                        var keys = curve.keys;
                        for (int k = 0; k < keys.Length; k++) keys[k].value += offset;
                        curve.keys = keys;
                        AnimationUtility.SetEditorCurve(clip, binding, curve);
                    }
                }
                else
                {
                    var settings = AnimationUtility.GetAnimationClipSettings(clip);
                    settings.level -= offset;
                    AnimationUtility.SetAnimationClipSettings(clip, settings);
                }
                AssetDatabase.CreateAsset(clip, folder + "/" + clip.name + ".anim");
                tree.AddChild(clip, endpoint);
            }
        }

        // Humanoid muscle values are normalized. Reserve a small numerical margin
        // below the limit for Unity's float arithmetic and clip serialization.
        const double MuscleCurveError = 0.00075;
        static readonly HashSet<string> MuscleBindings = new HashSet<string>(HumanTrait.MuscleName, StringComparer.Ordinal);

        internal static int OptimizeHeightCurves(AnimationClip clip)
        {
            if (!clip.humanMotion) return 0;
            var bindings = new List<EditorCurveBinding>();
            var curves = new List<AnimationCurve>();
            int removed = 0;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                // Leave root motion, all IK translations and rotations, blend shapes,
                // scale, and stepped/weighted animation unmodified.
                if (binding.type != typeof(Animator) || binding.path != "" || !MuscleBindings.Contains(binding.propertyName)) continue;
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                var keys = curve.keys;
                if (keys.Length < 3 || keys.Any(k => k.weightedMode != WeightedMode.None ||
                    !Finite(k.time) || !Finite(k.value) || !Finite(k.inTangent) || !Finite(k.outTangent))) continue;
                if (Enumerable.Range(1, keys.Length - 1).Any(i => keys[i].time <= keys[i - 1].time)) continue;
                var kept = new List<Keyframe>(keys.Length) { keys[0] };
                KeepEndpoints(keys, 0, keys.Length - 1, kept);
                if (kept.Count == keys.Length) continue;
                curve.keys = kept.ToArray();
                bindings.Add(binding);
                curves.Add(curve);
                removed += keys.Length - kept.Count;
            }
            if (bindings.Count != 0) AnimationUtility.SetEditorCurves(clip, bindings.ToArray(), curves.ToArray());
            return removed;
        }

        static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        static void KeepEndpoints(Keyframe[] keys, int first, int last, List<Keyframe> kept)
        {
            if (last == first + 1 || WithinError(keys, first, last))
            {
                kept.Add(keys[last]);
                return;
            }
            int midpoint = first + (last - first) / 2;
            KeepEndpoints(keys, first, midpoint, kept);
            KeepEndpoints(keys, midpoint, last, kept);
        }

        static bool WithinError(Keyframe[] keys, int first, int last)
        {
            var start = keys[first];
            var end = keys[last];
            double length = (double)end.time - start.time;
            double v0 = start.value, v1 = end.value;
            double d0 = length * start.outTangent, d1 = length * end.inTangent;
            double a = 2 * (v0 - v1) + d0 + d1;
            double b = 3 * (v1 - v0) - 2 * d0 - d1;
            double leftValue = v0, leftSlope = start.outTangent;
            for (int i = first + 1; i <= last; i++)
            {
                var left = keys[i - 1];
                var right = keys[i];
                double u = ((double)right.time - start.time) / length;
                double rightValue = ((a * u + b) * u + d0) * u + v0;
                double rightSlope = ((3 * a * u + 2 * b) * u + d0) / length;
                double valueErrorLeft = leftValue - left.value;
                double valueErrorRight = rightValue - right.value;
                double third = ((double)right.time - left.time) / 3;
                // The error is cubic on each original segment. Its four Bezier
                // control values bound the error for every time on that segment.
                if (Math.Abs(valueErrorLeft) > MuscleCurveError || Math.Abs(valueErrorRight) > MuscleCurveError ||
                    Math.Abs(valueErrorLeft + third * (leftSlope - left.outTangent)) > MuscleCurveError ||
                    Math.Abs(valueErrorRight - third * (rightSlope - right.inTangent)) > MuscleCurveError) return false;
                leftValue = rightValue;
                leftSlope = rightSlope;
            }
            return true;
        }
    }
}
