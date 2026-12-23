using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

/// <summary>One kind of device action: its validation, its execution and its label. Defined once, in <see cref="ActionCatalog"/>.</summary>
public interface IDeviceAction
{
    /// <summary>The lower-case name used in config, the API and the CLI.</summary>
    string Name { get; }

    /// <summary>The one-line help text of the action's CLI verb.</summary>
    string Description { get; }

    /// <summary>The first problem with <paramref name="args"/> (config wording, config field name), or null.</summary>
    EntryRules.Problem? Check(ActionArgs args);

    Task RunAsync(DeviceOps ops, IAdbDevice device, ActionArgs args, CancellationToken ct);

    /// <summary>A short label for logs and errors, e.g. <c>sleep</c> or <c>key KEYCODE_HOME</c>.</summary>
    string Describe(ActionArgs args);
}
