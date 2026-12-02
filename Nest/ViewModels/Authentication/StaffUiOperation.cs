using System.Windows.Threading;

namespace Nest.ViewModels.Authentication;

// UI-scoped operation bookkeeping only. No password, request, credential, SQL or crypto scheduler.
internal sealed class StaffUiOperation : IDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    private int disposed;
    internal StaffUiOperation(Guid generation, Guid draftVersion)
    { Id = Guid.NewGuid(); Generation = generation; DraftVersion = draftVersion; Token = cancellation.Token; }
    internal Guid Id { get; }
    internal Guid Generation { get; }
    internal Guid DraftVersion { get; }
    internal CancellationToken Token { get; }
    internal bool IsCancelled => Token.IsCancellationRequested;
    internal Task Completion { get; set; } = Task.CompletedTask;
    internal void Cancel()
    {
        try { cancellation.Cancel(); }
        catch (Exception) { /* Callback failures cannot interrupt form invalidation or expose inputs. */ }
    }
    public void Dispose()
    { if (Interlocked.Exchange(ref disposed, 1) == 0) cancellation.Dispose(); }
}
internal sealed class StaffUiContext
{
    private readonly Dispatcher dispatcher;
    private readonly Func<bool> current;
    private int state;
    internal StaffUiContext(StaffUiOperation operation, Dispatcher dispatcher, Func<bool> current)
    {
        AttemptId = operation.Id; ScreenGeneration = operation.Generation; DraftVersion = operation.DraftVersion;
        this.dispatcher = dispatcher; this.current = current;
    }
    internal Guid AttemptId { get; }
    internal Guid ScreenGeneration { get; }
    internal Guid DraftVersion { get; }
    internal bool IsCurrent => dispatcher.CheckAccess() && State == StaffNavigationState.Unused && current();
    internal StaffNavigationState State => (StaffNavigationState)Volatile.Read(ref state);
    internal bool WasApplied => State == StaffNavigationState.Applied;
    internal StaffNavigationState Seal()
    {
        dispatcher.VerifyAccess();
        Interlocked.CompareExchange(ref state, (int)StaffNavigationState.NotApplied, (int)StaffNavigationState.Unused);
        Interlocked.CompareExchange(ref state, (int)StaffNavigationState.Uncertain, (int)StaffNavigationState.Executing);
        return State;
    }
    internal bool TryApply(Action effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (!IsCurrent || Interlocked.CompareExchange(ref state, (int)StaffNavigationState.Executing, 0) != 0) return false;
        try
        {
            effect(); // Synchronous commit boundary only, NEVER async void.
            return Interlocked.CompareExchange(ref state, (int)StaffNavigationState.Applied,
                (int)StaffNavigationState.Executing) == (int)StaffNavigationState.Executing;
        }
        catch { Volatile.Write(ref state, (int)StaffNavigationState.Uncertain); throw; }
    }
    public override string ToString() => "StaffUiContext [redacted]";
}
// An event bridge, not a SQL/crypto limiter. Every posted callback has an observed completion.
// Close rejects racing old-generation posts before the owner takes its final Drain snapshot.
internal sealed class StaffUiNotifications(Dispatcher dispatcher)
{
    private readonly object gate = new();
    private readonly HashSet<Task> pending = new();
    private Guid? generation;
    internal void Open(Guid value) { lock (gate) generation = value; }
    internal void Close() { lock (gate) generation = null; }
    internal void Post(Guid value, Action action)
    {
        lock (gate)
        {
            if (generation != value) return;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(finished.Task);
            try
            {
                var worker = dispatcher.InvokeAsync(() =>
                {
                    lock (gate) { if (generation != value) return; }
                    action();
                }).Task;
                // The bridge observes all worker errors; its retained completion is awaited by Drain.
                _ = Observe(worker, finished);
            }
            catch { finished.TrySetResult(); pending.Remove(finished.Task); }
        }
    }
    private async Task Observe(Task worker, TaskCompletionSource finished)
    {
        try { await worker.ConfigureAwait(false); }
        catch { /* Dispatcher shutdown/UI callback fault: observed, no sensitive diagnostic. */ }
        finally { lock (gate) { finished.TrySetResult(); pending.Remove(finished.Task); } }
    }
    internal Task DrainAsync() { lock (gate) return Task.WhenAll(pending.ToArray()); }
}
