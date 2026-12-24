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
using SpaceRocks;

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

public class SpaceRocksGame : Game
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
    private RasterizerState _arenaRasterizer;
    int _windowedWidth = 1280;
    int _windowedHeight = 720;
    bool _changingDisplayMode;

    private Texture2D _pixelTexture;
    private SpriteFont _hudFont;
    readonly List<Particle> _particles = [];
    readonly List<Vector2> _previousShotPositions = [];
    int _previousShotCount;
    readonly Dictionary<byte, Vector2> _previousRockPositions = [];

    byte[] _receivedState = [];
    byte[] _localState = [];

    UdpClient _udpClient;

    enum ClientMode { Lobby, Playing, GameOver }

    readonly IPEndPoint _lobbyEndpoint;
    readonly IPEndPoint _gameEndpoint;
    readonly byte[] _clientId;
    readonly string _displayName;
    ClientMode _mode = ClientMode.Lobby;
    uint _gameId;
    byte _playerId;
    byte[] _playerToken = [];
    double _nextLobbySendMillis;
    double _gameOverAtMillis;
    bool _ready;
    bool _rejoining;
    bool _typingChat;
    string _chatInput = "";
    Guid? _pendingChatId;
    string _pendingChatText;
    long _lobbySequence;
    long _lastLobbyResponse;
    KeyboardState _previousKeyboard;
    MouseState _previousMouse;
    readonly List<string> _lobbyChat = [];
    readonly List<(string Name, long Score)> _leaderboard = [];
    int _waitingPlayers;
    int _waitSeconds;
    string _resultText = "Game over";
    double _inputToStateMs;
    bool _hasInputLatency;
    byte _serverStatus;
    uint _serverMillis;
    uint _lastAppliedServerMillis;
    ushort _playerScore;
    byte _playerHealth;
    int _alivePlayers;
    int _spaceRockCount;
    readonly List<(byte Id, ushort Score, bool Alive)> _playerScores = [];

    public SpaceRocksGame(IPEndPoint lobbyEndpoint, IPEndPoint gameEndpoint, byte[] clientId, string displayName)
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

        _graphics = new GraphicsDeviceManager(this)
        {
            PreferredBackBufferWidth = _windowedWidth,
            PreferredBackBufferHeight = _windowedHeight
        };
        _physicsWorld = new World(Vector2.Zero);
        Content.RootDirectory = "Content";
        IsMouseVisible = true;

        _lobbyEndpoint = lobbyEndpoint;
        _gameEndpoint = gameEndpoint;
        _clientId = clientId;
        _displayName = displayName;
        _udpClient = new UdpClient();
        Window.AllowUserResizing = true;
        Window.ClientSizeChanged += OnClientSizeChanged;
        Window.TextInput += OnTextInput;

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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _udpClient.Dispose();
            _arenaRasterizer?.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void LoadContent()
    {
        _spriteBatch = new SpriteBatch(GraphicsDevice);
        _arenaRasterizer = new RasterizerState { ScissorTestEnable = true };

        // Create a 1x1 white pixel texture for line drawing
        _pixelTexture = new Texture2D(GraphicsDevice, 1, 1);
        _pixelTexture.SetData([ Color.White ]);
        _hudFont = Content.Load<SpriteFont>("HudFont");
    }

    protected override void Update(GameTime gameTime)
    {
        var keyboard = Keyboard.GetState();
        if (keyboard.IsKeyDown(Keys.F11) && _previousKeyboard.IsKeyUp(Keys.F11))
            ToggleFullscreen();
        if (GamePad.GetState(PlayerIndex.One).Buttons.Back == ButtonState.Pressed ||
            (keyboard.IsKeyDown(Keys.Escape) && _previousKeyboard.IsKeyUp(Keys.Escape) && !_typingChat))
            Exit();

        var now = gameTime.TotalGameTime.TotalMilliseconds;
        switch (_mode)
        {
            case ClientMode.Lobby:
                UpdateLobbyControls(keyboard);
                if (now >= _nextLobbySendMillis)
                {
                    SendLobbyState();
                    _nextLobbySendMillis = now + 1000;
                }
                ReceiveLobbyUpdate();
                Window.Title = $"Space Rocks - Lobby: {_waitingPlayers} ready ({_waitSeconds}s)";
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
                    _ready = false;
                    _rejoining = true;
                    _typingChat = false;
                    _nextLobbySendMillis = 0;
                    _mode = ClientMode.Lobby;
                }
                Window.Title = $"Space Rocks - {_resultText}; returning to lobby...";
                break;
        }
        UpdateParticles(gameTime.ElapsedGameTime.TotalSeconds);
        _previousKeyboard = keyboard;
        _previousMouse = Mouse.GetState();

        base.Update(gameTime);
    }

    private void OnClientSizeChanged(object sender, EventArgs eventArgs)
    {
        if (_changingDisplayMode || _graphics.IsFullScreen)
            return;

        var width = Window.ClientBounds.Width;
        var height = Window.ClientBounds.Height;
        if (width <= 0 || height <= 0 ||
            width == _graphics.PreferredBackBufferWidth &&
            height == _graphics.PreferredBackBufferHeight)
        {
            return;
        }

        _windowedWidth = width;
        _windowedHeight = height;
        _graphics.PreferredBackBufferWidth = width;
        _graphics.PreferredBackBufferHeight = height;
        _graphics.ApplyChanges();
    }

    private void ToggleFullscreen()
    {
        _changingDisplayMode = true;
        try
        {
            if (_graphics.IsFullScreen)
            {
                _graphics.PreferredBackBufferWidth = _windowedWidth;
                _graphics.PreferredBackBufferHeight = _windowedHeight;
                _graphics.IsFullScreen = false;
            }
            else
            {
                var display = BestFullscreenMode();
                _windowedWidth = Math.Max(1, Window.ClientBounds.Width);
                _windowedHeight = Math.Max(1, Window.ClientBounds.Height);
                _graphics.PreferredBackBufferWidth = display.Width;
                _graphics.PreferredBackBufferHeight = display.Height;
                _graphics.IsFullScreen = true;
                _graphics.HardwareModeSwitch = true;
            }

            _graphics.ApplyChanges();
        }
        finally
        {
            _changingDisplayMode = false;
        }
    }

    private static DisplayMode BestFullscreenMode()
    {
        var adapter = GraphicsAdapter.DefaultAdapter;
        var nativeMode = adapter.CurrentDisplayMode;
        var nativeAspect = (double)nativeMode.Width / nativeMode.Height;
        const double aspectTolerance = 0.005;

        return adapter.SupportedDisplayModes
            .Where(mode =>
                Math.Abs((double)mode.Width / mode.Height - nativeAspect) <= aspectTolerance)
            .OrderBy(mode => Math.Abs(mode.Height - 1280))
            .ThenBy(mode => Math.Abs(mode.Width - 1920))
            .ThenBy(mode => mode.Width * mode.Height)
            .FirstOrDefault() ?? nativeMode;
    }

    protected override void Draw(GameTime gameTime)
    {
        GraphicsDevice.Clear(new Color(12, 19, 34));

        _spriteBatch.Begin();
        var viewport = GraphicsDevice.Viewport.Bounds;
        var arena = ArenaBounds(viewport);
        var scale = arena.Width / WORLD_WIDTH;
        var offset = new Vector2(arena.X, arena.Y);

        if (_mode != ClientMode.Lobby)
        {
            _spriteBatch.Draw(_pixelTexture, new Rectangle(arena.X, arena.Y, arena.Width + 1, arena.Height + 1),
                new Color(17, 29, 46));
            var edgeColor = new Color(92, 144, 164);
            _spriteBatch.Draw(_pixelTexture, new Rectangle(arena.X, arena.Y, arena.Width + 1, 1), edgeColor);
            _spriteBatch.Draw(_pixelTexture, new Rectangle(arena.X, arena.Bottom, arena.Width + 1, 1), edgeColor);
            _spriteBatch.Draw(_pixelTexture, new Rectangle(arena.X, arena.Y, 1, arena.Height + 1), edgeColor);
            _spriteBatch.Draw(_pixelTexture, new Rectangle(arena.Right, arena.Y, 1, arena.Height + 1), edgeColor);
        }
        _spriteBatch.End();

        if (_mode != ClientMode.Lobby)
        {
            var previousScissor = GraphicsDevice.ScissorRectangle;
            GraphicsDevice.ScissorRectangle = arena;
            _spriteBatch.Begin(rasterizerState: _arenaRasterizer);
            Span<Vector2> wrapOffsets = stackalloc Vector2[9];

            foreach (var body in _physicsWorld.BodyList)
            {
                if (!body.Enabled || _shotBodies.Contains(body) || body.FixtureList.Count == 0 ||
                    body.FixtureList[0].Shape is not nkast.Aether.Physics2D.Collision.Shapes.PolygonShape polygon)
                    continue;

                var vertices = polygon.Vertices;
                var min = new Vector2(float.MaxValue);
                var max = new Vector2(float.MinValue);
                foreach (var vertex in vertices)
                {
                    var point = body.GetWorldPoint(vertex);
                    min = Vector2.Min(min, point);
                    max = Vector2.Max(max, point);
                }
                var padding = new Vector2(4f / scale);
                var count = GetWrapOffsets(min - padding, max + padding, wrapOffsets);
                var playerIndex = _playerBodies.IndexOf(body);
                for (var copy = 0; copy < count; copy++)
                {
                    var copyOffset = offset + wrapOffsets[copy] * scale;
                    if (playerIndex == _playerId)
                    {
                        FillPolygonBody(_spriteBatch, body, polygon, copyOffset, scale, Color.Cyan);
                    }
                    for (var i = 0; i < vertices.Count; i++)
                    {
                        var v1 = WorldToScreen(body.GetWorldPoint(vertices[i]), copyOffset, scale);
                        var v2 = WorldToScreen(body.GetWorldPoint(vertices[(i + 1) % vertices.Count]), copyOffset, scale);
                        if (playerIndex == _playerId)
                        {
                            DrawLine(_spriteBatch, v1, v2, Color.White, 1.5f);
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

            foreach (var shot in _shotBodies)
            {
                if (!shot.Enabled)
                    continue;

                var radius = (int)MathF.Max(MIN_SHOT_SCREEN_RADIUS, 0.1f * scale);
                var extent = new Vector2((radius + 1f) / scale);
                var count = GetWrapOffsets(shot.Position - extent, shot.Position + extent, wrapOffsets);
                for (var copy = 0; copy < count; copy++)
                {
                    var position = WorldToScreen(shot.Position + wrapOffsets[copy], offset, scale);
                    _spriteBatch.Draw(_pixelTexture,
                        new Rectangle((int)position.X - radius, (int)position.Y - radius, radius * 2, radius * 2),
                        Color.Yellow);
                }
            }

            foreach (var particle in _particles)
            {
                var size = Math.Max(1, (int)(particle.Size * scale));
                var extent = new Vector2((size + 1f) / (2f * scale));
                var count = GetWrapOffsets(particle.Position - extent, particle.Position + extent, wrapOffsets);
                for (var copy = 0; copy < count; copy++)
                {
                    var position = WorldToScreen(particle.Position + wrapOffsets[copy], offset, scale);
                    _spriteBatch.Draw(_pixelTexture,
                        new Rectangle((int)position.X - size / 2, (int)position.Y - size / 2, size, size),
                        particle.Color);
                }
            }
            _spriteBatch.End();
            GraphicsDevice.ScissorRectangle = previousScissor;
        }

        _spriteBatch.Begin();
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

        _udpClient.SendAsync(_inputStateBuffer, _inputStateBuffer.Length, _gameEndpoint).GetAwaiter().GetResult();
    }

    private void ReceiveStateUpdates()
    {
        byte[] newest = [];
        while (_udpClient.Available > 0)
        {
            var sender = new IPEndPoint(IPAddress.Any, 0);
            byte[] data = _udpClient.Receive(ref sender);
            if (data.Length >= 8 &&
                (newest.Length == 0 || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) >
                    BinaryPrimitives.ReadUInt32LittleEndian(newest.AsSpan(4))))
            {
                newest = data;
            }
        }
        if (newest.Length > 0)
        {
            _receivedState = newest;
        }
    }

    private void ReconcileState(GameTime gameTime)
    {
        if (_receivedState.Length > 0)
        {
            var serverState = _receivedState;
            _receivedState = [];
            if (serverState.Length < 8)
            {
                return;
            }

            var clientMillis = (uint)gameTime.TotalGameTime.TotalMilliseconds;
            ReadOnlySpan<byte> state = serverState;
            _serverStatus = state[0];
            var playerCount = state[1];
            var spaceRockCount = state[2];
            _spaceRockCount = spaceRockCount;
            var shotCount = state[3];
            const int playerRecordSize = 31;
            var expectedLength = 8 + playerCount * playerRecordSize + spaceRockCount * 16 + shotCount * 18;
            if (state.Length < expectedLength)
            {
                return;
            }
            var serverMillis = BinaryPrimitives.ReadUInt32LittleEndian(state.Slice(4));
            if (serverMillis <= _lastAppliedServerMillis)
            {
                return;
            }
            _serverMillis = serverMillis;
            _lastAppliedServerMillis = serverMillis;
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
                var offset = 8 + i * playerRecordSize;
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
                var health = _localState[offset + 30];

                if (millis != 0)
                {
                    rankings.Add(((byte)i, score, millis == uint.MaxValue ? serverMillis : millis));
                    _playerScores.Add(((byte)i, score, millis > serverMillis));
                    if (millis > serverMillis)
                    {
                        _alivePlayers++;
                    }
                }

                if (i == _playerId)
                {
                    _playerScore = score;
                    _playerHealth = health;
                }
                if (i == _playerId && appliedInputMillis != 0)
                {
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
            var currentRockPositions = new Dictionary<byte, Vector2>(spaceRockCount);
            for(int i = 0; i < spaceRockCount; ++i) {
                // space rock
                var offset = 8 + playerCount * playerRecordSize + i * 16;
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
                currentRockPositions[id] = pos;
            }
            EmitRockParticles(currentRockPositions);
            _previousRockPositions.Clear();
            foreach (var rock in currentRockPositions)
                _previousRockPositions[rock.Key] = rock.Value;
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

                var offset = 8 + playerCount * playerRecordSize + spaceRockCount * 16 + i * 18;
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
            Window.Title = $"Space Rocks - Input {inputText}";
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

    private void FillPolygonBody(
        SpriteBatch spriteBatch,
        nkast.Aether.Physics2D.Dynamics.Body body,
        nkast.Aether.Physics2D.Collision.Shapes.PolygonShape polygon,
        Vector2 offset,
        float scale,
        Color color)
    {
        Span<Vector2> points = stackalloc Vector2[polygon.Vertices.Count];
        var minY = int.MaxValue;
        var maxY = int.MinValue;
        for (var i = 0; i < polygon.Vertices.Count; i++)
        {
            points[i] = WorldToScreen(body.GetWorldPoint(polygon.Vertices[i]), offset, scale);
            minY = Math.Min(minY, (int)MathF.Floor(points[i].Y));
            maxY = Math.Max(maxY, (int)MathF.Ceiling(points[i].Y));
        }

        for (var y = minY; y <= maxY; y++)
        {
            var scanY = y + 0.5f;
            var intersections = 0;
            var left = float.MaxValue;
            var right = float.MinValue;
            for (var i = 0; i < points.Length; i++)
            {
                var start = points[i];
                var end = points[(i + 1) % points.Length];
                if ((start.Y <= scanY && end.Y > scanY) ||
                    (end.Y <= scanY && start.Y > scanY))
                {
                    var x = start.X + (scanY - start.Y) * (end.X - start.X) / (end.Y - start.Y);
                    left = MathF.Min(left, x);
                    right = MathF.Max(right, x);
                    intersections++;
                }
            }
            if (intersections >= 2)
            {
                var startX = (int)MathF.Floor(left);
                var endX = (int)MathF.Ceiling(right);
                spriteBatch.Draw(_pixelTexture,
                    new Rectangle(startX, y, Math.Max(1, endX - startX + 1), 1),
                    color);
            }
        }
    }

    private static Vector2 WorldToScreen(Vector2 point, Vector2 offset, float scale)
    {
        return new Vector2(point.X * scale + offset.X, point.Y * scale + offset.Y);
    }

    private static int GetWrapOffsets(Vector2 min, Vector2 max, Span<Vector2> offsets)
    {
        var count = 0;
        for (var x = -1; x <= 1; x++)
        {
            if (x < 0 && max.X <= WORLD_WIDTH || x > 0 && min.X >= 0)
                continue;
            for (var y = -1; y <= 1; y++)
            {
                if (y < 0 && max.Y <= WORLD_HEIGHT || y > 0 && min.Y >= 0)
                    continue;
                offsets[count++] = new Vector2(x * WORLD_WIDTH, y * WORLD_HEIGHT);
            }
        }
        return count;
    }

    private static Rectangle ArenaBounds(Rectangle viewport)
    {
        var sideWidth = Math.Min(176, viewport.Width / 3);
        var availableWidth = Math.Max(1, viewport.Width - sideWidth - 36);
        var availableHeight = Math.Max(1, viewport.Height - 96);
        var size = Math.Min(availableWidth, availableHeight);
        return new Rectangle(12 + (availableWidth - size) / 2, 72 + (availableHeight - size) / 2, size, size);
    }

    private static uint ElapsedMillis(uint sent, uint received)
    {
        return received - sent;
    }

    private static double Smooth(double current, double sample)
    {
        return current == 0 ? sample : current + (sample - current) * 0.2;
    }

    private void UpdateLobbyControls(KeyboardState keyboard)
    {
        var enterPressed = keyboard.IsKeyDown(Keys.Enter) && _previousKeyboard.IsKeyUp(Keys.Enter);
        if (enterPressed)
        {
            if (!_typingChat)
            {
                _typingChat = true;
            }
            else if (!string.IsNullOrWhiteSpace(_chatInput) && _pendingChatId is null)
            {
                _pendingChatId = Guid.NewGuid();
                _pendingChatText = _chatInput.Trim();
                _chatInput = "";
                _typingChat = false;
                _nextLobbySendMillis = 0;
            }
            else if (_chatInput.Length == 0)
            {
                _typingChat = false;
            }
        }
        if (_typingChat && keyboard.IsKeyDown(Keys.Escape) && _previousKeyboard.IsKeyUp(Keys.Escape))
            _typingChat = false;

        var mouse = Mouse.GetState();
        if (!_typingChat &&
            ((keyboard.IsKeyDown(Keys.R) && _previousKeyboard.IsKeyUp(Keys.R)) ||
             (mouse.LeftButton == ButtonState.Pressed && _previousMouse.LeftButton == ButtonState.Released &&
              ReadyButton().Contains(mouse.Position))))
        {
            _ready = !_ready;
            _nextLobbySendMillis = 0;
        }
    }

    private void OnTextInput(object sender, TextInputEventArgs e)
    {
        if (_mode != ClientMode.Lobby || !_typingChat)
            return;
        if (e.Character == '\b' && _chatInput.Length > 0)
            _chatInput = _chatInput[..^1];
        else if (e.Character >= ' ' && e.Character <= '~' && _chatInput.Length < 80)
            _chatInput += e.Character;
    }

    private static Rectangle ReadyButton() => new(36, 84, 165, 40);

    private void SendLobbyState()
    {
        _lobbySequence = Math.Max(_lobbySequence + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var request = LobbyProtocol.WriteUpdate(_clientId, _displayName, _ready, _rejoining,
            _gameId, _lobbySequence, _pendingChatId, _pendingChatText);
        _udpClient.SendAsync(request, request.Length, _lobbyEndpoint).GetAwaiter().GetResult();
    }

    private void ReceiveLobbyUpdate()
    {
        if (_udpClient.Available == 0)
        {
            return;
        }

        var sender = new IPEndPoint(IPAddress.Any, 0);
        var data = _udpClient.Receive(ref sender);
        if (data.Length > 0 && data[0] == LobbyProtocol.Assignment &&
            LobbyProtocol.TryReadAssignment(data, out var assignment))
        {
            if (assignment.Sequence <= _lastLobbyResponse || _rejoining)
                return;
            _lastLobbyResponse = assignment.Sequence;
            _gameId = assignment.GameId;
            _playerId = assignment.PlayerId;
            _playerToken = assignment.Token;
            ResetUdpClient();
            _mode = ClientMode.Playing;
            _typingChat = false;
            _inputToStateMs = 0;
            _hasInputLatency = false;
            Window.Title = $"Space Rocks - Joining game {_gameId} as player {_playerId}";
            return;
        }
        if (data.Length > 0 && data[0] == LobbyProtocol.Lobby &&
            LobbyProtocol.TryReadLobby(data, out var lobby))
        {
            if (lobby.Sequence <= _lastLobbyResponse)
                return;
            _lastLobbyResponse = lobby.Sequence;
            _rejoining = false;
            _waitingPlayers = lobby.ReadyCount;
            _waitSeconds = (int)lobby.WaitSeconds;
            if (lobby.ChatAck == _pendingChatId)
            {
                _pendingChatId = null;
                _pendingChatText = null;
            }
            _lobbyChat.Clear();
            foreach (var chat in lobby.Chat)
                _lobbyChat.Add($"{chat.Name}: {chat.Text}");
            _leaderboard.Clear();
            _leaderboard.AddRange(lobby.Leaderboard);
            return;
        }
        Console.Error.WriteLine("Invalid lobby response.");
    }

    private void EnterGameOver(
        GameTime gameTime,
        List<(byte Id, ushort Score, uint SurvivalMs)> rankings)
    {
        if (_mode != ClientMode.Playing)
        {
            return;
        }
        ResetUdpClient();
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

    private void ResetUdpClient()
    {
        var next = new UdpClient(0);
        _udpClient.Dispose();
        _udpClient = next;
    }

    private void ClearBodies()
    {
        foreach (var body in _playerBodies.Concat(_spaceRockBodies).Concat(_shotBodies))
        {
            body.Enabled = false;
        }
        _receivedState = [];
        _localState = [];
        _particles.Clear();
        _previousShotPositions.Clear();
        _previousShotCount = 0;
        _previousRockPositions.Clear();
        _serverStatus = 0;
        _serverMillis = 0;
        _lastAppliedServerMillis = 0;
        _playerScore = 0;
        _playerHealth = 0;
        _alivePlayers = 0;
        _spaceRockCount = 0;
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

    private void EmitRockParticles(Dictionary<byte, Vector2> currentRockPositions)
    {
        if (_previousRockPositions.Count == 0)
            return;

        foreach (var previous in _previousRockPositions)
        {
            if (currentRockPositions.ContainsKey(previous.Key))
                continue;
            EmitRockBurst(previous.Value);
        }
        foreach (var current in currentRockPositions)
        {
            if (_previousRockPositions.ContainsKey(current.Key))
                continue;
            EmitRockBurst(current.Value);
        }
    }

    private void EmitRockBurst(Vector2 position)
    {
        for (var i = 0; i < 10; i++)
        {
            var angle = (float)(Random.Shared.NextDouble() * Math.Tau);
            var speed = 1.5f + (float)Random.Shared.NextDouble() * 4f;
            _particles.Add(new Particle(
                position,
                new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * speed,
                0.45,
                i % 2 == 0 ? Color.White : Color.Orange,
                0.35f));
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
            DrawLobby(spriteBatch, viewport);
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

        var panelColor = new Color(24, 35, 54);
        var mutedColor = new Color(160, 177, 198);
        spriteBatch.Draw(_pixelTexture, new Rectangle(12, 12, viewport.Width - 24, 48), panelColor);
        var hud = $"SCORE {_playerScore}  |  HULL {_playerHealth}%  |  ALIVE {_alivePlayers}  |  ROCKS {_spaceRockCount}  |  " +
                  $"TIME {Math.Max(0, (GameStateDurationMs - Math.Max(0, (int)_serverMillis - 3000)) / 1000)}s";
        DrawText(spriteBatch, hud, new Vector2(24, 14), Color.White);
        var input = _hasInputLatency ? $"{_inputToStateMs:0}ms" : "--";
        DrawText(spriteBatch, $"INPUT {input}", new Vector2(24, 36), mutedColor);
        DrawScorePanel(spriteBatch, viewport);

        var arena = ArenaBounds(viewport);
        if (_serverStatus == 0)
        {
            var count = Math.Max(1, 3 - (int)(_serverMillis / 1000));
            DrawCenteredText(spriteBatch, count.ToString(), new Vector2(arena.Center.X, arena.Center.Y), Color.Yellow);
        }
        else if (_serverMillis < 3500)
        {
            DrawCenteredText(spriteBatch, "GO!", new Vector2(arena.Center.X, arena.Center.Y), Color.LimeGreen);
        }
    }

    const int GameStateDurationMs = 300000;

    private void DrawLobby(SpriteBatch spriteBatch, Rectangle viewport)
    {
        var panelColor = new Color(24, 35, 54);
        var insetColor = new Color(15, 25, 41);
        var mutedColor = new Color(160, 177, 198);
        var accentColor = new Color(99, 216, 229);

        DrawText(spriteBatch, "SPACE ROCKS  /  LOBBY", new Vector2(24, 24), Color.White);
        var identity = FitText($"Playing as {_displayName}", Math.Max(0, viewport.Width - 340));
        DrawText(spriteBatch, identity,
            new Vector2(viewport.Width - 24 - _hudFont.MeasureString(identity).X, 24), mutedColor);

        spriteBatch.Draw(_pixelTexture, new Rectangle(24, 76, viewport.Width - 48, 56), panelColor);
        var button = ReadyButton();
        spriteBatch.Draw(_pixelTexture, button, _ready ? new Color(30, 115, 99) : new Color(54, 72, 96));
        DrawCenteredText(spriteBatch, _ready ? "[X] READY (R)" : "[ ] READY (R)",
            new Vector2(button.Center.X, button.Center.Y), Color.White);
        DrawText(spriteBatch, $"{_waitingPlayers} ready  |  {_waitSeconds}s waiting",
            new Vector2(button.Right + 18, 83), Color.White);
        DrawText(spriteBatch, _ready ? "You will join the next match" : "Set ready to join a match",
            new Vector2(button.Right + 18, 105), mutedColor);

        var contentWidth = viewport.Width - 64;
        var scoreWidth = Math.Min(300, contentWidth * 2 / 5);
        var chatPanel = new Rectangle(24, 148, contentWidth - scoreWidth, viewport.Height - 172);
        var scorePanel = new Rectangle(chatPanel.Right + 16, 148, scoreWidth, viewport.Height - 172);
        spriteBatch.Draw(_pixelTexture, chatPanel, panelColor);
        spriteBatch.Draw(_pixelTexture, scorePanel, panelColor);
        DrawText(spriteBatch, "LOBBY CHAT", new Vector2(chatPanel.X + 16, chatPanel.Y + 14), accentColor);
        DrawText(spriteBatch, "LEADERBOARD", new Vector2(scorePanel.X + 16, scorePanel.Y + 14), accentColor);
        spriteBatch.Draw(_pixelTexture, new Rectangle(chatPanel.X + 16, chatPanel.Y + 40, chatPanel.Width - 32, 1), mutedColor * 0.35f);
        spriteBatch.Draw(_pixelTexture, new Rectangle(scorePanel.X + 16, scorePanel.Y + 40, scorePanel.Width - 32, 1), mutedColor * 0.35f);

        var input = new Rectangle(chatPanel.X + 12, chatPanel.Bottom - 48, chatPanel.Width - 24, 34);
        var lineCount = Math.Max(0, (input.Y - chatPanel.Y - 51) / 22);
        var lines = _lobbyChat.SelectMany(message => WrapText(message, chatPanel.Width - 32)).TakeLast(lineCount).ToList();
        if (lines.Count == 0)
            DrawText(spriteBatch, "No messages yet", new Vector2(chatPanel.X + 16, chatPanel.Y + 52), mutedColor);
        for (var i = 0; i < lines.Count; i++)
            DrawText(spriteBatch, lines[i], new Vector2(chatPanel.X + 16, chatPanel.Y + 52 + i * 22), Color.White);

        spriteBatch.Draw(_pixelTexture, input, insetColor);
        var visibleInput = _chatInput;
        while (visibleInput.Length > 0 && _hudFont.MeasureString($"> {visibleInput}_").X > input.Width - 20)
            visibleInput = visibleInput[1..];
        var prompt = _typingChat ? $"> {visibleInput}_" : "Enter to chat";
        DrawText(spriteBatch, prompt, new Vector2(input.X + 10, input.Y + 7), _typingChat ? Color.White : mutedColor);
        if (_pendingChatId is not null)
            DrawText(spriteBatch, "Sending...", new Vector2(chatPanel.Right - 100, chatPanel.Y + 14), mutedColor);

        if (_leaderboard.Count == 0)
            DrawText(spriteBatch, "No scores yet", new Vector2(scorePanel.X + 16, scorePanel.Y + 52), mutedColor);
        for (var i = 0; i < _leaderboard.Count; i++)
        {
            var y = scorePanel.Y + 52 + i * 28;
            var rank = $"{i + 1}.";
            var score = _leaderboard[i].Score.ToString();
            var nameX = scorePanel.X + 46;
            var scoreTextWidth = _hudFont.MeasureString(score).X;
            var maxScoreWidth = Math.Max(1, scorePanel.Right - 28 - nameX - _hudFont.MeasureString("M...").X);
            var scoreScale = Math.Min(1f, maxScoreWidth / scoreTextWidth);
            var scoreX = scorePanel.Right - 16 - scoreTextWidth * scoreScale;
            var name = FitText(_leaderboard[i].Name, Math.Max(0, scoreX - nameX - 12));
            DrawText(spriteBatch, rank, new Vector2(scorePanel.X + 16, y), mutedColor);
            DrawText(spriteBatch, name, new Vector2(nameX, y), Color.White);
            DrawText(spriteBatch, score, new Vector2(scoreX, y + _hudFont.LineSpacing * (1 - scoreScale) / 2),
                Color.White, scoreScale);
        }
    }

    private string FitText(string text, float maxWidth)
    {
        if (_hudFont.MeasureString(text).X <= maxWidth)
            return text;
        const string suffix = "...";
        if (_hudFont.MeasureString(suffix).X > maxWidth)
            return "";
        while (text.Length > 0 && _hudFont.MeasureString(text + suffix).X > maxWidth)
            text = text[..^1];
        return text + suffix;
    }

    private IEnumerable<string> WrapText(string text, int maxWidth)
    {
        var line = "";
        foreach (var character in text)
        {
            if (line.Length > 0 && _hudFont.MeasureString(line + character).X > maxWidth)
            {
                var space = line.LastIndexOf(' ');
                if (space > 0)
                {
                    yield return line[..space];
                    line = line[(space + 1)..];
                }
                else
                {
                    yield return line;
                    line = "";
                }
            }
            line += character;
        }
        if (line.Length > 0)
            yield return line;
    }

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
        var width = Math.Min(176, viewport.Width / 3);
        var panel = new Rectangle(viewport.Width - width - 12, 72, width, 42 + _playerScores.Count * 22);
        var mutedColor = new Color(160, 177, 198);
        spriteBatch.Draw(_pixelTexture, panel, new Color(24, 35, 54));
        DrawText(spriteBatch, "SCORES", new Vector2(panel.X + 12, panel.Y + 10), new Color(99, 216, 229));
        var row = 0;
        foreach (var player in _playerScores
                     .OrderByDescending(p => p.Score)
                     .ThenBy(p => p.Id))
        {
            var y = panel.Y + 37 + row * 22;
            var color = player.Alive ? PlayerColor(player.Id) : Color.Gray;
            DrawText(spriteBatch, $"P{player.Id + 1}", new Vector2(panel.X + 12, y), color);
            if (player.Id == _playerId)
                DrawText(spriteBatch, "YOU", new Vector2(panel.X + 52, y), color);
            var score = player.Score.ToString();
            DrawText(spriteBatch, score, new Vector2(panel.Right - 12 - _hudFont.MeasureString(score).X, y), color);
            row++;
        }
        DrawText(spriteBatch, "EDGES WRAP", new Vector2(panel.X + 12, viewport.Height - 32), mutedColor);
    }

    private void DrawText(SpriteBatch spriteBatch, string text, Vector2 position, Color color, float scale = 1f)
    {
        spriteBatch.DrawString(_hudFont, text, position + Vector2.One, Color.Black, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
        spriteBatch.DrawString(_hudFont, text, position, color, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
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
