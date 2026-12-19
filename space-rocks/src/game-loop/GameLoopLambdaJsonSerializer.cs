[System.Text.Json.Serialization.JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DateTime))]

public partial class GameLoopLambdaJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }

public class GameLoopLambdaJsonSerializer : Amazon.Lambda.Core.ILambdaSerializer
{
    public void Serialize<T>(T value, Stream stream)
    {
        using var writer = new System.Text.Json.Utf8JsonWriter(stream);
        System.Text.Json.JsonSerializer.Serialize(writer, value, typeof(T), GameLoopLambdaJsonContext.Default);
    }

    public T Deserialize<T>(Stream stream)
    {
        return System.Text.Json.JsonSerializer.Deserialize(stream, typeof(T), GameLoopLambdaJsonContext.Default) is T result
            ? result
            : throw new System.Text.Json.JsonException($"Unable to deserialize {typeof(T).Name}");
    }
}