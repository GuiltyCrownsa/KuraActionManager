using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using nadena.dev.modular_avatar.core;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDKBase;
using Object = UnityEngine.Object;

namespace Kura.ActionInstaller
{
    public sealed partial class ActionInstallerBuilder
    {
        // One local selector and one replicated active Int per 255 actions.
        internal const int BankSize = byte.MaxValue;
        internal const int MaxActions = (256 / 8) * BankSize; // Before other synced parameters.
        internal static int BankCount(int count) => count <= 0 ? 1 : 1 + (count - 1) / BankSize;
        internal static int Bank(int id) => id == 0 ? 0 : (id - 1) / BankSize;
        internal static int Slot(int id) => id == 0 ? 0 : 1 + (id - 1) % BankSize;
        static string BankName(string name, int bank) => bank == 0 ? name : name + (bank + 1);
        int Banks => BankCount(entries.Count);
        string Active(int bank) => BankName(P("Active"), bank);
        string Selected(int bank) => BankName(P("Selected"), bank);

        // Menu positions and stable dance IDs are independent. Extra wire banks
        // use distinct tags so legacy receivers see stop, never a different dance.
        int[] syncBanks;
        internal static int[] SyncBanks(IEnumerable<int> ids) =>
            ids.Where(id => id > 0 && id <= MaxActions).Select(Bank).Append(0).Distinct().OrderBy(x => x).ToArray();
        static int SyncBit(int bank, int offset) => bank * 8 + offset + 1;
        internal static string WireCode(int id) =>
            (id <= BankSize ? "" : "通道" + (Bank(id) + 1) + " ") + Convert.ToString(Slot(id), 2).PadLeft(8, '0');

        ActionInstallProfile profile;
        List<ActionEntry> entries;
        Dictionary<ActionEntry, int> syncIds;
        string folder, prefix;
        GameObject root;
        string P(string name) { return prefix + "/" + name; }
        [Obsolete("This legacy lookup cannot resolve profile-wide assignments. Use ActionSyncIds.Resolve(profile).")]
        public static int SyncId(ActionEntry entry, int index) { return entry.importedSyncId == 0 ? index : entry.importedSyncId; }
        public static string SyncParameter(ActionInstallProfile p, int bit)
        {
            if (bit <= 8) return p.syncPrefix + bit + (p.legacySyncNames ? bit.ToString() : "");
            return p.syncPrefix + "_Ext" + (1 + (bit - 1) / 8) + "_" + (1 + (bit - 1) % 8);
        }

        internal static string ValidateProfile(ActionInstallProfile p)
        {
            if (p == null) return "请先新建或选择配置。";
            var overrideNames = new System.Collections.Generic.HashSet<string>();
            foreach (var item in p.parameterOverrides)
            {
                if (string.IsNullOrWhiteSpace(item.parameter) || item.parameter != item.parameter.Trim()) return "临时参数名称不能为空或带有首尾空格。";
                if (!overrideNames.Add(item.parameter)) return "临时参数重复：" + item.parameter;
                if (item.parameter.StartsWith(p.parameterPrefix + "/", StringComparison.Ordinal)) return "不能临时修改动作管理器自身参数：" + item.parameter;
                if (float.IsNaN(item.actionValue) || float.IsInfinity(item.actionValue)) return "临时参数值无效：" + item.parameter;
            }
            if (!Regex.IsMatch(p.parameterPrefix ?? "", @"^[A-Za-z][A-Za-z0-9_]*$")) return "安装标识只能包含英文字母、数字和下划线，并以字母开头。";
            if (p.sync && (!Regex.IsMatch(p.syncPrefix ?? "", @"^[A-Za-z][A-Za-z0-9_]*$"))) return "同步前缀只能包含英文字母、数字和下划线，并以字母开头。";
            if (string.IsNullOrWhiteSpace(p.menuName)) return "总菜单名称不能为空。";
            if (p.groups == null || p.groups.Count == 0) return "至少建立一个动作分组。";
            int count = 0;
            foreach (var group in p.groups)
            {
                if (string.IsNullOrWhiteSpace(group.name)) return "分组名称不能为空。";
                if (group.capacity < 1 || group.actions.Count > group.capacity) return "分组「" + group.name + "」超过容量，请提高容量或移出动作。";
                foreach (var e in group.actions)
                {
                    if (e.animation == null || string.IsNullOrWhiteSpace(e.name)) return "分组「" + group.name + "」有未填写的动作或名称。";
                    if (e.animation.legacy) return "动作「" + e.name + "」是 Legacy 动画，需先转换为 Humanoid 动画。";
                    if (e.expressionAnimation && (e.expressionAnimation.legacy || e.expressionAnimation.humanMotion ||
                        Mathf.Abs(e.expressionAnimation.length - e.animation.length) > .001f))
                        return "动作「" + e.name + "」的表情需为与首段等长的独立形态键动画。";
                    if (e.baseSpeed < 0 || float.IsNaN(e.baseSpeed) || float.IsInfinity(e.baseSpeed)) return "动作「" + e.name + "」的原始速度无效。";
                    foreach (var part in e.continuations)
                        if (part.animation == null || part.animation.legacy || part.exitTime < 0 || part.duration < 0 || part.speed < 0 ||
                            float.IsNaN(part.exitTime + part.duration + part.offset + part.speed) || float.IsInfinity(part.exitTime + part.duration + part.offset + part.speed))
                            return "动作「" + e.name + "」的后续动画或切换参数无效。";
                    count++;
                }
            }
            if (count < 1) return "请至少添加一个动作。";
            if (count > MaxActions || NetworkBits(p, count) > 256) return "动作管理器自身的联网参数已超过 256 bit，请减少动作或关闭部分功能。";
            if (p.sync)
            {
                string syncError = ActionSyncIds.Validate(p);
                if (syncError != null) return syncError;
            }
            if (p.height && (p.heightRange <= 0 || float.IsNaN(p.heightRange) || float.IsInfinity(p.heightRange))) return "高度范围需要是大于 0 的有限数值。";
            return null;
        }

