using Caliburn.Micro;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using Nest.ViewModels.Admin;
using Nest.ViewModels.Authentication;

namespace Nest.Composition;

internal sealed class StaffUiScreenLease(Guid id)
{
    internal Guid Id { get; } = id;
    internal bool Active, Retiring;
    internal HashSet<Guid> AccountOperations { get; } = new();
}
internal sealed record StaffUiReleaseResult(bool Completed);

// Dispatcher-confined registry. Completed instances are removed and only weak-key, credential-free
// release results remain. Retiring instances stay strongly owned until actual work/receipts finish.
internal sealed class StaffUiLifetimeOwner
{
    private readonly Dispatcher dispatcher;
    private readonly StaffAccountWriteJournal journal;
    private readonly StaffNavigationOwner navigation;
    private readonly Dictionary<Screen,OwnedScreen> screens = new();
    private readonly ConditionalWeakTable<Screen,StaffUiReleaseResult> released = new();
    private bool closing, faulted;
    private TaskCompletionSource<StaffUiCloseResult>? closeCompletion;
    private Task? closeWorker;
    private StaffUiCloseResult? originalClose;
    private sealed class OwnedScreen(Screen screen, StaffUiScreenLease lease)
    {
        internal Screen Screen = screen;
        internal StaffUiScreenLease Lease = lease;
        internal AsyncEventHandler<DeactivationEventArgs>? Handler;
        internal Task<StaffUiReleaseResult>? Retirement;
        internal Task? Activation;
    }
    internal StaffUiLifetimeOwner(Dispatcher dispatcher, StaffAccountWriteJournal journal, StaffNavigationOwner navigation)
    {
        this.dispatcher=dispatcher;this.journal=journal;this.navigation=navigation;
        navigation.SourceApplied=RetireAppliedSource;
        navigation.ResourceCleanupFailed=()=>{faulted=true;journal.SealForWrites();navigation.Seal();};
    }
    private void Verify()=>dispatcher.VerifyAccess();
    internal bool IsAccepting { get { Verify();return !closing && !faulted; } }
    internal int RetainedScreenCount { get { Verify();return screens.Count; } }
    internal bool CanStart(StaffUiScreenLease lease) { Verify();return IsAccepting && lease.Active && !lease.Retiring; }
    internal void Track(Screen screen,StaffUiScreenLease lease)
    {
        Verify();if(!IsAccepting)throw new InvalidOperationException("Staff UI composition is closing.");
        var owned=new OwnedScreen(screen,lease);
        owned.Handler=(_,_)=>
        {
            // Structured background retirement: retained Task never faults and is awaited by
            // ReleaseAsync/CloseAsync. The event itself must not await its own screen's Drain.
            StartRetirement(owned,false);return Task.CompletedTask;
        };
        screens.Add(screen,owned);screen.Deactivated+=owned.Handler;
    }
    internal Task ActivateAsync(Screen screen,CancellationToken token=default)
    {
        Verify();
        if(!IsAccepting || !screens.TryGetValue(screen,out var owned) || owned.Lease.Retiring)
            throw new InvalidOperationException("Staff screen is unavailable.");
        owned.Lease.Active=true;
        navigation.SetSource(screen is StaffLoginViewModel?owned.Lease.Id:null);
        try { owned.Activation=dispatcher.InvokeAsync(()=>((IActivate)screen).ActivateAsync(token)).Task.Unwrap(); }
        catch { owned.Activation=Task.FromException(new InvalidOperationException("Staff screen activation failed.")); }
        return dispatcher.InvokeAsync(()=>ObserveActivation(owned,owned.Activation)).Task.Unwrap();
    }
    private async Task ObserveActivation(OwnedScreen owned,Task activation)
    {
        try { await activation; }
        catch
        {
            await StartRetirement(owned,true);
            throw new InvalidOperationException("Staff screen activation failed; its lifecycle was retired.");
        }
    }
    internal Task DeactivateAsync(Screen screen)
    {
        Verify();if(!screens.TryGetValue(screen,out var owned))return Task.CompletedTask;
        owned.Lease.Active=false;navigation.ReleaseSource(owned.Lease.Id);
        return dispatcher.InvokeAsync(()=>((IDeactivate)screen).DeactivateAsync(false)).Task.Unwrap();
    }
    internal Task<StaffUiReleaseResult> ReleaseAsync(Screen screen)
    {
        Verify();
        if(released.TryGetValue(screen,out var result))return Task.FromResult(result);
        if(!screens.TryGetValue(screen,out var owned))throw new InvalidOperationException("Staff screen is not owned by this composition.");
        return StartRetirement(owned,true);
    }
    private Task<StaffUiReleaseResult> StartRetirement(OwnedScreen owned,bool deactivate)
    {
        if(owned.Retirement!=null)return owned.Retirement;
        if(owned.Lease.Retiring)return Task.FromResult(new StaffUiReleaseResult(false)); // Reentrant event; outer retirement owns the work.
        owned.Lease.Retiring=true;owned.Lease.Active=false;navigation.ReleaseSource(owned.Lease.Id);
        owned.Retirement=dispatcher.InvokeAsync(()=>Retire(owned,deactivate)).Task.Unwrap();return owned.Retirement;
    }
    private async Task<StaffUiReleaseResult> Retire(OwnedScreen owned,bool deactivate)
    {
        var success=true;
        if(deactivate)try { await ((IDeactivate)owned.Screen).DeactivateAsync(true); } catch { success=false; }
        try
        {
            if(owned.Screen is StaffLoginViewModel login)await login.DrainAsync();
            else if(owned.Screen is StaffAccountsViewModel accounts)await accounts.DrainAsync();
            else success=false;
        }
        catch { success=false; }
        // Caliburn activation itself can still be running after the VM's internal operation has
        // drained. Join that task, then close once more if its final callbacks reactivated state.
        if(owned.Activation!=null)try { await owned.Activation; } catch { /* activation failure is reported by its caller task */ }
        try
        {
            if(owned.Screen.IsActive)await ((IDeactivate)owned.Screen).DeactivateAsync(true);
            if(owned.Screen is StaffLoginViewModel login)await login.DrainAsync();
            else if(owned.Screen is StaffAccountsViewModel accounts)await accounts.DrainAsync();
        }
        catch { success=false; }
        // Observe/replay acknowledged receipts even if the screen was replaced or UI cleanup failed.
        try
        {
            if(owned.Screen is StaffLoginViewModel login)
                foreach(var receipt in login.NavigationCompletions)success=navigation.Replay(receipt) && success;
            if(owned.Screen is StaffAccountsViewModel accounts)
                foreach(var receipt in accounts.CompletedWrites)success=journal.TryComplete(receipt) && success;
            if(owned.Lease.AccountOperations.Any(journal.IsPending))success=false;
        }
        catch { success=false; }
        if(success)
        {
            owned.Screen.Deactivated-=owned.Handler;
            screens.Remove(owned.Screen);var result=new StaffUiReleaseResult(true);released.Add(owned.Screen,result);
            owned.Lease.AccountOperations.Clear();return result;
        }
        faulted=true;return new(false); // Preserve the screen/receipts for investigation; stop creating more.
    }
    private void RetireAppliedSource(Guid source)
    { Verify();var owned=screens.Values.FirstOrDefault(s=>s.Lease.Id==source);if(owned!=null)StartRetirement(owned,true); }
    internal Task CloseWorker { get { Verify(); return closeWorker ?? Task.CompletedTask; } }
    internal Task<StaffUiCloseResult> CloseAsync()
    {
        Verify();if(closeCompletion!=null)return closeCompletion.Task;
        closing=true;closeCompletion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Freeze synchronously, before returning the first Task. The async protocol itself is
        // dispatched so a raw STA caller without SynchronizationContext is also safe.
        try
        {
            journal.SealForWrites();navigation.Seal();
            closeWorker=dispatcher.InvokeAsync(()=>Close(closeCompletion)).Task.Unwrap();
        }
        catch
        {
            closeWorker=Task.CompletedTask;
            CompleteInitial(closeCompletion,new(StaffUiCloseOutcome.Incomplete,journal.PendingCount,navigation.PendingCount,journal.UncertainCount,navigation.UncertainCount,screens.Count,navigation.CleanupFailures));
        }
        return closeCompletion.Task;
    }
    private async Task Close(TaskCompletionSource<StaffUiCloseResult> completion)
    {
        try
        {
            var tasks=screens.Values.ToArray().Select(s=>StartRetirement(s,true)).ToArray();
            var results=await Task.WhenAll(tasks);await navigation.DrainAsync();
            var incomplete=faulted || results.Any(r=>!r.Completed) || screens.Count!=0 || journal.PendingCount!=0 ||
                navigation.PendingCount!=0 || navigation.OwnerNotificationFailed || navigation.CleanupFailures!=0;
            var outcome=incomplete?StaffUiCloseOutcome.Incomplete:journal.UncertainCount!=0 || navigation.UncertainCount!=0
                ?StaffUiCloseOutcome.InvestigationRequired:StaffUiCloseOutcome.Completed;
            CompleteInitial(completion,new(outcome,journal.PendingCount,navigation.PendingCount,journal.UncertainCount,navigation.UncertainCount,screens.Count,navigation.CleanupFailures));
        }
        catch
        { CompleteInitial(completion,new(StaffUiCloseOutcome.Incomplete,journal.PendingCount,navigation.PendingCount,journal.UncertainCount,navigation.UncertainCount,screens.Count,navigation.CleanupFailures)); }
        // closeWorker is retained; this helper catches errors and never abandons admitted work.
    }
    private void CompleteInitial(TaskCompletionSource<StaffUiCloseResult> completion,StaffUiCloseResult result)
    { originalClose??=result;completion.TrySetResult(originalClose); }
    internal async Task<bool> WaitForClosedAsync()
    {
        Verify();if(closeCompletion==null)return false;
        await closeCompletion.Task;await CloseWorker;return true;
    }
    internal StaffUiCloseResult AssessAfterInvestigation()
    {
        Verify();
        var incomplete=originalClose==null || originalClose.Outcome==StaffUiCloseOutcome.Incomplete || closeWorker?.IsCompletedSuccessfully!=true ||
            faulted || screens.Count!=0 || journal.PendingCount!=0 || navigation.PendingCount!=0 || navigation.OwnerNotificationFailed || navigation.CleanupFailures!=0;
        var outcome=incomplete?StaffUiCloseOutcome.Incomplete:journal.UncertainCount!=0 || navigation.UncertainCount!=0
            ?StaffUiCloseOutcome.InvestigationRequired:StaffUiCloseOutcome.Completed;
        return new(outcome,journal.PendingCount,navigation.PendingCount,journal.UncertainCount,navigation.UncertainCount,screens.Count,navigation.CleanupFailures);
    }
}
