using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using nkast.Aether.Physics2D.Dynamics;

namespace game_client;

public class Game1 : Game
{
    private World _physicsWorld;

    private readonly System.Collections.Generic.List<nkast.Aether.Physics2D.Dynamics.Body> _playerBodies = [];
    private readonly System.Collections.Generic.List<nkast.Aether.Physics2D.Dynamics.Body> _spaceRockBodies = [];
    private readonly System.Collections.Generic.List<nkast.Aether.Physics2D.Dynamics.Body> _shotBodies = [];
    const float WORLD_WIDTH = 100f;
    const float WORLD_HEIGHT = 100f;
    const float MIN_SHOT_SCREEN_RADIUS = 2.5f;

    private GraphicsDeviceManager _graphics;
    private SpriteBatch _spriteBatch;

    private Texture2D _pixelTexture;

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

    public Game1(IPEndPoint lobbyEndpoint, IPEndPoint gameEndpoint, byte[] clientId)
    {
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
                        var isLocalPlayer = ReferenceEquals(body, _playerBodies.ElementAtOrDefault(_playerId));
                        if (isLocalPlayer)
                        {
                            DrawLine(_spriteBatch, v1, v2, Color.DarkCyan, 7f);
                            DrawLine(_spriteBatch, v1, v2, Color.Cyan, 3f);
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
            var playerCount = state[1];
            var spaceRockCount = state[2];
            var shotCount = state[3];
            var expectedLength = 8 + playerCount * 30 + spaceRockCount * 16 + shotCount * 18;
            if (state.Length < expectedLength)
            {
                return;
            }
            var serverMillis = BinaryPrimitives.ReadUInt32LittleEndian(state.Slice(4));

            // Option A: Full override (simple, but janky)
            _localState = state.ToArray();
            var rankings = new List<(byte Id, ushort Score, uint SurvivalMs)>();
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

            while (_spaceRockBodies.Count < spaceRockCount)
            {
                _spaceRockBodies.Add(_physicsWorld.CreateRectangle(4f, 4f, 1f, Vector2.Zero, 0, BodyType.Dynamic));
            }
            for(int i = 0; i < spaceRockCount; ++i) {
                // space rock
                var offset = 8 + playerCount * 30 + i * 16;
                var x = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset));
                var y = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 4));
                var pos = new Vector2(x, y);
                var rotation = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 8));
                var size = BinaryPrimitives.ReadSingleLittleEndian(_localState.AsSpan(offset + 12));

                var body = _spaceRockBodies[i];
                var currentShape = body.FixtureList[0].Shape;
                if (currentShape is nkast.Aether.Physics2D.Collision.Shapes.PolygonShape polygon &&
                    MathF.Abs(polygon.Vertices.Max(v => v.X) - polygon.Vertices.Min(v => v.X) - size) > 0.01f)
                {
                    body.Remove(body.FixtureList[0]);
                    body.CreateFixture(new nkast.Aether.Physics2D.Collision.Shapes.PolygonShape(
                        new nkast.Aether.Physics2D.Common.Vertices
                        {
                            new Vector2(-size / 2, -size / 2),
                            new Vector2(size / 2, -size / 2),
                            new Vector2(size / 2, size / 2),
                            new Vector2(-size / 2, size / 2)
                        },
                        1f));
                }
                body.Position = pos;
                body.Rotation = rotation;
                body.Enabled = true;
            }
            for (var i = spaceRockCount; i < _spaceRockBodies.Count; i++)
            {
                _spaceRockBodies[i].Enabled = false;
            }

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
            }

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
}
