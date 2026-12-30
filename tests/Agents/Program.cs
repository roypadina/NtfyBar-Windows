using NtfyBar.Core;

var home = CliProgram.Home(Environment.GetEnvironmentVariable(CliProgram.HomeVariable), debug: true)!;
using var engine = new Engine(new ConfigStore(home), handler: new NoNetwork());
using var host = new CliPipeHost(CliWindows.PipeName(home), (command, input, stop) =>
{
    stop.ThrowIfCancellationRequested();
    var answer = engine.CommandChange(snapshot =>
        Cli.Run(command, input, snapshot with { Live = new(), Version = "fixture" }, CliProgram.Context(home)));
    return Task.FromResult(answer switch
    {
        CliOutcome.Answer(var reply) => reply,
        CliOutcome.SaveConfig(_, var reply) => reply,
        CliOutcome.SaveRules(_, var reply) => reply,
        _ => Cli.Failure(new("failed", "The fixture does not perform live work."), command.Json),
    });
});
Console.WriteLine("ready");
await Console.In.ReadLineAsync();

sealed class NoNetwork : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The fixture does not use the network.");
}
