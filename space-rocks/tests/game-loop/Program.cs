using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Amazon.Lambda.Core;
using game_loop;
using Microsoft.Xna.Framework;
using nkast.Aether.Physics2D.Dynamics;

Environment.SetEnvironmentVariable("STATE_TOPIC_ARN", "arn:aws:sns:us-west-2:123456789012:test");
Environment.SetEnvironmentVariable("AWS_REGION", "us-west-2");
Environment.SetEnvironmentVariable("LEADERBOARD_TABLE_NAME", "test");

var world = new World(Vector2.Zero);
var state = new GameState(1, [], [], [], [], 0) { status = GameStatus.InProgress };
for (byte id = 0; id < 2; id++)
{
    state.players[id] = new(id, world.CreateBody(), new byte[16]) { livedUntilMillis = uint.MaxValue };
}

using var inputs = new BlockingCollection<List<InputRecord>>(1);
var updates = Channel.CreateBounded<Function.StatePublication>(new BoundedChannelOptions(1)
{
    FullMode = BoundedChannelFullMode.DropOldest
});
var logger = new SimulationLogger(state);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

await Function.RunGameLoop(inputs, updates.Writer, state, world, [], logger, timeout.Token);

if (state.status != GameStatus.EndedWithWinner)
    throw new InvalidOperationException("The handler's state did not retain the simulation's winner status.");
if (state.currentMillis < 100)
    throw new InvalidOperationException("The handler's state did not retain the simulation's elapsed time.");
if (logger.lastPlayingState is not { } previous)
    throw new InvalidOperationException("The simulation did not produce a playing snapshot before ending.");

// Match the handler's terminal publication after the simulation has stopped.
state.currentMillis++;
var final = state.UpdateBuffer();
if (final[0] != (byte)GameStatus.EndedWithWinner ||
    BinaryPrimitives.ReadUInt32LittleEndian(final.AsSpan(4)) <=
        BinaryPrimitives.ReadUInt32LittleEndian(previous.AsSpan(4)))
{
    throw new InvalidOperationException("The terminal snapshot lost its winner status or was not newer than the playing snapshot.");
}

VerifyInitialPlacement();
VerifyShipRockCollision();
VerifyRockBounce();
VerifyRockDamage();
VerifyHealthSerialization();

Console.WriteLine("All game-loop final-state checks passed.");

static void VerifyInitialPlacement()
{
    var world = new World(Vector2.Zero);
    var state = new GameState(2, [], [], [], [], 0);
    var center = new Vector2(GameState.WORLD_WIDTH / 2f, GameState.WORLD_HEIGHT / 2f);
    Function.InitializeWorld(world, state, [new byte[16], new byte[16], new byte[16], new byte[16]]);

    for (byte id = 0; id < 4; id++)
    {
        var player = state.players[id];
        var radial = player.body.Position - center;
        if (MathF.Abs(radial.Length() - 16f) > 0.01f)
            throw new InvalidOperationException("Ships were not placed on the center ring.");
        var expectedRotation = MathF.Atan2(radial.Y, radial.X);
        var rotationDelta = MathF.Atan2(
            MathF.Sin(player.body.Rotation - expectedRotation),
            MathF.Cos(player.body.Rotation - expectedRotation));
        if (MathF.Abs(rotationDelta) > 0.01f)
            throw new InvalidOperationException("Ships were not facing outward.");
    }

    var rocks = state.spaceRocks.Values.Select(rock => rock.body.Position).ToArray();
    foreach (var position in rocks)
    {
        var radius = (position - center).Length();
        if (radius is < 37f or > 43f)
            throw new InvalidOperationException("Initial rocks were not placed mainly around the outside.");
    }
    for (var i = 0; i < rocks.Length; i++)
    {
        for (var j = i + 1; j < rocks.Length; j++)
        {
            if (WrappedDistance(rocks[i], rocks[j]) < 7.5f)
                throw new InvalidOperationException("Initial rocks overlapped.");
        }
    }

    if (state.players[0].body.Mass >= state.spaceRocks[0].body.Mass)
        throw new InvalidOperationException("Ships were not less dense than rocks.");
}

static void VerifyShipRockCollision()
{
    var (world, state) = CreateCollisionState();
    var player = CreatePlayer(world, state, new Vector2(45, 50), 8f);
    var rock = CreateRock(world, state, 0, new Vector2(48, 50), 0);
    Function.InitializeCollisionHandlers(world, state);

    world.Step(1f / 60f);
    state.ApplyDeferred();

    if (player.health >= GameState.MAX_PLAYER_HEALTH || rock.health >= 100f)
        throw new InvalidOperationException("A ship-rock collision did not apply impact damage.");
    if (player.body.LinearVelocity.X >= 8f || rock.body.LinearVelocity.X <= 0)
        throw new InvalidOperationException("A ship-rock collision did not transfer momentum.");
}

