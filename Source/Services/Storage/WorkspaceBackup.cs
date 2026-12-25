using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace IpaDesktop;

internal sealed record PortableOptions(bool SoundsEnabled, bool CheckGuiUpdates, bool IpaNameVersion,
    bool IpaNameMinimumOS, bool IpaNameAppId, int IpaCacheGiB, bool? AutoUpdate, bool? AutoUpdateDeviceTools)
{
    internal static PortableOptions From(State state) => new(state.SoundsEnabled, state.CheckGuiUpdates,
        state.IpaNameVersion, state.IpaNameMinimumOS, state.IpaNameAppId, state.IpaCacheGiB,
        RuntimePlatform.Windows ? state.AutoUpdate : null, RuntimePlatform.Windows ? state.AutoUpdateDeviceTools : null);

    internal void Apply(State state)
    {
        state.SoundsEnabled = SoundsEnabled;
        state.CheckGuiUpdates = CheckGuiUpdates;
        state.IpaNameVersion = IpaNameVersion;
        state.IpaNameMinimumOS = IpaNameMinimumOS;
        state.IpaNameAppId = IpaNameAppId;
        state.IpaCacheGiB = IpaCacheGiB;
        state.AutoUpdate = AutoUpdate ?? state.AutoUpdate;
        state.AutoUpdateDeviceTools = AutoUpdateDeviceTools ?? state.AutoUpdateDeviceTools;
    }
}

internal sealed record WorkspaceBackup(int Schema, PortableOptions Options, List<AppSet> Sets)
{
    internal static WorkspaceBackup Create(State state, IAppSets sets) =>
        new(1, PortableOptions.From(state), sets.Load().Select(set => new AppSet
        {
            Name = set.Name, Apps = sets.ResolveApps(set)
        }).ToList());

    internal static WorkspaceBackup Parse(string json)
    {
        var backup = JsonCodec.Deserialize<WorkspaceBackup>(json);
        if (backup is not { Schema: 1, Options: not null, Sets.Count: <= 100 } ||
            backup.Options.IpaCacheGiB is < 0 or > IpaArchiveCache.MaxGiB)
            throw new InvalidDataException("Неверный формат резервной копии.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var set in backup.Sets)
        {
            if (set?.Apps == null || set.Files != null || !names.Add(set.Name))
                throw new InvalidDataException("Неверный или повторяющийся набор.");
            AppSetRules.Validate(set);
        }
        return backup;
    }

    internal void Restore(ISettingsStore settings, AppSetStore store)
    {
        var merged = store.Load();
        merged.RemoveAll(old => Sets.Any(set => string.Equals(set.Name, old.Name, StringComparison.OrdinalIgnoreCase)));
        merged.AddRange(Sets);
        var previous = settings.Settings;
        settings.Settings = previous.Copy();
        var options = RuntimePlatform.Windows ? Options : Options with { AutoUpdate = null, AutoUpdateDeviceTools = null };
        options.Apply(settings.Settings);
        try
        {
            settings.Save();
            store.Write(merged);
        }
        catch
        {
            settings.Settings = previous;
            settings.Save();
            throw;
        }
    }
}
