using Caliburn.Micro;
using Nest.Security.Authentication;
using System.Windows;
using System.Windows.Threading;

namespace Nest.ViewModels.Authentication;

// Prepared UI path only. Bootstrapper, existing LoginViewModel and Shell do not construct it.
internal sealed class StaffLoginViewModel : Screen
{
    private readonly IStaffAuthentication authentication;
    private readonly IStaffNavigation navigation;
    private readonly IStaffMessages messages;
    private readonly Dispatcher dispatcher;
    private readonly HashSet<StaffUiOperation> pending = new();
    private StaffUiOperation? login, customer;
    private Guid generation, draftVersion = Guid.NewGuid();
    private bool open, showPassword, navigationUncertain;
    private readonly List<StaffNavigationCompletion> navigationCompletions = new();
    private string? userName = "", password = "";
    private string statusMessage = "";

    internal StaffLoginViewModel(IStaffAuthentication authentication, IStaffNavigation navigation, IStaffMessages messages)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Staff login requires its owning STA Dispatcher.");
        this.authentication = authentication ?? throw new ArgumentNullException(nameof(authentication));
        this.navigation = navigation ?? throw new ArgumentNullException(nameof(navigation));
        this.messages = messages ?? throw new ArgumentNullException(nameof(messages));
        dispatcher = Dispatcher.CurrentDispatcher;
    }
    public string? UserName
    {
        get => userName;
        set { dispatcher.VerifyAccess(); if (string.Equals(userName,value,StringComparison.Ordinal)) return; userName = value; InputChanged(); NotifyOfPropertyChange(() => UserName); }
    }
    public string? Password
    {
        get => password;
        set { dispatcher.VerifyAccess(); if (string.Equals(password,value,StringComparison.Ordinal)) return; password = value; InputChanged(); NotifyOfPropertyChange(() => Password); }
    }
    public bool ShowPassword
    {
        get => showPassword;
        set { dispatcher.VerifyAccess(); if (showPassword == value) return; showPassword = value; NotifyPasswordVisibility(); }
    }
    public Visibility PasswordBoxVisibility => ShowPassword ? Visibility.Collapsed : Visibility.Visible;
    public Visibility TextBoxVisibility => ShowPassword ? Visibility.Visible : Visibility.Collapsed;
    public bool IsBusy => login != null || customer != null;
    public bool CanLogin => open && !HasNavigationUncertainty && !IsBusy && !string.IsNullOrEmpty(UserName);
    public bool CanShowCustomer => open && !HasNavigationUncertainty && customer == null;
    public bool CanCancel => open && (login ?? customer) is { IsCancelled: false };
    public string StatusMessage => statusMessage;
    public bool HasNavigationUncertainty => navigationUncertain || OwnerRequiresRecovery();
    public IReadOnlyList<StaffNavigationCompletion> NavigationCompletions => navigationCompletions.AsReadOnly();
    private bool OwnerRequiresRecovery() { try { return navigation.RequiresRecovery; } catch { return true; } }
    internal int PendingOperations { get { dispatcher.VerifyAccess(); return pending.Count; } }

    public Task Login()
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(Login).Task.Unwrap();
        // Method-level guard is mandatory even when Caliburn has already evaluated CanLogin.
        if (!CanLogin || login != null || customer != null) return Task.CompletedTask;
        var operation = new StaffUiOperation(generation, draftVersion);
        var request = new LoginRequest(UserName, Password); // Exact input snapshot before notifications/await.
        login = operation; SetStatus(""); NotifyState();
        return Track(operation, () => LoginCore(operation, request));
    }
    public Task ShowCustomer()
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(ShowCustomer).Task.Unwrap();
        if (!CanShowCustomer) return Task.CompletedTask;
        var old = login; login = null;
        generation = Guid.NewGuid(); draftVersion = Guid.NewGuid();
        var operation = new StaffUiOperation(generation, draftVersion);
        customer = operation; old?.Cancel();
        ClearPassword(); SetStatus(""); NotifyState();
        return Track(operation, () => CustomerCore(operation));
    }
    public Task Cancel()
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(Cancel).Task.Unwrap();
        var operation = login ?? customer;
        if (!open || operation == null || operation.IsCancelled) return Task.CompletedTask;
        operation.Cancel(); NotifyState();
        if (Current(operation)) Publish(operation, StaffLoginNotice.Cancelling);
        return Task.CompletedTask; // Cancellation signals intent, never abandons/rolls back admitted work.
    }
    protected override Task OnActivatedAsync(CancellationToken cancellationToken)
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(() => OnActivatedAsync(cancellationToken)).Task.Unwrap();
        Retire(); generation = Guid.NewGuid(); draftVersion = Guid.NewGuid(); open = true;
        ClearPassword(); SetStatus(HasNavigationUncertainty ? StaffLoginText.For(StaffLoginNotice.NavigationUncertain) : ""); NotifyState();
        return Task.CompletedTask;
    }
    protected override Task OnDeactivateAsync(bool close, CancellationToken cancellationToken)
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(() => OnDeactivateAsync(close,cancellationToken)).Task.Unwrap();
        EndLifecycle(); return Task.CompletedTask;
    }
    private void EndLifecycle()
    {
        open = false; generation = Guid.NewGuid(); draftVersion = Guid.NewGuid();
        Retire(); ClearPassword(); SetStatus(""); NotifyState();
    }
    private void Retire()
    {
        var oldLogin = login; var oldCustomer = customer; login = customer = null;
        oldLogin?.Cancel(); oldCustomer?.Cancel();
        // Old tasks remain observed and own their CTS until they ACTUALLY finish.
    }
    private void InputChanged()
    {
        draftVersion = Guid.NewGuid(); login?.Cancel(); customer?.Cancel();
        SetStatus(HasNavigationUncertainty ? StaffLoginText.For(StaffLoginNotice.NavigationUncertain) : ""); NotifyState();
    }
    private bool Current(StaffUiOperation operation) => open && generation == operation.Generation &&
        draftVersion == operation.DraftVersion && (ReferenceEquals(login,operation) || ReferenceEquals(customer,operation));
    private StaffUiContext Context(StaffUiOperation operation, bool navigationContext = false) =>
        new(operation,dispatcher,() => Current(operation) && (!navigationContext || !operation.IsCancelled));
    private void ClearPassword()
    {
        // Internal success/discard clear does not invalidate the sent attempt. A NEW user edit does.
        password = ""; showPassword = false;
        NotifyOfPropertyChange(() => Password); NotifyPasswordVisibility();
    }
    private void NotifyPasswordVisibility()
    {
        NotifyOfPropertyChange(() => ShowPassword);
        NotifyOfPropertyChange(() => PasswordBoxVisibility); NotifyOfPropertyChange(() => TextBoxVisibility);
    }
    private void NotifyState()
    { NotifyOfPropertyChange(() => IsBusy); NotifyOfPropertyChange(() => CanLogin); NotifyOfPropertyChange(() => CanShowCustomer); NotifyOfPropertyChange(() => CanCancel); NotifyOfPropertyChange(() => HasNavigationUncertainty); }
    private void SetStatus(string value)
    { statusMessage = value; NotifyOfPropertyChange(() => StatusMessage); }
    private void Publish(StaffUiOperation operation, StaffLoginNotice notice)
    {
        if (!Current(operation)) return;
        var context = Context(operation); SetStatus(StaffLoginText.For(notice));
        if (!context.IsCurrent) return;
        try { messages.Show(notice,context); }
        catch { /* The safe StatusMessage remains available; no diagnostic exception text or retries. */ }
    }
    private async Task LoginCore(StaffUiOperation operation, LoginRequest request)
    {
        try
        {
            if (!Current(operation)) return;
            if (operation.IsCancelled) { Publish(operation,StaffLoginNotice.Cancelled); return; }
            AuthenticationResult? result;
            try { result = await authentication.AuthenticateAsync(request,operation.Token); }
            catch { if (Current(operation)) Publish(operation,StaffLoginNotice.Uncertain); return; }
            if (!Current(operation)) return;
            if (operation.IsCancelled) { Publish(operation,Refusal(result,true)); return; }
            if (!ValidIdentity(result)) { Publish(operation,Refusal(result,false)); return; }
            ClearPassword();
            if (!Current(operation) || operation.IsCancelled) return;
            var warning = result!.Outcome == AuthenticationOutcome.CommittedWithCleanupFailure;
            if (warning) Publish(operation,StaffLoginNotice.CleanupWarning);
            if (!Current(operation) || operation.IsCancelled) return;
            var target = new StaffLoginNavigation(result.User!,Context(operation,true),warning);
            try { _ = await navigation.EnterStaffAsync(target,operation.Token); }
            catch { /* Applied state, not a later adapter exception, determines the result. */ }
            CompleteNavigation(operation, target.Context, StaffNavigationTarget.Staff, result);
        }
        finally
        {
            if (ReferenceEquals(login,operation)) { login = null; NotifyState(); }
        }
    }
    private async Task CustomerCore(StaffUiOperation operation)
    {
        try
        {
            if (!Current(operation)) return;
            if (operation.IsCancelled) { Publish(operation,StaffLoginNotice.Cancelled); return; }
            var context = Context(operation,true);
            try { _ = await navigation.EnterCustomerAsync(context,operation.Token); }
            catch { /* A post-commit error cannot undo a confirmed transition. */ }
            CompleteNavigation(operation, context, StaffNavigationTarget.Customer, null);
        }
        finally { if (ReferenceEquals(customer,operation)) { customer = null; NotifyState(); } }
    }
    private void CompleteNavigation(StaffUiOperation operation, StaffUiContext context,
        StaffNavigationTarget target, AuthenticationResult? authenticationResult)
    {
        var state = context.Seal();
        var completion = new StaffNavigationCompletion(operation.Id, operation.Generation, operation.DraftVersion, target, state);
        navigationCompletions.Add(completion);
        if (state is StaffNavigationState.Executing or StaffNavigationState.Uncertain) navigationUncertain = true;
        try { if (!navigation.TryRecordCompletion(completion)) navigationUncertain = true; }
        catch { navigationUncertain = true; }
        // Retain outcomes for the owner even if this screen has already been replaced.
        // Close the confirmed source before UI notifications can fail or reenter it.
        if (state == StaffNavigationState.Applied && Current(operation)) { EndLifecycle(); return; }
        NotifyOfPropertyChange(() => NavigationCompletions); NotifyState();
        if (!Current(operation)) return;
        if (HasNavigationUncertainty) { Publish(operation, StaffLoginNotice.NavigationUncertain); return; }
        Publish(operation, operation.IsCancelled
            ? authenticationResult == null ? StaffLoginNotice.Cancelled : Refusal(authenticationResult, true)
            : StaffLoginNotice.NavigationFailure);
    }
    private static bool ValidIdentity(AuthenticationResult? result) => result?.IsAuthenticated == true &&
        result.User is { Id: > 0, UserName: not null, AccountRevision: >= 0 } user &&
        user.UserName.Length > 0 && AccountRules.RoleAllowed(user.Role);
    private static StaffLoginNotice Refusal(AuthenticationResult? result, bool cancelled)
    {
        if (result == null) return StaffLoginNotice.Uncertain;
        if (result.FinalizationOutcome is StoreOutcome.Success or StoreOutcome.CommittedWithCleanupFailure)
            return StaffLoginNotice.FinalizationConfirmed;
        var knownFinal = result.FinalizationOutcome is null or StoreOutcome.Rejected or
            StoreOutcome.ConcurrencyConflict or StoreOutcome.TechnicalFailure;
        if (!knownFinal || result.User != null) return StaffLoginNotice.Uncertain;
        if (result.Outcome is AuthenticationOutcome.CommitUncertain or AuthenticationOutcome.UncertainOutcome or
            AuthenticationOutcome.Unknown or AuthenticationOutcome.Success or AuthenticationOutcome.CommittedWithCleanupFailure)
            return StaffLoginNotice.Uncertain;
        if (result.Outcome is not (AuthenticationOutcome.Rejected or AuthenticationOutcome.ConcurrencyConflict or
            AuthenticationOutcome.TechnicalFailure or AuthenticationOutcome.Cancelled)) return StaffLoginNotice.Uncertain;
        return cancelled || result.Outcome == AuthenticationOutcome.Cancelled ? StaffLoginNotice.Cancelled : StaffLoginNotice.Failure;
    }
    private Task Track(StaffUiOperation operation, Func<Task> body)
    {
        pending.Add(operation);
        // InvokeAsync establishes DispatcherSynchronizationContext even for an STA caller
        // without one. Busy/input capture already happened synchronously above.
        var worker = dispatcher.InvokeAsync(body,DispatcherPriority.Normal).Task.Unwrap();
        operation.Completion = Observe(worker,operation);
        return operation.Completion;
    }
    private async Task Observe(Task worker, StaffUiOperation operation)
    {
        try { await worker.ConfigureAwait(false); }
        catch { /* Dispatcher shutdown or an unexpected UI callback: observe, never leak a task exception. */ }
        finally
        {
            operation.Dispose();
            try
            {
                await dispatcher.InvokeAsync(() =>
                {
                    pending.Remove(operation);
                    if (ReferenceEquals(login,operation)) { login = null; NotifyState(); }
                    if (ReferenceEquals(customer,operation)) { customer = null; NotifyState(); }
                }).Task.ConfigureAwait(false);
            }
            catch { /* Dispatcher shutdown: no further UI work is possible. */ }
        }
    }
    internal Task DrainAsync()
    { dispatcher.VerifyAccess(); return Task.WhenAll(pending.Select(x => x.Completion).ToArray()); }
}