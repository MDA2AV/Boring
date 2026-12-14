namespace Boring;

/// <summary>
/// The clocks on a connection: one waiting on a silent peer is ended, so is one whose send the peer stopped draining, and so
/// is one whose handler has returned and whose peer hasn't closed in its time.
/// </summary>
/// <remarks>
/// A pass over this reactor's own connections on its ~250 ms tick. Ending one from here is a shutdown of its socket, which
/// wakes what waits on it through the ordinary events: the reactor runs no handler code, the pool does.
/// </remarks>
internal sealed partial class Reactor
{
    private void TcpSweep()
    {
        long now = Native.MonotonicMs;
        int readMs = _config.Tcp.ReadTimeoutMs;
        int sendMs = _config.Tcp.SendTimeoutMs;

        for (int slot = 0; slot < _slotsUsed; slot++)
        {
            _connections[slot]?.Sweep(now, readMs, sendMs);
        }
    }
}
