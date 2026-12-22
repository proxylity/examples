using System.Globalization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.IO;
using System.Security.Cryptography;
using System.Text;

if (args is [] or ["--help"] or ["-h"])
{
    Console.WriteLine("Usage: space-rocks --lobby-endpoint <host:port> --game-endpoint <host:port> [--client-id <base64>] [--name <display-name>]");
    return;
}

var options = ParseOptions(args);
var lobbyEndpoint = ParseEndpoint(options.GetValueOrDefault("--lobby-endpoint")
    ?? throw new ArgumentException("Missing required --lobby-endpoint <host:port>."));
var gameEndpoint = ParseEndpoint(options.GetValueOrDefault("--game-endpoint")
    ?? throw new ArgumentException("Missing required --game-endpoint <host:port>."));
using var identity = options.ContainsKey("--client-id") ? null : OpenIdentity();
var clientId = options.TryGetValue("--client-id", out var value)
    ? Convert.FromBase64String(value)
    : ReadIdentity(identity!);

if (clientId.Length != 16)
{
    throw new ArgumentException("The client ID must decode to 16 bytes.");
}

var name = options.GetValueOrDefault("--name") ?? $"Pilot-{Convert.ToHexString(clientId.AsSpan(0, 4))}";
if (string.IsNullOrWhiteSpace(name) || name.Length > 16 || name.Any(c => c < ' ' || c > '~'))
    throw new ArgumentException("The display name must be 1-16 printable ASCII characters.");

using var game = new game_client.SpaceRocksGame(lobbyEndpoint, gameEndpoint, clientId, name);
game.Run();

static FileStream OpenIdentity()
{
    var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpaceRocks");
    Directory.CreateDirectory(directory);
    for (var slot = 0; slot < 100; slot++)
    {
        try
        {
            return new FileStream(Path.Combine(directory, $"identity-{slot}.txt"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 11 or 32 or 33)
        {
        }
    }
    throw new IOException("No free Space Rocks identity slots are available.");
}

static byte[] ReadIdentity(FileStream file)
{
    using var reader = new StreamReader(file, Encoding.UTF8, false, 1024, leaveOpen: true);
    var text = reader.ReadToEnd().Trim();
    if (text.Length != 0)
        return Convert.FromBase64String(text);
    var id = RandomNumberGenerator.GetBytes(16);
    var encoded = Encoding.ASCII.GetBytes(Convert.ToBase64String(id));
    file.Write(encoded);
    file.Flush();
    return id;
}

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
