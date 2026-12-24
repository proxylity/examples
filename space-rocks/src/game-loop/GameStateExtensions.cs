using System.Buffers.Binary;
using Microsoft.Xna.Framework;
using nkast.Aether.Physics2D.Dynamics;

namespace game_loop;

public static class GameStateExtensions
{
    public static bool Remove(this GameState gameState, Player player)
    {
        if (player.livedUntilMillis == uint.MaxValue)
        {
            player.livedUntilMillis = gameState.currentMillis;
            player.health = 0;
            return true;
        }
        else return false;
    }

    public static bool Remove(this GameState gameState, Shot shot)
    {
        return gameState.shots.Remove(shot);
    }

    public static bool Remove(this GameState gameState, SpaceRock spaceRock)
    {
        return gameState.spaceRocks.Remove(spaceRock.id);
    }

    public static void RemoveBody(this World world, Body body)
    {
        if (body != null && world.BodyList.Contains(body))
        {
            world.Remove(body);
        }
    }

    public static void ApplyPlayerInputs(
        this GameState game_state,
        List<InputRecord>? input_batch,
        World world,
        Dictionary<byte, ClientRoute> clientRoutes,
        bool applyActions)
    {
        foreach (var input in input_batch ?? [])
        {
            if (input.gameId != game_state.gameId)
                continue; // ignore inputs for other (previous) games

            if (!game_state.players.TryGetValue(input.playerId, out var player))
                continue; // invalid player

            if (!ValidateSignature(player.token, input))
                continue; // invalid signature

            if (unchecked((int)(input.millis - player.lastInputMillis)) > 0 || player.lastInputMillis == 0)
            {
                player.lastInputMillis = input.millis;
                if (input.route is { } route)
                {
                    clientRoutes[input.playerId] = route;
                }
            }

            if (!applyActions)
                continue;

            if (player.livedUntilMillis > game_state.currentMillis)
            {
                var playerBody = player.body;
                playerBody.AngularVelocity = 0;
                if (input.leftPressed)
                    playerBody.Rotation -= GameState.ROTATION_STEP;
                if (input.rightPressed)
                    playerBody.Rotation += GameState.ROTATION_STEP;
                if (input.thrustPressed)
                {
                    var force = new Vector2((float)Math.Cos(playerBody.Rotation), (float)Math.Sin(playerBody.Rotation)) * GameState.THRUST_FORCE;
                    playerBody.ApplyForce(force);
                }
                if (input.shootPressed &&
                    game_state.currentMillis - player.lastShotMillis >= GameState.SHOT_COOLDOWN_MILLIS)
                {
                    player.lastShotMillis = game_state.currentMillis;
                    var body = world.CreateRectangle(0.2f, 0.2f, 0.1f, playerBody.Position + new Vector2((float)Math.Cos(playerBody.Rotation), (float)Math.Sin(playerBody.Rotation)) * 2.2f, playerBody.Rotation, BodyType.Dynamic);
                    body.FixtureList[0].CollisionGroup = playerBody.FixtureList[0].CollisionGroup;
                    var shotVelocity = playerBody.LinearVelocity + new Vector2((float)Math.Cos(playerBody.Rotation), (float)Math.Sin(playerBody.Rotation)) * 50f;
                    body.LinearVelocity = shotVelocity;
                    body.IsBullet = true;
                    Shot shot = new(input.playerId, body, game_state.currentMillis) { player = player };
                    body.Tag = shot;
                    game_state.shots.Insert(0, shot); // newest shots at front
                }
            }
        }
    }

    private static bool ValidateSignature(byte[] token, InputRecord input)
    {
        if (token is null || token.Length != 16)
            return false;

        // validate HMAC signature against token and payload
        var hmac = new System.Security.Cryptography.HMACSHA256(token);
        var computed_signature = hmac.ComputeHash(input.payload);
        if (!computed_signature.AsSpan(0, 16).SequenceEqual(input.signature))
            return false;

        return true;
    }

    public static void LimitPlayerSpeed(this GameState gameState, float maxSpeed)
    {
        foreach (var player in gameState.players.Values)
        {
            if (player.livedUntilMillis > gameState.currentMillis)
            {
                var velocity = player.body.LinearVelocity;
                var speed = velocity.Length();
                if (speed > maxSpeed)
                {
                    var limitedVelocity = Vector2.Normalize(velocity) * maxSpeed;
                    player.body.LinearVelocity = limitedVelocity;
                }
            }
        }
    }

