using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda;
using Amazon.Lambda.Core;
using Amazon.Lambda.Model;
using Proxylity.UdpGateway.LambdaSdk;
using System.Text.Json.Serialization;

namespace lobby;

public sealed class Handler : IUdpGatewayHandlerAsync
{
    const int PresenceSeconds = 10;
    const int MaxPlayers = 10;
    const int MinimumPlayers = 2;
    const int MaximumWaitSeconds = 60;
    const int GameLeaseSeconds = 315;

    static readonly string TableName = System.Environment.GetEnvironmentVariable("LOBBY_TABLE_NAME")
        ?? throw new InvalidOperationException("LOBBY_TABLE_NAME is not set");
    static readonly string GameLoopArn = System.Environment.GetEnvironmentVariable("GAME_LOOP_ARN")
        ?? throw new InvalidOperationException("GAME_LOOP_ARN is not set");
    static readonly string GameQueueUrl = System.Environment.GetEnvironmentVariable("GAME_QUEUE_URL")
        ?? throw new InvalidOperationException("GAME_QUEUE_URL is not set");

    readonly AmazonDynamoDBClient _dynamo = new();
    readonly AmazonLambdaClient _lambda = new();

    public async Task<byte[]?> HandleAsync(UdpGatewayMessage message, ILambdaLogger logger)
    {
        if (message.Data.Length != 17 || message.Data[0] > 1)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var requestType = message.Data[0];
        var clientId = Convert.ToBase64String(message.Data.AsSpan(1));
        var existing = await GetClientAsync(clientId);

        if (requestType == 1 && existing is not null &&
            ReadString(existing, "ClientState") == "assigned")
        {
            await ReleaseGameLockAsync(existing);
        }

        if (requestType == 1 || existing is null ||
            !existing.TryGetValue("ExpiresAt", out var expiresAt) ||
            long.Parse(expiresAt.N) < now)
        {
            await WaitAsync(clientId, now);
            existing = await GetClientAsync(clientId);
        }
        else if (ReadString(existing, "ClientState") == "waiting")
        {
            await HeartbeatAsync(clientId, now);
        }

        if (existing is not null && ReadString(existing, "ClientState") == "assigned")
        {
            return Assignment(existing);
        }

        var waiting = await GetWaitingClientsAsync(now);
        var gameId = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        if (ShouldStart(waiting, now) && await TryAcquireStartLockAsync(now, gameId))
        {
            await StartGameAsync(waiting, now, gameId, logger);
            existing = await GetClientAsync(clientId);
            if (existing is not null && ReadString(existing, "ClientState") == "assigned")
            {
                return Assignment(existing);
            }
            waiting = await GetWaitingClientsAsync(now);
        }

        var response = new byte[5];
        response[0] = 0;
        response[1] = (byte)Math.Min(waiting.Count, byte.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(2), (ushort)Math.Min(
            waiting.Count == 0 ? 0 : now - waiting.Min(client => client.WaitingSince),
            ushort.MaxValue));
        response[4] = 0;
        return response;
    }

    private async Task<Dictionary<string, AttributeValue>?> GetClientAsync(string clientId)
    {
        var response = await _dynamo.GetItemAsync(new()
        {
            TableName = TableName,
            Key = new() { ["ClientId"] = new AttributeValue { S = clientId } },
            ConsistentRead = true
        });
        return response.IsItemSet ? response.Item : null;
    }

    private Task WaitAsync(string clientId, long now) =>
        _dynamo.PutItemAsync(new()
        {
            TableName = TableName,
            Item = new()
            {
                ["ClientId"] = S(clientId),
                ["ClientState"] = S("waiting"),
                ["WaitingSince"] = N(now),
                ["LastSeen"] = N(now),
                ["ExpiresAt"] = N(now + PresenceSeconds)
            }
        });

    private Task HeartbeatAsync(string clientId, long now) =>
        _dynamo.UpdateItemAsync(new()
        {
            TableName = TableName,
            Key = new() { ["ClientId"] = S(clientId) },
            UpdateExpression = "SET LastSeen = :now, ExpiresAt = :expires",
            ExpressionAttributeValues = new()
            {
                [":now"] = N(now),
                [":expires"] = N(now + PresenceSeconds)
            }
        });

    private async Task<List<WaitingClient>> GetWaitingClientsAsync(long now)
    {
        var response = await _dynamo.ScanAsync(new()
        {
            TableName = TableName,
            ConsistentRead = true,
            FilterExpression = "ClientState = :waiting AND ExpiresAt > :now",
            ExpressionAttributeValues = new()
            {
                [":waiting"] = S("waiting"),
                [":now"] = N(now)
            }
        });
        return response.Items
            .Select(item => new WaitingClient(
                ReadString(item, "ClientId"),
                long.Parse(ReadString(item, "WaitingSince"))))
            .OrderBy(client => client.WaitingSince)
            .Take(MaxPlayers)
            .ToList();
    }

