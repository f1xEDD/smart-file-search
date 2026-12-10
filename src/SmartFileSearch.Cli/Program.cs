using System.CommandLine;

var rootCommand = new RootCommand("Smart File Search");
return await rootCommand.Parse(args).InvokeAsync();