        public static string Validate(ActionInstallProfile p, GameObject avatar, Transform heightRoot)
        {
            if (!p) return "请先新建或选择配置。";
            if (avatar == null || avatar.GetComponent<VRCAvatarDescriptor>() == null) return "请拖入含 Avatar Descriptor 的角色根物件。";
            var animator = avatar.GetComponent<Animator>();
            if (animator == null || !animator.isHuman) return "角色需要有效的 Humanoid Animator。";
            var error = ValidateProfile(p);
            if (error != null) return error;
            var matches = avatar.transform.Cast<Transform>().Where(t => t.name == "KuraActions_" + p.parameterPrefix).ToArray();
            if (matches.Length > 1) return "发现多个同名安装，请先整理重复物件。";
            if (matches.Length == 1 && !matches[0].GetComponents<ModularAvatarMergeAnimator>().Any(m => m.animator != null && AssetDatabase.GetAssetPath(m.animator).StartsWith("Assets/KuraActionInstaller/Generated/", StringComparison.Ordinal)))
                return "同名物件不是可识别的动作管理器安装，不能自动覆盖。";
            return null;
        }

        public static GameObject Install(ActionInstallProfile p, GameObject avatar, Transform heightRoot)
        {
            return Apply(p, avatar, heightRoot, false, out _);
        }

