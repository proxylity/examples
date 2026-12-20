using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using nkast.Aether.Physics2D.Dynamics;

namespace game_client;

struct Particle
{
    public Vector2 Position;
    public Vector2 Velocity;
    public double LifeSeconds;
    public Color Color;
    public float Size;

    public Particle(Vector2 position, Vector2 velocity, double lifeSeconds, Color color, float size)
    {
        Position = position;
        Velocity = velocity;
        LifeSeconds = lifeSeconds;
        Color = color;
        Size = size;
    }
}

public class Game1 : Game
{
    private World _physicsWorld;

    private readonly System.Collections.Generic.List<nkast.Aether.Physics2D.Dynamics.Body> _playerBodies = [];
    private readonly System.Collections.Generic.List<nkast.Aether.Physics2D.Dynamics.Body> _spaceRockBodies = [];
    readonly float[] _spaceRockSizes = new float[26];
    private readonly System.Collections.Generic.List<nkast.Aether.Physics2D.Dynamics.Body> _shotBodies = [];
    const float WORLD_WIDTH = 100f;
    const float WORLD_HEIGHT = 100f;
    const float MIN_SHOT_SCREEN_RADIUS = 2.5f;
    const float SPACE_ROCK_SCALE = 1.4142135f;

    private GraphicsDeviceManager _graphics;
    private SpriteBatch _spriteBatch;

    private Texture2D _pixelTexture;
    private SpriteFont _hudFont;
    readonly List<Particle> _particles = [];
    readonly List<Vector2> _previousShotPositions = [];
    int _previousShotCount;

    readonly System.Collections.Generic.Queue<byte[]> _receivedStates = [];
    byte[] _localState = [];

    IPEndPoint _serverEndpoint;
    readonly UdpClient _udpClient;

    enum ClientMode { Lobby, Playing, GameOver }

    readonly IPEndPoint _lobbyEndpoint;
    readonly IPEndPoint _gameEndpoint;
    readonly byte[] _clientId;
    ClientMode _mode = ClientMode.Lobby;
    uint _gameId;
    byte _playerId;
    byte[] _playerToken = [];
    double _nextLobbySendMillis;
    double _gameOverAtMillis;
    byte _lobbyRequestType;
    int _waitingPlayers;
    int _waitSeconds;
    string _resultText = "Game over";
    double _roundTripMs;
    double _inputToStateMs;
    bool _hasInputLatency;
    byte _serverStatus;
    uint _serverMillis;
    ushort _playerScore;
    int _alivePlayers;
    int _spaceRockCount;
    readonly List<(byte Id, ushort Score, bool Alive)> _playerScores = [];

