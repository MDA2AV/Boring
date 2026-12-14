using System.Buffers.Text;

namespace Boring.Http;

/// <summary>The parameters the matched route captured from the path, as sent: <see cref="GetString"/> decodes them.</summary>
public sealed class RouteValues
{
    private ReadOnlyMemory<byte> _path;

    internal RouteValues(int capacity) => Captures = new (int, int)[capacity];

    internal (int Start, int Length)[] Captures { get; }

    internal Route? Route { get; set; }

    /// <summary>The pattern of the route that matched, as it was mapped.</summary>
    public string? Pattern => Route?.Pattern;

    /// <summary>How many parameters the route has.</summary>
    public int Count => Route?.ParameterNames.Length ?? 0;

    internal void Reset(ReadOnlyMemory<byte> path)
    {
        _path = path;
        Route = null;
    }

    /// <summary>The parameter's bytes as they came in the path, percent-escapes included.</summary>
    public bool TryGet(string name, out ReadOnlySpan<byte> raw)
    {
        string[]? names = Route?.ParameterNames;
        if (names is not null)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i] == name)
                {
                    (int start, int length) = Captures[i];
                    raw = _path.Span.Slice(start, length);
                    return true;
                }
            }
        }
        raw = default;
        return false;
    }

    /// <summary>The parameter decoded, or null when the route has none of that name.</summary>
    public string? GetString(string name) => TryGet(name, out ReadOnlySpan<byte> raw) ? Percent.Decode(raw, plusAsSpace: false) : null;

    public bool TryGetInt32(string name, out int value)
    {
        value = 0;
        return TryGet(name, out ReadOnlySpan<byte> raw) && Utf8Parser.TryParse(raw, out value, out int used) && used == raw.Length;
    }

    public bool TryGetInt64(string name, out long value)
    {
        value = 0;
        return TryGet(name, out ReadOnlySpan<byte> raw) && Utf8Parser.TryParse(raw, out value, out int used) && used == raw.Length;
    }
}
