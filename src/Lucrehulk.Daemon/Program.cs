using Lucrehulk.Daemon;

// lucrehulkd: the lucrehulk daemon. Exit codes (see DaemonExitCodes):
//   0  stopped cleanly (including on SIGTERM)
//   1  configuration error: malformed or unreadable file, wrong value type, invalid options (key paths listed)
//   2  environment error: XDG_RUNTIME_DIR unset, empty or relative; another lucrehulkd running; socket unusable
//   3  unexpected error (printed with its details)
// Expected failures print "lucrehulkd: <message>" on stderr, without a stack trace.

if (OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("lucrehulkd: Windows is not supported.");
    return DaemonExitCodes.Environment;
}

try
{
    await using var host = new DaemonHostBuilder(args).Build();
    await host.RunAsync();
    return 0;
}
catch (DaemonStartupException ex)
{
    Console.Error.WriteLine($"lucrehulkd: {ex.Message}");
    return ex.ExitCode;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"lucrehulkd: unexpected error: {ex}");
    return DaemonExitCodes.Unexpected;
}
