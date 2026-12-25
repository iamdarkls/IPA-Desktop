using System;

namespace IpaDesktop;

/// <summary>Recheck preferences and installed versions after waiting for a running operation.</summary>
internal sealed record ToolUpdatePlan(Release Engine, Release Devices)
{
    internal static bool EngineCurrent(State state, string tag) =>
        state.Source == EngineUpdater.SourceRepository &&
        string.Equals(tag, state.Version, StringComparison.Ordinal) &&
        !string.IsNullOrEmpty(state.Current);

    internal bool NeedsEngine(State state) =>
        Engine != null && state.AutoUpdate && !EngineCurrent(state, Engine.tag_name);

    internal bool NeedsDevices(State state, IToolUpdates tools) =>
        Devices != null && state.AutoUpdateDeviceTools && !tools.DeviceToolsCurrent(Devices);
}
