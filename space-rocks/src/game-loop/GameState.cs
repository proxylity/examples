namespace game_loop;

public readonly record struct ClientRoute(string address, int port);
public record struct InputRecord(uint gameId, byte playerId, uint millis, bool leftPressed, bool rightPressed, bool thrustPressed, bool shootPressed, byte[] signature, byte[] payload, ClientRoute? route);
public record class Player(byte id, nkast.Aether.Physics2D.Dynamics.Body body, byte[] token)
{
    public int score = 0;
    public float health = GameState.MAX_PLAYER_HEALTH;
    public uint livedUntilMillis;
    public uint lastInputMillis;
    public uint lastShotMillis;
};
public record class SpaceRock(byte id, nkast.Aether.Physics2D.Dynamics.Body body, float size)
{
    public float size = size;
    public float health = 100f;
}
public record struct Shot(byte id, nkast.Aether.Physics2D.Dynamics.Body body, uint firedAtMillis)
{
    public required Player player;
};

public enum GameStatus : byte
{
    WaitingForPlayers = 0,
    InProgress = 1,
    Ended = 8,
    EndedWithWinner = 9,
    EndedWithError = 10
}

public record class GameState(uint gameId, Dictionary<byte, Player> players, Dictionary<byte, SpaceRock> spaceRocks, List<Shot> shots, List<Action> deferred, uint currentMillis)
{
    public uint currentMillis { get; set; } = currentMillis;
    public GameStatus status = GameStatus.WaitingForPlayers;

    public const int GAME_DURATION_SECONDS = 300;
    public const int COUNTDOWN_MILLIS = 3000;
    public const float WORLD_HEIGHT = 100f;
    public const float WORLD_WIDTH = 100f;

    public const int PLAYERS = 10;
    public const int SPACE_ROCKS = 10;
    public const int MAX_SPACE_ROCKS = 26;
    public const float SPACE_ROCK_SCALE = 1.4142135f; // sqrt(2), doubling polygon area
    public const float MIN_SPACE_ROCK_SIZE = SPACE_ROCK_SCALE;
    public const int MAX_SHOTS_PER_PLAYER = 4;
    public const int MAX_SHOT_AGE_MILLIS = 3000;
    public const int SHOT_COOLDOWN_MILLIS = 175;
    public const int MAX_SHOTS = PLAYERS * MAX_SHOTS_PER_PLAYER;

    public const float MAX_PLAYER_SPEED = 20f;
    public const float MAX_PLAYER_HEALTH = 100f;
    public const float ROTATION_STEP = MathF.PI / 45f; // 4 degrees per input
    public const float THRUST_FORCE = 22f;
    public const float PLAYER_DENSITY = 0.35f;
    public const float ROCK_DENSITY = 1.2f;
    public const float COLLISION_RESTITUTION = 0.45f;
    public const float ROCK_CHIP_DAMAGE = 20f;
    public const float ROCK_SHATTER_DAMAGE = 140f;

    public const int PLAYER_RECORD_SIZE = 31; // x(4) y(4) rotation(4) vx(4) vy(4) score(2), livedUntilMillis(4), lastInputMillis(4), health(1)
    public const int SPACE_ROCK_RECORD_SIZE = 16; // x(4) y(4) rotation(4) id(1) sizeClass(1) reserved(2)
    public const int SHOT_RECORD_SIZE = 18; // x(4) y(4) vx(4) vy(4) player(1), reserved(1)
    public const int HEADER_SIZE = 8; // message type(1) player count(1) space rock count(1) shot count(1) currentMillis(4)

    public const int FRAME_BUFFER_SIZE = PLAYERS * PLAYER_RECORD_SIZE + MAX_SPACE_ROCKS * SPACE_ROCK_RECORD_SIZE + MAX_SHOTS * SHOT_RECORD_SIZE + HEADER_SIZE;

    public byte[] buffer = new byte[FRAME_BUFFER_SIZE]; // holds serialized game state
}
