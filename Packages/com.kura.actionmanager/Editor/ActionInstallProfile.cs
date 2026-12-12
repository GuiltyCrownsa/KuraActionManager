using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kura.ActionInstaller
{
    public enum ActionLoopMode { FollowClip, Loop, Once }
    [Serializable]
    public class ActionContinuation
    {
        public AnimationClip animation;
        public float exitTime = 1;
        public float duration;
        public bool fixedDuration = true;
        public float offset;
        public float speed = 1;
        public ActionLoopMode loopMode;
    }
    [Serializable]
    public class ActionEntry
    {
        public string name = "新动作";
        public AnimationClip animation;
        public AudioClip music;
        public AnimationClip expressionAnimation;
        public AudioClip introMusic;
        public bool loopMusic = true;
        public Texture2D thumbnail;
        public bool autoThumbnail = true;
        [HideInInspector] public bool captureOnImport;
        public float thumbnailTime = .5f;
        public float baseSpeed = 1;
        public ActionLoopMode loopMode;
        // Positive values are stable wire IDs. Zero is unassigned, -1 opts out.
        public int importedSyncId;
        public AnimationClip objectAnimation;
        public bool playObjectMotion;
        public List<ActionContinuation> continuations = new List<ActionContinuation>();
    }

    [Serializable]
    public class ActionGroup
    {
        public string name = "新建分组";
        public bool allowSync;
        public int capacity = 15;
        public List<ActionEntry> actions = new List<ActionEntry>();
    }

    [Serializable]
    public class ActionParameterOverride
    {
        public string parameter = "";
        public float actionValue;
    }

    public class ActionInstallProfile : ScriptableObject
    {
        [HideInInspector] public bool isActionPreset;
        [HideInInspector] public string presetInputs;
        [HideInInspector] public bool adaptPresetBindings;
        [HideInInspector] public List<string> ignoredPresetSwitches = new List<string>();
        public string menuName = "动作";
        public string parameterPrefix = "KuraActions";
        public bool height = true;
        public bool keepMuscleKeys;
        public bool sync = true;
        public bool headLock = true;
        public bool music = true;
        public bool mirror = true;
        public bool speed = true;
        public string syncPrefix = "Kurasync";
        public bool legacySyncNames;
        [HideInInspector] public int lastSyncId;
        public float heightRange = 1;
        public float volume = .5f;
        public bool objectSwitches = true;
        public GameObject objectPrefab;
        public string objectSourcePrefix = "";
        public List<ActionParameterOverride> parameterOverrides = new List<ActionParameterOverride>();
        public List<ActionGroup> groups = new List<ActionGroup> { new ActionGroup() };
    }
}
