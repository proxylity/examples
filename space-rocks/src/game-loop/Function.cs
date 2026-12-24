using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Text.Json;
using System.Threading.Channels;
using Amazon.Lambda.Core;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Microsoft.Xna.Framework;
using nkast.Aether.Physics2D.Dynamics;

namespace game_loop;

public class Function
{
    static readonly string STATE_TOPIC_ARN = Environment.GetEnvironmentVariable(nameof(STATE_TOPIC_ARN))
        ?? throw new InvalidOperationException($"{nameof(STATE_TOPIC_ARN)} environment variable is not set");
    static readonly string AWS_REGION = Environment.GetEnvironmentVariable(nameof(AWS_REGION))
        ?? throw new InvalidOperationException($"{nameof(AWS_REGION)} environment variable is not set");
    static readonly string LEADERBOARD_TABLE_NAME = Environment.GetEnvironmentVariable(nameof(LEADERBOARD_TABLE_NAME))
        ?? throw new InvalidOperationException($"{nameof(LEADERBOARD_TABLE_NAME)} environment variable is not set");
    const double FRAME_MS = 1000.0 / 60.0;
    const int FRAMES_PER_STATE_UPDATE = 3;
    const int MAX_EXCEPTIONS_LOGGED = 10;

    public static async Task<System.Text.Json.Nodes.JsonObject> FunctionHandler(System.Text.Json.Nodes.JsonObject request, ILambdaContext context)
    {
        // Each game has a unique ID
        var gameId = request["gameId"]?.GetValue<uint>() ?? throw new ArgumentException("gameId (uint) is required in request");
        var matchId = request["matchId"]?.GetValue<string>() ?? throw new ArgumentException("matchId is required in request");
        var queueUrl = request["sqsQueueUrl"]?.GetValue<string>() ?? throw new ArgumentException("sqsQueueUrl is required in request");
        var players = request["players"]?.AsArray().Select(n => n?.AsObject()
                ?? throw new ArgumentException("player is required"))
            .Select(p => (
                Token: Convert.FromBase64String(p["token"]?.GetValue<string>() ?? throw new ArgumentException("player token is required")),
                ClientId: p["clientId"]?.GetValue<string>() ?? throw new ArgumentException("player clientId is required"),
                Name: p["name"]?.GetValue<string>() ?? throw new ArgumentException("player name is required")))
            .ToArray() ?? throw new ArgumentException("players array is required in request");
        var player_tokens = players.Select(p => p.Token).ToArray();

        context.Logger.LogLine($"Starting game {gameId} with {player_tokens.Length} players. Game will run for {GameState.GAME_DURATION_SECONDS} seconds.");

        // Game runs for 5 minutes (300 seconds) plus a little extra time for cleanup
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(GameState.GAME_DURATION_SECONDS + 10));

        // Set up SQS client to poll for messages
        using var sqs = new Amazon.SQS.AmazonSQSClient();
        using var sns = new AmazonSimpleNotificationServiceClient();

        var game_state = new GameState(gameId, [], [], [], [], 0);

        // Initialize a headless World
        var world = new World(new Vector2(0, 0)); // Top-down, no gravity
        InitializeWorld(world, game_state, player_tokens);
        InitializeCollisionHandlers(world, game_state);

        context.Logger.LogInformation("World is initialized. Starting input loop and game loop.");

        // Run the SQS input polling in it's own loop and add events to a queue for the game loop to consume.
        var input_queue = new BlockingCollection<List<InputRecord>>(1);
        var state_updates = Channel.CreateBounded<StatePublication>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
        var clientRoutes = new Dictionary<byte, ClientRoute>();

        // Run concurrent loops for input polling and game loop
        var input_loop = InputLoopAsync(input_queue, sqs, queueUrl, context.Logger, cts.Token);
        var publisher = PublishStateUpdatesAsync(state_updates.Reader, sns, context.Logger);
        var game_loop = RunGameLoop(input_queue, state_updates.Writer, game_state, world, clientRoutes, context.Logger, cts.Token);

