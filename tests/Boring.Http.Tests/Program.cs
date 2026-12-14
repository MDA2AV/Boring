using Boring.Http.Tests;

// dotnet run -c Release --project tests/Boring.Http.Tests [part of a test name]
var runner = new Runner(args.FirstOrDefault());
RoutingTests.Register(runner);
BodyTests.Register(runner);
ConnectionTests.Register(runner);
MiddlewareTests.Register(runner);
CompressionTests.Register(runner);
TlsTests.Register(runner);
return runner.Finish();
