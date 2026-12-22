using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda;
using Amazon.Lambda.Core;
using Amazon.Lambda.Model;
using Proxylity.UdpGateway.LambdaSdk;
using SpaceRocks;
using Environment = System.Environment;

namespace lobby;

public sealed class Handler : IUdpGatewayHandlerAsync
{
    const int PresenceSeconds = 10;
    const int MaxPlayers = 10;
    const int MinimumPlayers = 2;
    const int MaximumWaitSeconds = 10;
    const int GameLeaseSeconds = 315;
    const int ChatLifetimeSeconds = 300;

    static readonly string TableName = Environment.GetEnvironmentVariable("LOBBY_TABLE_NAME")
        ?? throw new InvalidOperationException("LOBBY_TABLE_NAME is not set");
    static readonly string ChatTableName = Environment.GetEnvironmentVariable("CHAT_TABLE_NAME")
        ?? throw new InvalidOperationException("CHAT_TABLE_NAME is not set");
    static readonly string LeaderboardTableName = Environment.GetEnvironmentVariable("LEADERBOARD_TABLE_NAME")
        ?? throw new InvalidOperationException("LEADERBOARD_TABLE_NAME is not set");
    static readonly string GameLoopArn = Environment.GetEnvironmentVariable("GAME_LOOP_ARN")
        ?? throw new InvalidOperationException("GAME_LOOP_ARN is not set");
    static readonly string GameQueueUrl = Environment.GetEnvironmentVariable("GAME_QUEUE_URL")
        ?? throw new InvalidOperationException("GAME_QUEUE_URL is not set");

    readonly AmazonDynamoDBClient _dynamo = new();
    readonly AmazonLambdaClient _lambda = new();

    public async Task<byte[]?> HandleAsync(UdpGatewayMessage message, ILambdaLogger logger)
    {
        if (!LobbyProtocol.TryReadUpdate(message.Data, out var update))
        {
            logger.LogWarning("Ignoring invalid lobby packet.");
            return null;
        }
        var request = new LobbyRequest(Convert.ToBase64String(update.ClientId), update.Name,
            update.Ready, update.Rejoin, update.GameId, update.Sequence, update.ChatId?.ToString("N"), update.ChatText);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var existing = await GetClientAsync(request.clientId);
        if (request.rejoin && existing is not null && ReadString(existing, "ClientState") == "assigned" &&
            ReadLong(existing, "GameId") == request.gameId)
        {
            await ReleaseGameLockAsync(existing);
            await WaitAsync(request.clientId, request.name, false, now, request.sequence, request.gameId);
            existing = await GetClientAsync(request.clientId);
        }
        else if (existing is null || ReadLong(existing, "ExpiresAt") <= now)
        {
            await WaitAsync(request.clientId, request.name, request.ready, now, request.sequence, null);
            existing = await GetClientAsync(request.clientId);
        }
        else if (ReadString(existing, "ClientState") == "waiting")
        {
            await HeartbeatAsync(request, existing, now);
            existing = await GetClientAsync(request.clientId);
        }

        if (existing is not null && ReadString(existing, "ClientState") == "assigned")
            return Assignment(request.sequence, existing);

        string? chatAck = null;
        if (request.chatId is not null)
        {
            await StoreChatAsync(request, now);
            chatAck = request.chatId;
        }

        var waiting = await GetWaitingClientsAsync(now);
        if (ShouldStart(waiting, now))
        {
            var gameId = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
            if (await TryAcquireStartLockAsync(now, gameId))
            {
                await StartGameAsync(waiting, now, gameId, logger);
                existing = await GetClientAsync(request.clientId);
                if (existing is not null && ReadString(existing, "ClientState") == "assigned")
                    return Assignment(request.sequence, existing);
                waiting = await GetWaitingClientsAsync(now);
            }
        }

        var chat = await GetChatAsync(now);
        var leaderboard = await GetLeaderboardAsync();
        return LobbyProtocol.WriteLobby(request.sequence, (byte)waiting.Count,
            waiting.Count == 0 ? 0 : (uint)Math.Clamp(now - waiting[0].WaitingSince, 0, int.MaxValue),
            chatAck is null ? null : Guid.ParseExact(chatAck, "N"),
            chat.Select(message => (message.name, message.text)).ToArray(),
            leaderboard.Select(score => (score.name, score.score)).ToArray());
    }

