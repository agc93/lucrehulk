using Lucrehulk.Core.Actions;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Ops;
using Lucrehulk.Testing;

namespace Lucrehulk.Core.Tests;

public sealed class ActionCatalogTests
{
    private const string Component = "a.b/.C";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Row(ActionEntry Valid, string? Field = null, ActionEntry? Invalid = null);

    /// <summary>One valid and one invalid entry per action. A catalogued action without a row fails <see cref="EveryActionHasARow"/>.</summary>
    private static readonly Dictionary<string, Row> Table = new()
    {
        ["wake"] = new(new() { Action = "wake" }),
        ["sleep"] = new(new() { Action = "sleep" }),
        ["home"] = new(new() { Action = "home" }),
        // Invalid is null: a package cannot be carried by AdHocActionRequest or ActionEntry yet, so invalid packages are
        // checked at the surface level once they can (see CloseAction.Check tests in HomeCloseOpsTests for now).
        ["close"] = new(new() { Action = "close" }),
        ["key"] = new(new() { Action = "key", Key = "KEYCODE_HOME" }, "key", new() { Action = "key", Key = "-x" }),
        ["launch"] = new(new() { Action = "launch", Launch = new() { Component = Component } }, "launch",
            new() { Action = "launch", Launch = new() }),
    };

    public static TheoryData<string> Names => [.. ActionCatalog.All.Select(a => a.Name)];

    private static AdHocActionRequest ToRequest(ActionEntry e) =>
        new(e.Action!, e.Key, e.Launch is null ? null : new LaunchRequest(e.Launch.Component, e.Launch.Action, e.Launch.Data, null, false), false);

    [Fact]
    public void EveryActionHasARow() =>
        Assert.Equal(ActionCatalog.All.Select(a => a.Name).Order(), Table.Keys.Order());

    [Fact]
    public void NamesAreLowerCaseUniqueAndFound()
    {
        Assert.All(ActionCatalog.Names, n => Assert.Equal(n.ToLowerInvariant(), n));
        Assert.Equal(ActionCatalog.Names.Count, ActionCatalog.Names.Distinct().Count());
        Assert.Equal("wake", ActionCatalog.TryGet(" Wake ")?.Name);
        Assert.Null(ActionCatalog.TryGet("reboot"));
        Assert.Null(ActionCatalog.TryGet(null));
    }

    [Fact]
    public void UnknownMessageListsTheNames() =>
        Assert.Equal("Unknown action. Use wake, sleep, home, close, launch or key.", ActionCatalog.UnknownMessage);

    [Fact]
    public void InfersTheShorthand()
    {
        Assert.Equal("key", ActionCatalog.InferName(new() { Key = "KEYCODE_HOME" }));
        Assert.Equal("launch", ActionCatalog.InferName(new() { Launch = new() }));
        Assert.Equal("sleep", ActionCatalog.InferName(new() { Action = " Sleep " }));
        Assert.Null(ActionCatalog.InferName(new()));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task ActionConformsOnEverySurface(string name)
    {
        var action = ActionCatalog.TryGet(name)!;
        var row = Table[name];
        var ops = new DeviceOps();
        var valid = ActionCatalog.ToArgs(row.Valid);

        Assert.Null(action.Check(valid));
        Assert.Null(EntryRules.CheckAction(row.Valid));
        Assert.False(string.IsNullOrWhiteSpace(action.Description));
        Assert.StartsWith(name, action.Describe(valid));
        await AdHocActions.BuildAsync(ops, ToRequest(row.Valid));

        var server = new FakeAdbServer();
        var device = server.AddDevice("SER1");
        device.AddKnownComponent(Component);
        device.FocusedComponent = Component; // close with no package closes the app in front
        await action.RunAsync(ops, device, valid, Ct);
        Assert.NotEmpty(device.ShellCalls);

        if (row.Invalid is null) return;
        var invalid = ActionCatalog.ToArgs(row.Invalid);
        var problem = action.Check(invalid);
        Assert.NotNull(problem);
        Assert.Equal(row.Field, problem.Value.Field);
        Assert.Equal(problem, EntryRules.CheckAction(row.Invalid));
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => AdHocActions.BuildAsync(ops, ToRequest(row.Invalid)));
        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
    }
}