static void VerifyRockBounce()
{
    var (world, state) = CreateCollisionState();
    var first = CreateRock(world, state, 0, new Vector2(45, 50), 1f);
    var second = CreateRock(world, state, 1, new Vector2(49.5f, 50), -1f);
    Function.InitializeCollisionHandlers(world, state);

    world.Step(1f / 60f);
    state.ApplyDeferred();

    if (first.body.LinearVelocity.X >= 0 || second.body.LinearVelocity.X <= 0)
        throw new InvalidOperationException("Rock collisions were not semi-elastic.");
}

static void VerifyRockDamage()
{
    var (glancingWorld, glancingState) = CreateCollisionState();
    var glancingFirst = CreateRock(
        glancingWorld, glancingState, 0, new Vector2(45, 50), 2f, 3f);
    var glancingSecond = CreateRock(
        glancingWorld, glancingState, 1, new Vector2(49.5f, 50), -2f, -3f);
    Function.InitializeCollisionHandlers(glancingWorld, glancingState);

    glancingWorld.Step(1f / 60f);
    glancingState.ApplyDeferred();
    if (glancingState.spaceRocks.Count <= 2 ||
        !glancingState.spaceRocks.ContainsKey(0) ||
        !glancingState.spaceRocks.ContainsKey(1))
    {
        throw new InvalidOperationException("A glancing impact did not calve a small rock.");
    }
    if (MathF.Abs(glancingFirst.body.AngularVelocity) < 0.01f &&
        MathF.Abs(glancingSecond.body.AngularVelocity) < 0.01f)
    {
        throw new InvalidOperationException("A glancing impact did not transfer angular momentum.");
    }

    var (directWorld, directState) = CreateCollisionState();
    var directFirst = CreateRock(directWorld, directState, 0, new Vector2(45, 50), 12f);
    var directSecond = CreateRock(directWorld, directState, 1, new Vector2(49.5f, 50), -12f);
    Function.InitializeCollisionHandlers(directWorld, directState);

    directWorld.Step(1f / 60f);
    directState.ApplyDeferred();
    if (ReferenceEquals(directState.spaceRocks.GetValueOrDefault((byte)0), directFirst) ||
        ReferenceEquals(directState.spaceRocks.GetValueOrDefault((byte)1), directSecond))
    {
        throw new InvalidOperationException(
            $"A direct high-energy impact did not shatter the rocks. " +
            $"Count={directState.spaceRocks.Count}, firstHealth={directFirst.health}, " +
            $"secondHealth={directSecond.health}.");
    }
}

static void VerifyHealthSerialization()
{
    var world = new World(Vector2.Zero);
    var state = new GameState(3, [], [], [], [], 0);
    var player = CreatePlayer(world, state, new Vector2(10, 10), 0);
    player.health = 63.2f;

    var snapshot = state.UpdateBuffer();
    if (snapshot.Length != GameState.HEADER_SIZE + GameState.PLAYER_RECORD_SIZE ||
        snapshot[GameState.HEADER_SIZE + 30] != 64)
    {
        throw new InvalidOperationException("Player health was not serialized at the expected protocol offset.");
    }
}

static (World World, GameState State) CreateCollisionState()
{
    var world = new World(Vector2.Zero);
    var state = new GameState(4, [], [], [], [], 0) { status = GameStatus.InProgress };
    return (world, state);
}

static Player CreatePlayer(World world, GameState state, Vector2 position, float velocityX)
{
    var body = Function.CreatePlayerBody(world, position);
    var player = new Player(0, body, new byte[16]) { livedUntilMillis = uint.MaxValue };
    body.LinearVelocity = new Vector2(velocityX, 0);
    body.Tag = player;
    state.players[player.id] = player;
    return player;
}

static SpaceRock CreateRock(
    World world,
    GameState state,
    byte id,
    Vector2 position,
    float velocityX,
    float velocityY = 0)
{
    var size = 4f * GameState.SPACE_ROCK_SCALE;
    var body = Function.CreateSpaceRockBody(world, id, size, position, 0);
    var rock = new SpaceRock(id, body, size);
    body.LinearVelocity = new Vector2(velocityX, velocityY);
    body.Tag = rock;
    state.spaceRocks[id] = rock;
    return rock;
}

static float WrappedDistance(Vector2 a, Vector2 b)
{
    var x = MathF.Abs(a.X - b.X);
    var y = MathF.Abs(a.Y - b.Y);
    x = MathF.Min(x, GameState.WORLD_WIDTH - x);
    y = MathF.Min(y, GameState.WORLD_HEIGHT - y);
    return MathF.Sqrt(x * x + y * y);
}

sealed class SimulationLogger(GameState state) : ILambdaLogger
{
    public byte[]? lastPlayingState;

    public void Log(string message)
    {
        if (message.StartsWith("Game loop at ", StringComparison.Ordinal) &&
            state.status == GameStatus.InProgress && state.currentMillis >= 100)
        {
            lastPlayingState = state.UpdateBuffer();
            state.Remove(state.players[1]);
        }
    }

    public void LogLine(string message) => Log(message);
    public void Log(string level, string message, params object[] args) => Log(message);
}
