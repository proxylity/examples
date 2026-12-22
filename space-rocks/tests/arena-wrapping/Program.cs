using System.Reflection;
using game_client;
using Microsoft.Xna.Framework;

var method = typeof(SpaceRocksGame).GetMethod("GetWrapOffsets", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Wrap rendering helper not found.");
var getOffsets = method.CreateDelegate<WrapOffsets>();

Check(new(10, 10), new(20, 20), [new(0, 0)]);
Check(new(-1, 40), new(1, 60), [new(0, 0), new(100, 0)]);
Check(new(99, 40), new(101, 60), [new(0, 0), new(-100, 0)]);
Check(new(40, -1), new(60, 1), [new(0, 0), new(0, 100)]);
Check(new(40, 99), new(60, 101), [new(0, 0), new(0, -100)]);
Check(new(-1, -1), new(1, 1), [new(0, 0), new(100, 0), new(0, 100), new(100, 100)]);
Check(new(99, -1), new(101, 1), [new(0, 0), new(-100, 0), new(0, 100), new(-100, 100)]);
Check(new(-1, 99), new(1, 101), [new(0, 0), new(100, 0), new(0, -100), new(100, -100)]);
Check(new(99, 99), new(101, 101), [new(0, 0), new(-100, 0), new(0, -100), new(-100, -100)]);
Check(new(0, 0), new(100, 100), [new(0, 0)]);
Check(new(-2, 20), new(-1, 21), [new(0, 0), new(100, 0)]);
Check(new(-1, -1), new(101, 101),
    [new(-100, -100), new(-100, 0), new(-100, 100), new(0, -100), new(0, 0),
     new(0, 100), new(100, -100), new(100, 0), new(100, 100)]);
Console.WriteLine("All arena wrapping checks passed.");

void Check(Vector2 min, Vector2 max, Vector2[] expected)
{
    Span<Vector2> offsets = stackalloc Vector2[9];
    var count = getOffsets(min, max, offsets);
    if (count != expected.Length || !offsets[..count].ToArray().ToHashSet().SetEquals(expected))
        throw new InvalidOperationException($"Unexpected wrap copies for {min} to {max}.");
}

delegate int WrapOffsets(Vector2 min, Vector2 max, Span<Vector2> offsets);
