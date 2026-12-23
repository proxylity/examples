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

Console.WriteLine("All game-loop final-state checks passed.");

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