    public static IEnumerable<Shot> LimitShots(this GameState gameState, int maxShotsPerPlayer, int maxShotAgeMillis)
    {
        Span<int> shot_count_by_player = stackalloc int[GameState.PLAYERS];
        var shots_to_remove = new List<Shot>();
        foreach (var shot in gameState.shots)
        {
            shot_count_by_player[shot.player.id]++;
            if (shot_count_by_player[shot.player.id] > maxShotsPerPlayer || gameState.currentMillis - shot.firedAtMillis > maxShotAgeMillis)
            {
                shots_to_remove.Add(shot);
            }
        }
        foreach (var shot in shots_to_remove)
        {
            gameState.Remove(shot);
            yield return shot;
        }
    }

    public static void WrapCoordinates(this World world, Vector2 min, Vector2 max)
    {
        foreach (var body in world.BodyList)
        {
            var pos = body.Position;
            if (pos.X < min.X)
                pos.X = max.X;
            else if (pos.X > max.X)
                pos.X = min.X;

            if (pos.Y < min.Y)
                pos.Y = max.Y;
            else if (pos.Y > max.Y)
                pos.Y = min.Y;

            body.Position = pos;
        }
    }

    public static void ApplyDeferred(this GameState gameState)
    {
        foreach (var action in gameState.deferred)
        {
            action();
        }
        gameState.deferred.Clear();
    }

    public static byte[] UpdateBuffer(this GameState gameState)
    {
        var offset = 0;

        gameState.buffer[offset++] = (byte)gameState.status;
        gameState.buffer[offset++] = (byte)gameState.players.Count;
        gameState.buffer[offset++] = (byte)gameState.spaceRocks.Count;
        gameState.buffer[offset++] = (byte)gameState.shots.Count;

        BinaryPrimitives.WriteUInt32LittleEndian(gameState.buffer.AsSpan(offset), gameState.currentMillis);
        offset += 4;

        if (offset != GameState.HEADER_SIZE)
            throw new InvalidOperationException("Header size mismatch");

        foreach (var player in gameState.players.Values)
        {
            // x y rot vx vy score livedUntilMillis
            var pos = player.body.Position;
            var vel = player.body.LinearVelocity;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), pos.X);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), pos.Y);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), player.body.Rotation);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), vel.X);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), vel.Y);
            offset += 4;
            BinaryPrimitives.WriteUInt16LittleEndian(gameState.buffer.AsSpan(offset), (ushort)player.score);
            offset += 2;
            BinaryPrimitives.WriteUInt32LittleEndian(gameState.buffer.AsSpan(offset), player.livedUntilMillis);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(gameState.buffer.AsSpan(offset), player.lastInputMillis);
            offset += 4;
            gameState.buffer[offset++] = (byte)Math.Clamp((int)MathF.Ceiling(player.health), 0, 100);
        }
        foreach (var spaceRock in gameState.spaceRocks.Values)
        {
            // x y rot
            var pos = spaceRock.body.Position;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), pos.X);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), pos.Y);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), spaceRock.body.Rotation);
            offset += 4;
            gameState.buffer[offset++] = spaceRock.id;
            gameState.buffer[offset++] = spaceRock.size switch
            {
                >= 3f * GameState.SPACE_ROCK_SCALE => 2,
                >= 1.5f * GameState.SPACE_ROCK_SCALE => 1,
                _ => 0
            };
            gameState.buffer[offset++] = 0;
            gameState.buffer[offset++] = 0;
        }
        foreach (var shot in gameState.shots)
        {
            // x(4) y(4) vx(4) vy(4) player(1), reserved(1)
            var pos = shot.body.Position;
            var vel = shot.body.LinearVelocity;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), pos.X);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), pos.Y);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), vel.X);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(gameState.buffer.AsSpan(offset), vel.Y);
            offset += 4;
            gameState.buffer[offset++] = shot.player.id;
            gameState.buffer[offset++] = 0; // reserved
        }
        return gameState.buffer[..offset];
    }
}