    private async Task<Dictionary<string, AttributeValue>?> GetClientAsync(string clientId)
    {
        var response = await _dynamo.GetItemAsync(new()
        {
            TableName = TableName,
            Key = new() { ["ClientId"] = S(clientId) },
            ConsistentRead = true
        });
        return response.IsItemSet ? response.Item : null;
    }

    private async Task WaitAsync(string clientId, string name, bool ready, long now, long sequence, uint? previousGameId)
    {
        var values = new Dictionary<string, AttributeValue>();
        var condition = previousGameId.HasValue
            ? "ClientState = :assigned AND GameId = :gameId"
            : "attribute_not_exists(ClientId) OR ExpiresAt <= :now";
        if (previousGameId.HasValue)
        {
            values[":assigned"] = S("assigned");
            values[":gameId"] = N(previousGameId.Value);
        }
        else
        {
            values[":now"] = N(now);
        }
        try
        {
            await _dynamo.PutItemAsync(new()
            {
                TableName = TableName,
                ConditionExpression = condition,
                ExpressionAttributeValues = values,
                Item = new()
                {
                    ["ClientId"] = S(clientId),
                    ["ClientState"] = S("waiting"),
                    ["DisplayName"] = S(name),
                    ["Ready"] = new AttributeValue { BOOL = ready },
                    ["WaitingSince"] = N(now),
                    ["Sequence"] = N(sequence),
                    ["LastSeen"] = N(now),
                    ["ExpiresAt"] = N(now + PresenceSeconds)
                }
            });
        }
        catch (ConditionalCheckFailedException)
        {
        }
    }

    private async Task HeartbeatAsync(LobbyRequest request, Dictionary<string, AttributeValue> existing, long now)
    {
        while (ReadString(existing, "ClientState") == "waiting" && ReadLong(existing, "Sequence") < request.sequence)
        {
            var wasReady = existing.TryGetValue("Ready", out var value) && value.BOOL == true;
            try
            {
                await _dynamo.UpdateItemAsync(new()
                {
                    TableName = TableName,
                    Key = new() { ["ClientId"] = S(request.clientId) },
                    UpdateExpression = "SET LastSeen = :now, ExpiresAt = :expires, Ready = :ready, " +
                                       "WaitingSince = :since, DisplayName = :name, #seq = :seq",
                    ConditionExpression = "ClientState = :waiting AND #seq = :previous",
                    ExpressionAttributeNames = new() { ["#seq"] = "Sequence" },
                    ExpressionAttributeValues = new()
                    {
                        [":now"] = N(now),
                        [":expires"] = N(now + PresenceSeconds),
                        [":ready"] = new AttributeValue { BOOL = request.ready },
                        [":since"] = N(request.ready && !wasReady ? now : ReadLong(existing, "WaitingSince")),
                        [":name"] = S(request.name),
                        [":seq"] = N(request.sequence),
                        [":previous"] = N(ReadLong(existing, "Sequence")),
                        [":waiting"] = S("waiting")
                    }
                });
                return;
            }
            catch (ConditionalCheckFailedException)
            {
                var current = await GetClientAsync(request.clientId);
                if (current is null)
                    return;
                existing = current;
            }
        }
    }

