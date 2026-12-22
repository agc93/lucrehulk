using Lucrehulk.Core.Modes;
using Lucrehulk.Core.States;

namespace Lucrehulk.Core.Tests;

public sealed class StateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lucrehulk-ss-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "state.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(_dir, true);
        }
    }

    private static PersistedState Sample()
    {
        var s = new PersistedState();
        var t = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        s.ActiveModes.Add(new ActiveMode("a", Lease.Infinite, t));
        s.ActiveModes.Add(new ActiveMode("b", new Lease(t.AddMinutes(30)), t));
        s.PendingEnds.Add(new PendingEnd("a", "SER1", t));
        s.SavedSettings.Add(new SavedSetting("a", "SER1", "global/x", "v:1"));
        return s;
    }

    [Fact]
    public void MissingFileLoadsEmpty()
    {
        var s = new StateStore(_dir).Load();
        Assert.Equal(1, s.Version);
        Assert.Empty(s.ActiveModes);
        Assert.Empty(s.PendingEnds);
        Assert.Empty(s.SavedSettings);
    }

    [Fact]
    public void SaveThenLoadRoundTrips()
    {
        var store = new StateStore(_dir);
        store.Save(Sample());
        var loaded = store.Load();
        var expected = Sample();

        Assert.Equal(1, loaded.Version);
        Assert.Equal(expected.ActiveModes, loaded.ActiveModes);
        Assert.True(loaded.ActiveModes[0].Lease.IsInfinite);
        Assert.Equal(expected.ActiveModes[1].Lease.ExpiresAt, loaded.ActiveModes[1].Lease.ExpiresAt);
        Assert.Equal(expected.PendingEnds, loaded.PendingEnds);
        Assert.Equal(expected.SavedSettings, loaded.SavedSettings);
        Assert.Equal(["state.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void SaveReplacesPreviousContent()
    {
        var store = new StateStore(_dir);
        store.Save(Sample());
        store.Save(new PersistedState());
        Assert.Empty(store.Load().ActiveModes);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void FailedSaveLeavesPreviousFileIntactAndNoTempFile()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "chmod does not restrict a privileged process");
        var store = new StateStore(_dir);
        store.Save(Sample());
        var before = File.ReadAllText(File_);

        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.ThrowsAny<Exception>(() => store.Save(new PersistedState()));
        }
        finally
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(before, File.ReadAllText(File_));
        Assert.Equal(["state.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void FailedSaveThrowsAStateStoreExceptionNamingTheFile()
    {
        Directory.CreateDirectory(File_); // a directory squatting on state.json makes the rename fail
        var ex = Assert.Throws<StateStoreException>(() => new StateStore(_dir).Save(Sample()));
        Assert.Contains(File_, ex.Message);
        Assert.IsAssignableFrom<IOException>(ex.InnerException); // the cause stays reachable
        Assert.IsNotAssignableFrom<IOException>(ex); // so adb transport handling never mistakes it for an adb failure
    }

    [Fact]
    public void FailedRenameCleansUpTempFile()
    {
        Directory.CreateDirectory(File_); // a directory squatting on state.json makes the rename fail
        var store = new StateStore(_dir);
        Assert.ThrowsAny<Exception>(() => store.Save(Sample()));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData("{\"Version\":1,\"ActiveModes\":[{\"Mode\":\"a\"")]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"Version\":2,\"ActiveModes\":[],\"PendingEnds\":[],\"SavedSettings\":[]}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"Version\":1,\"ActiveModes\":null,\"PendingEnds\":[],\"SavedSettings\":[]}")]
    [InlineData("{\"Version\":1,\"ActiveModes\":[null]}")]
    [InlineData("{\"Version\":1,\"PendingEnds\":[null]}")]
    [InlineData("{\"Version\":1,\"SavedSettings\":[null]}")]
    [InlineData("{\"Version\":1,\"PendingEnds\":[{}]}")]
    [InlineData("{\"Version\":1,\"SavedSettings\":[{}]}")]
    [InlineData("{\"Version\":1,\"ActiveModes\":[{\"Mode\":\"a\",\"StartedAt\":\"2026-12-19T10:00:00+00:00\"}]}")]
    public void BadFileIsMovedAsideAndLoadsEmpty(string content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, content);

        var s = new StateStore(_dir).Load();

        Assert.Empty(s.ActiveModes);
        Assert.False(File.Exists(File_));
        var aside = Assert.Single(Directory.GetFiles(_dir));
        Assert.StartsWith("state.json.corrupt-", Path.GetFileName(aside));
        Assert.Equal(content, File.ReadAllText(aside));
        Assert.DoesNotContain(':', Path.GetFileName(aside));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void FailedAsideMoveLoadsEmptyWithoutThrowing()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "chmod does not restrict a privileged process");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, "garbage");
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Empty(new StateStore(_dir).Load().ActiveModes);
        }
        finally
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.Equal("garbage", File.ReadAllText(File_));
    }

    [Fact]
    public void BadFileReportsWhereItWasMovedAndWhy()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, "not json");
        var reports = new List<string>();

        new StateStore(_dir).Load(reports.Add);

        var aside = Assert.Single(Directory.GetFiles(_dir));
        var report = Assert.Single(reports);
        Assert.Contains(aside, report);
        Assert.Contains(File_, report);
        Assert.Contains("not valid JSON", report);
    }

    [Fact]
    public void InvalidContentIsReportedAsSuch()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, "{\"Version\":2,\"ActiveModes\":[],\"PendingEnds\":[],\"SavedSettings\":[]}");
        var reports = new List<string>();

        new StateStore(_dir).Load(reports.Add);

        Assert.Contains("not a valid state", Assert.Single(reports));
    }

    [Fact]
    public void AGoodOrMissingFileReportsNothing()
    {
        var reports = new List<string>();
        var store = new StateStore(_dir);
        store.Load(reports.Add);
        store.Save(Sample());
        store.Load(reports.Add);
        Assert.Empty(reports);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void FailedAsideMoveIsReported()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "chmod does not restrict a privileged process");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, "garbage");
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var reports = new List<string>();
        try
        {
            new StateStore(_dir).Load(reports.Add);
        }
        finally
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var report = Assert.Single(reports);
        Assert.Contains("could not be moved aside", report);
        Assert.Contains(File_, report);
    }

    [Fact]
    public async Task ConcurrentSavesDoNotCorruptTheFile()
    {
        var store = new StateStore(_dir);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.Save(Sample()), TestContext.Current.CancellationToken)));
        Assert.Equal(2, store.Load().ActiveModes.Count);
        Assert.Equal(["state.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }
}

public sealed class PersistedSavedSettingsTests
{
    [Fact]
    public void SaveIfAbsentStoresOnceAndSavesOnlyWhenStored()
    {
        var state = new PersistedState();
        var saves = 0;
        var sut = new PersistedSavedSettings(state, () => saves++);

        Assert.True(sut.SaveIfAbsent("m", "S", "k", "v:1"));
        Assert.False(sut.SaveIfAbsent("m", "S", "k", "v:2"));

        Assert.Equal(1, saves);
        Assert.Equal("v:1", sut.Get("m", "S", "k"));
        Assert.Single(state.SavedSettings);
        Assert.True(sut.SaveIfAbsent("m", "S2", "k", "unset"));
        Assert.Equal(2, saves);
    }

    [Fact]
    public void GetReturnsNullWhenAbsent() =>
        Assert.Null(new PersistedSavedSettings(new PersistedState(), () => { }).Get("m", "S", "k"));

    [Fact]
    public void RemoveDeletesAndSaves()
    {
        var saves = 0;
        var sut = new PersistedSavedSettings(new PersistedState(), () => saves++);
        sut.SaveIfAbsent("m", "S", "k", "v:1");
        sut.Remove("m", "S", "k");
        Assert.Null(sut.Get("m", "S", "k"));
        Assert.Equal(2, saves);
        Assert.True(sut.SaveIfAbsent("m", "S", "k", "v:3"));
    }
}
