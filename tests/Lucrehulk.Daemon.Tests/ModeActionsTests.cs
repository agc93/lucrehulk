using Lucrehulk.Core.Config;
using Lucrehulk.Daemon.Modes;

namespace Lucrehulk.Daemon.Tests;

public sealed class ModeActionsTests
{
    [Fact]
    public void DescribeGivesTheLabelOfEveryKindOfEntry()
    {
        Assert.Equal("home", ModeActions.Describe(new ActionEntry { Action = "home" }));
        Assert.Equal("sleep", ModeActions.Describe(new ActionEntry { Action = " Sleep " }));
        Assert.Equal("key KEYCODE_HOME", ModeActions.Describe(new ActionEntry { Action = "key", Key = "KEYCODE_HOME" }));
        Assert.Equal("close com.example.app", ModeActions.Describe(new ActionEntry { Action = "close", Package = "com.example.app" }));
        Assert.Equal("close", ModeActions.Describe(new ActionEntry { Action = "close" }));
    }

    [Fact]
    public void DescribeLabelsTheInferredShorthand()
    {
        Assert.Equal("key KEYCODE_BACK", ModeActions.Describe(new ActionEntry { Key = "KEYCODE_BACK" }));
        Assert.Equal("launch", ModeActions.Describe(new ActionEntry { Launch = new LaunchOptions { Component = "a.b/.C" } }));
        Assert.Equal("(empty)", ModeActions.Describe(new ActionEntry()));
        Assert.Equal("dance", ModeActions.Describe(new ActionEntry { Action = "Dance" }));
    }
}
