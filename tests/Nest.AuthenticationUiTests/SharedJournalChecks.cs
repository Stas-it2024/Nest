using Caliburn.Micro;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal static class SharedJournalChecks
{
    private static StaffAccountWriteContext Context() => new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),StaffAccountWriteKind.Profile,new(11,3,8));
    private static AccountListResult Fresh(bool deleted=false) => AccountListResult.Success(deleted
        ? new[]{AccountsFixture.Summary(29)} : new[]{AccountsFixture.Summary(11,30,80),AccountsFixture.Summary(73,1,1,"synthetic-created")});
    private static Task StartWrite(AccountsFixture f,StaffAccountWriteKind kind)
    {
        if(kind==StaffAccountWriteKind.Create){f.NewDraft();return f.Vm.Hinzufügen();}
        f.Select();
        if(kind is StaffAccountWriteKind.Profile or StaffAccountWriteKind.ProfileAndPassword)f.Vm.FullName="Edited A";
        if(kind is StaffAccountWriteKind.Password or StaffAccountWriteKind.ProfileAndPassword)f.Vm.Password=AccountsFixture.Secret;
        if(kind==StaffAccountWriteKind.SoftDelete){f.Confirmation.Result.TrySetResult(true);return f.Vm.Löschen();}
        return f.Vm.Aktualisieren();
    }
    internal static async Task Run()
    {
        foreach(var kind in new[]{StaffAccountWriteKind.Profile,StaffAccountWriteKind.Password,StaffAccountWriteKind.ProfileAndPassword,
            StaffAccountWriteKind.Create,StaffAccountWriteKind.SoftDelete})
        foreach(var readFirst in new[]{false,true})
        await Case("two live account screens crossing committed write "+kind+" read-first="+readFirst,async()=>
        {
            var journal=new AccountJournalFake();await using var a=new AccountsFixture(journal:journal);await using var b=new AccountsFixture(journal:journal);
            await a.Start();await b.Start();b.Select();b.Vm.FullName="Unsaved B";b.Vm.Password="Unsaved B password";
            var before=journal.State;var write=StartWrite(a,kind);await a.Management.Wait(1);
            Check(journal.State.HasPendingWrites && journal.State.ActivityVersion!=before.ActivityVersion && journal.State.DataVersion==before.DataVersion);
            Check(!b.Vm.IsListCurrent && !b.Vm.IsSelectionCurrent && !b.Vm.CanAktualisieren);
            var read=b.Vm.Reload();await b.Directory.Wait(2);
            if(readFirst){b.Directory.Calls[1].Result.TrySetResult(AccountsFixture.Rows());await read;}
            a.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));await a.Directory.Wait(2);
            Check(!journal.State.HasPendingWrites && journal.State.DataVersion!=before.DataVersion);
            if(!readFirst){b.Directory.Calls[1].Result.TrySetResult(AccountsFixture.Rows());await read;}
            a.Directory.Calls[1].Result.TrySetResult(Fresh(kind==StaffAccountWriteKind.SoftDelete));await write;
            await b.Vm.DrainNotificationsAsync();
            Check(!b.Vm.IsListCurrent && !b.Vm.IsSelectionCurrent && b.Vm.ReadState==StaffAccountReadState.Stale);
            Check(b.Vm.SelectedUser!.Stamp==new AccountStamp(11,3,8) && b.Vm.FullName=="Unsaved B" && b.Vm.Password=="Unsaved B password");
            await b.Vm.Aktualisieren();await b.Vm.Löschen();Check(b.Management.Calls.Count==0 && b.Confirmation.Calls==0,"direct stale actions denied");
            var reload=b.Vm.Reload();await b.Directory.Wait(3);b.Directory.Calls[2].Result.TrySetResult(Fresh(kind==StaffAccountWriteKind.SoftDelete));await reload;
            Check(b.Vm.IsListCurrent && b.Vm.Password=="" && b.Management.Calls.Count==0);
            if(kind==StaffAccountWriteKind.SoftDelete)Check(b.Vm.SelectedUser==null && b.Vm.FullName=="");
            else Check(b.Vm.SelectedUser!.Stamp==new AccountStamp(11,30,80) && b.Vm.FullName=="Synthetic One");
        });
        await Case("live notifications use owning Dispatcher and reflect another screen's write",async()=>
        {
            var journal=new AccountJournalFake();await using var a=new AccountsFixture(journal:journal);await using var b=new AccountsFixture(journal:journal);
            await a.Start();await b.Start();b.Select();b.Vm.FullName="Pending B draft";
            var owner=Environment.CurrentManagedThreadId;var props=new List<string?>();var threads=new List<int>();
            b.Vm.PropertyChanged+=(_,e)=>{props.Add(e.PropertyName);threads.Add(Environment.CurrentManagedThreadId);};
            var write=StartWrite(a,StaffAccountWriteKind.Profile);await a.Management.Wait(1);await b.Vm.DrainNotificationsAsync();
            Check(props.Contains("CanAktualisieren") && props.Contains("IsListCurrent") && !b.Vm.CanAktualisieren);
            props.Clear();a.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));await a.Directory.Wait(2);
            a.Directory.Calls[1].Result.TrySetResult(Fresh());await write;await b.Vm.DrainNotificationsAsync();
            Check(props.Contains("IsSelectionCurrent") && props.Contains("CanLöschen") && !b.Vm.IsListCurrent);
            Check(threads.Count>0 && threads.All(x=>x==owner));
        });
        foreach(var readOverlaps in new[]{false,true})
        await Case("definite no-change refusal preserves data epoch but rejects crossing read",async()=>
        {
            var journal=new AccountJournalFake();await using var a=new AccountsFixture(journal:journal);await using var b=new AccountsFixture(journal:journal);
            await a.Start();await b.Start();b.Select();b.Vm.FullName="B draft";var before=journal.State;
            var write=StartWrite(a,StaffAccountWriteKind.Profile);await a.Management.Wait(1);Task? read=null;
            if(readOverlaps){read=b.Vm.Reload();await b.Directory.Wait(2);}
            a.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Rejected));await write;
            if(read!=null){b.Directory.Calls[1].Result.TrySetResult(AccountsFixture.Rows());await read;}
            await b.Vm.DrainNotificationsAsync();
            Check(journal.State.DataVersion==before.DataVersion && journal.State.ActivityVersion!=before.ActivityVersion && !journal.BlocksWrites);
            Check(b.Vm.IsListCurrent==!readOverlaps && b.Vm.CanAktualisieren==!readOverlaps);
            Check(b.Vm.FullName=="B draft" && a.Vm.CompletedWrites.Single().Outcome==StoreOutcome.Rejected);
        });
        await Case("uncertain write invalidates all live and replacement screens",async()=>
        {
            var journal=new AccountJournalFake();await using var a=new AccountsFixture(journal:journal);await using var b=new AccountsFixture(journal:journal);
            await a.Start();await b.Start();b.Select();b.Vm.FullName="B draft";
            var write=StartWrite(a,StaffAccountWriteKind.Password);await a.Management.Wait(1);
            a.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.CommitUncertain));await write;await b.Vm.DrainNotificationsAsync();
            Check(b.Vm.HasUnresolvedWrite && !b.Vm.IsListCurrent && !b.Vm.CanAktualisieren);
            var read=b.Vm.Reload();await b.Directory.Wait(2);b.Directory.Calls[1].Result.TrySetResult(Fresh());await read;
            Check(b.Vm.HasUnresolvedWrite && !b.Vm.CanLöschen);b.NewDraft();await b.Vm.Hinzufügen();Check(b.Management.Calls.Count==0);
            await using var replacement=new AccountsFixture(journal:journal);await replacement.Start();replacement.NewDraft();
            Check(replacement.Vm.HasUnresolvedWrite && !replacement.Vm.CanHinzufügen);
        });
        await Case("version is rechecked atomically after UI eligibility and before registration",async()=>
        {
            await using var b=new AccountsFixture();await b.Start();b.Select();b.Vm.FullName="B draft";Check(b.Vm.CanAktualisieren);
            var journal=b.Journal;var interleaved=Context();var begin=false;var complete=false;var old=journal.State.DataVersion;
            journal.BeforeBegin=()=>{journal.BeforeBegin=null;begin=journal.TryBegin(interleaved,old);complete=journal.TryComplete(new(interleaved,StoreOutcome.Success));};
            await b.Vm.Aktualisieren();await b.Vm.DrainNotificationsAsync();
            Check(begin && complete && b.Management.Calls.Count==0 && !b.Vm.IsListCurrent);
            Check(journal.Pending.Count==0 && journal.Receipts.Count==1 && b.Vm.CompletedWrites.Count==0,"stale contender never admitted");
        });
        await Case("shared journal admits exactly one simultaneous contender",async()=>
        {
            var journal=new AccountJournalFake();var x=Context();var y=Context();var version=journal.State.DataVersion;
            var go=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first=Task.Run(async()=>{await go.Task;return journal.TryBegin(x,version);});
            var second=Task.Run(async()=>{await go.Task;return journal.TryBegin(y,version);});
            go.TrySetResult();var results=await Task.WhenAll(first,second).WaitAsync(TimeSpan.FromSeconds(5));
            Check(results.Count(z=>z)==1 && journal.Pending.Count==1);
            var winner=results[0]?x:y;Check(journal.TryComplete(new(winner,StoreOutcome.Rejected)) && !journal.BlocksWrites);
            journal.VerifyNoViolations();
        });
        await Case("completion invalidation and unblocking share one atomic boundary",async()=>
        {
            var journal=new AccountJournalFake();var write=Context();var contender=Context();var version=journal.State.DataVersion;
            Check(journal.TryBegin(write,version));
            using var release=new ManualResetEventSlim();var inside=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var competing=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            journal.CompletionInsideGate=()=>{inside.TrySetResult();if(!release.Wait(TimeSpan.FromSeconds(5)))throw new TimeoutException("test completion barrier");};
            journal.BeforeBegin=()=>competing.TrySetResult();
            var finish=Task.Run(()=>journal.TryComplete(new(write,StoreOutcome.Success)));Task<bool>? begin=null;
            try
            {
                await inside.Task.WaitAsync(TimeSpan.FromSeconds(5));begin=Task.Run(()=>journal.TryBegin(contender,version));
                await competing.Task.WaitAsync(TimeSpan.FromSeconds(5));Check(!finish.IsCompleted && !begin.IsCompleted,"contender cannot observe intermediate transition");
                release.Set();Check(await finish.WaitAsync(TimeSpan.FromSeconds(5)));Check(!await begin.WaitAsync(TimeSpan.FromSeconds(5)));
                Check(journal.State.DataVersion!=version && !journal.State.HasPendingWrites && journal.Pending.Count==0);
            }
            finally {release.Set();await finish.WaitAsync(TimeSpan.FromSeconds(5));if(begin!=null)await begin.WaitAsync(TimeSpan.FromSeconds(5));}
            journal.VerifyNoViolations();
        });
        await JournalIntegrityAndLifecycle();
    }
    private static async Task JournalIntegrityAndLifecycle()
    {
        await Case("identical completion is idempotent and contradictory repeat is retained fail-closed",async()=>
        {
            var journal=new AccountJournalFake();var context=Context();Check(journal.TryBegin(context,journal.State.DataVersion));
            var receipt=new StaffAccountWriteReceipt(context,StoreOutcome.Success);Check(journal.TryComplete(receipt));var state=journal.State;
            Check(journal.TryComplete(receipt) && journal.State==state && journal.Receipts.Count==1);
            Check(!journal.TryComplete(receipt with{Outcome=StoreOutcome.TechnicalFailure}));
            Check(journal.Receipts.Single().Outcome==StoreOutcome.Success && journal.BlocksWrites && journal.State.HasUncertainResult);
            journal.ExpectViolations("contradictory-completion");journal.VerifyNoViolations();await Task.CompletedTask;
        });
        foreach(var foreign in new[]{"id","generation","draft","kind","stamp"})
        await Case("journal rejects full-context mismatch "+foreign,async()=>
        {
            var journal=new AccountJournalFake();var original=Context();Check(journal.TryBegin(original,journal.State.DataVersion));
            var changed=foreign switch
            {
                "id"=>original with{OperationId=Guid.NewGuid()},"generation"=>original with{ScreenGeneration=Guid.NewGuid()},
                "draft"=>original with{DraftVersion=Guid.NewGuid()},"kind"=>original with{Kind=StaffAccountWriteKind.Password},
                _=>original with{Expected=new AccountStamp(29,3,8)}
            };
            var before=journal.State;Check(!journal.TryComplete(new(changed,StoreOutcome.Success)));
            Check(journal.Pending.ContainsKey(original.OperationId) && journal.State==before && journal.Receipts.Count==0);
            journal.ExpectViolations("foreign-context");Check(journal.TryComplete(new(original,StoreOutcome.Rejected)));journal.VerifyNoViolations();await Task.CompletedTask;
        });
        await Case("foreign completion violation survives a production catch",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.FullName="Edited";
            f.Journal.CompletionOverride=r=>r with{Context=r.Context with{DraftVersion=Guid.NewGuid()}};
            var task=f.Vm.Aktualisieren();await f.Management.Wait(1);f.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));
            await f.Directory.Wait(2);f.Directory.Calls[1].Result.TrySetResult(Fresh());await task;
            Check(f.Vm.CompletedWrites.Single().Outcome==StoreOutcome.Success && f.Vm.HasUnresolvedWrite && f.Journal.Pending.Count==1);
            // The VM has caught/handled the rejected journal acknowledgement. Its caller still
            // asserts the independently retained violation instead of relying on a thrown Check.
            f.Journal.ExpectViolations("foreign-context");f.Journal.CompletionOverride=null;
            Check(f.Journal.TryComplete(f.Vm.CompletedWrites.Single()));f.Journal.VerifyNoViolations();
        });
        await Case("closed subscription rejects late worker callbacks and reactivation resubscribes once",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();await f.Vm.DeactivateAsync(false);
            Check(f.Journal.SubscriberCount==0);
            using var release=new ManualResetEventSlim();var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            System.Action barrier=()=>{entered.TrySetResult();if(!release.Wait(TimeSpan.FromSeconds(5)))throw new TimeoutException("test event barrier");};
            f.Journal.Changed+=barrier;
            var activation=f.Vm.ActivateAsync();await f.Directory.Wait(2);f.Directory.Calls[1].Result.TrySetResult(AccountsFixture.Rows());await activation;
            Check(f.Journal.SubscriberCount==2);
            var context=Context();var version=f.Journal.State.DataVersion;var worker=Task.Run(()=>f.Journal.TryBegin(context,version));
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));await f.Vm.DeactivateAsync(false);
                var notifications=0;f.Vm.PropertyChanged+=(_,_)=>notifications++;
                release.Set();Check(await worker.WaitAsync(TimeSpan.FromSeconds(5)));await f.Vm.DrainNotificationsAsync();
                Check(notifications==0 && f.Journal.SubscriberCount==1,"late old-generation event does not touch closed VM");
            }
            finally {release.Set();await worker.WaitAsync(TimeSpan.FromSeconds(5));f.Journal.Changed-=barrier;f.Journal.TryComplete(new(context,StoreOutcome.Rejected));}
            Check(f.Journal.SubscriberCount==0);
        });
    }
}