        // if either loop ends, we're done
        await Task.WhenAny(game_loop, input_loop, publisher);
        context.Logger.LogInformation("Game or input loop has ended. Cancelling and cleaning up.");

        // End the remaining loops
        cts.Cancel();
        await Task.WhenAll(game_loop, input_loop);

        if (game_state.status < GameStatus.Ended)
        {
            game_state.status = GameStatus.Ended;
        }
        // Give the terminal state a timestamp newer than the last periodic update.
        game_state.currentMillis++;
        state_updates.Writer.TryWrite(new(
            game_state.UpdateBuffer(),
            clientRoutes.Values.ToArray()));
        state_updates.Writer.TryComplete();
        await publisher;

        using var dynamo = new AmazonDynamoDBClient();
        await UpdateLeaderboardAsync(dynamo, matchId, players.Select((player, index) =>
            (player.ClientId, player.Name, Score: game_state.players[(byte)index].score)).ToArray());

        var status = $"Game over at {DateTime.UtcNow} with {context.RemainingTime} remaining for execution. Players: " +
            string.Join(", ", game_state.players.Values.Select(p => $"Player {p.id}: Score {p.score}, Lived Until {p.livedUntilMillis}ms"));
        context.Logger.LogInformation(status);

        return new System.Text.Json.Nodes.JsonObject
        {
            ["status"] = status
        };
    }

    private static async Task UpdateLeaderboardAsync(IAmazonDynamoDB dynamo, string matchId, (string ClientId, string Name, int Score)[] players)
    {
        var marker = $"__match__:{matchId}";
        var writes = new List<TransactWriteItem>
        {
            new() { Put = new Put
            {
                TableName = LEADERBOARD_TABLE_NAME,
                Item = new()
                {
                    ["ClientId"] = new AttributeValue { S = marker },
                    ["ExpiresAt"] = new AttributeValue
                    {
                        N = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    }
                },
                ConditionExpression = "attribute_not_exists(ClientId)"
            } }
        };
        foreach (var player in players)
        {
            writes.Add(new() { Update = new Update
            {
                TableName = LEADERBOARD_TABLE_NAME,
                Key = new() { ["ClientId"] = new AttributeValue { S = player.ClientId } },
                UpdateExpression = "SET DisplayName = :name ADD TotalScore :score",
                ExpressionAttributeValues = new()
                {
                    [":name"] = new AttributeValue { S = player.Name },
                    [":score"] = new AttributeValue { N = player.Score.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                }
            } });
        }

        try
        {
            await dynamo.TransactWriteItemsAsync(new() { TransactItems = writes });
        }
        catch (TransactionCanceledException)
        {
            var existing = await dynamo.GetItemAsync(new()
            {
                TableName = LEADERBOARD_TABLE_NAME,
                Key = new() { ["ClientId"] = new AttributeValue { S = marker } },
                ConsistentRead = true
            });
            if (!existing.IsItemSet)
                throw;
        }
    }

    internal static async Task RunGameLoop(
        BlockingCollection<List<InputRecord>> input_queue,
        ChannelWriter<StatePublication> state_updates,
        GameState game_state,
        World world,
        Dictionary<byte, ClientRoute> clientRoutes,
        ILambdaLogger logger,
        CancellationToken token)
    {
        logger.LogInformation("Starting game loop.");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        long frame_number = 0;
        int exceptions = 0;
        while (!token.IsCancellationRequested)
        {
            if (frame_number % 60 == 0)
            {
                logger.LogInformation($"Game loop at {game_state.currentMillis}ms, frame {frame_number}.");
            }
            try {
                game_state.currentMillis = (uint)timer.Elapsed.TotalMilliseconds;
                if (game_state.status == GameStatus.WaitingForPlayers)
                {
                    if (input_queue.TryTake(out var waitingInputs, 1, token))
                    {
                        // Inputs sent during the countdown are intentionally discarded.
                        game_state.ApplyPlayerInputs(waitingInputs, world, clientRoutes, applyActions: false);
                    }

                    if (game_state.currentMillis >= GameState.COUNTDOWN_MILLIS)
                    {
                        game_state.status = GameStatus.InProgress;
                    }

                    QueueStateUpdate(state_updates, game_state, clientRoutes, frame_number);
                    frame_number++;
                    var countdownTarget = TimeSpan.FromMilliseconds(frame_number * FRAME_MS);
                    var countdownDelay = countdownTarget - timer.Elapsed;
                    if (countdownDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(countdownDelay, token);
                    }
                    continue;
                }

                if (input_queue.TryTake(out var input_batch, 1, token)){
                    logger.LogInformation($"Applying {input_batch.Count} input events to game state.");
                    game_state.ApplyPlayerInputs(input_batch, world, clientRoutes, applyActions: true);
                }

                // Limit speed to 20f and shots per player to 4, remove oldest if necessary
                game_state.LimitPlayerSpeed(GameState.MAX_PLAYER_SPEED);
                foreach (var shot in game_state.LimitShots(GameState.MAX_SHOTS_PER_PLAYER, GameState.MAX_SHOT_AGE_MILLIS))
                {
                    world.RemoveBody(shot.body);
                }

                // Step the physics world. Remove any bodies that collided and were marked for removal.
                game_state.deferred.Clear();
                world.Step(1f / 60f);
                game_state.ApplyDeferred();
                world.WrapCoordinates(new Vector2(0, 0), new Vector2(GameState.WORLD_WIDTH, GameState.WORLD_HEIGHT)); // wrap around edges
                // Check for end of game conditions
                var players_alive = game_state.players.Count(b => b.Value.livedUntilMillis > game_state.currentMillis);
                var human_players = game_state.players.Count(b => b.Value.token.Length > 0);
                if (players_alive == 0 || (human_players > 1 && players_alive < 2))
                {
                    game_state.status = GameStatus.Ended;
                    if (players_alive == 1)
                    {
                        game_state.status = GameStatus.EndedWithWinner;
                    }
                    logger.LogInformation("Game over - setting status to {0}.", game_state.status);
                }

                QueueStateUpdate(state_updates, game_state, clientRoutes, frame_number);

                // break the loop if game has ended
                if (game_state.status >= GameStatus.Ended)
                {
                    logger.LogInformation("Game over - one or fewer players remain.");
                    break;
                }

                // Maintain a steady 60fps
                frame_number++;
                var target_time = TimeSpan.FromMilliseconds(frame_number * FRAME_MS);
                var delay = target_time - timer.Elapsed;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, token);
                }
            }
            catch (OperationCanceledException)
            {
                logger.LogInformation("Game loop canceled.");
                break;
            }
            catch (Exception ex)
            {
                logger.LogInformation("Exception in game loop: {0}", ex.ToString());
                if (exceptions++ >= MAX_EXCEPTIONS_LOGGED)
                {
                    logger.LogInformation("Maximum exception count reached in game loop, ending.");
                    break;
                }
            }
        }
        logger.LogInformation("Game loop has ended.");
   }

    private static void QueueStateUpdate(
        ChannelWriter<StatePublication> state_updates,
        GameState game_state,
        Dictionary<byte, ClientRoute> clientRoutes,
        long frame_number)
    {
        if (frame_number % FRAMES_PER_STATE_UPDATE == 0)
        {
            state_updates.TryWrite(new(game_state.UpdateBuffer(), clientRoutes.Values.ToArray()));
        }
    }

    private static async Task PublishStateUpdatesAsync(
        ChannelReader<StatePublication> state_updates,
        AmazonSimpleNotificationServiceClient sns,
        ILambdaLogger logger)
    {
        await foreach (var update in state_updates.ReadAllAsync())
        {
            if (update.routes.Length == 0)
            {
                continue;
            }

            var data = Convert.ToBase64String(update.payload);
            var envelope = new OutboundEnvelope(
                update.routes
                    .Select(route => new OutboundMessage(new(route.address, route.port), "base64", data))
                    .ToList());
            try
            {
                await sns.PublishAsync(new PublishRequest
                {
                    TopicArn = STATE_TOPIC_ARN,
                    Message = JsonSerializer.Serialize(envelope, PacketSourceJsonContext.Default.OutboundEnvelope),
                    MessageAttributes = new()
                    {
                        ["EgressRegion"] = new MessageAttributeValue
                        {
                            DataType = "String",
                            StringValue = AWS_REGION
                        }
                    }
                });
            }
            catch (Amazon.Runtime.AmazonServiceException ex)
            {
                logger.LogError($"Failed to publish game state: {ex.Message}");
            }
        }
    }

    private static async Task InputLoopAsync(BlockingCollection<List<InputRecord>> input_queue, Amazon.SQS.AmazonSQSClient sqs, string queueUrl, ILambdaLogger logger, CancellationToken token)
    {
        logger.LogInformation("Starting input loop.");
        var lastInput = DateTime.UtcNow;
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Poll for client input state messages from the queue, and delete them immediately (in the background)
                var response = await sqs.ReceiveMessageAsync(new Amazon.SQS.Model.ReceiveMessageRequest
                {
                    QueueUrl = queueUrl,
                    MaxNumberOfMessages = 10,
                    WaitTimeSeconds = 1
                }, token);
                if (response.Messages?.Count > 0)
                {
                    logger.LogInformation($"Received {response.Messages.Count} input messages from SQS. Deleting...");
                    lastInput = DateTime.UtcNow;
                    _ = sqs.DeleteMessageBatchAsync(new()
                    {
                        QueueUrl = queueUrl,
                        Entries = [.. response.Messages.Select(m => new Amazon.SQS.Model.DeleteMessageBatchRequestEntry
                        {
                            Id = m.MessageId,
                            ReceiptHandle = m.ReceiptHandle
                        })]
                    }, token);
                    var events = new List<InputRecord>();
                    foreach (var message in response.Messages)
                    {
                        var body = System.Text.Json.JsonDocument.Parse(message.Body).RootElement;
                        if (body.TryGetProperty("Data", out var data_node) && data_node.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            var data = Convert.FromBase64String(data_node.GetString()!);

                            if (data.Length != 28)
                                continue; // invalid input record

                            var gameId = BinaryPrimitives.ReadUInt32LittleEndian(data);
                            var playerId = data[4];

                            var leftPressed = (data[5] & 0x01) != 0;
                            var rightPressed = (data[5] & 0x02) != 0;
                            var thrustPressed = (data[5] & 0x04) != 0;
                            var shootPressed = (data[5] & 0x08) != 0;

                            // bytes 6-7 are reserved

                            var millis = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8));
                            var signature = data[12..28]; // 16 byte signature

                            ClientRoute? route = null;
                            if (body.TryGetProperty("Remote", out var remote) &&
                                remote.TryGetProperty("IpAddress", out var address) &&
                                address.ValueKind == JsonValueKind.String &&
                                remote.TryGetProperty("Port", out var port) &&
                                port.TryGetInt32(out var portNumber) &&
                                portNumber is > 0 and <= 65535)
                            {
                                route = new(address.GetString()!, portNumber);
                            }

                            events.Add(new(
                                gameId: gameId,
                                playerId: playerId,
                                millis: millis,
                                leftPressed: leftPressed,
                                rightPressed: rightPressed,
                                thrustPressed: thrustPressed,
                                shootPressed: shootPressed,
                                signature: signature,
                                payload: data[0..12],
                                route: route
                            ));
                        }
                    }
                    logger.LogInformation($"Enqueuing {events.Count} input events for game loop.");
                    input_queue.Add(events, token);
                } else if ((DateTime.UtcNow - lastInput).TotalSeconds > 30)
                {
                    logger.LogInformation("No input messages received for 30 seconds, ending input loop.");
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                logger.LogInformation("Input loop canceled.");
                break;
            } catch (Exception ex)
            {
                logger.LogInformation("Exception in input loop: {0}", ex.ToString());
            }
        }
        logger.LogInformation("Input loop has ended.");
    }

    internal sealed record StatePublication(byte[] payload, ClientRoute[] routes);

    internal static void InitializeWorld(World world, GameState game_state, byte[][] player_tokens)
    {
        const float shipRingRadius = 16f;
        var arenaCenter = new Vector2(GameState.WORLD_WIDTH / 2f, GameState.WORLD_HEIGHT / 2f);

        for (byte i = 0; i < player_tokens.Length; i++)
        {
            var angle = -MathF.PI / 2f + MathF.Tau * i / Math.Max(1, player_tokens.Length);
            var pos = arenaCenter + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * shipRingRadius;
            var body = CreatePlayerBody(world, pos, angle);
            body.FixtureList[0].CollisionGroup = (short)-(i + 1);
            Player player = new(i, body, player_tokens[i]) { livedUntilMillis = uint.MaxValue };
            body.Tag = player;
            game_state.players[i] = player;
        }
        for (byte i = (byte)player_tokens.Length; i < GameState.PLAYERS; i++)
        {
            var angle = -MathF.PI / 2f + MathF.Tau * i / GameState.PLAYERS;
            var pos = arenaCenter + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * shipRingRadius;
            var body = CreatePlayerBody(world, pos, angle);
            body.Enabled = false;
            Player player = new(i, body, []) { livedUntilMillis = 0, health = 0 }; // npc players never lived (for now)
            body.Tag = player;
            game_state.players[i] = player;
        }

        var rockPositions = new List<Vector2>(GameState.SPACE_ROCKS);
        for (byte i = 0; i < GameState.SPACE_ROCKS; i++)
        {
            const float minimumSeparation = 7.5f;
            const float outerRadius = 40f;
            var pos = arenaCenter;
            var placed = false;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var slotAngle = MathF.Tau * i / GameState.SPACE_ROCKS;
                var jitter = (float)(Random.Shared.NextDouble() - 0.5) *
                    MathF.Tau / GameState.SPACE_ROCKS * 0.45f;
                var angle = slotAngle + jitter;
                var radius = outerRadius + (float)(Random.Shared.NextDouble() * 6 - 3);
                pos = arenaCenter + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
                if (rockPositions.All(other => WrappedDistanceSquared(pos, other) >=
                    minimumSeparation * minimumSeparation))
                {
                    placed = true;
                    break;
                }
            }
            if (!placed)
            {
                var angle = MathF.Tau * i / GameState.SPACE_ROCKS;
                pos = arenaCenter + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * outerRadius;
                if (rockPositions.Any(other => WrappedDistanceSquared(pos, other) <
                    minimumSeparation * minimumSeparation))
                {
                    throw new InvalidOperationException("Unable to place initial space rock without overlap.");
                }
            }
            rockPositions.Add(pos);
            var body = CreateSpaceRockBody(world, i, 4f * GameState.SPACE_ROCK_SCALE, pos, 0);
            body.AngularVelocity = (float)(Random.Shared.NextDouble() * 2 - 1); // Random spin
            var heading = (float)(Random.Shared.NextDouble() * Math.Tau);
            var speed = (float)(2 + Random.Shared.NextDouble() * 3);
            body.LinearVelocity = new Vector2(MathF.Cos(heading), MathF.Sin(heading)) * speed;
            SpaceRock spaceRock = new(i, body, 4f * GameState.SPACE_ROCK_SCALE);
            body.Tag = spaceRock;
            game_state.spaceRocks[i] = spaceRock;
        }
    }

    internal static Body CreatePlayerBody(World world, Vector2 position, float rotation = 0)
    {
        var body = world.CreateRectangle(3f, 2f, GameState.PLAYER_DENSITY, position, rotation, BodyType.Dynamic);
        body.Remove(body.FixtureList[0]);
        var fixture = body.CreateFixture(new nkast.Aether.Physics2D.Collision.Shapes.PolygonShape(
            [
                new Vector2(1.8f, 0f),
                new Vector2(-1.2f, -1f),
                new Vector2(-1.2f, 1f)
            ],
            GameState.PLAYER_DENSITY));
        fixture.Restitution = GameState.COLLISION_RESTITUTION;
        fixture.Friction = 0.35f;
        return body;
    }

    internal static void InitializeCollisionHandlers(World world, GameState game_state)
    {
        world.ContactManager.BeginContact += (contact) =>
        {
            var bodyA = contact.FixtureA.Body;
            var bodyB = contact.FixtureB.Body;

            // Simple collision handling logic (e.g., destroy shots on impact)
            switch (bodyA.Tag, bodyB.Tag)
            {
                case (Player a, Player b):
                    {
                        game_state.deferred.Add(() =>
                        {
                            if (game_state.Remove(a))
                            {
                                world.RemoveBody(a.body);
                                b.score += 1;
                            }

                            if (game_state.Remove(b))
                            {
                                world.RemoveBody(b.body);
                                a.score += 1;
                            }
                        });
                        return true;
                    }
                case (SpaceRock a, SpaceRock b):
                    {
                        var impact = CalculateCollisionImpact(bodyA, bodyB);
                        game_state.deferred.Add(() => DamageSpaceRocks(
                            world, game_state, a, b, impact));
                        return true;
                    }
                case (Shot a, Shot b):
                    {
                        game_state.deferred.Add(() =>
                        {
                            if (game_state.Remove(a))
                            {
                                world.RemoveBody(a.body);
                            }

                            if (game_state.Remove(b))
                            {
                                world.RemoveBody(b.body);
                            }
                        });
                        return true;
                    }
                case (Player a, Shot b):
                    {
                        game_state.deferred.Add(() =>
                        {
                            var scored = game_state.Remove(b);
                            if (scored)
                            {
                                world.RemoveBody(b.body);
                            }
                            if (scored && game_state.Remove(a))
                            {
                                world.RemoveBody(a.body);
                                b.player.score += 1;
                            }
                        });
                        return true;
                    }
                case (Shot a, Player b):
                    {
                        game_state.deferred.Add(() =>
                        {
                            var scored = game_state.Remove(a);
                            if (scored)
                            {
                                world.RemoveBody(a.body);
                            }
                            if (scored && game_state.Remove(b))
                            {
                                world.RemoveBody(b.body);
                                a.player.score += 1;
                            }
                        });
                        return true;
                    }
                case (SpaceRock a, Shot b):
                    {
                        game_state.deferred.Add(() =>
                        {
                            var shotRemoved = game_state.Remove(b);
                            if (shotRemoved)
                            {
                                world.RemoveBody(b.body);
                            }
                            if (shotRemoved && game_state.Remove(a))
                            {
                                SplitSpaceRock(world, game_state, a);
                                b.player.score += 1;
                            }
                        });
                        return true;
                    }
                case (Shot a, SpaceRock b):
                    {
                        game_state.deferred.Add(() =>
                        {
                            var shotRemoved = game_state.Remove(a);
                            if (shotRemoved)
                            {
                                world.RemoveBody(a.body);
                            }
                            if (shotRemoved && game_state.Remove(b))
                            {
                                SplitSpaceRock(world, game_state, b);
                                a.player.score += 1;
                            }
                        });
                        return true;
                    }
                case (SpaceRock a, Player b):
                    {
                        var impact = CalculateCollisionImpact(bodyA, bodyB);
                        game_state.deferred.Add(() => DamageShipRockCollision(
                            world, game_state, b, a, impact));
                        return true;
                    }
                case (Player a, SpaceRock b):
                    {
                        var impact = CalculateCollisionImpact(bodyA, bodyB);
                        game_state.deferred.Add(() => DamageShipRockCollision(
                            world, game_state, a, b, impact));
                        return true;
                    }
                default: return false; // default is no collision effect, but does that matter?
            }
            ;
        };
    }

    private static CollisionImpact CalculateCollisionImpact(Body a, Body b)
    {
        var delta = b.Position - a.Position;
        var normal = delta.LengthSquared() > 0
            ? Vector2.Normalize(delta)
            : Vector2.UnitX;
        var relativeVelocity = b.LinearVelocity - a.LinearVelocity;
        var normalSpeed = MathF.Abs(Vector2.Dot(relativeVelocity, normal));
        var tangentSpeed = MathF.Abs(relativeVelocity.X * normal.Y - relativeVelocity.Y * normal.X);
        var inverseMass = (a.Mass > 0 ? 1f / a.Mass : 0) +
            (b.Mass > 0 ? 1f / b.Mass : 0);
        var reducedMass = inverseMass > 0 ? 1f / inverseMass : 0;
        var angularSpeed = MathF.Abs(a.AngularVelocity - b.AngularVelocity);
        var energy = 0.5f * reducedMass *
            (normalSpeed * normalSpeed + tangentSpeed * tangentSpeed * 0.2f +
             angularSpeed * angularSpeed * 0.6f);
        return new(energy, normal);
    }

    private static void DamageSpaceRocks(
        World world,
        GameState gameState,
        SpaceRock first,
        SpaceRock second,
        CollisionImpact impact)
    {
        var damage = impact.Energy * 0.6f;
        DamageSpaceRock(world, gameState, first, damage, -impact.Normal);
        DamageSpaceRock(world, gameState, second, damage, impact.Normal);
    }

    private static void DamageSpaceRock(
        World world,
        GameState gameState,
        SpaceRock spaceRock,
        float damage,
        Vector2 breakDirection)
    {
        if (damage <= 0 || !gameState.spaceRocks.TryGetValue(spaceRock.id, out var current) ||
            !ReferenceEquals(current, spaceRock))
        {
            return;
        }

        spaceRock.health -= damage;
        if (damage >= GameState.ROCK_SHATTER_DAMAGE || spaceRock.health <= 0)
        {
            if (gameState.Remove(spaceRock))
            {
                SplitSpaceRock(world, gameState, spaceRock);
            }
        }
        else if (damage >= GameState.ROCK_CHIP_DAMAGE)
        {
            ChipSpaceRock(world, gameState, spaceRock, breakDirection);
        }
    }

    private static void DamageShipRockCollision(
        World world,
        GameState gameState,
        Player player,
        SpaceRock spaceRock,
        CollisionImpact impact)
    {
        var damage = impact.Energy * 0.35f;
        if (damage > 0)
        {
            player.health = MathF.Max(0, player.health - damage);
        }

        if (player.health <= 0 && gameState.Remove(player))
        {
            world.RemoveBody(player.body);
        }

        var rockDirection = spaceRock.body.Position - player.body.Position;
        if (rockDirection.LengthSquared() > 0)
        {
            rockDirection = Vector2.Normalize(rockDirection);
        }
        DamageSpaceRock(world, gameState, spaceRock, damage, rockDirection);
    }

    private static void ChipSpaceRock(
        World world,
        GameState gameState,
        SpaceRock spaceRock,
        Vector2 breakDirection)
    {
        if (spaceRock.size <= GameState.MIN_SPACE_ROCK_SIZE * 1.01f ||
            gameState.spaceRocks.Count >= GameState.MAX_SPACE_ROCKS)
        {
            return;
        }

        if (breakDirection.LengthSquared() == 0)
        {
            breakDirection = Vector2.UnitX;
        }
        else
        {
            breakDirection = Vector2.Normalize(breakDirection);
        }

        var childSize = GameState.MIN_SPACE_ROCK_SIZE;
        var remainingSize = MathF.Sqrt(MathF.Max(
            childSize * childSize,
            spaceRock.size * spaceRock.size - childSize * childSize));
        spaceRock.size = remainingSize;
        ReplaceSpaceRockShape(spaceRock.body, spaceRock.id, remainingSize);

        var id = Enumerable.Range(0, GameState.MAX_SPACE_ROCKS)
            .Select(i => (byte)i)
            .First(candidate => !gameState.spaceRocks.ContainsKey(candidate));
        var tangent = new Vector2(-breakDirection.Y, breakDirection.X);
        var offset = breakDirection * ((spaceRock.size + childSize) * 0.5f + 0.3f);
        var body = CreateSpaceRockBody(
            world, id, childSize, spaceRock.body.Position + offset, spaceRock.body.Rotation);
        body.LinearVelocity = spaceRock.body.LinearVelocity +
            breakDirection * 2f + tangent * spaceRock.body.AngularVelocity;
        body.AngularVelocity = spaceRock.body.AngularVelocity +
            (float)(Random.Shared.NextDouble() * 2 - 1);
        var child = new SpaceRock(id, body, childSize) { health = 40f };
        body.Tag = child;
        gameState.spaceRocks[id] = child;
    }

    private static void SplitSpaceRock(World world, GameState gameState, SpaceRock spaceRock)
    {
        world.RemoveBody(spaceRock.body);
        var childSize = spaceRock.size * 0.5f;
        if (childSize < GameState.MIN_SPACE_ROCK_SIZE || gameState.spaceRocks.Count + 2 > GameState.MAX_SPACE_ROCKS)
        {
            return;
        }

        var perpendicular = new Vector2(-spaceRock.body.LinearVelocity.Y, spaceRock.body.LinearVelocity.X);
        if (perpendicular.LengthSquared() > 0)
        {
            perpendicular = Vector2.Normalize(perpendicular);
        }
        else
        {
            perpendicular = Vector2.UnitY;
        }

        for (var direction = -1; direction <= 1; direction += 2)
        {
            var id = Enumerable.Range(0, GameState.MAX_SPACE_ROCKS)
                .Select(i => (byte)i)
                .First(candidate => !gameState.spaceRocks.ContainsKey(candidate));
            var angle = (float)(Random.Shared.NextDouble() * Math.Tau);
            var velocityDelta = new Vector2(MathF.Cos(angle), MathF.Sin(angle))
                * (float)(1 + Random.Shared.NextDouble() * 2);
            var offset = perpendicular * direction * childSize * 0.75f;
            var body = CreateSpaceRockBody(
                world,
                id,
                childSize,
                spaceRock.body.Position + offset,
                spaceRock.body.Rotation);
            body.LinearVelocity = spaceRock.body.LinearVelocity + velocityDelta * direction;
            body.AngularVelocity = spaceRock.body.AngularVelocity
                + (float)(Random.Shared.NextDouble() * 2 - 1);
            var child = new SpaceRock(id, body, childSize) { health = 100f * childSize / spaceRock.size };
            body.Tag = child;
            gameState.spaceRocks[id] = child;
        }
    }

    internal static Body CreateSpaceRockBody(
        World world,
        byte id,
        float size,
        Vector2 position,
        float rotation)
    {
        var body = world.CreateRectangle(size, size, GameState.ROCK_DENSITY, position, rotation, BodyType.Dynamic);
        body.Remove(body.FixtureList[0]);
        ReplaceSpaceRockShape(body, id, size);
        return body;
    }

    private static void ReplaceSpaceRockShape(Body body, byte id, float size)
    {
        foreach (var oldFixture in body.FixtureList.ToArray())
        {
            body.Remove(oldFixture);
        }
        var fixture = body.CreateFixture(new nkast.Aether.Physics2D.Collision.Shapes.PolygonShape(
            SpaceRockVertices(id, size),
            GameState.ROCK_DENSITY));
        fixture.Restitution = GameState.COLLISION_RESTITUTION;
        fixture.Friction = 0.35f;
    }

    private static float WrappedDistanceSquared(Vector2 a, Vector2 b)
    {
        var x = MathF.Abs(a.X - b.X);
        var y = MathF.Abs(a.Y - b.Y);
        x = MathF.Min(x, GameState.WORLD_WIDTH - x);
        y = MathF.Min(y, GameState.WORLD_HEIGHT - y);
        return x * x + y * y;
    }

    private readonly record struct CollisionImpact(float Energy, Vector2 Normal);

    private static nkast.Aether.Physics2D.Common.Vertices SpaceRockVertices(byte id, float size)
    {
        var random = new Random(id * 7919 + 17);
        var vertices = new nkast.Aether.Physics2D.Common.Vertices();
        var vertexCount = 7 + random.Next(4);
        for (var i = 0; i < vertexCount; i++)
        {
            var angle = i * MathF.Tau / vertexCount +
                (float)(random.NextDouble() - 0.5) * MathF.Tau / vertexCount * 0.45f;
            var radius = size * (0.24f + (float)random.NextDouble() * 0.26f);
            vertices.Add(new Vector2(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius));
        }
        return nkast.Aether.Physics2D.Common.ConvexHull.GiftWrap.GetConvexHull(vertices);
    }
}
