using BufferPool.Tests;

// dotnet run -c Release --project tests/BufferPool.Tests [part of a test name]
var runner = new Runner(args.FirstOrDefault());
OptionsTests.Register(runner);
FreeListTests.Register(runner);
RentReturnTests.Register(runner);
AddressTests.Register(runner);
ThreadCacheTests.Register(runner);
ThreadTests.Register(runner);
DisposeTests.Register(runner);
return runner.Finish();
