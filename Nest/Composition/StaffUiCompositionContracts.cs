using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;

namespace Nest.Composition;

// The isolated host prepares without changing the visible destination. Apply is a synchronous,
// final host commit (never async void). Cleanup may fail AFTER Apply and must not undo its result.
internal interface IStaffNavigationHost
{
    Task<IStaffNavigationEffect> PrepareStaffAsync(AuthenticatedUser user, CancellationToken token);
    Task<IStaffNavigationEffect> PrepareCustomerAsync(CancellationToken token);
}
internal interface IStaffNavigationEffect : IAsyncDisposable { void Apply(); }
internal enum StaffUiCloseOutcome { Completed, InvestigationRequired, Incomplete }
internal sealed record StaffUiCloseResult(StaffUiCloseOutcome Outcome, int PendingWrites, int PendingNavigations,
    int UncertainWrites, int UncertainNavigations, int RetainedScreens, int CleanupFailures = 0)
{
    internal bool CanStopDispatcher => Outcome == StaffUiCloseOutcome.Completed;
}
// A reference to an authoritative EXTERNAL investigation, not proof by itself. Only a trusted
// future administrative caller may submit it; this is not an authorization mechanism or UI reset.
// Original ambiguous receipts are retained. No credential verification belongs in this API.
internal sealed record StaffAccountInvestigation(Guid Reference, StaffAccountWriteReceipt Expected,
    StoreOutcome EstablishedOutcome, int? ConfirmedCreatedId = null);
internal sealed record StaffNavigationInvestigation(Guid Reference, StaffNavigationCompletion Expected,
    Guid InspectedHostGeneration, StaffNavigationState EstablishedState);

// Scope-local unique tokens, with collision detection and no arithmetic/overflow. Used identifiers
// remain reserved for the scope's lifetime. No externally supplied generator/callback under locks.
internal sealed class StaffUiIdentifiers
{
    private readonly HashSet<Guid> used = new();
    internal Guid Next()
    {
        for (var attempt = 0; attempt < 64; attempt++)
        { var value = Guid.NewGuid(); if (value != Guid.Empty && used.Add(value)) return value; }
        throw new InvalidOperationException("Staff UI identifier allocation failed.");
    }
}
