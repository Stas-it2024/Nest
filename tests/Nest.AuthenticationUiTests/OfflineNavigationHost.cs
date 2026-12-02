using Nest.Composition;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
namespace AuthenticationUiTests;
internal enum OfflineNavigationMode { Normal, HoldPreparation, UncertainBeforeEffect, UncertainAfterEffect }
internal sealed class OfflineNavigationHost(OfflineSyntheticServices services,System.Action<string> apply) : IStaffNavigationHost
{
    internal OfflineNavigationMode Next;
    private StaffUiComposition? owner;
    private readonly List<Fact> facts=new();
    private readonly Dictionary<Guid,StaffNavigationInvestigation> evidence=new();
    private sealed class Fact(StaffNavigationTarget target,string destination,OfflineNavigationMode mode)
    {internal StaffNavigationTarget Target=target;internal string Destination=destination;internal OfflineNavigationMode Mode=mode;internal bool? Applied;internal bool Started,Finished;}
    internal void Attach(StaffUiComposition scope){if(owner!=null)throw new InvalidOperationException("Offline navigation already attached.");owner=scope;}
    public Task<IStaffNavigationEffect> PrepareStaffAsync(AuthenticatedUser user,CancellationToken token)=>Prepare(StaffNavigationTarget.Staff,user.Role==StaffRole.Admin?"Admin":"Receptionist");
    public Task<IStaffNavigationEffect> PrepareCustomerAsync(CancellationToken token)=>Prepare(StaffNavigationTarget.Customer,"Kundenportal");
    private async Task<IStaffNavigationEffect> Prepare(StaffNavigationTarget target,string destination)
    {
        var mode=Next;var fact=new Fact(target,destination,mode);facts.Add(fact);
        await services.PauseAsync(mode==OfflineNavigationMode.HoldPreparation);
        return new Effect(fact,apply); // No visible mutation during preparation.
    }
    private sealed class Effect(Fact fact,System.Action<string> apply) : IStaffNavigationEffect
    {
        public void Apply()
        {
            fact.Started=true;
            if(fact.Mode==OfflineNavigationMode.UncertainBeforeEffect){fact.Applied=false;throw new InvalidOperationException("Synthetic pre-effect fault.");}
            apply(fact.Destination);fact.Applied=true;
            if(fact.Mode==OfflineNavigationMode.UncertainAfterEffect)throw new InvalidOperationException("Synthetic post-effect fault.");
        }
        public ValueTask DisposeAsync(){if(!fact.Started)fact.Applied=false;fact.Finished=true;return ValueTask.CompletedTask;}
    }
    internal IReadOnlyList<StaffNavigationInvestigation> Investigate(StaffUiComposition scope)
    {
        if(!ReferenceEquals(scope,owner))throw new InvalidOperationException("Foreign offline scope.");var result=new List<StaffNavigationInvestigation>();
        foreach(var receipt in scope.Navigation.Receipts.Where(r=>r.State==StaffNavigationState.Uncertain))
        {
            if(evidence.TryGetValue(receipt.AttemptId,out var old)){if(old.Expected!=receipt)throw new InvalidOperationException("Offline navigation receipt mismatch.");result.Add(old);continue;}
            var candidates=facts.Where(f=>f.Target==receipt.Target && f.Finished && f.Mode is OfflineNavigationMode.UncertainBeforeEffect or OfflineNavigationMode.UncertainAfterEffect).ToArray();
            if(candidates.Length!=1 || candidates[0].Applied==null)throw new InvalidOperationException("Offline host fact is not uniquely verified.");
            var resolution=new StaffNavigationInvestigation(Guid.NewGuid(),receipt,scope.Navigation.HostGeneration,candidates[0].Applied==true?StaffNavigationState.Applied:StaffNavigationState.NotApplied);
            evidence.Add(receipt.AttemptId,resolution);result.Add(resolution);
        }
        return result.AsReadOnly();
    }
}
