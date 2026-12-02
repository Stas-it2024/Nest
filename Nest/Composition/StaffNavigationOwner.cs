using System.Windows.Threading;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;

namespace Nest.Composition;

// Dispatcher-confined host state. This owner is NOT a staff authorization/session service.
internal sealed class StaffNavigationOwner
{
    private readonly Dispatcher dispatcher;
    private readonly IStaffNavigationHost host;
    private readonly StaffUiIdentifiers identifiers = new();
    private readonly Dictionary<Guid,Entry> entries = new();
    private readonly Dictionary<Guid,StaffNavigationCompletion> receipts = new();
    private readonly Dictionary<Guid,Guid> receiptSources = new();
    internal Action<Guid>? SourceApplied;
    internal Action? ResourceCleanupFailed;
    private readonly List<IStaffNavigationEffect> failedEffects = new();
    internal int CleanupFailures { get { Verify(); return failedEffects.Count; } }
    internal bool OwnerNotificationFailed { get; private set; }
    private readonly Dictionary<Guid,StaffNavigationInvestigation> investigations = new();
    private readonly HashSet<Guid> investigationReferences = new();
    private Guid generation;
    private Guid? activeSource;
    private bool closed, integrityUncertain;
    private int admitted;
    private sealed class Entry(Guid source, Guid epoch, StaffUiContext context, StaffNavigationTarget target)
    {
        internal readonly Guid Source = source, Epoch = epoch;
        internal readonly StaffUiContext Context = context;
        internal readonly StaffNavigationTarget Target = target;
        internal bool Admitted, Finished;
        internal Task<bool> Work = Task.FromResult(false);
    }
    internal StaffNavigationOwner(IStaffNavigationHost host, Dispatcher dispatcher)
    { this.host = host ?? throw new ArgumentNullException(nameof(host)); this.dispatcher = dispatcher; generation = identifiers.Next(); }
    private void Verify() => dispatcher.VerifyAccess();
    internal Guid HostGeneration { get { Verify(); return generation; } }
    internal int PendingCount { get { Verify(); return entries.Count; } }
    internal int UncertainCount { get { Verify(); return receipts.Values.Count(r=>r.State==StaffNavigationState.Uncertain && !investigations.ContainsKey(r.AttemptId)) + (integrityUncertain ? 1 : 0); } }
    internal bool RequiresRecovery { get { Verify(); return closed || integrityUncertain || UncertainCount != 0 || entries.Values.Any(e=>e.Context.State==StaffNavigationState.Uncertain); } }
    internal IReadOnlyList<StaffNavigationCompletion> Receipts { get { Verify(); return Array.AsReadOnly(receipts.Values.ToArray()); } }
    internal IStaffNavigation CreateEndpoint(Guid source) { Verify(); if (closed || source == Guid.Empty) throw new InvalidOperationException("Staff navigation is closed."); return new Endpoint(this,source); }
    internal void SetSource(Guid? source) { Verify(); if (closed) throw new InvalidOperationException("Staff navigation is closed."); generation = identifiers.Next(); activeSource = source; }
    internal void ReleaseSource(Guid source) { Verify(); if (activeSource == source) { generation = identifiers.Next(); activeSource = null; } }
    internal void Seal() { Verify(); if (closed) return; closed = true; generation = identifiers.Next(); activeSource = null; }
    private sealed class Endpoint(StaffNavigationOwner owner, Guid source) : IStaffNavigation
    {
        public bool RequiresRecovery => owner.RequiresRecovery;
        public Task<bool> EnterStaffAsync(StaffLoginNavigation request, CancellationToken token) => owner.Enter(source,request.Context,StaffNavigationTarget.Staff,request.User,token);
        public Task<bool> EnterCustomerAsync(StaffUiContext context, CancellationToken token) => owner.Enter(source,context,StaffNavigationTarget.Customer,null,token);
        public bool TryRecordCompletion(StaffNavigationCompletion completion) => owner.Record(source,completion);
    }
    private Task<bool> Enter(Guid source, StaffUiContext context, StaffNavigationTarget target, AuthenticatedUser? user, CancellationToken token)
    {
        Verify();
        if (entries.ContainsKey(context.AttemptId) || receipts.ContainsKey(context.AttemptId))
        { integrityUncertain = true; return Task.FromResult(false); }
        var entry = new Entry(source,generation,context,target);
        entries.Add(context.AttemptId,entry);
        entry.Admitted = !closed && !RequiresRecovery && admitted == 0 && activeSource == source && context.IsCurrent && !token.IsCancellationRequested;
        if (entry.Admitted) admitted++;
        entry.Work = Run(entry,user,token); return entry.Work;
    }
    private async Task<bool> Run(Entry entry, AuthenticatedUser? user, CancellationToken token)
    {
        IStaffNavigationEffect? effect = null;
        try
        {
            if (!entry.Admitted) return false;
            effect = entry.Target == StaffNavigationTarget.Staff
                ? await host.PrepareStaffAsync(user!,token) : await host.PrepareCustomerAsync(token);
            if (effect == null) throw new InvalidOperationException("Staff navigation preparation failed.");
            // Prepare is side-effect-free. No await or external callback separates this final
            // host-generation check from the context's synchronous one-shot Apply boundary.
            if (closed || RequiresRecovery || generation != entry.Epoch || activeSource != entry.Source ||
                token.IsCancellationRequested || !entry.Context.IsCurrent) return false;
            return entry.Context.TryApply(effect.Apply);
        }
        finally
        {
            var state = entry.Context.State;
            if (state == StaffNavigationState.Uncertain) { generation = identifiers.Next(); activeSource = null; }
            else if (state == StaffNavigationState.Applied && generation == entry.Epoch && activeSource == entry.Source)
            { generation = identifiers.Next(); activeSource = null; }
            try { if (effect != null) await effect.DisposeAsync(); }
            catch
            {
                // The transition remains Applied/Uncertain as recorded above. Resource release
                // failed independently: retain the opaque resource for investigation, never retry
                // it automatically and never claim the composition is safe to shut down.
                if(effect!=null)failedEffects.Add(effect);
                try { ResourceCleanupFailed?.Invoke(); } catch { OwnerNotificationFailed=true; }
                throw;
            }
            finally { entry.Finished = true; }
        }
    }
    private bool Record(Guid source, StaffNavigationCompletion completion)
    {
        Verify();
        if (completion == null || completion.AttemptId == Guid.Empty) return false;
        if (receipts.TryGetValue(completion.AttemptId,out var original))
        { if (original == completion && receiptSources[completion.AttemptId] == source) return true; integrityUncertain = true; return false; }
        if (!entries.TryGetValue(completion.AttemptId,out var entry) || entry.Source != source || !entry.Finished ||
            completion.ScreenGeneration != entry.Context.ScreenGeneration || completion.DraftVersion != entry.Context.DraftVersion ||
            completion.Target != entry.Target || completion.State != entry.Context.State || completion.State is not
                (StaffNavigationState.Applied or StaffNavigationState.NotApplied or StaffNavigationState.Uncertain))
        { integrityUncertain = true; return false; }
        receipts.Add(completion.AttemptId,completion); receiptSources.Add(completion.AttemptId,source); entries.Remove(completion.AttemptId);
        if (entry.Admitted) admitted--;
        if (completion.State == StaffNavigationState.Applied)
            try { SourceApplied?.Invoke(source); } catch { OwnerNotificationFailed = true; }
        return true;
    }
    internal bool Replay(StaffNavigationCompletion completion)
    {
        Verify();
        if (receipts.TryGetValue(completion.AttemptId,out var original)) return original == completion;
        return entries.TryGetValue(completion.AttemptId,out var entry) && Record(entry.Source,completion);
    }
    internal Task DrainAsync()
    { Verify(); return Task.WhenAll(entries.Values.Select(e=>Observe(e.Work)).ToArray()); }
    private static async Task Observe(Task task) { try { await task; } catch { /* receipt/state determine result, not driver/host text */ } }
    internal bool TryResolveAfterInvestigation(StaffNavigationInvestigation resolution)=>Resolve(resolution,false);
    internal bool TryResolveForShutdownAfterInvestigation(StaffNavigationInvestigation resolution)=>Resolve(resolution,true);
    internal IReadOnlyList<StaffNavigationInvestigation> Investigations { get { Verify();return Array.AsReadOnly(investigations.Values.ToArray()); } }
    private bool Resolve(StaffNavigationInvestigation resolution,bool shutdown)
    {
        Verify();
        if(resolution==null || closed!=shutdown || entries.Count!=0 || integrityUncertain || resolution.Reference==Guid.Empty || resolution.Expected==null ||
            resolution.EstablishedState is not (StaffNavigationState.Applied or StaffNavigationState.NotApplied) ||
            !receipts.TryGetValue(resolution.Expected.AttemptId,out var original) || original!=resolution.Expected || original.State!=StaffNavigationState.Uncertain)return false;
        if(investigations.TryGetValue(original.AttemptId,out var previous))return shutdown && previous==resolution;
        if(resolution.InspectedHostGeneration!=generation || investigationReferences.Contains(resolution.Reference))return false;
        investigations.Add(original.AttemptId,resolution);investigationReferences.Add(resolution.Reference);
        generation=identifiers.Next();activeSource=null;return true; // closed is NEVER cleared; no Apply/cleanup retry.
    }
}
