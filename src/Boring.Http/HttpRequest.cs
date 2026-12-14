using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Glyph11.Protocol;

namespace Boring.Http;

/// <summary>
/// The request being served, parsed by Glyph11. What it holds points into the connection's buffers and is only valid
/// until the handler's task completes: copy out what has to outlive it.
/// </summary>
public sealed class HttpRequest
{
    internal readonly BinaryRequest Parsed = new();
    private string? _path;

    internal HttpRequest(int routeParameters) => RouteValues = new RouteValues(routeParameters);

    /// <summary>The method, as sent.</summary>
    public string Method => Parsed.Method.Span switch
    {
        var m when m.SequenceEqual("GET"u8) => "GET",
        var m when m.SequenceEqual("POST"u8) => "POST",
        var m when m.SequenceEqual("PUT"u8) => "PUT",
        var m when m.SequenceEqual("DELETE"u8) => "DELETE",
        var m when m.SequenceEqual("PATCH"u8) => "PATCH",
        var m when m.SequenceEqual("HEAD"u8) => "HEAD",
        var m => Encoding.ASCII.GetString(m),
    };

    public ReadOnlySpan<byte> MethodBytes => Parsed.Method.Span;

    /// <summary>The path as sent, without the query string, percent-escapes included.</summary>
    public ReadOnlySpan<byte> RawPath => Parsed.Path.Span;

    /// <summary>The path, decoded.</summary>
    public string Path => _path ??= Percent.Decode(RawPath, plusAsSpace: false);

    public QueryCollection Query => new(Parsed.QueryParameters);

    public HeaderCollection Headers => new(Parsed.Headers);

    /// <summary>What the matched route captured.</summary>
    public RouteValues RouteValues { get; }

    /// <summary>The whole body, decoded from chunked if it came so; empty when there is none.</summary>
    public ReadOnlyMemory<byte> Body { get; internal set; }

    public bool IsHttp10 { get; internal set; }

    public string? ContentType => Headers.GetString("Content-Type");

    public string BodyAsString() => Encoding.UTF8.GetString(Body.Span);

    /// <summary>The body as <typeparamref name="T"/>; a body that isn't valid JSON for it is a 400.</summary>
    public T? ReadJson<T>(JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(Body.Span, typeInfo);
        }
        catch (JsonException e)
        {
            throw new HttpStatusException(400, "The body is not valid JSON.", e);
        }
    }

    /// <summary>The body as a JSON document to read and change; a body that isn't JSON is a 400.</summary>
    public JsonNode? ReadJsonNode()
    {
        try
        {
            return JsonNode.Parse(Body.Span);
        }
        catch (JsonException e)
        {
            throw new HttpStatusException(400, "The body is not valid JSON.", e);
        }
    }

    internal void Reset()
    {
        _path = null;
        Body = default;
        IsHttp10 = false;
    }
}

/// <summary>The request's header fields. Names compare without case; values are as sent.</summary>
public readonly struct HeaderCollection
{
    private readonly KeyValueList _list;

    internal HeaderCollection(KeyValueList list) => _list = list;

    public int Count => _list.Count;

    public KeyValuePair<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> this[int index] => _list[index];

    public bool TryGet(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        foreach (KeyValuePair<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> field in _list.AsSpan())
        {
            if (Ascii.EqualsIgnoreCase(field.Key.Span, name))
            {
                value = field.Value.Span;
                return true;
            }
        }
        value = default;
        return false;
    }

    public bool TryGet(string name, out ReadOnlySpan<byte> value)
    {
        foreach (KeyValuePair<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> field in _list.AsSpan())
        {
            if (Ascii.EqualsIgnoreCase(field.Key.Span, name))
            {
                value = field.Value.Span;
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>The first field of that name, or empty.</summary>
    public ReadOnlySpan<byte> Get(ReadOnlySpan<byte> name) => TryGet(name, out ReadOnlySpan<byte> value) ? value : default;

    public string? GetString(string name) => TryGet(name, out ReadOnlySpan<byte> value) ? Encoding.Latin1.GetString(value) : null;

    public bool Contains(string name) => TryGet(name, out _);

    public ReadOnlySpan<KeyValuePair<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>>.Enumerator GetEnumerator() => _list.AsSpan().GetEnumerator();
}

/// <summary>The query string's parameters, in order. Names compare exactly; <see cref="GetString"/> decodes the value.</summary>
public readonly struct QueryCollection
{
    private readonly KeyValueList _list;

    internal QueryCollection(KeyValueList list) => _list = list;

    public int Count => _list.Count;

    public KeyValuePair<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> this[int index] => _list[index];

    /// <summary>The first parameter of that name, as sent.</summary>
    public bool TryGet(string name, out ReadOnlySpan<byte> raw)
    {
        foreach (KeyValuePair<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> parameter in _list.AsSpan())
        {
            if (Ascii.Equals(parameter.Key.Span, name))
            {
                raw = parameter.Value.Span;
                return true;
            }
        }
        raw = default;
        return false;
    }

    public string? GetString(string name) => TryGet(name, out ReadOnlySpan<byte> raw) ? Percent.Decode(raw, plusAsSpace: true) : null;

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

    public ReadOnlySpan<KeyValuePair<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>>.Enumerator GetEnumerator() => _list.AsSpan().GetEnumerator();
}

/// <summary>Thrown by a handler, or by the request's readers, to answer with <see cref="StatusCode"/> instead of a 500.</summary>
public sealed class HttpStatusException(int statusCode, string? message = null, Exception? inner = null)
    : Exception(message ?? $"HTTP {statusCode}", inner)
{
    public int StatusCode { get; } = statusCode;
}
