using System;
using UnityEditor;
using UnityEngine;

namespace Kura.ActionInstaller
{
    // Per-editor, per-project setting. No scene, avatar, sync or preset dependency.
    // The bundle contains only render data. Build the hierarchy inside the
    // PreviewRenderUtility which owns it and releases it after each capture.
    [PreferBinarySerialization]
    internal sealed class ActionThumbnailModel : ScriptableObject
    {
        [Serializable]
        internal struct Node
        {
            public string name;
            public int parent;
            public Vector3 position, scale;
            public Quaternion rotation;
            public bool active;
        }

        [Serializable]
        internal struct Skin
        {
            public Mesh mesh;
            public Material[] materials;
            public int transformIndex, root;
            public int[] bones;
            public Bounds bounds;
        }

        [HideInInspector] public Avatar humanoid;
        [HideInInspector] public Node[] nodes;
        [HideInInspector] public Skin[] skins;

        internal Animator CreateIn(PreviewRenderUtility preview)
        {
            var transforms = new Transform[nodes.Length];
            for (int i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                var go = new GameObject(node.name);
                var t = transforms[i] = go.transform;
                if (i == 0) preview.AddSingleGO(go);
                else t.SetParent(transforms[node.parent], false);
                go.SetActive(i == 0 || node.active);
                t.localPosition = node.position;
                t.localRotation = node.rotation;
                t.localScale = node.scale;
            }
            foreach (var skin in skins)
            {
                var renderer = transforms[skin.transformIndex].gameObject.AddComponent<SkinnedMeshRenderer>();
                renderer.sharedMesh = skin.mesh;
                renderer.sharedMaterials = skin.materials;
                renderer.rootBone = transforms[skin.root];
                renderer.bones = Array.ConvertAll(skin.bones, index => transforms[index]);
                renderer.localBounds = skin.bounds;
                renderer.quality = SkinQuality.Bone4;
                renderer.updateWhenOffscreen = true;
            }
            var animator = transforms[0].gameObject.AddComponent<Animator>();
            animator.avatar = humanoid;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.Rebind();
            return animator;
        }