        public static GameObject Apply(ActionInstallProfile p, GameObject avatar, Transform heightRoot, bool forceFull, out string report)
        {
            string error = Validate(p, avatar, heightRoot);
            if (error != null) throw new InvalidOperationException(error);
            if (EditorApplication.isPlaying) throw new InvalidOperationException("请退出播放模式后安装或更新。");
            var old = avatar.transform.Find("KuraActions_" + p.parameterPrefix);
            string oldName = old == null ? null : old.name;
            string previousFolder = ActionGeneratedStorage.InstallationFolder(old == null ? null : old.gameObject);
            var b = new ActionInstallerBuilder { profile = p, entries = p.groups.SelectMany(g => g.actions).ToList(), prefix = p.parameterPrefix };
            if (p.height)
            {
                b.heightRig = FindSharedHeightRig(avatar, heightRoot, old);
                if (b.heightRig != null) b.heightScale = avatar.GetComponent<Animator>().humanScale;
            }
            b.syncIds = p.sync ? ActionSyncIds.Resolve(p) : new Dictionary<ActionEntry, int>();
            b.syncBanks = SyncBanks(b.syncIds.Values);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            report = "";
            if (EditorUtility.IsPersistent(p)) AssetDatabase.SaveAssetIfDirty(p);
            if (old != null && !forceFull) b.ReadIndex(old.gameObject, ref previousFolder);
            b.CaptureInputs();
            if (b.TryDelta(avatar, old, previousFolder, out report))
            {
                report += Timing(timer) + b.OptimizationReport();
                return old.gameObject;
            }
            // An update replaces disk assets after Save; do not offer an Undo operation whose
            // restored object would reference resources already reclaimed by the cleanup.
            bool allowUndo = old == null;
            if (allowUndo) Undo.IncrementCurrentGroup();
            int undoGroup = Undo.GetCurrentGroup();
            if (allowUndo) Undo.SetCurrentGroupName("安装动作管理器");
            string output = KuraPaths.Ensure("Generated");
            b.folder = AssetDatabase.GenerateUniqueAssetPath(output + "/" + p.parameterPrefix + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            AssetDatabase.CreateFolder(output, System.IO.Path.GetFileName(b.folder));
            b.root = new GameObject("KuraActions_" + p.parameterPrefix);
            if (allowUndo) Undo.RegisterCreatedObjectUndo(b.root, "安装动作菜单");
            b.root.transform.SetParent(avatar.transform, false);
            try
            {
                if (old != null)
                {
                    old.name = oldName + "_Previous_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    b.root.transform.localPosition = old.localPosition;
                    b.root.transform.localRotation = old.localRotation;
                    b.root.transform.localScale = old.localScale;
                    b.root.transform.SetSiblingIndex(old.GetSiblingIndex());
                    b.root.SetActive(old.gameObject.activeSelf);
                }
                b.PrepareObjects(avatar);
                b.Parameters();
                b.Menus();
                if (p.sync) b.Contacts();
                b.Resolver();
                b.ParameterOverrides();
                b.Body();
                b.ObjectEffects();
                if (p.music) b.Music();
                if (p.sync) b.Senders();
                var syncReport = new System.Text.StringBuilder("同步前缀：" + p.syncPrefix + "\n同步ID\t分组\t动作\t编码\t本地菜单编号\n");
                int menuIndex = 0;
                foreach (var group in p.groups)
                    foreach (var entry in group.actions)
                    {
                        menuIndex++;
                        if (b.syncIds.TryGetValue(entry, out int wireId))
                            syncReport.AppendLine(wireId + "\t" + group.name + "\t" + entry.name + "\t" + WireCode(wireId) + "\t" + menuIndex);
                    }
                System.IO.File.WriteAllText(b.folder + "/同步ID对照表.txt", syncReport.ToString());
                AssetDatabase.ImportAsset(b.folder + "/同步ID对照表.txt");
                foreach (string guid in AssetDatabase.FindAssets("", new[] { b.folder }))
                    foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GUIDToAssetPath(guid)))
                        if (asset != null) EditorUtility.SetDirty(asset);
                AssetDatabase.SaveAssets();
                b.FinishIndex();
                ActionGeneratedStorage.Register(b.folder, previousFolder, p.parameterPrefix, b.current);
                report = (b.prior != null ? "已更新关联结构，复用 " + b.reusedMotions + " 段动作。" :
                    (old != null && !forceFull ? "已完整更新并建立增量索引。" : "已完成完整安装。")) + Timing(timer) + " 请保存场景。" + b.OptimizationReport();
                // Commit only after all generation and asset writes succeed.
                if (old != null) Object.DestroyImmediate(old.gameObject);
                if (allowUndo) Undo.CollapseUndoOperations(undoGroup);
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(avatar.scene);
                if (b.presetWarnings.Count != 0) report += "\n" + string.Join("\n", b.presetWarnings);
                Selection.activeGameObject = b.root;
                return b.root;
            }
            catch
            {
                if (allowUndo) Undo.DestroyObjectImmediate(b.root);
                else Object.DestroyImmediate(b.root);
                if (old != null) old.name = oldName;
                // Only this installation's newly created output folder is rolled back.
                AssetDatabase.DeleteAsset(b.folder);
                throw;
            }
        }

        void Parameters()
        {
            var ma = root.AddComponent<ModularAvatarParameters>();
            ma.parameters.AddRange(RequiredParameters(profile));
        }

        // The preview and generated MA component use the same parameter definitions.
        internal static int NetworkBits(ActionInstallProfile p, int count) =>
            count > MaxActions ? int.MaxValue : BaseParameters(p, count).Where(c => !c.localOnly)
                .Sum(c => c.syncType == ParameterSyncType.Bool ? 1 : 8);

        public static List<ParameterConfig> RequiredParameters(ActionInstallProfile p)
        {
            var result = BaseParameters(p, p.groups.Sum(g => g.actions.Count));
            if (p.sync)
            {
                foreach (int bank in SyncBanks(ActionSyncIds.Resolve(p).Values))
                    for (int bit = 0; bit < 8; bit++) AddParameter(result, SyncParameter(p, SyncBit(bank, bit)), ParameterSyncType.Bool, 0, false, true);
            }
            return result;
        }

