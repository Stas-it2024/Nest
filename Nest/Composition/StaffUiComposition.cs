using Caliburn.Micro;
using System.Windows.Threading;
using Nest.Security.Authentication;
using Nest.ViewModels.Admin;
using Nest.ViewModels.Authentication;

namespace Nest.Composition;

// Explicit isolated composition only. Neither Bootstrapper nor Shell references this type.
// Dependencies are borrowed, constructor performs NO SQL, credential lookup, hashing or UI launch.
internal sealed class StaffUiComposition : IAsyncDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly StaffUiIdentifiers identifiers=new();
    private readonly IStaffAuthentication authentication;
    private readonly IStaffAccountManagement management;
    private readonly IAccountDirectory directory;
    private readonly IStaffMessages messages;
    private readonly IStaffAccountConfirmation confirmation;
    private readonly StaffUiLifetimeOwner lifetime;
    internal StaffAccountWriteJournal Journal { get; }
    internal StaffNavigationOwner Navigation { get; }
    internal int RetainedScreenCount => lifetime.RetainedScreenCount;
    internal bool IsAccepting => lifetime.IsAccepting;
    internal StaffUiComposition(AuthenticationService authentication,UserManagementService management,IAccountDirectory directory,
        IStaffMessages messages,IStaffAccountConfirmation confirmation,IStaffNavigationHost host)
        : this(new StaffAuthenticationAdapter(authentication),new StaffAccountManagementAdapter(management),directory,messages,confirmation,host) { }
    internal StaffUiComposition(IStaffAuthentication authentication,IStaffAccountManagement management,IAccountDirectory directory,
        IStaffMessages messages,IStaffAccountConfirmation confirmation,IStaffNavigationHost host)
    {
        if(Thread.CurrentThread.GetApartmentState()!=ApartmentState.STA)throw new InvalidOperationException("Staff composition requires its owning STA Dispatcher.");
        this.authentication=authentication??throw new ArgumentNullException(nameof(authentication));
        this.management=management??throw new ArgumentNullException(nameof(management));
        this.directory=directory??throw new ArgumentNullException(nameof(directory));
        this.messages=messages??throw new ArgumentNullException(nameof(messages));
        this.confirmation=confirmation??throw new ArgumentNullException(nameof(confirmation));
        dispatcher=Dispatcher.CurrentDispatcher;Journal=new();Navigation=new(host,dispatcher);lifetime=new(dispatcher,Journal,Navigation);
    }
    private StaffUiScreenLease NewLease()
    { dispatcher.VerifyAccess();if(!lifetime.IsAccepting)throw new InvalidOperationException("Staff composition is closing.");return new(identifiers.Next()); }
    internal StaffLoginViewModel CreateLogin()
    {
        var lease=NewLease();var screen=new StaffLoginViewModel(new AuthenticationGate(this,lease),Navigation.CreateEndpoint(lease.Id),messages);
        lifetime.Track(screen,lease);return screen;
    }
    internal StaffAccountsViewModel CreateAccounts()
    {
        var lease=NewLease();var screen=new StaffAccountsViewModel(new DirectoryGate(this,lease),new ManagementGate(this,lease),confirmation,new JournalEndpoint(this,lease));
        lifetime.Track(screen,lease);return screen;
    }
    internal Task ActivateAsync(Screen screen,CancellationToken token=default)
    { if(!dispatcher.CheckAccess())return dispatcher.InvokeAsync(()=>ActivateAsync(screen,token)).Task.Unwrap();return lifetime.ActivateAsync(screen,token); }
    internal Task DeactivateAsync(Screen screen)
    { if(!dispatcher.CheckAccess())return dispatcher.InvokeAsync(()=>DeactivateAsync(screen)).Task.Unwrap();return lifetime.DeactivateAsync(screen); }
    internal Task<StaffUiReleaseResult> ReleaseAsync(Screen screen)
    { if(!dispatcher.CheckAccess())return dispatcher.InvokeAsync(()=>ReleaseAsync(screen)).Task.Unwrap();return lifetime.ReleaseAsync(screen); }
    internal Task<StaffUiCloseResult> CloseAsync()
    {
        if(!dispatcher.CheckAccess())return CloseFromOtherThread();
        var closing=lifetime.CloseAsync(); // Admission closes synchronously on the owning thread.
        return dispatcher.InvokeAsync(async()=>
        {
            var result=await closing;await lifetime.CloseWorker;return result;
        }).Task.Unwrap();
    }
    private async Task<StaffUiCloseResult> CloseFromOtherThread()
    {
        try { return await dispatcher.InvokeAsync(CloseAsync).Task.Unwrap().ConfigureAwait(false); }
        catch { return new(StaffUiCloseOutcome.Incomplete,Journal.PendingCount,-1,Journal.UncertainCount,-1,-1,-1); } // -1 means not verified.
    }
    // Explicit external-investigation protocol. It does not invoke Close, reopen admission, retry
    // writes/Apply/cleanup, or replace the immutable original CloseAsync result.
    internal Task<StaffUiShutdownReview> ReassessShutdownAsync(IReadOnlyList<StaffAccountInvestigation>? accounts=null,
        IReadOnlyList<StaffNavigationInvestigation>? navigations=null)
    {
        var accountCopy=accounts?.ToArray()??Array.Empty<StaffAccountInvestigation>();
        var navigationCopy=navigations?.ToArray()??Array.Empty<StaffNavigationInvestigation>();
        return dispatcher.InvokeAsync(async()=>
        {
            if(!await lifetime.WaitForClosedAsync())return new StaffUiShutdownReview(false,lifetime.AssessAfterInvestigation());
            var accepted=true;
            foreach(var resolution in accountCopy)accepted=Journal.TryResolveForShutdownAfterInvestigation(resolution)&&accepted;
            foreach(var resolution in navigationCopy)accepted=Navigation.TryResolveForShutdownAfterInvestigation(resolution)&&accepted;
            return new StaffUiShutdownReview(accepted,lifetime.AssessAfterInvestigation());
        }).Task.Unwrap();
    }
    public async ValueTask DisposeAsync()
    {
        var result=await CloseAsync();
        if(!result.CanStopDispatcher)throw new InvalidOperationException("Staff UI shutdown requires investigation; retained state must not be discarded.");
    }
    private sealed class AuthenticationGate(StaffUiComposition scope,StaffUiScreenLease lease) : IStaffAuthentication
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request,CancellationToken token) => scope.lifetime.CanStart(lease)
            ?scope.authentication.AuthenticateAsync(request,token):Task.FromResult(new AuthenticationResult(AuthenticationOutcome.Cancelled));
    }
    private sealed class ManagementGate(StaffUiComposition scope,StaffUiScreenLease lease) : IStaffAccountManagement
    {
        private bool Allowed => scope.lifetime.CanStart(lease);
        public Task<UserWriteResult> CreateAsync(CreateUserRequest request,CancellationToken token)=>Allowed
            ?scope.management.CreateAsync(request,token):Task.FromResult(new UserWriteResult(StoreOutcome.Cancelled));
        public Task<UserWriteResult> EditAsync(EditUserRequest request,CancellationToken token)=>Allowed
            ?scope.management.EditAsync(request,token):Task.FromResult(new UserWriteResult(StoreOutcome.Cancelled));
        public Task<UserWriteResult> DeleteAsync(AccountStamp expected,CancellationToken token)=>Allowed
            ?scope.management.DeleteAsync(expected,token):Task.FromResult(new UserWriteResult(StoreOutcome.Cancelled));
    }
    private sealed class DirectoryGate(StaffUiComposition scope,StaffUiScreenLease lease) : IAccountDirectory
    {
        public Task<AccountListResult> GetAllAsync(CancellationToken token)=>scope.lifetime.CanStart(lease)
            ?scope.directory.GetAllAsync(token):Task.FromResult(AccountListResult.Failure(AccountReadOutcome.Cancelled));
        public Task<AccountResult> GetByIdAsync(int id,CancellationToken token)=>scope.lifetime.CanStart(lease)
            ?scope.directory.GetByIdAsync(id,token):Task.FromResult(AccountResult.Failure(AccountReadOutcome.Cancelled));
    }
    private sealed class JournalEndpoint(StaffUiComposition scope,StaffUiScreenLease lease) : IStaffAccountWriteJournal
    {
        // All endpoints delegate to ONE journal/epoch. A lease only associates registered IDs
        // with their lifecycle owner; no second journal, limiter or configuration is introduced.
        public StaffAccountJournalState State=>scope.Journal.State;
        public event System.Action Changed
        {
            add { if(scope.lifetime.CanStart(lease))scope.Journal.Changed+=value; }
            remove { scope.Journal.Changed-=value; }
        }
        public bool TryBegin(StaffAccountWriteContext context,Guid expectedDataVersion)
        {
            if(!scope.lifetime.CanStart(lease))return false;
            var accepted=scope.Journal.TryBegin(context,expectedDataVersion);
            if(accepted)lease.AccountOperations.Add(context.OperationId);return accepted;
        }
        public bool TryComplete(StaffAccountWriteReceipt receipt)=>receipt!=null && lease.AccountOperations.Contains(receipt.Context.OperationId) && scope.Journal.TryComplete(receipt);
    }
}

internal sealed record StaffUiShutdownReview(bool ResolutionsAccepted,StaffUiCloseResult Assessment)
{
    internal bool CanStopDispatcher=>ResolutionsAccepted && Assessment.CanStopDispatcher;
}
