using System.Text;
using SmartFileSearch.Cli;

Console.OutputEncoding = Encoding.UTF8;
return await SfsCli.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);
