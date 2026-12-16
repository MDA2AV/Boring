namespace Boring;

/// <summary>What a read that parks is finished into, instead of a value task of the connection's: how the pipe readers wait.</summary>
internal interface IRecvListener
{
    /// <summary>The read is about to park: get the caller's value task ready, before the completion can run.</summary>
    void OnParking();

    /// <summary>The parked read completed, on the pool thread that finished it or the thread that ended the connection.</summary>
    void OnRecvReady(RecvSnapshot snapshot);
}

/// <summary>What a flush that parks is finished into.</summary>
internal interface IFlushListener
{
    /// <summary>The flush is about to park: get the caller's value task ready, before the completion can run.</summary>
    void OnParking();

    /// <summary>The parked flush completed, on the pool thread that finished it or the thread that ended the connection.</summary>
    void OnFlushDone();
}

/// <summary>A flush nobody waits for: a pipe writer's completion, whose end follows it.</summary>
internal sealed class NoFlushListener : IFlushListener
{
    public static readonly NoFlushListener Instance = new();

    public void OnParking()
    {
    }

    public void OnFlushDone()
    {
    }
}

/// <summary>A pipe reader holding received buffers, which the connection's end gives back if the reader didn't.</summary>
internal interface IRecvBufferHolder
{
    void ReleaseHeldBuffers();
}
