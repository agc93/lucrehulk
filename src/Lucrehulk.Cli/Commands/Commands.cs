using Lucrehulk.Core;
using Lucrehulk.Core.Contracts;
using Microsoft.Extensions.Hosting;
using Spectre.Console;

namespace Lucrehulk.Cli.Commands;

/// <summary>
/// A command that can run without the daemon (the local client answers it): its --wait is a wait for the device, not
/// for the daemon, so it never retries a failed daemon connection.
/// </summary>
public abstract class AdHocCommand<TSettings>(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : ClientCommand<TSettings>(client, output, lifetime, run) where TSettings : CommonSettings
{
    protected sealed override bool WaitsForDaemon => false;
}

public sealed class DevicesCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AdHocCommand<CommonSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(CommonSettings settings, CancellationToken ct)
    {
        var devices = await Client.GetDevicesAsync(ct);
        Output.Out.Write(Tables.Devices(devices));
    }
}

public sealed class StatusCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AdHocCommand<CommonSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(CommonSettings settings, CancellationToken ct)
    {
        var status = await Client.GetStatusAsync(ct);
        Output.Out.Write(Tables.Devices(status.Devices));
        Output.Out.Write(Tables.Modes(status.Modes));
    }
}

public sealed class WakeCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AdHocCommand<ActionSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(ActionSettings s, CancellationToken ct)
    {
        await Client.RunActionAsync(s.Device, new AdHocActionRequest("wake", null, null, s.Force), ct);
        Output.Out.WriteLine($"Woke {s.Device}.");
    }
}

public sealed class SleepCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AdHocCommand<ActionSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(ActionSettings s, CancellationToken ct)
    {
        await Client.RunActionAsync(s.Device, new AdHocActionRequest("sleep", null, null, s.Force), ct);
        Output.Out.WriteLine($"Put {s.Device} to sleep.");
    }
}

public sealed class KeyCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AdHocCommand<KeySettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(KeySettings s, CancellationToken ct)
    {
        await Client.RunActionAsync(s.Device, new AdHocActionRequest("key", s.KeyCode, null, s.Force), ct);
        Output.Out.WriteLine($"Sent {s.KeyCode} to {s.Device}.");
    }
}

public sealed class LaunchCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AdHocCommand<LaunchSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(LaunchSettings s, CancellationToken ct)
    {
        if (!Extras.TryParse(s.Extra, out var extras, out var error)) throw new UsageException(error);
        var launch = new LaunchRequest(s.Component, s.IntentAction, s.Data, extras, s.ForceStop);
        await Client.RunActionAsync(s.Device, new AdHocActionRequest("launch", null, launch, s.Force), ct);
        Output.Out.WriteLine($"Launched on {s.Device}.");
    }
}

public sealed class HomeCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AdHocCommand<ActionSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(ActionSettings s, CancellationToken ct)
    {
        await Client.RunActionAsync(s.Device, new AdHocActionRequest("home", null, null, s.Force), ct);
        Output.Out.WriteLine($"Took {s.Device} to the home screen.");
    }
}

public sealed class CloseCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AdHocCommand<CloseSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(CloseSettings s, CancellationToken ct)
    {
        await Client.RunActionAsync(s.Device, new AdHocActionRequest("close", null, null, s.Force, s.Package, s.Now), ct);
        Output.Out.WriteLine($"Closed {s.Package ?? "the foreground app"} on {s.Device}.");
    }
}

public sealed class RecheckCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : ClientCommand<DeviceSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(DeviceSettings s, CancellationToken ct)
    {
        await Client.RecheckAsync(s.Device, ct);
        Output.Out.WriteLine($"Recheck requested for {s.Device}.");
    }
}

public sealed class ModeStartCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : ClientCommand<ModeStartSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(ModeStartSettings s, CancellationToken ct)
    {
        var lease = s.Infinite ? "infinite" : s.Lease ?? throw new UsageException("mode start needs either --lease <duration> or --infinite.");
        var status = await Client.StartModeAsync(s.Mode, new StartModeRequest(lease), ct);
        Output.Out.WriteLine($"Mode {s.Mode} started ({Tables.Lease(status)}).");
    }
}

public sealed class ModeStopCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : ClientCommand<ModeSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(ModeSettings s, CancellationToken ct)
    {
        await Client.StopModeAsync(s.Mode, ct);
        Output.Out.WriteLine($"Mode {s.Mode} stopped.");
    }
}

public sealed class ModeActionCommand(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : ClientCommand<ModeActionSettings>(client, output, lifetime, run)
{
    protected override async Task RunAsync(ModeActionSettings s, CancellationToken ct)
    {
        await Client.RunModeActionAsync(s.Mode, s.Action, ct);
        Output.Out.WriteLine($"Ran {s.Action} for mode {s.Mode}.");
    }
}

internal static class Tables
{
    public static string Lease(ModeStatus m) =>
        !m.Active ? "inactive"
        : m.LeaseExpiresAt is { } at ? $"lease expires {at.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
        : "infinite lease";

    public static Table Devices(IEnumerable<DeviceInfo> devices)
    {
        var t = new Table().AddColumns("Device", "Serial", "Connection", "Mode");
        foreach (var d in devices) t.AddRow(Markup.Escape(d.Name), Markup.Escape(d.Serial), d.Connection.ToString(), Markup.Escape(d.Mode ?? "-"));
        return t;
    }

    public static Table Modes(IEnumerable<ModeStatus> modes)
    {
        var t = new Table().AddColumns("Mode", "State", "Device", "Connection", "Satisfied", "Last error");
        foreach (var m in modes)
        {
            var state = Markup.Escape(!m.Active ? "inactive" : m.LeaseExpiresAt is { } at ? $"active until {at.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "active (infinite)");
            if (m.Devices.Count == 0) t.AddRow(Markup.Escape(m.Mode), state, "-", "-", "-", "-");
            foreach (var d in m.Devices.Values)
                t.AddRow(Markup.Escape(m.Mode), state, Markup.Escape(d.Device), d.Connection.ToString(), d.Satisfied ? "yes" : "no", Markup.Escape(d.LastError ?? "-"));
        }
        return t;
    }
}