    public Game1(IPEndPoint lobbyEndpoint, IPEndPoint gameEndpoint, byte[] clientId)
    {
        const string spriteFontReader =
            "Microsoft.Xna.Framework.Content.SpriteFontReader, MonoGame.Framework, Version=3.8.4.1, Culture=neutral, PublicKeyToken=null";
        const string texture2DReader =
            "Microsoft.Xna.Framework.Content.Texture2DReader, MonoGame.Framework, Version=3.8.4.1, Culture=neutral, PublicKeyToken=null";
        ContentTypeReaderManager.AddTypeCreator(
            spriteFontReader,
            () => CreateContentReader("Microsoft.Xna.Framework.Content.SpriteFontReader"));
        ContentTypeReaderManager.AddTypeCreator(
            texture2DReader,
            () => CreateContentReader("Microsoft.Xna.Framework.Content.Texture2DReader"));

        _graphics = new GraphicsDeviceManager(this);
        _physicsWorld = new World(Vector2.Zero);
        Content.RootDirectory = "Content";
        IsMouseVisible = true;

        _lobbyEndpoint = lobbyEndpoint;
        _gameEndpoint = gameEndpoint;
        _serverEndpoint = lobbyEndpoint;
        _clientId = clientId;
        _udpClient = new UdpClient();

        TargetElapsedTime = TimeSpan.FromMilliseconds(50);
        IsFixedTimeStep = true;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026",
        Justification = "MonoGame.Framework is a TrimmerRootAssembly, preserving its internal content readers.")]
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2072",
        Justification = "MonoGame.Framework is a TrimmerRootAssembly, preserving reader constructors.")]
    private static ContentTypeReader CreateContentReader(string typeName)
    {
        var readerType = typeof(ContentManager).Assembly.GetType(typeName, throwOnError: true)!;
        return (ContentTypeReader)Activator.CreateInstance(readerType, nonPublic: true)!;
    }

    protected override void Initialize()
    {
        base.Initialize();
    }

    protected override void LoadContent()
    {
        _spriteBatch = new SpriteBatch(GraphicsDevice);

        // Create a 1x1 white pixel texture for line drawing
        _pixelTexture = new Texture2D(GraphicsDevice, 1, 1);
        _pixelTexture.SetData([ Color.White ]);
        _hudFont = Content.Load<SpriteFont>("HudFont");
    }

    protected override void Update(GameTime gameTime)
    {
        if (GamePad.GetState(PlayerIndex.One).Buttons.Back == ButtonState.Pressed || Keyboard.GetState().IsKeyDown(Keys.Escape))
            Exit();

        var now = gameTime.TotalGameTime.TotalMilliseconds;
        switch (_mode)
        {
            case ClientMode.Lobby:
                if (now >= _nextLobbySendMillis)
                {
                    SendLobbyState();
                    _nextLobbySendMillis = now + 1000;
                }
                ReceiveLobbyUpdate();
                Window.Title = $"Space Rocks - Lobby: {_waitingPlayers} waiting ({_waitSeconds}s)";
                break;
            case ClientMode.Playing:
                SendInputStateToServer(gameTime);
                ReceiveStateUpdates();
                ReconcileState(gameTime);
                EmitThrusterParticles();
                break;
            case ClientMode.GameOver:
                if (now - _gameOverAtMillis >= 5000)
                {
                    ClearBodies();
                    _lobbyRequestType = 1;
                    _nextLobbySendMillis = 0;
                    _mode = ClientMode.Lobby;
                }
                Window.Title = $"Space Rocks - {_resultText}; returning to lobby...";
                break;
        }
        UpdateParticles(gameTime.ElapsedGameTime.TotalSeconds);

        base.Update(gameTime);
    }

    protected override void Draw(GameTime gameTime)
    {
        GraphicsDevice.Clear(Color.CornflowerBlue);

        _spriteBatch.Begin();
        var viewport = GraphicsDevice.Viewport.Bounds;
        var scale = MathF.Min(viewport.Width / WORLD_WIDTH, viewport.Height / WORLD_HEIGHT);
        var offset = new Vector2(
            (viewport.Width - WORLD_WIDTH * scale) * 0.5f,
            (viewport.Height - WORLD_HEIGHT * scale) * 0.5f);

        foreach (var body in _physicsWorld.BodyList)
        {
            if (!body.Enabled || _shotBodies.Contains(body))
            {
                continue;
            }
            // Draw each body (player, space rock, shot) based on its position and rotation using
            // line drawings of the shape.
            if (body.FixtureList.Count > 0)
            {
                var shape = body.FixtureList[0].Shape;
                if (shape is nkast.Aether.Physics2D.Collision.Shapes.PolygonShape polygon)
                {
                    var vertices = polygon.Vertices;
                    for (int i = 0; i < vertices.Count; i++)
                    {
                        var v1 = WorldToScreen(body.GetWorldPoint(vertices[i]), offset, scale);
                        var v2 = WorldToScreen(body.GetWorldPoint(vertices[(i + 1) % vertices.Count]), offset, scale);
                        var playerIndex = _playerBodies.IndexOf(body);
                        var isLocalPlayer = playerIndex == _playerId;
                        if (isLocalPlayer)
                        {
                            DrawLine(_spriteBatch, v1, v2, Color.DarkCyan, 4f);
                            DrawLine(_spriteBatch, v1, v2, Color.Cyan, 2f);
                        }
                        else if (playerIndex >= 0)
                        {
                            DrawLine(_spriteBatch, v1, v2, PlayerColor(playerIndex), 2f);
                        }
                        else
                        {
                            DrawLine(_spriteBatch, v1, v2, Color.White, 2f);
                        }
                    }
                }
            }
        }

        foreach (var shot in _shotBodies)
        {
            if (!shot.Enabled)
            {
                continue;
            }

            var position = WorldToScreen(shot.Position, offset, scale);
            var radius = (int)MathF.Max(MIN_SHOT_SCREEN_RADIUS, 0.1f * scale);
            _spriteBatch.Draw(
                _pixelTexture,
                new Rectangle(
                    (int)position.X - radius,
                    (int)position.Y - radius,
                    radius * 2,
                    radius * 2),
                Color.Yellow);
        }

        foreach (var particle in _particles)
        {
            var position = WorldToScreen(particle.Position, offset, scale);
            var size = Math.Max(1, (int)(particle.Size * scale));
            _spriteBatch.Draw(
                _pixelTexture,
                new Rectangle((int)position.X - size / 2, (int)position.Y - size / 2, size, size),
                particle.Color);
        }

        DrawScreenOverlay(gameTime, _spriteBatch);

        _spriteBatch.End();

        base.Draw(gameTime);
    }

    byte[] _inputStateBuffer = new byte[28];
    private void SendInputStateToServer(GameTime gameTime)
    {
        var keyboardState = Keyboard.GetState();
        var millis = (uint)gameTime.TotalGameTime.TotalMilliseconds;

        BinaryPrimitives.WriteUInt32LittleEndian(_inputStateBuffer, _gameId);
        _inputStateBuffer[4] = _playerId;
        _inputStateBuffer[5] = keyboardState.IsKeyDown(Keys.Left) ? (byte)1 : (byte)0;
        _inputStateBuffer[5] |= keyboardState.IsKeyDown(Keys.Right) ? (byte)2 : (byte)0;
        _inputStateBuffer[5] |= keyboardState.IsKeyDown(Keys.Up) ? (byte)4 : (byte)0;
        _inputStateBuffer[5] |= keyboardState.IsKeyDown(Keys.Space) ? (byte)8 : (byte)0;
        _inputStateBuffer[6] = 0;
        _inputStateBuffer[7] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(_inputStateBuffer.AsSpan(8), millis);

        var hmac = new System.Security.Cryptography.HMACSHA256(_playerToken);
        var computed_signature = hmac.ComputeHash(_inputStateBuffer, 0, 12);
        Array.Copy(computed_signature, 0, _inputStateBuffer, 12, 16);

        _udpClient.SendAsync(_inputStateBuffer, _inputStateBuffer.Length, _serverEndpoint).GetAwaiter().GetResult();
    }

    private void ReceiveStateUpdates()
    {
        // Non-blocking receive
        if (_udpClient.Available > 0)
        {
            byte[] data = _udpClient.Receive(ref _serverEndpoint);
            _receivedStates.Enqueue(data);
        }
    }

    private void ReconcileState(GameTime gameTime)
    {
        if (_receivedStates.Count > 0)
        {
            var serverState = _receivedStates.Dequeue();
            if (serverState.Length < 12)
            {
                return;
            }

            var responseMillis = BinaryPrimitives.ReadUInt32LittleEndian(serverState);
            var clientMillis = (uint)gameTime.TotalGameTime.TotalMilliseconds;
            var roundTripMs = ElapsedMillis(responseMillis, clientMillis);
            _roundTripMs = Smooth(_roundTripMs, roundTripMs);

            ReadOnlySpan<byte> state = serverState.AsSpan(4);
            _serverStatus = state[0];
            var playerCount = state[1];
            var spaceRockCount = state[2];
            _spaceRockCount = spaceRockCount;
            var shotCount = state[3];
            var expectedLength = 8 + playerCount * 30 + spaceRockCount * 16 + shotCount * 18;
            if (state.Length < expectedLength)
            {
                return;
            }
            var serverMillis = BinaryPrimitives.ReadUInt32LittleEndian(state.Slice(4));
            _serverMillis = serverMillis;
            _alivePlayers = 0;

            // Option A: Full override (simple, but janky)
            _localState = state.ToArray();
            var rankings = new List<(byte Id, ushort Score, uint SurvivalMs)>();
            _playerScores.Clear();
            while (_playerBodies.Count < playerCount)
            {
                var body = CreatePlayerBody();
                _playerBodies.Add(body);
            }
            for(int i = 0; i < playerCount; ++i) {
                // player
                var offset = 8 + i * 30;
                var x = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset));
                var y = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 4));
                var pos = new Vector2(x, y);
                var rotation = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 8));
                var vx = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 12));
                var vy = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 16));
                var v = new Vector2(vx, vy);
                var score = BinaryPrimitives.ReadUInt16LittleEndian(_localState.AsSpan(offset + 20));
                var millis = BinaryPrimitives.ReadUInt32LittleEndian(_localState.AsSpan(offset + 22));
                var appliedInputMillis = BinaryPrimitives.ReadUInt32LittleEndian(_localState.AsSpan(offset + 26));

                if (millis != 0)
                {
                    rankings.Add(((byte)i, score, millis == uint.MaxValue ? serverMillis : millis));
                    _playerScores.Add(((byte)i, score, millis > serverMillis));
                    if (millis > serverMillis)
                    {
                        _alivePlayers++;
                    }
                }

                if (i == _playerId && appliedInputMillis != 0)
                {
                    _playerScore = score;
                    var inputToStateMs = ElapsedMillis(appliedInputMillis, clientMillis);
                    _inputToStateMs = Smooth(_inputToStateMs, inputToStateMs);
                    _hasInputLatency = true;
                }

                var body = _playerBodies[i];
                var is_alive = millis > serverMillis;
                if (!is_alive) {
                    body.Enabled = false;
                    continue;
                }
                body.Position = pos;
                body.Rotation = rotation;
                body.LinearVelocity = v;
                body.Enabled = true;
            }

            while (_spaceRockBodies.Count < 26)
            {
                var id = (byte)_spaceRockBodies.Count;
                var body = CreateSpaceRockBody(id, 4f);
                body.Enabled = false;
                _spaceRockBodies.Add(body);
            }
            foreach (var body in _spaceRockBodies)
            {
                body.Enabled = false;
            }
            for(int i = 0; i < spaceRockCount; ++i) {
                // space rock
                var offset = 8 + playerCount * 30 + i * 16;
                var x = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset));
                var y = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 4));
                var pos = new Vector2(x, y);
                var rotation = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 8));
                var id = _localState[offset + 12];
                var size = _localState[offset + 13] switch
                {
                    2 => 4f * SPACE_ROCK_SCALE,
                    1 => 2f * SPACE_ROCK_SCALE,
                    _ => SPACE_ROCK_SCALE
                };
                if (id >= _spaceRockBodies.Count)
                {
                    continue;
                }
                var body = _spaceRockBodies[id];
                if (_spaceRockSizes[id] != size)
                {
                    ReplaceSpaceRockShape(body, id, size);
                    _spaceRockSizes[id] = size;
                }
                body.Position = pos;
                body.Rotation = rotation;
                body.Enabled = true;
            }
            var currentShotPositions = new List<Vector2>(shotCount);
            while (_shotBodies.Count < shotCount)
            {
                var shot = _physicsWorld.CreateRectangle(0.2f, 0.2f, 0.1f, Vector2.Zero, 0, BodyType.Dynamic);
                shot.Enabled = false;
                _shotBodies.Add(shot);
            }
            for (int i = 0; i < _shotBodies.Count; i++)
            {
                _shotBodies[i].Enabled = i < shotCount;
                if (i >= shotCount)
                {
                    continue;
                }

                var offset = 8 + playerCount * 30 + spaceRockCount * 16 + i * 18;
                var x = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset));
                var y = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 4));
                var vx = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 8));
                var vy = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 12));
                _shotBodies[i].Position = new Vector2(x, y);
                _shotBodies[i].LinearVelocity = new Vector2(vx, vy);
                currentShotPositions.Add(_shotBodies[i].Position);
            }
            EmitImpactParticles(currentShotPositions);
            _previousShotPositions.Clear();
            _previousShotPositions.AddRange(currentShotPositions);
            _previousShotCount = currentShotPositions.Count;

            var inputText = _hasInputLatency ? $"{_inputToStateMs:0} ms" : "--";
            Window.Title = $"Space Rocks - RTT {_roundTripMs:0} ms | Input {inputText}";
            if (state[0] >= 8)
            {
                EnterGameOver(gameTime, rankings);
            }

            // Option B: Interpolation (smooth)
            // _localState = Interpolate(_localState, serverState, 0.1f);

            // Option C: Prediction + reconciliation (advanced)
            // Replay unacknowledged inputs on top of server state
        }
    }

    private void DrawLine(SpriteBatch spriteBatch, Vector2 start, Vector2 end, Color color, float thickness = 1f)
    {
        Vector2 edge = end - start;
        float angle = (float)Math.Atan2(edge.Y, edge.X);

        spriteBatch.Draw(_pixelTexture,
            new Rectangle((int)start.X, (int)start.Y, (int)edge.Length(), (int)thickness),
            null,
            color,
            angle,
            new Vector2(0, 0.5f),
            SpriteEffects.None,
            0);
    }

    private static Vector2 WorldToScreen(Vector2 point, Vector2 offset, float scale)
    {
        return new Vector2(point.X * scale + offset.X, point.Y * scale + offset.Y);
    }

    private static uint ElapsedMillis(uint sent, uint received)
    {
        return received - sent;
    }

    private static double Smooth(double current, double sample)
    {
        return current == 0 ? sample : current + (sample - current) * 0.2;
    }

    private void SendLobbyState()
    {
        var request = new byte[17];
        request[0] = _lobbyRequestType;
        _clientId.CopyTo(request, 1);
        _serverEndpoint = _lobbyEndpoint;
        _udpClient.SendAsync(request, request.Length, _lobbyEndpoint).GetAwaiter().GetResult();
        _lobbyRequestType = 0;
    }

    private void ReceiveLobbyUpdate()
    {
        if (_udpClient.Available == 0)
        {
            return;
        }

        var data = _udpClient.Receive(ref _serverEndpoint);
        if (data.Length == 5 && data[0] == 0)
        {
            _waitingPlayers = data[1];
            _waitSeconds = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2));
            return;
        }
        if (data.Length != 22 || data[0] != 1)
        {
            return;
        }

        _gameId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1));
        _playerId = data[5];
        _playerToken = data.AsSpan(6, 16).ToArray();
        _serverEndpoint = _gameEndpoint;
        _mode = ClientMode.Playing;
        _roundTripMs = 0;
        _inputToStateMs = 0;
        _hasInputLatency = false;
        Window.Title = $"Space Rocks - Joining game {_gameId} as player {_playerId}";
    }

    private void EnterGameOver(
        GameTime gameTime,
        List<(byte Id, ushort Score, uint SurvivalMs)> rankings)
    {
        if (_mode != ClientMode.Playing)
        {
            return;
        }
        _mode = ClientMode.GameOver;
        _gameOverAtMillis = gameTime.TotalGameTime.TotalMilliseconds;
        var order = rankings
            .OrderByDescending(player => player.SurvivalMs)
            .ThenByDescending(player => player.Score)
            .Select(player => player.Id)
            .ToList();
        var place = order.IndexOf(_playerId) + 1;
        _resultText = place switch
        {
            1 => "You win!",
            2 => "Second place",
            3 => "Third place",
            > 3 => $"{place}th place",
            _ => "Game over"
        };
        Window.Title = $"Space Rocks - {_resultText}";
    }

    private void ClearBodies()
    {
        foreach (var body in _playerBodies.Concat(_spaceRockBodies).Concat(_shotBodies))
        {
            body.Enabled = false;
        }
        _receivedStates.Clear();
        _localState = [];
        _particles.Clear();
        _previousShotPositions.Clear();
        _serverStatus = 0;
        _playerScores.Clear();
    }

    private void EmitThrusterParticles()
    {
        if (_serverStatus != 1 ||
            !Keyboard.GetState().IsKeyDown(Keys.Up) ||
            _playerId >= _playerBodies.Count)
        {
            return;
        }

        var ship = _playerBodies[_playerId];
        if (!ship.Enabled)
        {
            return;
        }

        var forward = new Vector2(MathF.Cos(ship.Rotation), MathF.Sin(ship.Rotation));
        var rear = ship.Position - forward * 1.25f;
        var random = Random.Shared;
        for (var i = 0; i < 2; i++)
        {
            var velocity = -forward * (4f + (float)random.NextDouble() * 4f);
            velocity += new Vector2(
                (float)(random.NextDouble() - 0.5),
                (float)(random.NextDouble() - 0.5));
            _particles.Add(new Particle(rear, velocity, 0.35, Color.Orange, 0.5f));
        }
    }

    private void EmitImpactParticles(List<Vector2> currentShotPositions)
    {
        if (_previousShotCount <= currentShotPositions.Count)
        {
            return;
        }

        foreach (var previous in _previousShotPositions)
        {
            if (currentShotPositions.Any(current => Vector2.DistanceSquared(current, previous) < 25f))
            {
                continue;
            }

            for (var i = 0; i < 8; i++)
            {
                var angle = (float)(Random.Shared.NextDouble() * Math.Tau);
                var speed = 2f + (float)Random.Shared.NextDouble() * 5f;
                _particles.Add(new Particle(
                    previous,
                    new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * speed,
                    0.35,
                    Color.Yellow,
                    0.4f));
            }
        }
    }

    private void UpdateParticles(double elapsedSeconds)
    {
        for (var i = _particles.Count - 1; i >= 0; i--)
        {
            var particle = _particles[i];
            particle.LifeSeconds -= elapsedSeconds;
            if (particle.LifeSeconds <= 0)
            {
                _particles.RemoveAt(i);
                continue;
            }

            particle.Position += particle.Velocity * (float)elapsedSeconds;
            particle.Velocity *= 0.96f;
            _particles[i] = particle;
        }
    }

    private void DrawScreenOverlay(GameTime gameTime, SpriteBatch spriteBatch)
    {
        var viewport = GraphicsDevice.Viewport.Bounds;
        if (_mode == ClientMode.Lobby)
        {
            DrawCenteredText(spriteBatch, "WAITING FOR PLAYERS", new Vector2(viewport.Width / 2f, viewport.Height / 2f - 20), Color.White);
            DrawCenteredText(spriteBatch, $"{_waitingPlayers} waiting  |  oldest {_waitSeconds}s", new Vector2(viewport.Width / 2f, viewport.Height / 2f + 18), Color.LightGray);
            return;
        }

        if (_mode == ClientMode.GameOver)
        {
            var secondsLeft = Math.Max(0, 5 - (int)((gameTime.TotalGameTime.TotalMilliseconds - _gameOverAtMillis) / 1000));
            spriteBatch.Draw(_pixelTexture, viewport, Color.Black * 0.6f);
            DrawCenteredText(spriteBatch, _resultText, new Vector2(viewport.Width / 2f, viewport.Height / 2f - 25), Color.Yellow);
            DrawCenteredText(spriteBatch, $"Score {_playerScore}  |  Returning in {secondsLeft}", new Vector2(viewport.Width / 2f, viewport.Height / 2f + 18), Color.White);
            return;
        }

        var hud = $"Score {_playerScore}   Alive {_alivePlayers}   Rocks {_spaceRockCount}   " +
                  $"Time {Math.Max(0, (GameStateDurationMs - Math.Max(0, (int)_serverMillis - 3000)) / 1000)}s";
        DrawText(spriteBatch, hud, new Vector2(14, 12), Color.White);
        var input = _hasInputLatency ? $"{_inputToStateMs:0}ms" : "--";
        DrawText(spriteBatch, $"RTT {_roundTripMs:0}ms   Input {input}", new Vector2(14, 34), Color.LightGray);
        DrawScorePanel(spriteBatch, viewport);

        if (_serverStatus == 0)
        {
            var count = Math.Max(1, 3 - (int)(_serverMillis / 1000));
            DrawCenteredText(spriteBatch, count.ToString(), new Vector2(viewport.Width / 2f, viewport.Height / 2f), Color.Yellow);
        }
        else if (_serverMillis < 3500)
        {
            DrawCenteredText(spriteBatch, "GO!", new Vector2(viewport.Width / 2f, viewport.Height / 2f), Color.LimeGreen);
        }
    }

    const int GameStateDurationMs = 300000;

    private static Color PlayerColor(int playerId) =>
        playerId switch
        {
            0 => Color.Cyan,
            1 => Color.Orange,
            2 => Color.LimeGreen,
            3 => Color.Magenta,
            4 => Color.Gold,
            5 => Color.CornflowerBlue,
            6 => Color.LightPink,
            7 => Color.Turquoise,
            8 => Color.OrangeRed,
            _ => Color.LightGreen
        };

    private void DrawScorePanel(SpriteBatch spriteBatch, Rectangle viewport)
    {
        if (_playerScores.Count == 0)
        {
            return;
        }

        var x = viewport.Width - 150;
        DrawText(spriteBatch, "SCORE", new Vector2(x, 12), Color.White);
        var row = 0;
        foreach (var player in _playerScores
                     .OrderByDescending(p => p.Score)
                     .ThenBy(p => p.Id))
        {
            var label = $"P{player.Id + 1}  {player.Score}{(player.Id == _playerId ? "  YOU" : "")}";
            DrawText(spriteBatch, label, new Vector2(x, 34 + row * 20),
                player.Alive ? PlayerColor(player.Id) : Color.Gray);
            row++;
        }
    }

    private void DrawText(SpriteBatch spriteBatch, string text, Vector2 position, Color color)
    {
        spriteBatch.DrawString(_hudFont, text, position + Vector2.One, Color.Black);
        spriteBatch.DrawString(_hudFont, text, position, color);
    }

    private void DrawCenteredText(SpriteBatch spriteBatch, string text, Vector2 center, Color color)
    {
        var size = _hudFont.MeasureString(text);
        DrawText(spriteBatch, text, center - size / 2f, color);
    }

    private nkast.Aether.Physics2D.Dynamics.Body CreatePlayerBody()
    {
        var body = _physicsWorld.CreateRectangle(3f, 2f, 1f, Vector2.Zero, 0, BodyType.Dynamic);
        body.Remove(body.FixtureList[0]);
        body.CreateFixture(new nkast.Aether.Physics2D.Collision.Shapes.PolygonShape(
        [
            new Vector2(1.8f, 0f),
            new Vector2(-1.2f, -1f),
            new Vector2(-1.2f, 1f)
        ],
        1f));
        return body;
    }

    private nkast.Aether.Physics2D.Dynamics.Body CreateSpaceRockBody(byte id, float size)
    {
        var body = _physicsWorld.CreateRectangle(size, size, 1f, Vector2.Zero, 0, BodyType.Dynamic);
        ReplaceSpaceRockShape(body, id, size);
        return body;
    }

    private static void ReplaceSpaceRockShape(
        nkast.Aether.Physics2D.Dynamics.Body body,
        byte id,
        float size)
    {
        if (body.FixtureList.Count > 0)
        {
            body.Remove(body.FixtureList[0]);
        }
        body.CreateFixture(new nkast.Aether.Physics2D.Collision.Shapes.PolygonShape(
            SpaceRockVertices(id, size),
            1f));
    }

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
