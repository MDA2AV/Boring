using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Boring.Http;

/// <summary>
/// The answer being built. Its body is buffered, and sent with a Content-Length once the handler's task completes.
/// </summary>
public sealed class HttpResponse : IBufferWriter<byte>
{
    private byte[] _body = [];   // rented while there is a body
    private int _length;
    private List<KeyValuePair<string, string>>? _headers;
    private Utf8JsonWriter? _json;

    public int StatusCode { get; set; } = 200;

    /// <summary>The Content-Type sent, if any.</summary>
    public string? ContentType { get; set; }

    /// <summary>Whether the connection ends after this answer.</summary>
    public bool CloseRequested { get; private set; }

    /// <summary>The body written so far.</summary>
    public ReadOnlySpan<byte> Body => _body.AsSpan(0, _length);

    /// <summary>The header fields added, besides Content-Type and the ones the framework writes.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers => _headers is null ? [] : _headers;

    /// <summary>End the connection after this answer: it goes out with Connection: close.</summary>
    public void CloseConnection() => CloseRequested = true;

    /// <summary>
    /// Adds a header field. Content-Type sets <see cref="ContentType"/>; the framing fields (Content-Length,
    /// Transfer-Encoding, Connection) are the framework's and are refused.
    /// </summary>
    public void AddHeader(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        if (name.AsSpan().IndexOfAny(":\r\n ") >= 0 || value.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException($"Not a valid header field: \"{name}\".", nameof(name));
        }
        if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
        {
            ContentType = value;
            return;
        }
        if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{name} is written by the framework.", nameof(name));
        }
        (_headers ??= []).Add(new(name, value));
    }

    public bool HasHeader(string name) => _headers?.Exists(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? false;

    public void Write(ReadOnlySpan<byte> data)
    {
        data.CopyTo(GetSpan(data.Length));
        _length += data.Length;
    }

    /// <summary>Writes <paramref name="text"/> as UTF-8.</summary>
    public void Write(string text)
    {
        int written = Encoding.UTF8.GetBytes(text, GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length)));
        _length += written;
    }

    /// <summary>Answers with <paramref name="text"/> as text/plain.</summary>
    public void Text(string text, int status = 200)
    {
        StatusCode = status;
        ContentType = "text/plain; charset=utf-8";
        Write(text);
    }

    /// <summary>Answers with <paramref name="body"/> as <paramref name="contentType"/>.</summary>
    public void Bytes(ReadOnlySpan<byte> body, string contentType, int status = 200)
    {
        StatusCode = status;
        ContentType = contentType;
        Write(body);
    }

    /// <summary>Answers with <paramref name="value"/> serialized by System.Text.Json.</summary>
    public void Json<T>(T value, JsonTypeInfo<T> typeInfo, int status = 200)
    {
        StatusCode = status;
        ContentType = "application/json";
        Utf8JsonWriter writer = JsonWriter();
        JsonSerializer.Serialize(writer, value, typeInfo);
        writer.Flush();
    }

    /// <summary>Answers with a JSON document.</summary>
    public void Json(JsonNode? node, int status = 200)
    {
        StatusCode = status;
        ContentType = "application/json";
        Utf8JsonWriter writer = JsonWriter();
        if (node is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            node.WriteTo(writer);
        }
        writer.Flush();
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _body.Length - _length);
        _length += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return _body.AsMemory(_length);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return _body.AsSpan(_length);
    }

    /// <summary>Takes <paramref name="rented"/> as the body, as compression does; the old one goes back to the pool.</summary>
    internal void ReplaceBody(byte[] rented, int length)
    {
        ReturnBody();
        _body = rented;
        _length = length;
    }

    /// <summary>Drops what a failed handler wrote, for an error answer in its place.</summary>
    internal void Discard()
    {
        ReturnBody();
        _headers?.Clear();
        ContentType = null;
    }

    /// <summary>Ready for the next request; the body goes back to the pool, so an idle connection holds none.</summary>
    internal void Reset()
    {
        ReturnBody();
        _headers?.Clear();
        StatusCode = 200;
        ContentType = null;
        CloseRequested = false;
    }

    private Utf8JsonWriter JsonWriter()
    {
        if (_json is null)
        {
            _json = new Utf8JsonWriter(this);
        }
        else
        {
            _json.Reset(this);
        }
        return _json;
    }

    private void Reserve(int sizeHint)
    {
        int needed = Math.Max(sizeHint, 1);
        if (_body.Length - _length >= needed)
        {
            return;
        }

        byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(_length + needed, Math.Max(_body.Length * 2, 512)));
        _body.AsSpan(0, _length).CopyTo(larger);
        if (_body.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_body);
        }
        _body = larger;
    }

    private void ReturnBody()
    {
        if (_body.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_body);
        }
        _body = [];
        _length = 0;
    }
}
