using System.Text;
using RolloutBay.Cli;

Console.OutputEncoding = Encoding.UTF8;
return await CommandLine.RunAsync(args, Console.Out, Console.Error).ConfigureAwait(false);