        const string DataGuid = "07a36ae2afae3e840ba157d40249edac";
        static readonly string Key = "Kura.Actions.Thumbnail." + Hash128.Compute(Application.dataPath);
        static readonly string[] Names = { "原版辉夜（轻量）", "自定义素体", "跟随安装角色" };
        static readonly string[] StandardNames = { "自定义素体", "跟随安装角色" };
        const string OriginalGuid = "0ed0aa9aed6b65f48b7cc4d77c6567c0";
        static string dataPath, originalPath;
        static string ExistingPath(string guid)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            // Unity can retain a recently deleted GUID until the next editor restart.
            return !string.IsNullOrEmpty(path) && AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) == guid &&
                AssetDatabase.GetMainAssetTypeAtPath(path) != null ? path : "";
        }
        static string DataPath => dataPath ?? (dataPath = ExistingPath(DataGuid));
        static string OriginalPath => originalPath ?? (originalPath = ExistingPath(OriginalGuid));
        static bool HasStudio => DataPath.Length != 0 || (OriginalPath.Length != 0 && Shader.Find("lilToon"));
        static readonly string[] OriginalNames = { "原版辉夜（本地）", "自定义素体", "跟随安装角色" };
        static GameObject original;
        internal static bool IsOriginal(GameObject model) => model && model == original && Mode == 0;
        static ActionThumbnailModel studio;
        static GameObject custom;
        static string triedId;
        static int Mode
        {
            get
            {
                int mode = Mathf.Clamp(EditorPrefs.GetInt(Key + ".mode", 0), 0, 2);
                // Public installs work without any optional local studio assets.
                return mode == 0 && !HasStudio ? 2 : mode;
            }
        }

        static ActionThumbnailModel()
        {
            EditorApplication.hierarchyChanged += () => { if (!custom) triedId = null; };
            EditorApplication.projectChanged += () => { triedId = null; dataPath = originalPath = null; studio = null; original = null; };
        }

        static GameObject GetCustom()
        {
            if (custom) return custom;
            var id = EditorPrefs.GetString(Key + ".custom", "");
            if (triedId == id) return null;
            triedId = id;
            if (GlobalObjectId.TryParse(id, out var key))
                custom = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(key) as GameObject;
            return custom;
        }

        internal static void Select(int mode, GameObject model)
        {
            if (mode == 1)
            {
                custom = model;
                triedId = "";
                if (model && (EditorUtility.IsPersistent(model) || !string.IsNullOrEmpty(model.scene.path)))
                {
                    var id = GlobalObjectId.GetGlobalObjectIdSlow(model);
                    if (id.targetObjectId != 0) triedId = id.ToString();
                }
                EditorPrefs.SetString(Key + ".custom", triedId);
            }
            EditorPrefs.SetInt(Key + ".mode", mode);
        }

        static UnityEngine.Object Get(int mode, GameObject avatar)
        {
            if (mode == 2) return avatar;
            if (mode == 1) return GetCustom();
            if (DataPath.Length != 0)
            {
                if (!studio) studio = AssetDatabase.LoadAssetAtPath<ActionThumbnailModel>(DataPath);
                return studio;
            }
            if (!original && OriginalPath.Length != 0)
                original = AssetDatabase.LoadAssetAtPath<GameObject>(OriginalPath);
            return original;
        }

        static string Issue(int mode, UnityEngine.Object source)
        {
            if (mode == 0 && DataPath.Length != 0)
            {
                var rig = source as ActionThumbnailModel;
                if (!rig || !rig.humanoid || !rig.humanoid.isValid || !rig.humanoid.isHuman ||
                    rig.nodes == null || rig.nodes.Length == 0 || rig.skins == null || rig.skins.Length == 0)
                    return "本地拍摄数据不完整，请选择其他拍摄素体。";
                return Shader.Find("lilToon") ? null : "本地辉夜需要 lilToon，请安装后再拍摄，或选择自定义素体。";
            }
            var model = source as GameObject;
            if (!model) return mode == 1 ? "请拖入自定义 Humanoid 根物件或预制体。场景物件需在当前打开的场景中。"
                : "请选择安装角色，或改用独立拍摄素体。";
            var animator = model.GetComponent<Animator>();
            if (!animator || !animator.avatar || !animator.avatar.isValid || !animator.avatar.isHuman)
                return "拍摄素体根物件需要有效的 Humanoid Animator。";
            return null;
        }

        internal static UnityEngine.Object Resolve(GameObject avatar)
        {
            int mode = Mode;
            var model = Get(mode, avatar);
            var issue = Issue(mode, model);
            if (issue != null) throw new InvalidOperationException(issue);
            return model;
        }

        internal static bool Draw(GameObject avatar)
        {
            int mode = Mode;
            UnityEngine.Object model;
            using (new EditorGUILayout.HorizontalScope())
            {
                var label = new GUIContent("拍摄素体", "只用于缩略图。选择按本机工程记忆，不更改安装目标或已拍好的图标，也不随动作预设导出。");
                int first = HasStudio ? 0 : 1;
                int next = first + EditorGUILayout.Popup(label, mode - first, first != 0 ? StandardNames : DataPath.Length > 0 ? Names : OriginalNames,
                    GUILayout.Width(EditorGUIUtility.labelWidth + 166f));
                if (next != mode) Select(next, next == 1 ? GetCustom() : null);
                mode = next;
                model = Get(mode, avatar);
                if (mode == 1)
                {
                    var value = (GameObject)EditorGUILayout.ObjectField(model, typeof(GameObject), true);
                    if (value != model) { model = value; Select(1, value); }
                }
            }
            var issue = Issue(mode, model);
            if (issue != null) EditorGUILayout.HelpBox(issue, MessageType.Warning);
            return issue == null;
        }
    }
}
