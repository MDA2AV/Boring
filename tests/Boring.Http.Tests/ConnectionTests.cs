using System.Diagnostics;
using System.Text;

namespace Boring.Http.Tests;

internal static class ConnectionTests
{
    public static void Register(Runner runner)
    {
        runner.Test("connections: 200 requests in one write come back in order", () =>
        {
            HttpApp app = Apps.Start(a => a.MapGet("/n/{n}", ctx => ctx.Response.Text(ctx.Request.RouteValues.GetString("n")!)));
            using Http http = Http.Connect(app);
            var batch = new StringBuilder();
            for (int i = 0; i < 200; i++)
            {
                batch.Append($"GET /n/{i} HTTP/1.1\r\nHost: test\r\n\r\n");
            }
            http.Send(batch.ToString());
            for (int i = 0; i < 200; i++)
            {
                Check.Equal(i.ToString(), http.Read().Text, $"answer {i}");
            }
        });

        runner.Test("connections: a handler that waits keeps the order, and the answers before it go out while it waits", () =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            HttpApp app = Apps.Start(a =>
            {
                a.MapGet("/fast", ctx => ctx.Response.Text("fast"));
                a.MapGet("/slow", async ctx =>
                {
                    await release.Task;
                    ctx.Response.Text("slow");
                });
            });
            using Http http = Http.Connect(app);
            http.Send("GET /fast HTTP/1.1\r\nHost: test\r\n\r\nGET /slow HTTP/1.1\r\nHost: test\r\n\r\nGET /fast HTTP/1.1\r\nHost: test\r\n\r\n");
            Check.Equal("fast", http.Read().Text, "the first answer, while the second waits");
            release.SetResult();
            Check.Equal("slow", http.Read().Text, "the second");
            Check.Equal("fast", http.Read().Text, "the third");
        });

        runner.Test("connections: Connection: close ends it after the answer, and HTTP/1.0 ends it unless asked to keep it", () =>
        {
            HttpApp app = Apps.Start(a => a.MapGet("/", ctx => ctx.Response.Text("ok")));
            using (Http http = Http.Connect(app))
            {
                Response answer = http.Get("/", "Connection: close\r\n");
                Check.Equal("close", answer.Header("Connection"), "Connection");
                Check.True(http.SeesEnd(), "the connection ends");
            }
            using (Http http = Http.Connect(app))
            {
                http.Send("GET / HTTP/1.0\r\nHost: test\r\n\r\n");
                Check.Equal("ok", http.Read().Text, "HTTP/1.0");
                Check.True(http.SeesEnd(), "HTTP/1.0 ends");
            }
            using (Http http = Http.Connect(app))
            {
                http.Send("GET / HTTP/1.0\r\nHost: test\r\nConnection: keep-alive\r\n\r\n");
                Check.Equal("keep-alive", http.Read().Header("Connection"), "HTTP/1.0 kept");
                Check.Equal("ok", http.Get("/").Text, "the next request");
            }
            using (Http http = Http.Connect(app))
            {
                http.Send("GET / HTTP/1.1\r\nHost: test\r\n\r\n");
                http.Read();
                Check.True(!http.SeesEnd(timeoutMs: 300), "HTTP/1.1 is kept by default");
            }
        });

        runner.Test("connections: a handler that blocks holds only its own thread, and another connection is answered meanwhile", () =>
        {
            using var blocked = new ManualResetEventSlim();
            HttpApp app = Apps.Start(a =>
            {
                a.MapGet("/block", ctx =>
                {
                    blocked.Wait(10_000);
                    ctx.Response.Text("unblocked");
                });
                a.MapGet("/", ctx => ctx.Response.Text("ok"));
            });
            using Http slow = Http.Connect(app);
            slow.Send("GET /block HTTP/1.1\r\nHost: test\r\n\r\n");
            Thread.Sleep(50);
            var clock = Stopwatch.StartNew();
            using Http fast = Http.Connect(app);
            Check.Equal("ok", fast.Get("/").Text, "the other connection");
            Check.True(clock.ElapsedMilliseconds < 2_000, $"answered in {clock.ElapsedMilliseconds} ms");
            blocked.Set();
            Check.Equal("unblocked", slow.Read().Text, "the blocked one, released");
        });

        runner.Test("connections: one silent past ReadTimeoutMs is closed, before a request and between two", () =>
        {
            HttpApp app = Apps.Start(a => a.MapGet("/", ctx => ctx.Response.Text("ok")), readTimeoutMs: 300);
            using Http fresh = Http.Connect(app);
            Check.True(fresh.SeesEnd(timeoutMs: 3_000), "a connection that never sent anything");
            using Http used = Http.Connect(app);
            Check.Equal("ok", used.Get("/").Text, "a request");
            Check.True(used.SeesEnd(timeoutMs: 3_000), "idle after it");
        });

        runner.Test("connections: 32 clients send 300 requests each, waiting for every answer", () =>
        {
            HttpApp app = Apps.Start(a => a.MapPost("/add/{a}", ctx =>
            {
                ctx.Request.RouteValues.TryGetInt64("a", out long x);
                ctx.Response.Text((x + long.Parse(ctx.Request.BodyAsString())).ToString());
            }));
            var failures = new List<string>();
            Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 32 }, client =>
            {
                using Http http = Http.Connect(app);
                for (int i = 0; i < 300; i++)
                {
                    string body = (client * 1000 + i).ToString();
                    http.Send($"POST /add/{i} HTTP/1.1\r\nHost: test\r\nContent-Length: {body.Length}\r\n\r\n{body}");
                    string answer = http.Read().Text;
                    if (answer != (client * 1000 + 2 * i).ToString())
                    {
                        lock (failures)
                        {
                            failures.Add($"client {client} request {i}: {answer}");
                        }
                        return;
                    }
                }
            });
            Check.True(failures.Count == 0, string.Join("; ", failures));
        });
    }
}
