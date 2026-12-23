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
        ["close"] = new(new() { Action = "close" }, "package",
            new() { Action = "close", Package = "-x" }),
        ["key"] = new(new() { Action = "key", Key = "KEYCODE_HOME" }, "key", new() { Action = "key", Key = "-x" }),
        ["launch"] = new(new() { Action = "launch", Launch = new() { Component = Component } }, "launch",
            new() { Action = "launch", Launch = new() }),
    };

    public static TheoryData<string> Names => [.. ActionCatalog.All.Select(a => a.Name)];

    private static AdHocActionRequest ToRequest(ActionEntry e) =>
        new(e.Action!, e.Key, e.Launch is null ? null : new LaunchRequest(e.Launch.Component, e.Launch.Action, e.Launch.Data, null, false), false,
            e.Package, e.Now);

    [Fact]
    public void ToArgsCarriesPackageAndNowFromAnEntry()
    {
        var args = ActionCatalog.ToArgs(new ActionEntry { Action = "close", Package = "com.example.app", Now = true });
        Assert.Equal("com.example.app", args.Package);
        Assert.True(args.Now);
    }

    [Fact]
    public void ToArgsCarriesPackageAndNowFromARequest()
    {
        var args = ActionCatalog.ToArgs(new AdHocActionRequest("close", null, null, false, "com.example.app", true));
        Assert.Equal("com.example.app", args.Package);
        Assert.True(args.Now);
    }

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

    [Theory]
    [InlineData("wake", "Wake a device.")]
    [InlineData("sleep", "Put a device to sleep.")]
    [InlineData("home", "Wake a device and go to its home screen.")]
    [InlineData("close", "Close an app (the one in front if none is named): gracefully, or immediately with --now.")]
    [InlineData("key", "Send a key event to a device.")]
    [InlineData("launch", "Launch an app or intent on a device.")]
    public void DescriptionIsTheCliHelpText(string name, string description) =>
        Assert.Equal(description, ActionCatalog.TryGet(name)!.Description);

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
        if (name == "close") device.FocusedComponent = Component; // the row names no package that is running; close the app in front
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

public sealed class AdHocActionRequestWireTests
{
    [Fact]
    public void ARequestWithoutThePackageAndNowFieldsStillDeserializes()
    {
        var r = System.Text.Json.JsonSerializer.Deserialize<AdHocActionRequest>(
            """{"action":"wake","force":true}""", LucrehulkJson.Options)!;
        Assert.Equal(new AdHocActionRequest("wake", null, null, true), r);
    }

    [Fact]
    public void ARequestWithoutPackageAndNowLeavesThemOffTheWire()
    {
        // A daemon from before close rejects unknown members, so the fields are sent only when they carry a value.
        var json = System.Text.Json.JsonSerializer.Serialize(new AdHocActionRequest("wake", null, null, false), LucrehulkJson.Options);
        Assert.DoesNotContain("\"package\"", json);
        Assert.DoesNotContain("\"now\"", json);
        Assert.Equal("""{"action":"wake","key":null,"launch":null,"force":false}""", json);
    }

    [Fact]
    public void PackageAndNowRoundTripAsCamelCase()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new AdHocActionRequest("close", null, null, false, "a.b", true), LucrehulkJson.Options);
        Assert.Contains("\"package\":\"a.b\"", json);
        Assert.Contains("\"now\":true", json);
        Assert.Equal(new AdHocActionRequest("close", null, null, false, "a.b", true),
            System.Text.Json.JsonSerializer.Deserialize<AdHocActionRequest>(json, LucrehulkJson.Options));
    }
}