        static List<ParameterConfig> BaseParameters(ActionInstallProfile p, int count)
        {
            var result = new List<ParameterConfig>();
            string prefix = p.parameterPrefix + "/";
            int banks = BankCount(count);
            for (int bank = 0; bank < banks; bank++)
            {
                AddParameter(result, BankName(prefix + "Selected", bank), ParameterSyncType.Int, 0, false, true);
                AddParameter(result, BankName(prefix + "Active", bank), ParameterSyncType.Int);
            }
            if (p.music) AddParameter(result, prefix + "Music", ParameterSyncType.Bool, 1, true);
            if (p.headLock) AddParameter(result, prefix + "HeadLock", ParameterSyncType.Bool, 1, true);
            if (p.height) AddParameter(result, prefix + "Height", ParameterSyncType.Float, .5f);
            if (p.mirror) AddParameter(result, prefix + "Mirror", ParameterSyncType.Bool);
            if (p.speed) AddParameter(result, prefix + "Speed", ParameterSyncType.Float, .5f);
            if (p.sync)
            {
                AddParameter(result, prefix + "Transmit", ParameterSyncType.Bool);
                AddParameter(result, prefix + "Sync", ParameterSyncType.Bool, 0, true);
            }
            return result;
        }

        static void AddParameter(List<ParameterConfig> parameters, string name, ParameterSyncType type, float value = 0, bool saved = false, bool local = false)
        {
            parameters.Add(new ParameterConfig { nameOrPrefix = name, syncType = type, defaultValue = value,
                hasExplicitDefaultValue = true, saved = saved, localOnly = local });
        }

        void Menus()
        {
            var settings = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            settings.name = "设置";
            if (profile.music) settings.controls.Add(ActionMenus.Toggle("音乐", P("Music")));
            if (profile.height) settings.controls.Add(ActionMenus.Radial("动作高度", P("Height")));
            if (profile.sync) settings.controls.Add(ActionMenus.Toggle("同步舞蹈", P("Sync")));
            if (profile.headLock) settings.controls.Add(ActionMenus.Toggle("头部固定", P("HeadLock")));
            if (profile.mirror) settings.controls.Add(ActionMenus.Toggle("动作镜像", P("Mirror")));
            if (profile.speed) settings.controls.Add(ActionMenus.Radial("动作速度（50%=原速）", P("Speed")));
            AssetDatabase.CreateAsset(settings, folder + "/Settings.asset");
            var groups = new List<VRCExpressionsMenu.Control>();
            int id = 0, groupIndex = 0;
            foreach (var group in profile.groups)
            {
                var items = group.actions.Select(e => { id++; var control = ActionMenus.Toggle(e.name, Selected(Bank(id)), Slot(id)); control.icon = e.thumbnail; return control; }).ToList();
                groups.Add(ActionMenus.Sub(group.name, ActionMenus.Pages(folder, "Group" + (++groupIndex), items)));
            }
            var top = ActionMenus.Pages(folder, "Main", groups, settings, true);
            var install = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            install.name = profile.menuName;
            install.controls.Add(ActionMenus.Sub(profile.menuName, top));
            AssetDatabase.CreateAsset(install, folder + "/InstallMenu.asset");
            root.AddComponent<ModularAvatarMenuInstaller>().menuToAppend = install;
        }

        AnimatorController Controller(string name, VRCAvatarDescriptor.AnimLayerType type, bool absolute = false)
        {
            var c = AnimatorController.CreateAnimatorControllerAtPath(folder + "/" + name + ".controller");
            c.layers = new AnimatorControllerLayer[0];
            for (int bank = 0; bank < Banks; bank++) Param(c, Active(bank), AnimatorControllerParameterType.Int);
            var ma = root.AddComponent<ModularAvatarMergeAnimator>();
            ma.animator = c;
            ma.layerType = type;
            ma.pathMode = absolute ? MergeAnimatorPathMode.Absolute : MergeAnimatorPathMode.Relative;
            ma.matchAvatarWriteDefaults = true;
            ma.deleteAttachedAnimator = true;
            return c;
        }

        static void Param(AnimatorController c, string name, AnimatorControllerParameterType type, float value = 0)
        {
            if (c.parameters.Any(p => p.name == name)) return;
            c.AddParameter(new AnimatorControllerParameter { name = name, type = type,
                defaultBool = value != 0, defaultFloat = value, defaultInt = (int)value });
        }

