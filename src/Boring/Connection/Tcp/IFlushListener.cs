namespace Boring;

/// <summary>What a flush that parks on the connection is finished into.</summary>
internal interface IFlushListener
{
    /// <summary>The flush is about to park: get the caller's value task ready, before the completion can run.</summary>
    void OnParking();

    /// <summary>The parked flush completed, on the pool thread that finished it, or on the thread that ended the connection.</summary>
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
