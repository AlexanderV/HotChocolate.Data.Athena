using HotChocolate.Data.Athena.Tool;

using var cancellation = new CancellationTokenSource();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

return await AthenaToolCommands.RunAsync(args, AthenaCatalogFactory.Create, Console.Out, Console.Error, cancellation.Token);
