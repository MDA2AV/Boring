namespace Boring;

/// <summary>
/// What a read that parks on the connection is finished into, instead of a value task of the connection's: the pipe
/// readers park this way, so a read that waits allocates nothing.
/// </summary>
internal interface IRecvListener
{
    /// <summary>The read is about to park: get the caller's value task ready, before the completion can run.</summary>
    void OnParking();

    /// <summary>The parked read completed, on the pool thread that finished it, or on the thread that ended the connection.</summary>
    void OnRecvReady(RecvSnapshot snapshot);
}
