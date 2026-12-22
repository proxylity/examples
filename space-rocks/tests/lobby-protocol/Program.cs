using System.Buffers.Binary;
using SpaceRocks;

var clientId = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
var chatId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
var update = LobbyProtocol.WriteUpdate(clientId, "Pilot", true, true, 0x12345678, 42, chatId, "Hello");
Check(update[0] == 0x01 && update[1] == 1 && update[2] == 7 &&
      update.AsSpan(3, 16).SequenceEqual(clientId) &&
      BinaryPrimitives.ReadInt64LittleEndian(update.AsSpan(19)) == 42 &&
      BinaryPrimitives.ReadUInt32LittleEndian(update.AsSpan(27)) == 0x12345678 &&
      update.AsSpan(37, 16).SequenceEqual(Convert.FromHexString("00112233445566778899AABBCCDDEEFF")),
    "update wire format");
Check(LobbyProtocol.TryReadUpdate(update, out var decoded) &&
      decoded.ClientId.SequenceEqual(clientId) && decoded.Name == "Pilot" && decoded.Ready && decoded.Rejoin &&
      decoded.Sequence == 42 && decoded.GameId == 0x12345678 && decoded.ChatId == chatId && decoded.ChatText == "Hello",
    "update round trip");
var plain = LobbyProtocol.WriteUpdate(clientId, "Pilot", false, false, 0, 43, null, null);
Check(LobbyProtocol.TryReadUpdate(plain, out decoded) && !decoded.Ready && !decoded.Rejoin && decoded.ChatId is null,
    "update without chat");

var chat = Enumerable.Repeat((Name: new string('N', 16), Text: new string('T', 80)), 5).ToArray();
var scores = Enumerable.Repeat((Name: new string('S', 16), Score: long.MaxValue), 5).ToArray();
var lobby = LobbyProtocol.WriteLobby(44, 10, 123, chatId, chat, scores);
Check(lobby.Length == 649 && lobby[0] == 0x81 && lobby[1] == 1 &&
      BinaryPrimitives.ReadInt64LittleEndian(lobby.AsSpan(2)) == 44 &&
      lobby[10] == 10 && BinaryPrimitives.ReadUInt32LittleEndian(lobby.AsSpan(11)) == 123 &&
      lobby[15] == 1 && lobby.AsSpan(16, 16).SequenceEqual(Convert.FromHexString("00112233445566778899AABBCCDDEEFF")),
    "maximum lobby packet and wire format");
Check(LobbyProtocol.TryReadLobby(lobby, out var status) && status.Sequence == 44 && status.ReadyCount == 10 &&
      status.WaitSeconds == 123 && status.ChatAck == chatId && status.Chat.SequenceEqual(chat) &&
      status.Leaderboard.SequenceEqual(scores), "lobby status round trip");
var emptyLobby = LobbyProtocol.WriteLobby(45, 0, 0, null, [], []);
Check(LobbyProtocol.TryReadLobby(emptyLobby, out status) && status.ChatAck is null &&
      status.Chat.Count == 0 && status.Leaderboard.Count == 0, "empty lobby status");

var assignment = LobbyProtocol.WriteAssignment(46, 0x12345678, 9, clientId);
Check(assignment.Length == 31 && assignment[0] == 0x82 && assignment[1] == 1 &&
      BinaryPrimitives.ReadInt64LittleEndian(assignment.AsSpan(2)) == 46 &&
      BinaryPrimitives.ReadUInt32LittleEndian(assignment.AsSpan(10)) == 0x12345678 &&
      assignment[14] == 9 && assignment.AsSpan(15).SequenceEqual(clientId), "assignment wire format");
Check(LobbyProtocol.TryReadAssignment(assignment, out var assigned) && assigned.Sequence == 46 &&
      assigned.GameId == 0x12345678 && assigned.PlayerId == 9 && assigned.Token.SequenceEqual(clientId),
    "assignment round trip");

for (var length = 0; length < update.Length; length++)
    Check(!LobbyProtocol.TryReadUpdate(update[..length], out _), $"truncated update at {length}");
for (var length = 0; length < lobby.Length; length++)
    Check(!LobbyProtocol.TryReadLobby(lobby[..length], out _), $"truncated lobby at {length}");
for (var length = 0; length < assignment.Length; length++)
    Check(!LobbyProtocol.TryReadAssignment(assignment[..length], out _), $"truncated assignment at {length}");
Check(!LobbyProtocol.TryReadUpdate([.. update, 0], out _) &&
      !LobbyProtocol.TryReadLobby([.. lobby, 0], out _) &&
      !LobbyProtocol.TryReadAssignment([.. assignment, 0], out _), "trailing bytes rejected");
var invalid = (byte[])update.Clone();
invalid[1] = 2;
Check(!LobbyProtocol.TryReadUpdate(invalid, out _), "unknown version rejected");
invalid = (byte[])update.Clone();
invalid[2] |= 0x80;
Check(!LobbyProtocol.TryReadUpdate(invalid, out _), "unknown flags rejected");
invalid = (byte[])update.Clone();
invalid[32] = 0x80;
Check(!LobbyProtocol.TryReadUpdate(invalid, out _), "non-ASCII text rejected");
invalid = (byte[])lobby.Clone();
invalid[32] = 6;
Check(!LobbyProtocol.TryReadLobby(invalid, out _), "excess chat entries rejected");

var maxUpdate = LobbyProtocol.WriteUpdate(clientId, new string('N', 16), true, false, 0, 47, chatId, new string('M', 80));
Check(maxUpdate.Length == 145 && LobbyProtocol.TryReadUpdate(maxUpdate, out _), "maximum update size");
Console.WriteLine("All lobby protocol checks passed.");

static void Check(bool success, string description)
{
    if (!success)
        throw new InvalidOperationException($"Failed: {description}");
}
