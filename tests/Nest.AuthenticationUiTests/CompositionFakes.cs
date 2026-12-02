using Nest.ViewModels.Authentication;
using Nest.Composition;
using Nest.Security.Authentication;
using Nest.ViewModels.Admin;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal sealed class CompositionHost : IStaffNavigationHost
{
    internal int Prepares, Applies, Cleanups;
    internal bool HoldPrepare, HoldCleanup, ThrowPrepare, ThrowBeforeApply, ThrowAfterApply, ThrowCleanup;
    internal readonly List<StaffNavigationTarget> Destinations=new();
    internal TaskCompletionSource PrepareEntered=new(TaskCreationOptions.RunContinuationsAsynchronously), PrepareRelease=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource CleanupEntered=new(TaskCreationOptions.RunContinuationsAsynchronously), CleanupRelease=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<IStaffNavigationEffect> PrepareStaffAsync(AuthenticatedUser user,CancellationToken token)=>Prepare(StaffNavigationTarget.Staff);
    public Task<IStaffNavigationEffect> PrepareCustomerAsync(CancellationToken token)=>Prepare(StaffNavigationTarget.Customer);
    private async Task<IStaffNavigationEffect> Prepare(StaffNavigationTarget target)
    {
        Prepares++;PrepareEntered.TrySetResult();if(HoldPrepare)await PrepareRelease.Task;
        if(ThrowPrepare)throw new InvalidOperationException("synthetic host preparation detail");return new Effect(this,target);
    }
    private sealed class Effect(CompositionHost host,StaffNavigationTarget target) : IStaffNavigationEffect
    {
        public void Apply()
        {
            if(host.ThrowBeforeApply)throw new InvalidOperationException("synthetic host effect detail");
            host.Applies++;host.Destinations.Add(target);
            if(host.ThrowAfterApply)throw new InvalidOperationException("synthetic partial host detail");
        }
        public async ValueTask DisposeAsync()
        {
            host.Cleanups++;host.CleanupEntered.TrySetResult();if(host.HoldCleanup)await host.CleanupRelease.Task;
            if(host.ThrowCleanup)throw new InvalidOperationException("synthetic cleanup detail");
        }
    }
    internal void Release(){PrepareRelease.TrySetResult();CleanupRelease.TrySetResult();}
}
internal sealed class CompositionFixture : IAsyncDisposable
{
    internal readonly FakeAuthentication Authentication=new();
    internal readonly AccountManagementFake Management=new();
    internal readonly AccountDirectoryFake Directory=new();
    internal readonly FakeMessages Messages=new();
    internal readonly AccountConfirmationFake Confirmation=new();
    internal readonly CompositionHost Host=new();
    internal StaffUiComposition Scope;
    internal bool ExpectIncomplete;
    internal CompositionFixture()=>Scope=new(Authentication,Management,Directory,Messages,Confirmation,Host);
    internal async Task<StaffAccountsViewModel> Accounts()
    {
        var screen=Scope.CreateAccounts();var next=Directory.Calls.Count+1;var activation=Scope.ActivateAsync(screen);
        await Directory.Wait(next);Directory.Calls[next-1].Result.TrySetResult(AccountsFixture.Rows());await activation.WaitAsync(TimeSpan.FromSeconds(5));return screen;
    }
    public async ValueTask DisposeAsync()
    {
        Host.Release();Authentication.Release();Management.Release();Directory.Release();Confirmation.Result.TrySetResult(false);
        var result=await Scope.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(result.Outcome!=StaffUiCloseOutcome.Incomplete || ExpectIncomplete,"composition teardown is explicit and drained");
        Check(Scope.Journal.SubscriberCount==0 && Scope.Journal.PendingCount==0,"composition removes subscriptions and observes writes");
    }
}
