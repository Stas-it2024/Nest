using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;

namespace Nest.Composition;

// In-memory, scope-owned operational state, NOT a durable audit log or crash-recovery mechanism.
// Process exit loses it. There is no automatic resolution, persistence, account data or credential.
internal sealed class StaffAccountWriteJournal : IStaffAccountWriteJournal
{
    private readonly object sync = new();
    private readonly StaffUiIdentifiers identifiers = new();
    private readonly Dictionary<Guid,StaffAccountWriteContext> pending = new();
    private readonly Dictionary<Guid,StaffAccountWriteReceipt> completed = new();
    private readonly Dictionary<Guid,StaffAccountInvestigation> investigations = new();
    private readonly HashSet<Guid> investigationReferences = new();
    private readonly Queue<Action[]> notifications = new();
    private Action? subscribers;
    private Guid dataVersion, activityVersion;
    private bool publishing, sealedForWrites, integrityUncertain;
    private long subscriberFailures;
    internal StaffAccountWriteJournal() { dataVersion = identifiers.Next(); activityVersion = identifiers.Next(); }
    private static bool Definite(StoreOutcome o) => o is StoreOutcome.Success or StoreOutcome.CommittedWithCleanupFailure or
        StoreOutcome.Rejected or StoreOutcome.ConcurrencyConflict or StoreOutcome.TechnicalFailure or StoreOutcome.Cancelled;
    private bool Uncertain => integrityUncertain || completed.Values.Any(r => !Definite(r.Outcome) && !investigations.ContainsKey(r.Context.OperationId));
    public StaffAccountJournalState State { get { lock(sync) return new(dataVersion,activityVersion,pending.Count != 0,Uncertain); } }
    internal IReadOnlyList<StaffAccountWriteReceipt> Receipts { get { lock(sync) return Array.AsReadOnly(completed.Values.ToArray()); } }
    internal IReadOnlyList<StaffAccountInvestigation> Investigations { get { lock(sync) return Array.AsReadOnly(investigations.Values.ToArray()); } }
    internal bool IsPending(Guid operationId) { lock(sync) return pending.ContainsKey(operationId); }
    internal int PendingCount { get { lock(sync) return pending.Count; } }
    internal int UncertainCount { get { lock(sync) return completed.Values.Count(r=>!Definite(r.Outcome) && !investigations.ContainsKey(r.Context.OperationId)) + (integrityUncertain ? 1 : 0); } }
    internal long SubscriberFailures { get { lock(sync) return subscriberFailures; } }
    internal int SubscriberCount { get { lock(sync) return subscribers?.GetInvocationList().Length ?? 0; } }
    public event Action Changed { add { lock(sync) subscribers += value; } remove { lock(sync) subscribers -= value; } }
    private static bool Valid(StaffAccountWriteContext? c) => c != null && c.OperationId != Guid.Empty &&
        c.ScreenGeneration != Guid.Empty && c.DraftVersion != Guid.Empty && (c.Kind == StaffAccountWriteKind.Create ? c.Expected == null :
        c.Kind is StaffAccountWriteKind.Profile or StaffAccountWriteKind.Password or StaffAccountWriteKind.ProfileAndPassword or StaffAccountWriteKind.SoftDelete &&
        c.Expected is { UserId: > 0, CredentialRevision: >= 0, AccountRevision: >= 0 });
    // Called under sync. Exactly one publisher drains transition-ordered subscriber snapshots.
    private bool QueueNotification()
    {
        notifications.Enqueue(subscribers?.GetInvocationList().Cast<Action>().ToArray() ?? Array.Empty<Action>());
        if (publishing) return false; publishing = true; return true;
    }
    private void Publish(bool lead)
    {
        if (!lead) return;
        while (true)
        {
            Action[] next;
            lock(sync)
            { if (notifications.Count == 0) { publishing = false; return; } next = notifications.Dequeue(); }
            foreach (var callback in next)
                try { callback(); }
                catch { lock(sync) { if (subscriberFailures < long.MaxValue) subscriberFailures++; } }
        }
        // Changed is an invalidation signal, not a historical snapshot: State always reads the
        // latest committed transition. Callbacks must be nonblocking; reentrant transitions queue.
    }
    public bool TryBegin(StaffAccountWriteContext context, Guid expectedDataVersion)
    {
        bool publish;
        lock(sync)
        {
            if (!Valid(context) || sealedForWrites || pending.Count != 0 || Uncertain || expectedDataVersion != dataVersion ||
                pending.ContainsKey(context.OperationId) || completed.ContainsKey(context.OperationId)) return false;
            var nextActivity = identifiers.Next();
            pending.Add(context.OperationId,context); activityVersion = nextActivity; publish = QueueNotification();
        }
        Publish(publish); return true;
    }
    public bool TryComplete(StaffAccountWriteReceipt receipt)
    {
        if (receipt == null || !Valid(receipt.Context)) return false;
        bool publish, accepted;
        lock(sync)
        {
            var id = receipt.Context.OperationId;
            if (completed.TryGetValue(id,out var original))
            {
                if (original == receipt) return true;
                integrityUncertain = true; dataVersion = identifiers.Next(); activityVersion = identifiers.Next();
                publish = QueueNotification(); accepted = false; // Never overwrite the acknowledged receipt.
            }
            else
            {
                if (!pending.TryGetValue(id,out var registered) || registered != receipt.Context) return false;
                var nextActivity = identifiers.Next();
                var nextData = receipt.Outcome is StoreOutcome.Rejected or StoreOutcome.TechnicalFailure or StoreOutcome.Cancelled
                    ? dataVersion : identifiers.Next();
                completed.Add(id,receipt); dataVersion = nextData; activityVersion = nextActivity;
                pending.Remove(id); publish = QueueNotification(); accepted = true;
            }
        }
        Publish(publish); return accepted;
    }
    internal void SealForWrites()
    {
        bool publish;
        lock(sync)
        { if (sealedForWrites) return; sealedForWrites = true; dataVersion = identifiers.Next(); activityVersion = identifiers.Next(); publish = QueueNotification(); }
        Publish(publish); // Completions remain admissible after sealing.
    }
    internal bool TryResolveAfterInvestigation(StaffAccountInvestigation resolution) => Resolve(resolution,false);
    internal bool TryResolveForShutdownAfterInvestigation(StaffAccountInvestigation resolution) => Resolve(resolution,true);
    private bool Resolve(StaffAccountInvestigation resolution,bool shutdown)
    {
        if (resolution == null || resolution.Reference == Guid.Empty || resolution.Expected == null || !Valid(resolution.Expected.Context) ||
            resolution.EstablishedOutcome is not (StoreOutcome.Success or StoreOutcome.CommittedWithCleanupFailure or StoreOutcome.Rejected or StoreOutcome.TechnicalFailure)) return false;
        bool publish;
        lock(sync)
        {
            var id=resolution.Expected.Context.OperationId;
            if(sealedForWrites!=shutdown || pending.Count!=0 || integrityUncertain ||
                !completed.TryGetValue(id,out var original) || original!=resolution.Expected || Definite(original.Outcome))return false;
            if(original.Context.Kind==StaffAccountWriteKind.Create && AccountRules.Committed(resolution.EstablishedOutcome)
                ? resolution.ConfirmedCreatedId is not >0 : resolution.ConfirmedCreatedId!=null)return false;
            if(investigations.TryGetValue(id,out var previous))return shutdown && previous==resolution;
            if(investigationReferences.Contains(resolution.Reference))return false;
            investigations.Add(id,resolution);investigationReferences.Add(resolution.Reference);
            dataVersion=identifiers.Next();activityVersion=identifiers.Next();publish=QueueNotification();
        }
        Publish(publish);return true; // sealedForWrites is NEVER cleared.
    }
}
