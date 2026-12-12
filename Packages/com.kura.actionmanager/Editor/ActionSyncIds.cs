using System;
using System.Collections.Generic;
using System.Linq;

namespace Kura.ActionInstaller
{
    // Wire IDs are independent of the local action selector. Zero on disk means a
    // pre-upgrade automatic entry, while zero on the wire is reserved for stop.
    public static class ActionSyncIds
    {
        internal const int MaxId = ActionInstallerBuilder.MaxActions;

        static HashSet<int> Reserved(ActionInstallProfile profile)
        {
            return new HashSet<int>(profile.groups.SelectMany(g => g.actions)
                .Select(e => e.importedSyncId).Where(id => id >= 1 && id <= MaxId));
        }

        static int Next(HashSet<int> used, int after)
        {
            // Preserve the legacy wrap/search order for old profiles. Grow only
            // when the currently allocated wire banks have no free ID left.
            int limit = ActionInstallerBuilder.BankCount(after) * ActionInstallerBuilder.BankSize;
            for (int n = 0; n < limit; n++)
            {
                int id = (after + n) % limit + 1;
                if (used.Add(id)) return id;
            }
            for (int id = limit + 1; id <= MaxId; id++) if (used.Add(id)) return id;
            return 0;
        }

        public static Dictionary<ActionEntry, int> Resolve(ActionInstallProfile profile)
        {
            var result = new Dictionary<ActionEntry, int>();
            var used = Reserved(profile);
            var autos = new List<KeyValuePair<ActionEntry, int>>();
            int position = 0;
            foreach (var group in profile.groups)
            foreach (var entry in group.actions)
            {
                position++;
                if (!group.allowSync || entry.importedSyncId == -1) continue;
                if (entry.importedSyncId == 0) autos.Add(new KeyValuePair<ActionEntry, int>(entry, position));
                else result.Add(entry, entry.importedSyncId);
            }
            // Preserve the positional IDs of previously playable automatic actions first.
            // Empty placeholders have never been installable, so resolve those afterwards.
            foreach (var pair in autos)
                if (pair.Key.animation != null && pair.Value <= MaxId && used.Add(pair.Value))
                    result.Add(pair.Key, pair.Value);
            int last = used.Count == 0 ? 0 : used.Max();
            foreach (var pair in autos)
            {
                if (result.ContainsKey(pair.Key)) continue;
                int id = pair.Value <= MaxId && used.Add(pair.Value) ? pair.Value : Next(used, last);
                result.Add(pair.Key, id);
                if (id > 0) last = id;
            }
            return result;
        }

        public static string Validate(ActionInstallProfile profile)
        {
            var owners = new Dictionary<int, string>();
            foreach (var pair in Resolve(profile))
            {
                int id = pair.Value;
                if (id < 1 || id > MaxId) return "动作「" + pair.Key.name + "」缺少可用同步 ID，或 ID 超出 1–" + MaxId + "。";
                string previous;
                if (owners.TryGetValue(id, out previous))
                    return "同步 ID " + id + " 重复：「" + previous + "」和「" + pair.Key.name + "」。请在动作编排中修改编号。";
                owners.Add(id, pair.Key.name);
            }
            return null;
        }

        static bool Freeze(Dictionary<ActionEntry, int> resolved)
        {
            bool changed = false;
            foreach (var pair in resolved)
                if (pair.Key.importedSyncId == 0 && pair.Value > 0)
                {
                    pair.Key.importedSyncId = pair.Value;
                    changed = true;
                }
            return changed;
        }

        public static bool FreezeLegacy(ActionInstallProfile profile)
        {
            return Freeze(Resolve(profile));
        }

        public static bool TrySet(ActionInstallProfile profile, ActionEntry entry, int id, out string error)
        {
            error = null;
            if (id != -1 && (id < 1 || id > MaxId)) error = "同步 ID 请输入 1–" + MaxId + "，或填 -1 停用该动作同步。";
            var entries = profile.groups.SelectMany(g => g.actions);
            if (error == null && !entries.Contains(entry)) error = "动作不属于当前配置。";
            if (error != null) return false;
            var resolved = Resolve(profile);
            if (id > 0)
            {
                var owner = entries.FirstOrDefault(e => e != entry && (e.importedSyncId == id ||
                    (resolved.TryGetValue(e, out var effective) && effective == id)));
                if (owner != null)
                {
                    error = "同步 ID " + id + " 已由动作「" + owner.name + "」使用。";
                    return false;
                }
            }
            Freeze(resolved);
            entry.importedSyncId = id;
            if (id > 0) profile.lastSyncId = id;
            return true;
        }

        public static void AssignNew(ActionInstallProfile profile, IEnumerable<ActionEntry> entries)
        {
            var pending = entries.ToList();
            if (pending.Count == 0) return;
            var resolved = Resolve(profile);
            var used = Reserved(profile);
            used.UnionWith(resolved.Values.Where(id => id > 0 && id <= MaxId));
            int last = profile.lastSyncId;
            if (last < 1 || last > MaxId) last = used.Count == 0 ? 0 : used.Max();
            var ids = new List<int>(pending.Count);
            foreach (var entry in pending)
            {
                if (entry.importedSyncId != 0 || resolved.ContainsKey(entry))
                    throw new InvalidOperationException("只能为尚未分配同步 ID 的新动作分配编号。");
                last = Next(used, last);
                if (last == 0) throw new InvalidOperationException("可用同步 ID 不足（1–" + MaxId + "）。");
                ids.Add(last);
            }
            Freeze(resolved);
            for (int i = 0; i < pending.Count; i++) pending[i].importedSyncId = ids[i];
            profile.lastSyncId = last;
        }
    }
}
