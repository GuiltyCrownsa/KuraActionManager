using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

namespace Kura.ActionInstaller
{
    public sealed partial class ActionInstallerBuilder
    {
        const string HeightLayerName = "动作高度位移";
        const string HeightObjectName = "ActionHeightOffset";
        const string HeightCenterName = "HeightOffsetCenter";
        const string HeightNormalName = "HeightOffset";
        const string HeightReverseName = "HeightOffsetReverse";
        Transform heightRig;
        float heightScale;
        readonly Dictionary<int, int> heightModes = new Dictionary<int, int>();

        internal static Transform FindSharedHeightRig(GameObject avatar, Transform requested, Transform installed)
        {
            var animator = avatar.GetComponent<Animator>();
            if (animator == null || !animator.isHuman) return null;
            var hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            if (hips == null) return null;
            var wrapper = hips.parent;
            // A dedicated non-humanoid wrapper lets the constraint move all animated
            // bones together without writing to a Humanoid bone or to the avatar root.
            if (wrapper == null || wrapper == avatar.transform || wrapper.parent != avatar.transform ||
                wrapper.childCount != 1 || (requested != null && requested != wrapper) ||
                wrapper.GetComponents<Component>().Any(c => !(c is Transform))) return null;
            foreach (var constraint in avatar.GetComponentsInChildren<VRCConstraintBase>(true))
            {
                if (installed != null && constraint.transform.IsChildOf(installed)) continue;
                var target = constraint.TargetTransform != null ? constraint.TargetTransform : constraint.transform;
                if (target == wrapper || target == hips) return null;
            }
            return wrapper;
        }

        // Older clips that carry MotionT.y used the inverse offset convention.
        // Preserve that direction, even when a chain has both clip types.
        internal static int SharedHeightMode(AnimationClip clip, string rigPath)
        {
            if (clip == null || !clip.humanMotion) return 0;
            var bindings = AnimationUtility.GetCurveBindings(clip);
            if (bindings.Any(b => b.type == typeof(Transform) && b.path == rigPath)) return 0;
            return bindings.Any(b => b.type == typeof(Animator) && b.propertyName == "MotionT.y") ? -1 : 1;
        }

        int EntryHeightMode(int index)
        {
            if (heightRig == null) return 0;
            if (heightModes.TryGetValue(index, out int mode)) return mode;
            var entry = entries[index];
            mode = SharedHeightMode(entry.animation, heightRig.name);
            if (mode != 0 && entry.continuations.Any(c => SharedHeightMode(c.animation, heightRig.name) != mode))
                mode = 0;
            heightModes.Add(index, mode);
            return mode;
        }

        internal static void InstallSharedHeightLayer(AnimatorController controller, Transform module, Transform rig, float range,
            string parameter, string destination, int banks = 1)
        {
            if (rig == null) throw new ArgumentNullException(nameof(rig));
            var driver = new GameObject(HeightObjectName).transform;
            driver.SetParent(module, false);
            var constraint = driver.gameObject.AddComponent<VRCPositionConstraint>();
            constraint.TargetTransform = rig;
            constraint.SolveInLocalSpace = true;
            constraint.AffectsPositionX = false;
            constraint.AffectsPositionY = true;
            constraint.AffectsPositionZ = false;
            constraint.GlobalWeight = 1;
            constraint.PositionAtRest = rig.localPosition;
            constraint.PositionOffset = new Vector3(0, rig.localPosition.y, 0);
            constraint.AddSource(new VRCConstraintSource { SourceTransform = driver, Weight = 1 });
            constraint.Locked = true;
            constraint.IsActive = true;

            string binding = AnimationUtility.CalculateTransformPath(driver, module.parent);
            var low = OffsetClip(destination, binding, "HeightOffsetLow", -range);
            var high = OffsetClip(destination, binding, "HeightOffsetHigh", range);
            var center = OffsetClip(destination, binding, HeightCenterName, 0);
            var forward = OffsetTree(destination, parameter, HeightNormalName, low, high);
            var reverse = OffsetTree(destination, parameter, HeightReverseName, high, low);

            // Avatar controller mergers can discard synced layers. A normal layer
            // follows the same resolved action ID as the body controller. Every
            // phase of a shared action has the same height direction, so it does
            // not need a second playback clock or a copy of its transitions.
            var body = controller.layers[0].stateMachine;
            var height = Layer(controller, HeightLayerName);
            var neutral = State(height, "归零", center);
            height.defaultState = neutral;
            var normal = State(height, "正向", forward);
            var reversed = State(height, "反向", reverse);
            var active = parameter.Substring(0, parameter.LastIndexOf('/') + 1) + "Active";
            MatchActive(Any(height, neutral), active, banks, 0);
            foreach (var group in body.states.Select(item => item.state)
                         .Where(state => state.motion != null)
                         .GroupBy(state => int.Parse(state.name.Substring(0, state.name.IndexOf(' ')),
                             System.Globalization.CultureInfo.InvariantCulture)))
            {
                var modes = group.Select(state => SharedHeightMode(state.motion as AnimationClip, rig.name)).Distinct().ToArray();
                if (modes.Length != 1) throw new InvalidOperationException("动作各阶段的高度方向不一致：" + group.Key);
                MatchActive(Any(height, modes[0] == 1 ? normal : modes[0] == -1 ? reversed : neutral), active, banks, group.Key);
            }
            EditorUtility.SetDirty(controller);
        }

        static AnimationClip OffsetClip(string path, string binding, string name, float y)
        {
            var clip = new AnimationClip { name = name, frameRate = 60 };
            // The lower body layer contains no transform binding for the driver.
            foreach (string axis in new[] { "x", "y", "z" })
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(binding, typeof(Transform), "m_LocalPosition." + axis),
                    AnimationCurve.Constant(0, 1f / 60, axis == "y" ? y : 0));
            AssetDatabase.CreateAsset(clip, path + "/" + name + ".anim");
            return clip;
        }

        static BlendTree OffsetTree(string path, string parameter, string name, AnimationClip first, AnimationClip last)
        {
            var tree = new BlendTree { name = name, blendType = BlendTreeType.Simple1D, blendParameter = parameter, useAutomaticThresholds = false };
            tree.AddChild(first, 0);
            tree.AddChild(last, 1);
            AssetDatabase.CreateAsset(tree, path + "/" + name + ".asset");
            return tree;
        }

    }
}
