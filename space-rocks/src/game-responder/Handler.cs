using System.Net;
using System.Buffers.Binary;
using Amazon.Lambda.Core;
using Proxylity.UdpGateway.LambdaSdk;

namespace game_responder;

public class Handler : IUdpGatewayHandlerAsync
{
    static readonly string VALKEY_CONNECTION_STRING = Environment.GetEnvironmentVariable(nameof(VALKEY_CONNECTION_STRING))
        ?? throw new InvalidOperationException($"{nameof(VALKEY_CONNECTION_STRING)} environment variable is not set");

    // Set up ValKey client to store game state
    Valkey.Glide.ConnectionMultiplexer _connection = null!;
    Valkey.Glide.IDatabase _valkey = null!;

    Dictionary<uint, byte[]> _endedGameIdsToFinalResult = [];

    // Handler for UDP (customize as needed)
    public async Task<byte[]?> HandleAsync(UdpGatewayMessage message, ILambdaLogger logger)
    {
        logger.LogLine($"Received tunneled UDP packet from {message.Remote.IpAddress}:{message.Remote.Port}");
        _connection ??= await Valkey.Glide.ConnectionMultiplexer.ConnectAsync(VALKEY_CONNECTION_STRING);
        _valkey ??= _connection.GetDatabase();

        // Filter out invalid messages
        if (message.Data.Length != 28)
        {
            return null;
        }
        // 0. Extract gameId and playerId from the message
        var gameId = BinaryPrimitives.ReadUInt32LittleEndian(message.Data);
        var playerId = message.Data[4];
        var clientMillis = BinaryPrimitives.ReadUInt32LittleEndian(message.Data.AsSpan(8));
        if (_endedGameIdsToFinalResult.TryGetValue(gameId, out var finalResult))
        {
            return CreateResponse(finalResult, clientMillis);
        }

        // 1. Get the current game state from ValKey.
        var gameStateBytes = await _valkey.StringGetAsync($"game_state:{gameId}");
        if (gameStateBytes.IsNullOrEmpty)
        {
            return null; // no response
        }

        byte[] gameState = gameStateBytes!;
        if (gameState.Length < 8)
        {
            return null;
        }
        var isGameEnded = gameState[0] >= 8; // check GameStatus byte
        if (isGameEnded)
        {
            _endedGameIdsToFinalResult[gameId] = gameState;
        }

        // 2. Transform the game state specific to client/player `playerId`'s perspective.
        // 3. Serialize the transformed game state to a byte array and return it.

        return CreateResponse(gameState, clientMillis);
    }

    private static byte[] CreateResponse(byte[] gameState, uint clientMillis)
    {
        var response = new byte[gameState.Length + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(response, clientMillis);
        gameState.CopyTo(response, 4);
        return response;
    }
}
