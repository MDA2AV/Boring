namespace Boring;

/// <summary>A pipe reader holding received buffers, which the connection's end gives back if its reader didn't.</summary>
internal interface IRecvBufferHolder
{
    void ReleaseHeldBuffers();
}
