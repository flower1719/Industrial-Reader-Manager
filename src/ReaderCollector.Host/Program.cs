using ReaderCollector.Host;

await using var app = ReaderCollectorApp.Build(args);
await app.RunAsync();

public partial class Program;
