namespace Boring;

// Not unsafe: it awaits the handler, and await isn't allowed in an unsafe context. The rest of the connection is.
public sealed partial class TcpConnection
{
    /// <summary>The work item that runs the handler, queued by the reactor that accepted the connection.</summary>
    internal IThreadPoolWorkItem Start => new HandlerStart(this);

    private sealed class HandlerStart(TcpConnection connection) : IThreadPoolWorkItem
    {
        void IThreadPoolWorkItem.Execute() => connection.RunHandler();
    }

    internal void RunHandler()
    {
        Task pending;
        try
        {
            pending = _server.TcpHandle!(this);
        }
        catch (Exception e)
        {
            _server.ReportError(e);
            HandlerExited();
            return;
        }

        if (!pending.IsCompleted)
        {
            _ = AwaitHandler(pending);
            return;
        }

        if (pending.Exception is { } fault)
        {
            _server.ReportError(fault.InnerExceptions.Count == 1 ? fault.InnerException! : fault);
        }
        HandlerExited();
    }

    private async Task AwaitHandler(Task pending)
    {
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _server.ReportError(e);
        }
        finally
        {
            HandlerExited();
        }
    }
}
