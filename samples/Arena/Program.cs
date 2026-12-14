using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Boring.Http;
using Boring.Tls;

// ─────────────────────────────────────────────────────────────────────────────────────────────
//  arena - the HttpArena entry's app, on Boring.Http: the HTTP/1.1 profiles' endpoints.
//
//      BORING_PORT=18093 BORING_TLS_PORT=18443 DATASET_PATH=<HttpArena>/data/dataset.json \
//          dotnet run -c Release --project samples/Arena
//
//  Knobs, from the environment:
//      BORING_PORT              8080
//      BORING_TLS_PORT          8081, served when the certificate is there
//      BORING_REACTORS          the framework's default: one per 16 cores
//      TLS_CERT / TLS_KEY       /certs/server.crt, /certs/server.key
//      DATASET_PATH             /data/dataset.json
// ─────────────────────────────────────────────────────────────────────────────────────────────

string certificate = Environment.GetEnvironmentVariable("TLS_CERT") ?? "/certs/server.crt";
string key = Environment.GetEnvironmentVariable("TLS_KEY") ?? "/certs/server.key";
bool tls = File.Exists(certificate) && File.Exists(key);
DatasetItem[] dataset = Dataset.Load(Environment.GetEnvironmentVariable("DATASET_PATH") ?? "/data/dataset.json");

ushort port = (ushort)Env("BORING_PORT", 8080);
ushort tlsPort = (ushort)Env("BORING_TLS_PORT", 8081);
var app = new HttpApp(new HttpOptions
{
    ReactorCount = Env("BORING_REACTORS", new HttpOptions().ReactorCount),
    Port = port,
    TlsPort = tls ? tlsPort : null,
    Tls = tls ? new TlsOptions { CertificatePath = certificate, KeyPath = key } : null,
});

app.UseCompression();

// baseline, limited-conn, uneven-con, latency, connections: a + b, plus the body's number on a POST.
app.MapGet("/baseline11", Sum);
app.MapPost("/baseline11", Sum);

// json-comp and json-tls: the first count items, each with its total for the multiplier.
app.MapGet("/json/{count}", ctx =>
{
    if (!ctx.Request.RouteValues.TryGetInt32("count", out int count) || count < 0)
    {
        ctx.Response.Text("count is a whole number", 400);
        return;
    }
    long m = ctx.Request.Query.TryGetInt64("m", out long multiplier) ? multiplier : 1;
    count = Math.Min(count, dataset.Length);

    var items = new ResponseItem[count];
    for (int i = 0; i < count; i++)
    {
        DatasetItem item = dataset[i];
        items[i] = new ResponseItem(item.Id, item.Name, item.Category, item.Price, item.Quantity, item.Active, item.Tags,
            item.Rating, (long)item.Price * item.Quantity * m);
    }
    ctx.Response.Json(new JsonResponse(items, count), ArenaJson.Default.JsonResponse);
});

// json: the posted document with every array reversed, then rotated right by k.
app.MapPost("/json", ctx =>
{
    if (!ctx.Request.Query.TryGetInt64("k", out long k) || k < 0)
    {
        ctx.Response.Text("k is a whole number", 400);
        return;
    }
    JsonNode? document = ctx.Request.ReadJsonNode();
    Reorder(document, k);
    ctx.Response.Json(document);
});

// async: answer after the delay the path names.
app.MapGet("/delay/{ms}", async ctx =>
{
    if (!ctx.Request.RouteValues.TryGetInt32("ms", out int ms) || ms < 0)
    {
        ctx.Response.Text("ms is a whole number", 400);
        return;
    }
    await Task.Delay(ms);
    ctx.Response.Text(ms.ToString());
});

// 8gbit: the body back as it came.
app.MapPost("/echo", ctx => ctx.Response.Bytes(ctx.Request.Body.Span, "application/octet-stream"));

Console.WriteLine($"[boring arena] :{port}{(tls ? $" and :{tlsPort} over TLS" : " (no certificate, no TLS)")}, " +
                  $"{app.Options.ReactorCount} reactor(s), {dataset.Length} dataset items");
app.Run();

static void Sum(HttpContext ctx)
{
    QueryCollection query = ctx.Request.Query;
    if (!query.TryGetInt64("a", out long a) || !query.TryGetInt64("b", out long b))
    {
        ctx.Response.Text("a and b are whole numbers", 400);
        return;
    }

    long sum = a + b;
    ReadOnlySpan<byte> body = ctx.Request.Body.Span.Trim(" \t\r\n"u8);
    if (!body.IsEmpty)
    {
        if (!Utf8Parser.TryParse(body, out long value, out int used) || used != body.Length)
        {
            ctx.Response.Text("the body is a whole number", 400);
            return;
        }
        sum += value;
    }
    ctx.Response.Text(sum.ToString());
}

static void Reorder(JsonNode? node, long k)
{
    switch (node)
    {
        case JsonObject obj:
            foreach (KeyValuePair<string, JsonNode?> member in obj)
            {
                Reorder(member.Value, k);
            }
            break;

        case JsonArray array:
            foreach (JsonNode? element in array)
            {
                Reorder(element, k);
            }
            int n = array.Count;
            if (n < 2)
            {
                break;
            }
            // Reversed, then rotated right by k: the element at i lands at (n - 1 - i + k) mod n.
            var moved = new JsonNode?[n];
            int shift = (int)(k % n);
            for (int i = 0; i < n; i++)
            {
                moved[(n - 1 - i + shift) % n] = array[i];
            }
            array.Clear();
            foreach (JsonNode? element in moved)
            {
                array.Add(element);
            }
            break;
    }
}

static int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;

internal static class Dataset
{
    public static DatasetItem[] Load(string path)
    {
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"[boring arena] no dataset at {path}: /json/{{count}} answers with no items");
            return [];
        }
        using FileStream file = File.OpenRead(path);
        return JsonSerializer.Deserialize(file, ArenaJson.Default.DatasetItemArray) ?? [];
    }
}

internal sealed record Rating(int Score, int Count);

internal sealed record DatasetItem(int Id, string Name, string Category, int Price, int Quantity, bool Active, string[] Tags, Rating Rating);

internal sealed record ResponseItem(int Id, string Name, string Category, int Price, int Quantity, bool Active, string[] Tags,
    Rating Rating, long Total);

internal sealed record JsonResponse(ResponseItem[] Items, int Count);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DatasetItem[]))]
[JsonSerializable(typeof(JsonResponse))]
internal sealed partial class ArenaJson : JsonSerializerContext;
