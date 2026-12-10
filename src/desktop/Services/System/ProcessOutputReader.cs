namespace VibeCode.Services;

/// <summary>
/// Windows redirects process output through synchronous pipes. ReadLineAsync on those pipes occupies a shared
/// worker until the child writes again. Give each long-lived reader its own background thread so idle agents
/// cannot exhaust the pool used by MCP, timers and protocol continuations. The reader must use synchronous IO.
/// </summary>
internal static class ProcessOutputReader
{
    public static Task Run(Action read, string name)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { read(); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true, Name = "VibeCode " + name };
        thread.Start();
        return completion.Task;
    }
}
