using System;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using nadena.dev.modular_avatar.core;
using VRC.SDK3.Avatars.Components;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

namespace Kura.ActionInstaller
{
    public static class ActionHeightAudit
    {
        // A manually evaluated editor graph does not run the VRChat constraint
        // player loop. Execute its SDK jobs explicitly for the disposable test rig.
        sealed class ConstraintPreview : IDisposable
        {
            const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            readonly Type manager = typeof(VRCConstraintBase).Assembly.GetType("VRC.Dynamics.VRCConstraintManager");
            readonly VRCPositionConstraint constraint;
            readonly PropertyInfo allow;
            readonly object wasAllowed;

            internal ConstraintPreview(VRCPositionConstraint constraint, Animator animator)
            {
                this.constraint = constraint;
                allow = manager.GetProperty("CanExecuteConstraintJobsInEditMode", Static);
                wasAllowed = allow.GetValue(null);
                try
                {
                    allow.SetValue(null, true);
                    typeof(VRCConstraintBase).GetMethod("SetupAvatarConstraint",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .Invoke(constraint, new object[] { animator.transform, Array.Empty<VRCPhysBoneBase>(), animator, false });
                    Invoke("RegisterConstraint", constraint);
                    Invoke("Sdk_ManuallyRefreshGroups", (object)new VRCConstraintBase[] { constraint });
                }
                catch { Dispose(); throw; }
            }

            object Invoke(string name, params object[] parameters) =>
                manager.GetMethod(name, Static).Invoke(null, parameters);

            internal void Evaluate()
            {
                Invoke("UpdateConstraints");
                var scheduled = (Unity.Jobs.JobHandle)Invoke("ScheduleReadJob", default(Unity.Jobs.JobHandle));
                var schedule = manager.GetMethod("ScheduleExecutionJobs", Static);
                foreach (var stage in Enum.GetValues(schedule.GetParameters()[0].ParameterType))
                    scheduled = (Unity.Jobs.JobHandle)schedule.Invoke(null, new object[] { stage, false, scheduled });
                scheduled.Complete();
                Invoke("PostUpdateConstraints");
            }

            public void Dispose()
            {
                try { Invoke("UnregisterConstraint", constraint); }
                finally { allow.SetValue(null, wasAllowed); }
            }
        }

        static void Copy(Transform source, Transform parent)
        {
            var target = new GameObject(source.name).transform;
            target.SetParent(parent, false);
            target.localPosition = source.localPosition;
            target.localRotation = source.localRotation;
            target.localScale = source.localScale;
            foreach (Transform child in source) Copy(child, target);
        }
        public static string Run(GameObject source, AnimationClip clip)
        {
            var scene = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
            var go = new GameObject("HeightAudit");
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go, scene);
            var profile = ScriptableObject.CreateInstance<ActionInstallProfile>();
            profile.parameterPrefix = "HeightAudit";
            profile.height = true;
            profile.sync = profile.music = profile.headLock = profile.speed = profile.mirror = false;
            profile.groups[0].actions.Add(new ActionEntry { name = "Pose", animation = clip });
            string folder = null;
            var graph = default(PlayableGraph);
            ConstraintPreview constraints = null;
            try
            {
                foreach (Transform child in source.transform) Copy(child, go.transform);
                var animator = go.AddComponent<Animator>(); animator.avatar = source.GetComponent<Animator>().avatar;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                go.AddComponent<VRCAvatarDescriptor>();
                var root = ActionInstallerBuilder.Install(profile, go, null);
                var driver = root.GetComponentInChildren<VRCPositionConstraint>();
                if (driver != null) constraints = new ConstraintPreview(driver, animator);
                var controller = (AnimatorController)root.GetComponents<ModularAvatarMergeAnimator>().Single(m => m.layerType == VRCAvatarDescriptor.AnimLayerType.Action).animator;
                folder = System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(controller)).Replace('\\', '/');
                var state = controller.layers[0].stateMachine.states.Single(s => s.state.name == "1 Pose").state;
                state.speed = 0;
                graph = PlayableGraph.Create("HeightAudit");
                var playable = AnimatorControllerPlayable.Create(graph, controller);
                AnimationPlayableOutput.Create(graph, "body", animator).SetSourcePlayable(playable);
                graph.Play();
                playable.SetInteger("HeightAudit/Active", 1);
                var values = new float[3];
                for (int i = 0; i < 3; i++)
                {
                    playable.SetFloat("HeightAudit/Height", i * .5f);
                    for (int frame = 0; frame < 5; frame++) graph.Evaluate(.02f);
                    constraints?.Evaluate();
                    values[i] = animator.GetBoneTransform(HumanBodyBones.Hips).position.y;
                }
                int direction = AnimationUtility.GetCurveBindings(clip).Any(b =>
                    b.type == typeof(Animator) && b.propertyName == "MotionT.y") ? -1 : 1;
                if ((values[1] - values[0]) * direction < .05f || (values[2] - values[1]) * direction < .05f)
                    throw new Exception("Height does not follow the expected direction: " + string.Join(",", values.Select(v => v.ToString()).ToArray()));
                if (go.GetComponentsInChildren<RectTransform>(true).Length != 0) throw new Exception("RectTransform unexpectedly present");
                playable.SetFloat("HeightAudit/Height", .5f); graph.Evaluate(.02f);
                constraints?.Evaluate();
                if (Mathf.Abs(animator.GetBoneTransform(HumanBodyBones.Hips).position.y - values[1]) > .001f) throw new Exception("Center changed");
                return "PASS ordinary Transform rig; hips at low/center/high=" + string.Join(",", values.Select(v => v.ToString("F4")).ToArray());
            }
            finally
            {
                if (graph.IsValid()) graph.Destroy();
                constraints?.Dispose();
                UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene);
                UnityEngine.Object.DestroyImmediate(profile);
                if (folder != null && folder.StartsWith("Assets/KuraActionInstaller/Generated/HeightAudit_")) AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