    private async Task<List<WaitingClient>> GetWaitingClientsAsync(long now)
    {
        var clients = new List<WaitingClient>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var response = await _dynamo.ScanAsync(new()
            {
                TableName = TableName,
                ConsistentRead = true,
                ExclusiveStartKey = start,
                FilterExpression = "ClientState = :waiting AND ExpiresAt > :now AND Ready = :ready",
                ExpressionAttributeValues = new()
                {
                    [":waiting"] = S("waiting"),
                    [":now"] = N(now),
                    [":ready"] = new AttributeValue { BOOL = true }
                }
            });
            clients.AddRange(response.Items.Select(item => new WaitingClient(
                ReadString(item, "ClientId"), ReadString(item, "DisplayName"), ReadLong(item, "WaitingSince"))));
            start = response.LastEvaluatedKey;
        } while (start is { Count: > 0 });
        return clients.OrderBy(client => client.WaitingSince).Take(MaxPlayers).ToList();
    }

    private static bool ShouldStart(List<WaitingClient> waiting, long now) =>
        waiting.Count >= MaxPlayers ||
        waiting.Count >= MinimumPlayers && now - waiting[0].WaitingSince >= MaximumWaitSeconds;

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

    private async Task StartGameAsync(List<WaitingClient> waiting, long now, uint gameId, ILambdaLogger logger)
    {
        var players = new List<PlayerToken>();
        var assignments = new List<TransactWriteItem>();
        for (byte playerId = 0; playerId < waiting.Count; playerId++)
        {
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var player = waiting[playerId];
            players.Add(new PlayerToken(token, player.ClientId, player.Name));
            assignments.Add(new()
            {
                Update = new()
                {
                    TableName = TableName,
                    Key = new() { ["ClientId"] = S(player.ClientId) },
                    UpdateExpression = "SET ClientState = :starting, GameId = :gameId, PlayerId = :playerId, " +
                                       "PlayerToken = :token, LastSeen = :now, ExpiresAt = :expires",
                    ConditionExpression = "ClientState = :waiting AND ExpiresAt > :now AND Ready = :ready AND WaitingSince = :since",
                    ExpressionAttributeValues = new()
                    {
                        [":starting"] = S("starting"),
                        [":gameId"] = N(gameId),
                        [":playerId"] = N(playerId),
                        [":token"] = S(token),
                        [":now"] = N(now),
                        [":expires"] = N(now + GameLeaseSeconds),
                        [":waiting"] = S("waiting"),
                        [":ready"] = new AttributeValue { BOOL = true },
                        [":since"] = N(player.WaitingSince)
                    }
                }
            });
        }

        try
        {
            await _dynamo.TransactWriteItemsAsync(new() { TransactItems = assignments });
        }
        catch (TransactionCanceledException ex) when (ex.CancellationReasons?.Any(reason => reason.Code == "ConditionalCheckFailed") == true)
        {
            await ReleaseGameLockAsync(new() { ["GameId"] = N(gameId) });
            logger.LogInformation("Lobby changed while forming a match; will retry.");
            return;
        }

        var payload = JsonSerializer.Serialize(
            new StartGameRequest(gameId, Guid.NewGuid().ToString("N"), GameQueueUrl, players),
            LobbyJsonContext.Default.StartGameRequest);
        InvokeResponse invoke;
        try
        {
            invoke = await _lambda.InvokeAsync(new()
            {
                FunctionName = GameLoopArn,
                InvocationType = InvocationType.Event,
                Payload = payload
            });
        }
        catch (AmazonLambdaException ex) when ((int)ex.StatusCode is >= 400 and < 500 and not 408)
        {
            logger.LogError($"Game loop invocation was rejected for game {gameId}: {ex.Message}");
            var rollback = waiting.Select(player => new TransactWriteItem
            {
                Update = new Update
                {
                    TableName = TableName,
                    Key = new() { ["ClientId"] = S(player.ClientId) },
                    UpdateExpression = "SET ClientState = :waiting, ExpiresAt = :expires REMOVE GameId, PlayerId, PlayerToken",
                    ConditionExpression = "ClientState = :starting AND GameId = :gameId",
                    ExpressionAttributeValues = new()
                    {
                        [":waiting"] = S("waiting"),
                        [":starting"] = S("starting"),
                        [":gameId"] = N(gameId),
                        [":expires"] = N(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + PresenceSeconds)
                    }
                }
            }).ToList();
            rollback.Add(new TransactWriteItem
            {
                Delete = new Delete
                {
                    TableName = TableName,
                    Key = new() { ["ClientId"] = S("__active_game__") },
                    ConditionExpression = "GameId = :gameId",
                    ExpressionAttributeValues = new() { [":gameId"] = N(gameId) }
                }
            });
            await _dynamo.TransactWriteItemsAsync(new() { TransactItems = rollback });
            throw;
        }
        if (invoke.StatusCode != 202)
            throw new InvalidOperationException($"Game loop invocation returned {invoke.StatusCode}.");
        await _dynamo.TransactWriteItemsAsync(new()
        {
            TransactItems = waiting.Select(player => new TransactWriteItem
            {
                Update = new Update
                {
                    TableName = TableName,
                    Key = new() { ["ClientId"] = S(player.ClientId) },
                    UpdateExpression = "SET ClientState = :assigned",
                    ConditionExpression = "ClientState = :starting AND GameId = :gameId",
                    ExpressionAttributeValues = new()
                    {
                        [":assigned"] = S("assigned"),
                        [":starting"] = S("starting"),
                        [":gameId"] = N(gameId)
                    }
                }
            }).ToList()
        });
        logger.LogInformation($"Started game {gameId} with {waiting.Count} players.");
    }

    private async Task ReleaseGameLockAsync(Dictionary<string, AttributeValue> client)
    {
        if (!client.TryGetValue("GameId", out var gameId))
            return;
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

    private async Task StoreChatAsync(LobbyRequest request, long now)
    {
        var marker = $"D#{request.clientId}#{request.chatId}";
        var messageKey = $"M#{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():D16}#{request.chatId}";
        var expires = N(now + ChatLifetimeSeconds);
        try
        {
            await _dynamo.TransactWriteItemsAsync(new()
            {
                TransactItems =
                [
                    new() { Put = new Put
                    {
                        TableName = ChatTableName,
                        Item = new() { ["Room"] = S("lobby"), ["MessageKey"] = S(marker), ["ExpiresAt"] = expires },
                        ConditionExpression = "attribute_not_exists(MessageKey)"
                    } },
                    new() { Put = new Put
                    {
                        TableName = ChatTableName,
                        Item = new()
                        {
                            ["Room"] = S("lobby"), ["MessageKey"] = S(messageKey), ["ExpiresAt"] = expires,
                            ["DisplayName"] = S(request.name), ["Text"] = S(request.chatText!)
                        }
                    } }
                ]
            });
        }
        catch (TransactionCanceledException)
        {
            var existing = await _dynamo.GetItemAsync(new()
            {
                TableName = ChatTableName,
                Key = new() { ["Room"] = S("lobby"), ["MessageKey"] = S(marker) },
                ConsistentRead = true
            });
            if (!existing.IsItemSet)
                throw;
        }
    }

    private async Task<List<LobbyChat>> GetChatAsync(long now)
    {
        var response = await _dynamo.QueryAsync(new()
        {
            TableName = ChatTableName,
            KeyConditionExpression = "Room = :room AND begins_with(MessageKey, :prefix)",
            FilterExpression = "ExpiresAt > :now",
            ExpressionAttributeValues = new() { [":room"] = S("lobby"), [":prefix"] = S("M#"), [":now"] = N(now) },
            ConsistentRead = true,
            ScanIndexForward = false,
            Limit = 5
        });
        return response.Items.AsEnumerable().Reverse().Select(item => new LobbyChat(
            ReadString(item, "MessageKey"), ReadString(item, "DisplayName"), ReadString(item, "Text"))).ToList();
    }

    private async Task<List<LobbyScore>> GetLeaderboardAsync()
    {
        var scores = new List<LobbyScore>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var response = await _dynamo.ScanAsync(new()
            {
                TableName = LeaderboardTableName,
                ExclusiveStartKey = start,
                FilterExpression = "attribute_exists(TotalScore)"
            });
            scores.AddRange(response.Items.Select(item => new LobbyScore(
                ReadString(item, "DisplayName"), ReadLong(item, "TotalScore"))));
            start = response.LastEvaluatedKey;
        } while (start is { Count: > 0 });
        return scores.OrderByDescending(score => score.score).ThenBy(score => score.name).Take(5).ToList();
    }

    private static byte[] Assignment(long sequence, Dictionary<string, AttributeValue> client) =>
        LobbyProtocol.WriteAssignment(sequence, uint.Parse(ReadString(client, "GameId")),
            byte.Parse(ReadString(client, "PlayerId")), Convert.FromBase64String(ReadString(client, "PlayerToken")));

    static AttributeValue S(string value) => new() { S = value };
    static AttributeValue N(long value) => new() { N = value.ToString(System.Globalization.CultureInfo.InvariantCulture) };
    static string ReadString(Dictionary<string, AttributeValue> item, string name) =>
        item.TryGetValue(name, out var value) ? value.S ?? value.N ?? "" : "";
    static long ReadLong(Dictionary<string, AttributeValue> item, string name) =>
        long.TryParse(ReadString(item, name), out var value) ? value : 0;

    private sealed record WaitingClient(string ClientId, string Name, long WaitingSince);
}

public sealed record LobbyRequest(string clientId, string name, bool ready, bool rejoin, uint gameId, long sequence, string? chatId, string? chatText);
public sealed record LobbyChat(string id, string name, string text);
public sealed record LobbyScore(string name, long score);
public sealed record PlayerToken(string token, string clientId, string name);
public sealed record StartGameRequest(uint gameId, string matchId, string sqsQueueUrl, List<PlayerToken> players);

[JsonSerializable(typeof(StartGameRequest))]
public partial class LobbyJsonContext : JsonSerializerContext;
