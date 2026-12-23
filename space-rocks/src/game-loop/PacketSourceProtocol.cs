using System.Text.Json.Serialization;

namespace game_loop;

public sealed record OutboundRemote(string Address, int Port);
public sealed record OutboundMessage(OutboundRemote Remote, string Formatter, string Data);
public sealed record OutboundEnvelope(List<OutboundMessage> Messages);

[JsonSerializable(typeof(OutboundEnvelope))]
public partial class PacketSourceJsonContext : JsonSerializerContext;
