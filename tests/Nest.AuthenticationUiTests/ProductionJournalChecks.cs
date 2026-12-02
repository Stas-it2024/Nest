using Nest.Composition;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal static class ProductionJournalChecks
{
    internal static StaffAccountWriteContext Context(StaffAccountWriteKind kind=StaffAccountWriteKind.Profile)=>
        new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),kind,kind==StaffAccountWriteKind.Create?null:new AccountStamp(11,3,8));
    internal static async Task Run()
    {
        foreach(var outcome in new[]{StoreOutcome.Unknown,StoreOutcome.Success,StoreOutcome.ConcurrencyConflict,StoreOutcome.Rejected,
            StoreOutcome.CommitUncertain,StoreOutcome.UncertainOutcome,StoreOutcome.CommittedWithCleanupFailure,StoreOutcome.TechnicalFailure,StoreOutcome.Cancelled,(StoreOutcome)999})
        await Case("production journal outcome "+(int)outcome,async()=>
        {
            var j=new StaffAccountWriteJournal();var c=Context();var before=j.State;
            Check(before.IsValid && !before.BlocksWrites && j.TryBegin(c,before.DataVersion));var started=j.State;
            Check(started.HasPendingWrites && started.DataVersion==before.DataVersion && started.ActivityVersion!=before.ActivityVersion);
            var receipt=new StaffAccountWriteReceipt(c,outcome);Check(j.TryComplete(receipt));var done=j.State;
            var noChanges=outcome is StoreOutcome.Rejected or StoreOutcome.TechnicalFailure or StoreOutcome.Cancelled;
            var uncertain=outcome is StoreOutcome.Unknown or StoreOutcome.CommitUncertain or StoreOutcome.UncertainOutcome || (int)outcome==999;
            Check(!done.HasPendingWrites && done.ActivityVersion!=started.ActivityVersion && (done.DataVersion==before.DataVersion)==noChanges);
            Check(done.HasUncertainResult==uncertain && j.Receipts.Single()==receipt);
            Check(j.TryComplete(receipt) && j.State==done && j.Receipts.Count==1,"idempotent completed receipt");
            Check(!j.TryBegin(c,done.DataVersion),"completed operation ID cannot be reused");
            await Task.CompletedTask;
        });
        await Case("production journal simultaneous admission and stale expected version",async()=>
        {
            var j=new StaffAccountWriteJournal();var a=Context();var b=Context();var initial=j.State;
            var go=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var x=Task.Run(async()=>{await go.Task;return j.TryBegin(a,initial.DataVersion);});
            var y=Task.Run(async()=>{await go.Task;return j.TryBegin(b,initial.DataVersion);});go.TrySetResult();
            var result=await Task.WhenAll(x,y).WaitAsync(TimeSpan.FromSeconds(5));Check(result.Count(z=>z)==1 && j.PendingCount==1);
            Check(j.TryComplete(new(result[0]?a:b,StoreOutcome.Success)));
            Check(!j.TryBegin(Context(),initial.DataVersion) && !j.TryBegin(Context(),Guid.Empty));
            var last=Context();Check(j.TryBegin(last,j.State.DataVersion));Check(j.TryComplete(new(last,StoreOutcome.Rejected)));
        });
        foreach(var field in new[]{"id","generation","draft","kind","stamp"})
        await Case("production journal rejects foreign full context "+field,async()=>
        {
            var j=new StaffAccountWriteJournal();var c=Context();Check(j.TryBegin(c,j.State.DataVersion));var before=j.State;
            var foreign=field switch{"id"=>c with{OperationId=Guid.NewGuid()},"generation"=>c with{ScreenGeneration=Guid.NewGuid()},
                "draft"=>c with{DraftVersion=Guid.NewGuid()},"kind"=>c with{Kind=StaffAccountWriteKind.Password},_=>c with{Expected=new AccountStamp(29,3,8)}};
            Check(!j.TryComplete(new(foreign,StoreOutcome.Success)) && j.PendingCount==1 && j.State==before && j.Receipts.Count==0);
            Check(j.TryComplete(new(c,StoreOutcome.Rejected)));await Task.CompletedTask;
        });
        await Case("production journal never overwrites confirmed receipt on contradiction",async()=>
        {
            var j=new StaffAccountWriteJournal();var c=Context();Check(j.TryBegin(c,j.State.DataVersion));var confirmed=new StaffAccountWriteReceipt(c,StoreOutcome.Success);
            Check(j.TryComplete(confirmed));var version=j.State.DataVersion;
            Check(!j.TryComplete(confirmed with{Outcome=StoreOutcome.TechnicalFailure}));
            Check(j.Receipts.Single()==confirmed && j.State.BlocksWrites && j.State.DataVersion!=version && !j.TryBegin(Context(),j.State.DataVersion));
            await Task.CompletedTask;
        });
        await Case("production journal ordered nonrecursive notifications and isolated subscriber errors",async()=>
        {
            var j=new StaffAccountWriteJournal();var c=Context();var trace=new List<string>();var nested=false;var inHandler=false;var completed=false;var old=j.State.DataVersion;
            j.Changed+=()=>{trace.Add("throw");throw new InvalidOperationException("synthetic subscriber");};
            j.Changed+=()=>
            {
                if(inHandler)nested=true;inHandler=true;trace.Add("reentrant");
                if(j.State.HasPendingWrites)completed=j.TryComplete(new(c,StoreOutcome.Success));
                inHandler=false;
            };
            var staleAccepted=false;var sawUnblockedOldVersion=false;
            j.Changed+=()=>{trace.Add("last");var s=j.State;if(!s.HasPendingWrites){sawUnblockedOldVersion|=s.DataVersion==old;staleAccepted|=j.TryBegin(Context(),old);}};
            Check(j.TryBegin(c,old));
            Check(completed && !nested && !sawUnblockedOldVersion && !staleAccepted && j.PendingCount==0);
            Check(trace.SequenceEqual(new[]{"throw","reentrant","last","throw","reentrant","last"}));
            Check(j.SubscriberFailures==2 && j.Receipts.Single().Outcome==StoreOutcome.Success);
            await Task.CompletedTask;
        });
        await Case("production journal close seals admission but accepts admitted completion",async()=>
        {
            var j=new StaffAccountWriteJournal();var c=Context();Check(j.TryBegin(c,j.State.DataVersion));var old=j.State;
            j.SealForWrites();var sealedState=j.State;Check(sealedState.HasPendingWrites && sealedState.DataVersion!=old.DataVersion);
            Check(!j.TryBegin(Context(),sealedState.DataVersion) && j.TryComplete(new(c,StoreOutcome.Success)));
            j.SealForWrites();Check(!j.TryBegin(Context(),j.State.DataVersion) && j.PendingCount==0 && j.Receipts.Count==1);await Task.CompletedTask;
        });
        await Case("production journal versions and operation IDs do not wrap or repeat",async()=>
        {
            var j=new StaffAccountWriteJournal();var tokens=new HashSet<Guid>{j.State.DataVersion,j.State.ActivityVersion};
            for(var n=0;n<100;n++)
            {
                var c=Context();Check(j.TryBegin(c,j.State.DataVersion));Check(tokens.Add(j.State.ActivityVersion));
                Check(j.TryComplete(new(c,StoreOutcome.Success)));Check(tokens.Add(j.State.ActivityVersion) && tokens.Add(j.State.DataVersion));
            }
            Check(j.Receipts.Count==100 && !j.State.BlocksWrites);await Task.CompletedTask;
        });
        await Case("external investigation is explicit precise and retains ambiguous original",async()=>
        {
            var j=new StaffAccountWriteJournal();var c=Context(StaffAccountWriteKind.Create);Check(j.TryBegin(c,j.State.DataVersion));
            var original=new StaffAccountWriteReceipt(c,StoreOutcome.CommitUncertain);Check(j.TryComplete(original));
            Check(!j.TryResolveAfterInvestigation(new(Guid.NewGuid(),original,StoreOutcome.Success)),"created identity cannot be guessed");
            var resolution=new StaffAccountInvestigation(Guid.NewGuid(),original,StoreOutcome.Success,73);
            Check(j.TryResolveAfterInvestigation(resolution) && !j.State.BlocksWrites && j.Receipts.Single()==original);
            Check(j.Investigations.Single()==resolution && !j.TryResolveAfterInvestigation(resolution));
            Check(!j.TryBegin(c,j.State.DataVersion));await Task.CompletedTask;
        });
        await Case("journal stores no secret-bearing request/model fields",async()=>
        {
            var fields=typeof(StaffAccountWriteJournal).GetFields(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
            Check(fields.All(f=>f.FieldType!=typeof(AuthenticationSnapshot) && f.FieldType!=typeof(CreateUserRequest) && f.FieldType!=typeof(EditUserRequest) && f.FieldType!=typeof(PreparedCredential) && f.FieldType!=typeof(string)));
            await Task.CompletedTask;
        });
    }
}
