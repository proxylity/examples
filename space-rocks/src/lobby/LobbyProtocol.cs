#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SpaceRocks;

internal static class LobbyProtocol
{
    public const byte Update = 0x01;
    public const byte Lobby = 0x81;
    public const byte Assignment = 0x82;
    const byte Version = 1;
    const byte Ready = 1;
    const byte Rejoin = 2;
    const byte ChatPresent = 4;
    const byte ChatAcknowledged = 1;
    const int IdLength = 16;
    const int MaxNameLength = 16;
    const int MaxChatLength = 80;
    const int MaxEntries = 5;

    public static byte[] WriteUpdate(byte[] clientId, string name, bool ready, bool rejoin,
        uint gameId, long sequence, Guid? chatId, string? chatText)
    {
        if (clientId.Length != IdLength || (chatId is null) != (chatText is null))
            throw new ArgumentException("Invalid lobby update.");

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII);
        writer.Write(Update);
        writer.Write(Version);
        writer.Write((byte)((ready ? Ready : 0) | (rejoin ? Rejoin : 0) | (chatId.HasValue ? ChatPresent : 0)));
        writer.Write(clientId);
        writer.Write(sequence);
        writer.Write(gameId);
        WriteText(writer, name, MaxNameLength);
        if (chatId is Guid id)
        {
            writer.Write(id.ToByteArray(bigEndian: true));
            WriteText(writer, chatText!, MaxChatLength);
        }
        return stream.ToArray();
    }

    public static bool TryReadUpdate(byte[] data,
        out (byte[] ClientId, string Name, bool Ready, bool Rejoin, uint GameId, long Sequence, Guid? ChatId, string? ChatText) update)
    {
        update = default;
        if (data.Length > 145)
            return false;
        try
        {
            using var reader = Reader(data);
            CheckHeader(reader, Update);
            var flags = reader.ReadByte();
            if ((flags & ~(Ready | Rejoin | ChatPresent)) != 0)
                return false;
            var clientId = ReadBytes(reader, IdLength);
            var sequence = reader.ReadInt64();
            var gameId = reader.ReadUInt32();
            var name = ReadText(reader, MaxNameLength);
            Guid? chatId = null;
            string? chatText = null;
            if ((flags & ChatPresent) != 0)
            {
                chatId = new Guid(ReadBytes(reader, IdLength), bigEndian: true);
                chatText = ReadText(reader, MaxChatLength);
            }
            if (!AtEnd(reader))
                return false;
            update = (clientId, name, (flags & Ready) != 0, (flags & Rejoin) != 0, gameId, sequence, chatId, chatText);
            return true;
        }
        catch (EndOfStreamException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    public static byte[] WriteLobby(long sequence, byte readyCount, uint waitSeconds, Guid? chatAck,
        IReadOnlyList<(string Name, string Text)> chat, IReadOnlyList<(string Name, long Score)> leaderboard)
    {
        if (readyCount > 10 || waitSeconds > int.MaxValue || chat.Count > MaxEntries || leaderboard.Count > MaxEntries)
            throw new ArgumentException("Invalid lobby status.");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII);
        writer.Write(Lobby);
        writer.Write(Version);
        writer.Write(sequence);
        writer.Write(readyCount);
        writer.Write(waitSeconds);
        writer.Write(chatAck.HasValue ? ChatAcknowledged : (byte)0);
        if (chatAck is Guid id)
            writer.Write(id.ToByteArray(bigEndian: true));
        writer.Write((byte)chat.Count);
        foreach (var (name, text) in chat)
        {
            WriteText(writer, name, MaxNameLength);
            WriteText(writer, text, MaxChatLength);
        }
        writer.Write((byte)leaderboard.Count);
        foreach (var (name, score) in leaderboard)
        {
            WriteText(writer, name, MaxNameLength);
            writer.Write(score);
        }
        return stream.ToArray();
    }

    public static bool TryReadLobby(byte[] data,
        out (long Sequence, byte ReadyCount, uint WaitSeconds, Guid? ChatAck,
            List<(string Name, string Text)> Chat, List<(string Name, long Score)> Leaderboard) lobby)
    {
        lobby = default;
        if (data.Length > 649)
            return false;
        try
        {
            using var reader = Reader(data);
            CheckHeader(reader, Lobby);
            var sequence = reader.ReadInt64();
            var readyCount = reader.ReadByte();
            var waitSeconds = reader.ReadUInt32();
            var flags = reader.ReadByte();
            if (readyCount > 10 || waitSeconds > int.MaxValue || (flags & ~ChatAcknowledged) != 0)
                return false;
            Guid? ack = (flags & ChatAcknowledged) != 0
                ? new Guid(ReadBytes(reader, IdLength), bigEndian: true) : null;
            var chatCount = reader.ReadByte();
            if (chatCount > MaxEntries)
                return false;
            var chat = new List<(string Name, string Text)>(chatCount);
            for (var i = 0; i < chatCount; i++)
                chat.Add((ReadText(reader, MaxNameLength), ReadText(reader, MaxChatLength)));
            var scoreCount = reader.ReadByte();
            if (scoreCount > MaxEntries)
                return false;
            var scores = new List<(string Name, long Score)>(scoreCount);
            for (var i = 0; i < scoreCount; i++)
                scores.Add((ReadText(reader, MaxNameLength), reader.ReadInt64()));
            if (!AtEnd(reader))
                return false;
            lobby = (sequence, readyCount, waitSeconds, ack, chat, scores);
            return true;
        }
        catch (EndOfStreamException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    public static byte[] WriteAssignment(long sequence, uint gameId, byte playerId, byte[] token)
    {
        if (token.Length != IdLength || playerId >= 10)
            throw new ArgumentException("Invalid game assignment.");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII);
        writer.Write(Assignment);
        writer.Write(Version);
        writer.Write(sequence);
        writer.Write(gameId);
        writer.Write(playerId);
        writer.Write(token);
        return stream.ToArray();
    }

    public static bool TryReadAssignment(byte[] data,
        out (long Sequence, uint GameId, byte PlayerId, byte[] Token) assignment)
    {
        assignment = default;
        if (data.Length != 31)
            return false;
        try
        {
            using var reader = Reader(data);
            CheckHeader(reader, Assignment);
            var sequence = reader.ReadInt64();
            var gameId = reader.ReadUInt32();
            var playerId = reader.ReadByte();
            if (playerId >= 10)
                return false;
            assignment = (sequence, gameId, playerId, ReadBytes(reader, IdLength));
            return true;
        }
        catch (EndOfStreamException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    static BinaryReader Reader(byte[] data) => new(new MemoryStream(data, writable: false), Encoding.ASCII);
    static bool AtEnd(BinaryReader reader) => reader.BaseStream.Position == reader.BaseStream.Length;

    static void CheckHeader(BinaryReader reader, byte type)
    {
        if (reader.ReadByte() != type || reader.ReadByte() != Version)
            throw new InvalidDataException("Invalid lobby packet header.");
    }

    static byte[] ReadBytes(BinaryReader reader, int length)
    {
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException();
        return bytes;
    }

    static string ReadText(BinaryReader reader, int limit)
    {
        var length = reader.ReadByte();
        if (length == 0 || length > limit)
            throw new InvalidDataException("Invalid lobby text length.");
        var bytes = ReadBytes(reader, length);
        var hasNonSpace = false;
        foreach (var b in bytes)
        {
            if (b < ' ' || b > '~')
                throw new InvalidDataException("Invalid lobby text.");
            hasNonSpace |= b != ' ';
        }
        if (!hasNonSpace)
            throw new InvalidDataException("Empty lobby text.");
        return Encoding.ASCII.GetString(bytes);
    }

    static void WriteText(BinaryWriter writer, string text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit)
            throw new ArgumentException("Invalid lobby text.");
        foreach (var c in text)
            if (c < ' ' || c > '~')
                throw new ArgumentException("Invalid lobby text.");
        writer.Write((byte)text.Length);
        writer.Write(Encoding.ASCII.GetBytes(text));
    }
}
