using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

// TEST DOUBLE ONLY. Lock-serialized transitions; notifications outside the lock on the caller's
// thread. Violations are retained and asserted OUTSIDE production catch blocks.
internal sealed class AccountJournalFake : IStaffAccountWriteJournal
{
    private readonly object gate = new();
    private readonly Dictionary<Guid,StaffAccountWriteContext> pending = new();
    private readonly Dictionary<Guid,StaffAccountWriteReceipt> receipts = new();
    private readonly List<string> violations = new();
    private Guid dataVersion = Guid.NewGuid(), activityVersion = Guid.NewGuid();
    private bool integrityUncertain;
    private Action? changed;
    internal bool ThrowBegin, RefuseBegin, ThrowComplete, RefuseComplete;
    // Deterministic test barriers only; not part of the journal contract or production wiring.
    internal Action? BeforeBegin, CompletionInsideGate;
    internal Func<StaffAccountWriteReceipt,StaffAccountWriteReceipt>? CompletionOverride;
    internal IReadOnlyDictionary<Guid,StaffAccountWriteContext> Pending { get { lock(gate) return new Dictionary<Guid,StaffAccountWriteContext>(pending); } }
    internal IReadOnlyList<StaffAccountWriteReceipt> Receipts { get { lock(gate) return receipts.Values.ToArray(); } }
    internal int SubscriberCount { get { lock(gate) return changed?.GetInvocationList().Length ?? 0; } }
    private bool Uncertain => integrityUncertain || receipts.Values.Any(r=>r.Outcome is not
        (StoreOutcome.Success or StoreOutcome.CommittedWithCleanupFailure or StoreOutcome.Rejected or
         StoreOutcome.TechnicalFailure or StoreOutcome.Cancelled or StoreOutcome.ConcurrencyConflict));
    public StaffAccountJournalState State { get { lock(gate) return new(dataVersion,activityVersion,pending.Count>0,Uncertain); } }
    internal bool HasUncertainResult => State.HasUncertainResult;
    internal bool BlocksWrites => State.BlocksWrites;
    public event Action Changed { add { lock(gate) changed+=value; } remove { lock(gate) changed-=value; } }
    private void Publish(Action? observers)
    {
        if(observers==null)return;
        foreach(Action observer in observers.GetInvocationList())
            try { observer(); } catch { lock(gate) violations.Add("notification-fault"); }
    }
    private static bool Valid(StaffAccountWriteContext c) => c != null && c.OperationId!=Guid.Empty &&
        c.ScreenGeneration!=Guid.Empty && c.DraftVersion!=Guid.Empty &&
        (c.Kind==StaffAccountWriteKind.Create ? c.Expected==null :
            c.Kind is StaffAccountWriteKind.Profile or StaffAccountWriteKind.Password or StaffAccountWriteKind.ProfileAndPassword or StaffAccountWriteKind.SoftDelete &&
            c.Expected is { UserId:>0,CredentialRevision:>=0,AccountRevision:>=0 });
    public bool TryBegin(StaffAccountWriteContext context,Guid expectedDataVersion)
    {
        BeforeBegin?.Invoke();
        if(ThrowBegin)throw new InvalidOperationException("synthetic-journal-private");
        Action? observers;
        lock(gate)
        {
            if(!Valid(context)){violations.Add("invalid-context");return false;}
            if(pending.ContainsKey(context.OperationId)||receipts.ContainsKey(context.OperationId))
            {violations.Add("duplicate-begin");return false;}
            if(RefuseBegin || expectedDataVersion!=dataVersion || pending.Count>0 || Uncertain)return false;
            pending.Add(context.OperationId,context);activityVersion=Guid.NewGuid();observers=changed;
        }
        Publish(observers);return true;
    }
    public bool TryComplete(StaffAccountWriteReceipt receipt)
    {
        if(CompletionOverride!=null)receipt=CompletionOverride(receipt);
        if(ThrowComplete)throw new InvalidOperationException("synthetic-journal-private");
        Action? observers;bool accepted;
        lock(gate)
        {
            if(RefuseComplete)return false;
            if(receipt==null){violations.Add("null-receipt");return false;}
            if(receipts.TryGetValue(receipt.Context.OperationId,out var previous))
            {
                if(previous==receipt)return true; // Idempotent acknowledgement, no epoch/event change.
                violations.Add("contradictory-completion");integrityUncertain=true;
                dataVersion=Guid.NewGuid();activityVersion=Guid.NewGuid();observers=changed;accepted=false;
            }
            else if(!pending.TryGetValue(receipt.Context.OperationId,out var registered) || registered!=receipt.Context)
            {violations.Add("foreign-context");return false;}
            else
            {
                receipts.Add(receipt.Context.OperationId,receipt);
                if(receipt.Outcome is not (StoreOutcome.Rejected or StoreOutcome.TechnicalFailure or StoreOutcome.Cancelled))
                    dataVersion=Guid.NewGuid();
                activityVersion=Guid.NewGuid();
                CompletionInsideGate?.Invoke();
                pending.Remove(receipt.Context.OperationId); // Last step inside the SAME atomic transition.
                observers=changed;accepted=true;
            }
        }
        Publish(observers);return accepted;
    }
    internal void VerifyNoViolations()
    { lock(gate) Check(violations.Count==0,"no hidden journal contract violations"); }
    internal void ExpectViolations(params string[] expected)
    { lock(gate) { Check(violations.SequenceEqual(expected),"explicit journal contract violations");violations.Clear(); } }
}
