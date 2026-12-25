// BraidDB `braid` command-line entry point. All command logic lives in CliApplication (internal, testable).

return await BraidDB.Cli.CliApplication.RunAsync(args, Console.In, Console.Out, Console.Error);
