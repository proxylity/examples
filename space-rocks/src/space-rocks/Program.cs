using System.Globalization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

if (args is [] or ["--help"] or ["-h"])
{
    Console.WriteLine("Usage: space-rocks --lobby-endpoint <host:port> --game-endpoint <host:port> [--client-id <base64>]");
    return;
}

var options = ParseOptions(args);
var lobbyEndpoint = ParseEndpoint(options.GetValueOrDefault("--lobby-endpoint")
    ?? throw new ArgumentException("Missing required --lobby-endpoint <host:port>."));
var gameEndpoint = ParseEndpoint(options.GetValueOrDefault("--game-endpoint")
    ?? throw new ArgumentException("Missing required --game-endpoint <host:port>."));
var clientId = options.TryGetValue("--client-id", out var value)
    ? Convert.FromBase64String(value)
    : System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);

if (clientId.Length != 16)
{
    throw new ArgumentException("The client ID must decode to 16 bytes.");
}

using var game = new game_client.Game1(lobbyEndpoint, gameEndpoint, clientId);
game.Run();

static Dictionary<string, string> ParseOptions(string[] arguments)
{
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < arguments.Length; i += 2)
    {
        if (i + 1 >= arguments.Length || !arguments[i].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid argument at position {i}: '{arguments[i]}'.");
        }
        result[arguments[i]] = arguments[i + 1];
    }
    return result;
}

static IPEndPoint ParseEndpoint(string value)
{
    var separator = value.LastIndexOf(':');
    if (separator <= 0 || !int.TryParse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
    {
        throw new ArgumentException($"Invalid endpoint '{value}'. Expected host:port.");
    }

    var host = value[..separator].Trim('[', ']');
    var address = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        ?? Dns.GetHostAddresses(host).FirstOrDefault()
        ?? throw new ArgumentException($"Could not resolve endpoint host '{host}'.");
    return new(address, port);
}
