using Nest.Security.Authentication;

namespace Nest.ViewModels.Authentication;

// A narrow seam for UI orchestration tests. Production adapter delegates to the existing service.
internal interface IStaffAuthentication
{
    Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, CancellationToken cancellationToken);
}
internal sealed class StaffAuthenticationAdapter(AuthenticationService service) : IStaffAuthentication
{
    private readonly AuthenticationService service = service ?? throw new ArgumentNullException(nameof(service));
    public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, CancellationToken cancellationToken) =>
        service.AuthenticateAsync(request, cancellationToken);
}
internal interface IStaffNavigation
{
    // Prepare asynchronously, then call request.TryApply on the owning Dispatcher immediately
    // before the final effect. Recheck after awaits; do not queue an unguarded effect after checking.
    // A future Shell adapter must ALSO check its own navigation generation/active login screen.
    // true means the one-shot guarded effect completed. Cancellation cannot undo an applied effect.
    // Shared navigation owner must retain uncertain receipts across screen replacement.
    // No UI reset: inspect the host, reconcile its actual destination, then explicitly resolve
    // the owner and create a new login screen. Cancellation/reopening alone proves nothing.
    bool RequiresRecovery { get; }
    bool TryRecordCompletion(StaffNavigationCompletion completion);
    Task<bool> EnterStaffAsync(StaffLoginNavigation request, CancellationToken cancellationToken);
    Task<bool> EnterCustomerAsync(StaffUiContext context, CancellationToken cancellationToken);
}
internal interface IStaffMessages
{
    // No requests, exception details, passwords or credentials. If delivery is deferred,
    // call context.TryApply at actual delivery, never merely when enqueuing a message.
    void Show(StaffLoginNotice notice, StaffUiContext context);
}
internal enum StaffLoginNotice
{
    Failure, Uncertain, FinalizationConfirmed, CleanupWarning, Cancelling, Cancelled, NavigationFailure, NavigationUncertain
}
internal static class StaffLoginText
{
    internal static string For(StaffLoginNotice notice) => notice switch
    {
        StaffLoginNotice.Failure => "Die Anmeldung konnte nicht durchgeführt werden. Bitte prüfen Sie Ihre Eingaben.",
        StaffLoginNotice.Uncertain => "Der technische Abschluss der Anmeldung ist nicht eindeutig bestätigt. Änderungen können bereits gespeichert sein. Bitte lassen Sie den aktuellen Stand prüfen.",
        StaffLoginNotice.FinalizationConfirmed => "Die Anmeldung wurde nicht geöffnet. Der technische Abschluss wurde bestätigt. Änderungen können bereits gespeichert sein. Bitte lassen Sie den aktuellen Stand prüfen.",
        StaffLoginNotice.CleanupWarning => "Die Anmeldung wurde bestätigt. Beim Freigeben technischer Ressourcen ist ein Fehler aufgetreten.",
        StaffLoginNotice.Cancelling => "Die Anmeldung wird abgebrochen. Der technische Abschluss wird noch abgewartet.",
        StaffLoginNotice.Cancelled => "Die Anmeldung wurde abgebrochen.",
        StaffLoginNotice.NavigationUncertain => "Der Zustand des Ansichtswechsels ist nicht eindeutig bestätigt. Ein weiterer Wechsel ist bis zur Prüfung gesperrt.",
        StaffLoginNotice.NavigationFailure => "Die Ansicht konnte nicht geöffnet werden. Bitte versuchen Sie den Wechsel erneut.",
        _ => "Die Anmeldung konnte nicht durchgeführt werden."
    };
}
internal sealed class StaffLoginNavigation
{
    internal StaffLoginNavigation(AuthenticatedUser user, StaffUiContext context, bool cleanupWarning)
    { User = user; Context = context; CleanupWarning = cleanupWarning; }
    internal AuthenticatedUser User { get; }
    internal StaffUiContext Context { get; }
    internal bool CleanupWarning { get; }
    internal bool WasApplied => Context.WasApplied;
    internal bool TryApply(Action<AuthenticatedUser> effect) => Context.TryApply(() => effect(User));
    public override string ToString() => "StaffLoginNavigation [redacted]";
}
// Account UI orchestration seams. No SQL, credentials, requester authorization or new storage.
internal interface IStaffAccountManagement
{
    Task<UserWriteResult> CreateAsync(CreateUserRequest request, CancellationToken token);
    Task<UserWriteResult> EditAsync(EditUserRequest request, CancellationToken token);
    Task<UserWriteResult> DeleteAsync(AccountStamp expected, CancellationToken token);
}
internal sealed class StaffAccountManagementAdapter(UserManagementService service) : IStaffAccountManagement
{
    private readonly UserManagementService service = service ?? throw new ArgumentNullException(nameof(service));
    public Task<UserWriteResult> CreateAsync(CreateUserRequest request, CancellationToken token) => service.CreateUserAsync(request, token);
    public Task<UserWriteResult> EditAsync(EditUserRequest request, CancellationToken token) => service.EditUserAsync(request, token);
    public Task<UserWriteResult> DeleteAsync(AccountStamp expected, CancellationToken token) => service.SoftDeleteAsync(expected, token);
}
internal enum StaffNavigationState { Unused, Executing, Applied, NotApplied, Uncertain }
internal enum StaffNavigationTarget { Staff, Customer }
internal sealed record StaffNavigationCompletion(Guid AttemptId, Guid ScreenGeneration, Guid DraftVersion,
    StaffNavigationTarget Target, StaffNavigationState State)
{
    public override string ToString() => "StaffNavigationCompletion [redacted]";
}
internal enum StaffAccountReadState { NotLoaded, Loaded, Empty, Cancelled, TechnicalFailure, InvalidResult, Stale }
internal enum StaffAccountWriteKind { Create, Profile, Password, ProfileAndPassword, SoftDelete }
internal sealed record StaffAccountWriteContext(Guid OperationId, Guid ScreenGeneration, Guid DraftVersion,
    StaffAccountWriteKind Kind, AccountStamp? Expected)
{
    // Create has NO assumed ID. No profile, username, password or credential belongs in this receipt.
    public override string ToString() => "StaffAccountWriteContext [redacted]";
}
internal sealed record StaffAccountWriteReceipt(StaffAccountWriteContext Context, StoreOutcome Outcome)
{
    public override string ToString() => "StaffAccountWriteReceipt [redacted]";
}
// Atomic immutable snapshot. DataVersion is a catalog freshness epoch, NOT a SQL revision.
// ActivityVersion changes at every begin/end to detect reads crossing even rejected writes.
internal readonly record struct StaffAccountJournalState(Guid DataVersion, Guid ActivityVersion,
    bool HasPendingWrites, bool HasUncertainResult)
{
    internal bool IsValid => DataVersion != Guid.Empty && ActivityVersion != Guid.Empty;
    internal bool BlocksWrites => !IsValid || HasPendingWrites || HasUncertainResult;
}
internal interface IStaffAccountWriteJournal
{
    // One shared owner across all account screens. State access and both transitions must be
    // linearizable/thread-safe. No callbacks while holding its synchronization lock.
    StaffAccountJournalState State { get; }
    // Raised AFTER atomic state publication; may run on any thread. Consumers marshal to their
    // Dispatcher and unsubscribe on deactivation. State/atomic admission, not this event, guards writes.
    event Action Changed;
    // Atomically: validate context, expected DataVersion, no pending/uncertain writes; register
    // once and change ActivityVersion. Never split version checking from registration.
    bool TryBegin(StaffAccountWriteContext context, Guid expectedDataVersion);
    // Validate FULL original context; only its owner may finish it. Identical repeats acknowledge
    // the retained receipt without changing state; contradictory/foreign completions fail closed.
    // Atomically retain outcome, invalidate DataVersion for committed/conflict/uncertain/invalid
    // outcomes, change ActivityVersion, and only THEN clear pending. No unblocked stale interval.
    // Rejected/TechnicalFailure/Cancelled prove no changes: preserve DataVersion.
    // Unknown/invalid outcomes remain uncertain and blocked. No credential data in this owner.
    bool TryComplete(StaffAccountWriteReceipt receipt);
    // No reset API. Future explicit external investigation resolves the owner, then recreates
    // the screen. Successful reading alone does not resolve an uncertain password/create.
    // Closing owner must stop admission, deactivate ALL retained screens, await ALL DrainAsync
    // tasks/receipt acknowledgements, then stop Dispatcher. In-memory state cannot survive a crash.
}
internal interface IStaffAccountConfirmation
{
    // Only safe ID/stamp/context. Recheck live context AFTER awaiting confirmation, before admission.
    Task<bool> ConfirmDeleteAsync(StaffAccountWriteContext context, StaffUiContext validity, CancellationToken token);
}
