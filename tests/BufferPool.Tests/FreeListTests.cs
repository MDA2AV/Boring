namespace BufferPool.Tests;

/// <summary>The stack of free ids that the core lists and the shared list are made of.</summary>
internal static class FreeListTests
{
    public static void Register(Runner runner)
    {
        runner.Test("free list: the id pushed last pops first", () =>
        {
            var list = new FreeList(4);
            list.Push(7);
            list.Push(3);
            list.Push(9);
            Check.Equal(3, list.Count, "ids held");
            Expect(list, [9, 3, 7]);
        });

        runner.Test("free list: an empty one has nothing to pop", () =>
        {
            var list = new FreeList(4);
            Check.True(!list.TryPop(out _), "an empty list gave an id");
            list.Push(1);
            list.TryPop(out _);
            Check.True(!list.TryPop(out _), "a list emptied again gave an id");
        });

        runner.Test("free list: a range goes on with its lowest id on top", () =>
        {
            var list = new FreeList(0);
            list.Push(100);
            list.PushRange(10, 5);
            Check.Equal(6, list.Count, "ids held");
            Expect(list, [10, 11, 12, 13, 14, 100]);
        });

        runner.Test("free list: it grows from no room at all to as many ids as are pushed", () =>
        {
            var list = new FreeList(0);
            for (int id = 0; id < 10_000; id++)
            {
                list.Push(id);
            }
            list.PushRange(10_000, 5_000);
            Check.Equal(15_000, list.Count, "ids held");
            for (int id = 10_000; id < 15_000; id++)
            {
                Check.True(list.TryPop(out int got) && got == id, $"expected {id}");
            }
            for (int id = 9_999; id >= 0; id--)
            {
                Check.True(list.TryPop(out int got) && got == id, $"expected {id}");
            }
        });

        runner.Test("free list: a move takes the ids on top, keeps their order, and stops at what there is", () =>
        {
            var from = new FreeList(0);
            var to = new FreeList(0);
            from.PushRange(0, 10);
            to.Push(50);

            Check.Equal(4, from.MoveTo(to, 4), "moved");
            Check.Equal(6, from.Count, "left behind");
            Check.Equal(5, to.Count, "at the destination");
            Expect(to, [0, 1, 2, 3, 50]);

            Check.Equal(6, from.MoveTo(to, 100), "moved when asked for more than there is");
            Check.Equal(0, from.Count, "left behind");
            Expect(to, [4, 5, 6, 7, 8, 9]);
        });

        runner.Test("free list: moving nothing, or from an empty list, changes nothing", () =>
        {
            var from = new FreeList(0);
            var to = new FreeList(0);
            to.Push(1);
            Check.Equal(0, from.MoveTo(to, 5), "moved from an empty list");
            from.Push(2);
            Check.Equal(0, from.MoveTo(to, 0), "moved when asked for none");
            Check.Equal(1, from.Count, "left behind");
            Expect(to, [1]);
        });

        runner.Test("free list: clear drops every id", () =>
        {
            var list = new FreeList(0);
            list.PushRange(0, 100);
            list.Clear();
            Check.Equal(0, list.Count, "ids held");
            Check.True(!list.TryPop(out _), "a cleared list gave an id");
            list.Push(5);
            Expect(list, [5]);
        });
    }

    // Pops the list empty, checking it gives exactly these ids in this order.
    private static void Expect(FreeList list, int[] ids)
    {
        foreach (int id in ids)
        {
            Check.True(list.TryPop(out int got), $"empty, expected {id}");
            Check.Equal(id, got, "popped");
        }
        Check.True(!list.TryPop(out int extra), $"one more id than expected: {extra}");
    }
}
