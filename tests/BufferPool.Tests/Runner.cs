using System.Diagnostics;

namespace BufferPool.Tests;

/// <summary>Runs each test on a thread of its own with a time limit, prints PASS or FAIL, and exits non-zero on a failure.</summary>
internal sealed class Runner(string? filter)
{
    private int _passed, _failed;

    public void Test(string name, Action body, int timeoutMs = 30_000)
    {
        if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var clock = Stopwatch.StartNew();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception e)
            {
                failure = e;
            }
        }) { IsBackground = true, Name = "test" };
        thread.Start();
        if (!thread.Join(timeoutMs))
        {
            failure = new TimeoutException($"still running after {timeoutMs} ms");
        }

        if (failure is null)
        {
            _passed++;
            Console.WriteLine($"PASS  {name} ({clock.ElapsedMilliseconds} ms)");
        }
        else
        {
            _failed++;
            Console.WriteLine($"FAIL  {name}: {failure.GetType().Name}: {failure.Message}");
        }
    }

    public int Finish()
    {
        Console.WriteLine();
        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }
}

internal static class OnThread
{
    /// <summary>
    /// Runs work to its end on a new thread of its own, which has exited by the time this returns. A background thread, so
    /// one stuck by a bug can't keep the test process from ending.
    /// </summary>
    public static T Run<T>(Func<T> work)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception e)
            {
                failure = e;
            }
        }) { IsBackground = true };
        thread.Start();
        thread.Join();
        return failure is null ? result : throw failure;
    }
}

internal static class Check
{
    public static void True(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"{what}: expected {expected}, got {actual}");
        }
    }

    public static TException Throws<TException>(Action action, string what) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException e)
        {
            return e;
        }
        catch (Exception e)
        {
            throw new Exception($"{what}: expected {typeof(TException).Name}, got {e.GetType().Name}: {e.Message}");
        }
        throw new Exception($"{what}: expected {typeof(TException).Name}, got none");
    }
}
