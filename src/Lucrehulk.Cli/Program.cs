using Lucrehulk.Cli;

using var cts = new CancellationTokenSource();
return await CliApp.RunAsync(args, CliOutput.ForProcess(), ct: cts.Token);
