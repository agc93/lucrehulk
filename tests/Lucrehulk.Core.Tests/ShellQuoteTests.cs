using System.Diagnostics;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.Tests;

public sealed class ShellQuoteTests
{
    public static TheoryData<string> Words => new()
    {
        "a b",
        "it's",
        "x;y",
        "$(id)",
        "`id`",
        "",
        "héllo wörld ✓ 日本語",
    };

    [Theory]
    [MemberData(nameof(Words))]
    public async Task Join_SingleArgument_IsOneLiteralWordForPosixShell(string word)
    {
        var output = await RunShellAsync($"printf %s {ShellQuote.Join([word])}");
        Assert.Equal(word, output);
    }

    [Fact]
    public async Task Join_MultipleArguments_PreservesBoundaries()
    {
        string[] argv = ["a b", "it's", "", "$(id)"];
        var output = await RunShellAsync($"printf '%s|' {ShellQuote.Join(argv)}");
        Assert.Equal("a b|it's||$(id)|", output);
    }

    [Fact]
    public void Join_UsesExpectedQuotingRule()
    {
        Assert.Equal("'it'\\''s' ''", ShellQuote.Join(["it's", ""]));
    }

    [Fact]
    public void Join_EmptyList_IsEmptyString() => Assert.Equal("", ShellQuote.Join([]));

    private static async Task<string> RunShellAsync(string script)
    {
        var psi = new ProcessStartInfo("sh") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        using var p = Process.Start(psi)!;
        var text = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
        return text;
    }
}