    private static bool ShouldStart(List<WaitingClient> waiting, long now) =>
        waiting.Count >= MaxPlayers ||
        waiting.Count >= MinimumPlayers &&
        now - waiting[0].WaitingSince >= MaximumWaitSeconds;

    private async Task<bool> TryAcquireStartLockAsync(long now, uint gameId)
    {
        try
        {
            await _dynamo.PutItemAsync(new()
            {
                TableName = TableName,
                Item = new()
                {
                    ["ClientId"] = S("__active_game__"),
                    ["GameId"] = N(gameId),
                    ["ExpiresAt"] = N(now + GameLeaseSeconds)
                },
                ConditionExpression = "attribute_not_exists(ClientId) OR ExpiresAt < :now",
                ExpressionAttributeValues = new() { [":now"] = N(now) }
            });
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    private async Task StartGameAsync(
        List<WaitingClient> waiting,
        long now,
        uint gameId,
        ILambdaLogger logger)
    {
        var players = new List<PlayerToken>();
        var assignments = new List<TransactWriteItem>();

        for (byte playerId = 0; playerId < waiting.Count; playerId++)
        {
            var tokenBytes = RandomNumberGenerator.GetBytes(16);
            var token = Convert.ToBase64String(tokenBytes);
            players.Add(new PlayerToken(token));
            assignments.Add(new()
            {
                Update = new()
                {
                    TableName = TableName,
                    Key = new() { ["ClientId"] = S(waiting[playerId].ClientId) },
                    UpdateExpression =
                        "SET ClientState = :assigned, GameId = :gameId, PlayerId = :playerId, " +
                        "PlayerToken = :token, LastSeen = :now, ExpiresAt = :expires",
                    ConditionExpression = "ClientState = :waiting AND ExpiresAt > :now",
                    ExpressionAttributeValues = new()
                    {
                        [":assigned"] = S("assigned"),
                        [":gameId"] = N(gameId),
                        [":playerId"] = N(playerId),
                        [":token"] = S(token),
                        [":now"] = N(now),
                        [":expires"] = N(now + GameLeaseSeconds),
                        [":waiting"] = S("waiting")
                    }
                }
            });
        }

        var payload = JsonSerializer.Serialize(
            new StartGameRequest(gameId, GameQueueUrl, players),
            LobbyJsonContext.Default.StartGameRequest);
        var invoke = await _lambda.InvokeAsync(new()
        {
            FunctionName = GameLoopArn,
            InvocationType = InvocationType.Event,
            Payload = payload
        });
        if (invoke.StatusCode != 202)
        {
            throw new InvalidOperationException($"Game loop invocation returned {invoke.StatusCode}.");
        }

        await _dynamo.TransactWriteItemsAsync(new() { TransactItems = assignments });
        logger.LogInformation($"Started game {gameId} with {waiting.Count} players.");
    }

    private async Task ReleaseGameLockAsync(Dictionary<string, AttributeValue> client)
    {
        if (!client.TryGetValue("GameId", out var gameId))
        {
            return;
        }

        try
        {
            await _dynamo.DeleteItemAsync(new()
            {
                TableName = TableName,
                Key = new() { ["ClientId"] = S("__active_game__") },
                ConditionExpression = "GameId = :gameId",
                ExpressionAttributeValues = new() { [":gameId"] = gameId }
            });
        }
        catch (ConditionalCheckFailedException)
        {
        }
    }

    private static byte[] Assignment(Dictionary<string, AttributeValue> client)
    {
        var response = new byte[22];
        response[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(1), uint.Parse(ReadString(client, "GameId")));
        response[5] = byte.Parse(ReadString(client, "PlayerId"));
        Convert.FromBase64String(ReadString(client, "PlayerToken")).CopyTo(response.AsSpan(6));
        return response;
    }

    static AttributeValue S(string value) => new() { S = value };
    static AttributeValue N(long value) => new() { N = value.ToString() };
    static AttributeValue N(uint value) => new() { N = value.ToString() };
    static string ReadString(Dictionary<string, AttributeValue> item, string name) =>
        item[name].S ?? item[name].N ?? "";

    private sealed record WaitingClient(string ClientId, long WaitingSince);
}

public sealed record PlayerToken(string token);
public sealed record StartGameRequest(uint gameId, string sqsQueueUrl, List<PlayerToken> players);

[JsonSerializable(typeof(StartGameRequest))]
public partial class LobbyJsonContext : JsonSerializerContext;