        static AnimatorStateMachine Layer(AnimatorController c, string name)
        {
            c.AddLayer(name);
            var ls = c.layers;
            ls[ls.Length - 1].defaultWeight = 1;
            c.layers = ls;
            return ls[ls.Length - 1].stateMachine;
        }

        static AnimatorState State(AnimatorStateMachine sm, string name, Motion clip = null)
        {
            var s = sm.AddState(name);
            s.motion = clip;
            s.writeDefaultValues = false;
            return s;
        }

        static AnimatorStateTransition Any(AnimatorStateMachine sm, AnimatorState s)
        {
            var t = sm.AddAnyStateTransition(s);
            t.hasExitTime = false;
            t.duration = 0;
            t.canTransitionToSelf = false;
            return t;
        }
        static void Eq(AnimatorStateTransition t, string p, int value) { t.AddCondition(AnimatorConditionMode.Equals, value, p); }
        static void Bool(AnimatorStateTransition t, string p, bool value) { t.AddCondition(value ? AnimatorConditionMode.If : AnimatorConditionMode.IfNot, 0, p); }

        AnimationClip Clip(string name)
        {
            var clip = new AnimationClip { name = name, frameRate = 60 };
            AssetDatabase.CreateAsset(clip, folder + "/" + name + ".anim");
            return clip;
        }
        static void Curve(AnimationClip clip, string path, Type type, string property, float value)
        {
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, type, property), AnimationCurve.Constant(0, 1f / 60, value));
            EditorUtility.SetDirty(clip);
        }
        // Exactly one bank owns an active action. Zero across all banks means stopped.
        static void MatchActive(AnimatorStateTransition t, string active, int banks, int id)
        {
            for (int bank = 0; bank < banks; bank++)
                Eq(t, BankName(active, bank), bank == Bank(id) ? Slot(id) : 0);
        }
        void MatchActive(AnimatorStateTransition t, int id) => MatchActive(t, P("Active"), Banks, id);
        void ExcludeActive(AnimatorStateTransition t, int id) =>
            t.AddCondition(AnimatorConditionMode.NotEqual, Slot(id), Active(Bank(id)));
        void NoSelection(AnimatorStateTransition t)
        {
            for (int bank = 0; bank < Banks; bank++) Eq(t, Selected(bank), 0);
        }

        void Driver(AnimatorState state, int value)
        {
            var d = state.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
            d.localOnly = true;
            for (int bank = 0; bank < Banks; bank++)
            {
                bool here = value != 0 && bank == Bank(value);
                d.parameters.Add(new VRC_AvatarParameterDriver.Parameter { name = Active(bank), type = VRC_AvatarParameterDriver.ChangeType.Set, value = here ? Slot(value) : 0 });
                // A toggle in another bank does not automatically clear the previous toggle.
                if (value != 0 && !here)
                    d.parameters.Add(new VRC_AvatarParameterDriver.Parameter { name = Selected(bank), type = VRC_AvatarParameterDriver.ChangeType.Set, value = 0 });
            }
        }

        void Resolver()
        {
            var c = Controller("动作选择", VRCAvatarDescriptor.AnimLayerType.FX);
            Param(c, "IsLocal", AnimatorControllerParameterType.Bool);
            for (int bank = 0; bank < Banks; bank++) Param(c, Selected(bank), AnimatorControllerParameterType.Int);
            if (profile.sync)
            {
                Param(c, P("Sync"), AnimatorControllerParameterType.Bool);
                foreach (int bank in syncBanks)
                    for (int bit = 0; bit < 8; bit++) Param(c, SyncParameter(profile, SyncBit(bank, bit)), AnimatorControllerParameterType.Bool);
            }
            var sm = Layer(c, "选择与同步接收");
            if (profile.sync)
            {
                Param(c, P("Transmit"), AnimatorControllerParameterType.Bool);
                var origin = Layer(c, "主动发起标记");
                for (int enabled = 0; enabled <= 1; enabled++)
                {
                    var s = State(origin, enabled == 0 ? "跟随或停止" : "主动播放");
                    var driver = s.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                    driver.localOnly = true;
                    driver.parameters.Add(new VRC_AvatarParameterDriver.Parameter { name = P("Transmit"), type = VRC_AvatarParameterDriver.ChangeType.Set, value = enabled });
                    for (int bank = 0; bank < (enabled == 0 ? 1 : Banks); bank++)
                    {
                        var t = Any(origin, s);
                        Bool(t, "IsLocal", true);
                        if (enabled == 0) NoSelection(t);
                        else t.AddCondition(AnimatorConditionMode.Greater, 0, Selected(bank));
                    }
                }
            }
            var idle = State(sm, "停止");
            Driver(idle, 0);
            for (int i = 1; i <= entries.Count; i++)
            {
                var state = State(sm, i + " " + entries[i - 1].name);
                Driver(state, i);
                var manual = Any(sm, state);
                Bool(manual, "IsLocal", true);
                Eq(manual, Selected(Bank(i)), Slot(i));
                // Both toggles can be nonzero during a cross-bank switch.
                if (Banks > 1) ExcludeActive(manual, i);
                if (syncIds.TryGetValue(entries[i - 1], out int wireId))
                {
                    var follow = Any(sm, state);
                    Bool(follow, "IsLocal", true);
                    NoSelection(follow);
                    Bool(follow, P("Sync"), true);
                    Bits(follow, wireId);
                }
            }
            var stop = Any(sm, idle);
            Bool(stop, "IsLocal", true);
            NoSelection(stop);
            if (profile.sync)
            {
                Bool(stop, P("Sync"), false);
                // The first nonzero bank wins. Missing codes and all-zero input stop playback.
                var assignedCodes = new HashSet<int>(syncIds.Values);
                foreach (int bank in syncBanks)
                for (int slot = bank == syncBanks[syncBanks.Length - 1] ? 0 : 1; slot <= BankSize; slot++)
                {
                    int code = slot == 0 ? 0 : bank * BankSize + slot;
                    if (assignedCodes.Contains(code)) continue;
                    var invalid = Any(sm, idle);
                    Bool(invalid, "IsLocal", true);
                    NoSelection(invalid);
                    Bool(invalid, P("Sync"), true);
                    Bits(invalid, code);
                }
            }
        }
        void Bits(AnimatorStateTransition t, int value)
        {
            foreach (int bank in syncBanks)
            {
                int slot = bank == Bank(value) ? Slot(value) : 0;
                for (int b = 0; b < 8; b++)
                    Bool(t, SyncParameter(profile, SyncBit(bank, b)), (slot & (1 << b)) != 0);
                if (slot != 0) break;
            }
        }

        static void Tracking(AnimatorState s, bool playing, bool includeHead)
        {
            var b = s.AddStateMachineBehaviour<VRCAnimatorTrackingControl>();
            var t = playing ? VRC_AnimatorTrackingControl.TrackingType.Animation : VRC_AnimatorTrackingControl.TrackingType.Tracking;
            b.trackingLeftHand = b.trackingRightHand = b.trackingHip = b.trackingLeftFoot = b.trackingRightFoot = t;
            b.trackingLeftFingers = b.trackingRightFingers = t;
            if (includeHead) b.trackingHead = t;
        }
        static void Weight(AnimatorState s, float weight)
        {
            var b = s.AddStateMachineBehaviour<VRCPlayableLayerControl>();
            b.layer = VRC_PlayableLayerControl.BlendableLayer.Action;
            b.goalWeight = weight;
            b.blendDuration = .15f;
        }
        void Body()
        {
            var c = Controller("动画", VRCAvatarDescriptor.AnimLayerType.Action, true);
            if (profile.height) Param(c, P("Height"), AnimatorControllerParameterType.Float, .5f);
            if (profile.mirror) Param(c, P("Mirror"), AnimatorControllerParameterType.Bool);
            if (profile.speed) Param(c, P("Speed"), AnimatorControllerParameterType.Float, .5f);
            var sm = Layer(c, "角色动作");
            var idle = State(sm, "停止");
            Tracking(idle, false, !profile.headLock);
            Weight(idle, 0);
            Param(c, P("BodyCurrent"), AnimatorControllerParameterType.Int);
            RememberAction(idle, "BodyCurrent", 0);
            EnterAction(sm, idle, "BodyCurrent", 0);
            for (int i = 1; i <= entries.Count; i++)
            {
                var entry = entries[i - 1];
                var s = State(sm, i + " " + entry.name, MotionFor(i - 1, 0));
                if (profile.mirror) { s.mirrorParameterActive = true; s.mirrorParameter = P("Mirror"); }
                if (profile.speed) { s.speed = 2; s.speedParameterActive = true; s.speedParameter = P("Speed"); }
                s.speed = entries[i - 1].baseSpeed * (profile.speed ? 2 : 1);
                Tracking(s, true, false);
                Weight(s, 1);
                RememberAction(s, "BodyCurrent", i);
                EnterAction(sm, s, "BodyCurrent", i);
                var previous = s;
                int phase = 0;
                foreach (var part in entry.continuations)
                {
                    phase++;
                    var next = State(sm, i + " " + entry.name + " / " + phase, MotionFor(i - 1, phase));
                    ConfigureSpeed(next, part.speed);
                    // Use the real transition (including speed and pause), not a wall-clock delay.
                    // The music controller remains responsible for stopping playback on action exit.
                    if (phase == 1 && profile.music && entry.introMusic)
                        SetAudio(next.AddStateMachineBehaviour<VRCAnimatorPlayAudio>(), entry, true);
                    if (profile.mirror) { next.mirrorParameterActive = true; next.mirrorParameter = P("Mirror"); }
                    ContinueAction(previous, next, part, i);
                    previous = next;
                }
            }
            if (heightRig != null)
                InstallSharedHeightLayer(c, root.transform, heightRig, heightScale * profile.heightRange, P("Height"), folder, Banks);
            if (!profile.headLock) return;
            Param(c, P("HeadLock"), AnimatorControllerParameterType.Bool, 1);
            var heads = Layer(c, "头部固定");
            var mask = new AvatarMask { name = "仅控制跟踪状态" };
            for (int part = 0; part < (int)AvatarMaskBodyPart.LastBodyPart; part++) mask.SetHumanoidBodyPartActive((AvatarMaskBodyPart)part, false);
            mask.transformCount = 0;
            AssetDatabase.CreateAsset(mask, folder + "/TrackingOnly.mask");
            var layers = c.layers;
            layers[layers.Length - 1].avatarMask = mask;
            c.layers = layers;
            var free = State(heads, "自由头部");
            free.AddStateMachineBehaviour<VRCAnimatorTrackingControl>().trackingHead = VRC_AnimatorTrackingControl.TrackingType.Tracking;
            var locked = State(heads, "固定头部");
            locked.AddStateMachineBehaviour<VRCAnimatorTrackingControl>().trackingHead = VRC_AnimatorTrackingControl.TrackingType.Animation;
            MatchActive(Any(heads, free), 0);
            Bool(Any(heads, free), P("HeadLock"), false);
            for (int bank = 0; bank < Banks; bank++)
            {
                var t = Any(heads, locked);
                t.AddCondition(AnimatorConditionMode.Greater, 0, Active(bank));
                Bool(t, P("HeadLock"), true);
            }
        }

        void Music()
        {
            var parent = new GameObject("Music");
            parent.transform.SetParent(root.transform, false);
            var audio = parent.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.volume = Mathf.Clamp01(profile.volume);
            audio.spatialBlend = 1;
            audio.rolloffMode = AudioRolloffMode.Linear;
            audio.minDistance = 1;
            audio.maxDistance = 1.8f;
            audio.dopplerLevel = 0;
            var c = Controller("动画 1", VRCAvatarDescriptor.AnimLayerType.FX);
            if (profile.speed) Param(c, P("Speed"), AnimatorControllerParameterType.Float, .5f);
            var playback = Layer(c, "动作配乐播放");
            for (int i = 0; i <= entries.Count; i++)
            {
                var state = State(playback, i == 0 ? "停止" : i + " " + entries[i - 1].name);
                float baseSpeed = i == 0 ? 1 : entries[i - 1].baseSpeed;
                state.motion = ReuseAuxiliary(i, true) ?? MakePitch(i, baseSpeed);
                if (profile.speed) { state.timeParameterActive = true; state.timeParameter = P("Speed"); }
                PlayAudio(state, i == 0 ? null : entries[i - 1]);
                MatchActive(Any(playback, state), i);
            }
            Param(c, P("Music"), AnimatorControllerParameterType.Bool, 1);
            var volume = Layer(c, "音乐开关");
            for (int enabled = 1; enabled >= 0; enabled--)
            {
                var clip = Clip("MusicVolume" + enabled);
                Curve(clip, "Music", typeof(AudioSource), "m_Volume", enabled == 1 ? profile.volume : 0);
                var s = State(volume, enabled == 1 ? "开" : "关", clip);
                Bool(Any(volume, s), P("Music"), enabled == 1);
            }
        }

        void PlayAudio(AnimatorState state, ActionEntry entry)
        {
            SetAudio(state.AddStateMachineBehaviour<VRCAnimatorPlayAudio>(), entry);
        }

        void SetAudio(VRCAnimatorPlayAudio play, ActionEntry entry, bool continuation = false)
        {
            bool intro = !continuation && entry != null && entry.introMusic && entry.continuations.Count > 0;
            var clip = intro ? entry.introMusic : entry?.music;
            if (clip)
            {
                var importer = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(clip)) as AudioImporter;
                // SDK requires background loading for Decompress On Load clips in state behaviours.
                if (importer != null && !importer.loadInBackground)
                {
                    importer.loadInBackground = true;
                    importer.SaveAndReimport();
                }
            }
            play.SourcePath = root.name + "/Music";
            play.PlaybackOrder = VRC_AnimatorPlayAudio.Order.Roundabout;
            play.Clips = clip ? new[] { clip } : new AudioClip[0];
            play.ClipsApplySettings = VRC_AnimatorPlayAudio.ApplySettings.ApplyIfStopped;
            play.Volume = Vector2.one;
            // The separate FX music switch owns volume, including while a new action starts.
            play.VolumeApplySettings = VRC_AnimatorPlayAudio.ApplySettings.NeverApply;
            play.Pitch = Vector2.one;
            // Animator owns pitch so starting a track never resets the speed control.
            play.PitchApplySettings = VRC_AnimatorPlayAudio.ApplySettings.NeverApply;
            play.Loop = !intro && entry != null && entry.loopMusic;
            play.LoopApplySettings = VRC_AnimatorPlayAudio.ApplySettings.ApplyIfStopped;
            play.StopOnEnter = true;
            play.PlayOnEnter = clip != null;
            play.StopOnExit = !continuation;
            play.PlayOnExit = false;
            play.DelayInSeconds = 0;
        }

        void Contacts()
        {
            var parent = new GameObject("Contacts");
            parent.transform.SetParent(root.transform, false);
            foreach (int bank in syncBanks)
            for (int bit = 0; bit < 8; bit++)
            {
                int i = SyncBit(bank, bit);
                var s = new GameObject("SD" + i + "S");
                s.transform.SetParent(parent.transform, false);
                var sender = s.AddComponent<VRCContactSender>();
                sender.radius = 100;
                sender.collisionTags = new List<string> { SyncParameter(profile, i) };
                s.SetActive(false);
                var r = new GameObject("SD" + i + "R");
                r.transform.SetParent(parent.transform, false);
                var receiver = r.AddComponent<VRCContactReceiver>();
                receiver.radius = .5f;
                receiver.allowSelf = false;
                receiver.allowOthers = true;
                receiver.parameter = SyncParameter(profile, i);
                receiver.collisionTags = new List<string> { SyncParameter(profile, i) };
            }
            parent.SetActive(false);
        }

        void Senders()
        {
            var c = Controller("Sync_FX", VRCAvatarDescriptor.AnimLayerType.FX);
            // Only active banks and the one-bit origin marker need network synchronization.
            // Remote copies transmit manually selected dances, never received dances.
            Param(c, P("Transmit"), AnimatorControllerParameterType.Bool);
            Param(c, P("Sync"), AnimatorControllerParameterType.Bool);
            Param(c, "IsLocal", AnimatorControllerParameterType.Bool);
            var sm = Layer(c, "同步发送");
            for (int action = 0; action <= entries.Count; action++)
            {
                var clip = ReuseAuxiliary(action, false);
                if (clip == null)
                {
                    clip = Clip("SyncSend" + action);
                    int transmitted = 0;
                    if (action > 0) syncIds.TryGetValue(entries[action - 1], out transmitted);
                    foreach (int bank in syncBanks)
                    {
                        int slot = bank == Bank(transmitted) ? Slot(transmitted) : 0;
                        for (int bit = 0; bit < 8; bit++)
                            Curve(clip, "Contacts/SD" + SyncBit(bank, bit) + "S", typeof(GameObject), "m_IsActive", (slot & (1 << bit)) != 0 ? 1 : 0);
                    }
                }
                var s = State(sm, action.ToString(), clip);
                var t = Any(sm, s);
                MatchActive(t, action);
                if (action > 0) Bool(t, P("Transmit"), true);
                else Bool(Any(sm, s), P("Transmit"), false);
            }
            var contacts = Layer(c, "同步开关");
            for (int enabled = 0; enabled <= 1; enabled++)
            {
                var clip = Clip("SyncEnabled" + enabled);
                Curve(clip, "Contacts", typeof(GameObject), "m_IsActive", enabled);
                var s = State(contacts, enabled == 0 ? "关" : "开", clip);
                Bool(Any(contacts, s), P("Sync"), enabled == 1);
            }
        }
    }
}
