using Amazon.Lambda.Core;

namespace game_loop;

public static class Program
{
    public static async Task Main()
    {
        var builder = Amazon.Lambda.RuntimeSupport.LambdaBootstrapBuilder.Create<System.Text.Json.Nodes.JsonObject, System.Text.Json.Nodes.JsonObject>(
            Function.FunctionHandler,
            new GameLoopLambdaJsonSerializer());
        await builder.Build().RunAsync();
    }
}