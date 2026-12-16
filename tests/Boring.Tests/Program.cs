using Boring.Tests;

// dotnet run -c Release --project tests/Boring.Tests [part of a test name]
var runner = new Runner(args.FirstOrDefault());
EchoTests.Register(runner);
LifetimeTests.Register(runner);
ConcurrencyTests.Register(runner);
TimeoutTests.Register(runner);
FileTests.Register(runner);
BufferTests.Register(runner);
TlsTests.Register(runner);
return runner.Finish();
