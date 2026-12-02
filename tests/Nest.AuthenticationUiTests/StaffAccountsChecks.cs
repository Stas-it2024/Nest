using Caliburn.Micro;
using System.Reflection;
using System.Windows.Threading;
using Nest.Security.Authentication;
using Nest.ViewModels.Admin;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal static class StaffAccountsChecks
{
    private static async Task Refuse(AccountsFixture f,Task task,StoreOutcome outcome)
    { await f.Management.Wait(1);f.Management.Calls[^1].Result.TrySetResult(new(outcome));await task.WaitAsync(TimeSpan.FromSeconds(5)); }
    private static AccountListResult Malformed(AccountReadOutcome outcome, IReadOnlyList<AccountSummary>? payload) =>
        (AccountListResult)Activator.CreateInstance(typeof(AccountListResult),BindingFlags.Instance|BindingFlags.NonPublic,null,new object?[]{outcome,payload},null)!;
    internal static async Task Run()
    {
        await Case("accounts constructor performs no I/O",async()=>
        {
            await using var f=new AccountsFixture();
            Check(f.Directory.Calls.Count==0 && f.Management.Calls.Count==0 && !f.Vm.IsBusy && !f.Vm.CanReload);
            await f.Vm.Hinzufügen();await f.Vm.Aktualisieren();await f.Vm.Löschen();await f.Vm.Reload();
            Check(f.Directory.Calls.Count==0 && f.Management.Calls.Count==0);
        });
        await Case("async activation and owning Dispatcher notifications",async()=>
        {
            await using var f=new AccountsFixture();var owner=Environment.CurrentManagedThreadId;var threads=new List<int>();var props=new List<string?>();
            f.Vm.PropertyChanged+=(_,e)=>{threads.Add(Environment.CurrentManagedThreadId);props.Add(e.PropertyName);};
            var task=f.Vm.ActivateAsync();Check(f.Vm.IsBusy && !f.Vm.CanReload);
            await f.Directory.Wait(1);var ping=false;await Dispatcher.CurrentDispatcher.InvokeAsync(()=>ping=true,DispatcherPriority.Input);
            Check(ping && !task.IsCompleted);
            f.Directory.Calls[0].Result.TrySetResult(AccountsFixture.Rows());await task;
            Check(f.Vm.Users.Count==2 && f.Vm.Users[1].Status=="Inaktiv" && f.Vm.IsListCurrent && !f.Vm.IsBusy);
            Check(threads.Count>0 && threads.All(x=>x==owner));
            Check(new[]{"Users","SelectedUser","Password","IsBusy","CanReload","CanHinzufügen","CanAktualisieren","CanLöschen"}.All(props.Contains));
        });
        await Case("safe row and independent editable draft",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();var row=f.Vm.SelectedUser!;
            Check(row.Stamp==new AccountStamp(11,3,8) && row.DateAdded==new DateTime(2026,1,1));
            f.Vm.UserName="draft-only";f.Vm.FullName="Changed Full";f.Vm.Role="Rezeptionist";f.Vm.Status="Inaktiv";f.Vm.Password=AccountsFixture.Secret;
            Check(row.UserName=="synthetic-one" && row.FullName=="Synthetic One" && row.Role=="Admin" && row.Status=="Aktiv");
            Check(typeof(StaffAccountRow).GetProperties().All(p=>p.SetMethod==null));
            Check(!typeof(StaffAccountRow).GetMembers(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)
                .Any(p=>p.Name.Contains("password",StringComparison.OrdinalIgnoreCase)||p.Name.Contains("credential",StringComparison.OrdinalIgnoreCase)||p.Name.Contains("snapshot",StringComparison.OrdinalIgnoreCase)));
            var props=typeof(StaffAccountRow).GetProperties();Check(props.All(p=>p.PropertyType!=typeof(AuthenticationSnapshot)));
            f.Vm.SelectedUser=row;Check(f.Vm.Password==AccountsFixture.Secret,"same selection retains draft");
            f.Select(1);Check(f.Vm.Password=="" && f.Vm.FullName=="Synthetic Two" && f.Vm.SelectedUser!.Stamp==new AccountStamp(29,6,17));
            f.Vm.ClearForm();Check(f.Vm.SelectedUser==null && f.Vm.Password=="" && f.Vm.UserName=="");
        });
        var reads=new AccountListResult?[]{AccountListResult.Success(Array.Empty<AccountSummary>()),
            AccountListResult.Failure(AccountReadOutcome.TechnicalFailure),AccountListResult.Failure(AccountReadOutcome.Cancelled),null,
            Malformed(AccountReadOutcome.Unknown,null),Malformed((AccountReadOutcome)999,null),Malformed(AccountReadOutcome.Success,null),
            Malformed(AccountReadOutcome.TechnicalFailure,new[]{AccountsFixture.Summary()}),
            AccountListResult.Success(new[]{AccountsFixture.Summary(),AccountsFixture.Summary()})};
        foreach(var result in reads)
        await Case("read classification retains confirmed list on failure",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            var previous=f.Vm.Users;var task=f.Vm.Reload();Check(f.Vm.IsBusy && !f.Vm.IsListCurrent && !f.Vm.CanAktualisieren && !f.Vm.CanLöschen);
            await f.FinishRead(task,result);
            var empty=result?.Outcome==AccountReadOutcome.Success && result.Accounts?.Count==0;
            Check(f.Vm.IsListCurrent==empty);
            var expected=empty?StaffAccountReadState.Empty:
                result?.Outcome==AccountReadOutcome.Cancelled && result.Accounts==null?StaffAccountReadState.Cancelled:
                result?.Outcome==AccountReadOutcome.TechnicalFailure && result.Accounts==null?StaffAccountReadState.TechnicalFailure:
                StaffAccountReadState.InvalidResult;
            Check(f.Vm.ReadState==expected,"explicit read classification");
            if(empty)Check(f.Vm.Users.Count==0 && f.Vm.SelectedUser==null && f.Vm.Password=="");
            else { Check(ReferenceEquals(previous,f.Vm.Users) && f.Vm.Password==AccountsFixture.Secret);f.Select(1);Check(!f.Vm.CanLöschen); }
            Check(!f.Vm.IsBusy && f.Vm.CanReload);
        });
        await Case("read exception does not erase list or reveal details",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();var old=f.Vm.Users;var task=f.Vm.Reload();await f.Directory.Wait(2);
            f.Directory.Calls[1].Result.TrySetException(new Exception("synthetic-private"+AccountsFixture.Secret));await task;
            Check(ReferenceEquals(old,f.Vm.Users) && !f.Vm.IsListCurrent && !f.Vm.StatusMessage.Contains("synthetic-private"));
        });
        await Case("refresh preserves selected ID but never rebases unsaved draft",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.FullName="unsaved";f.Vm.Password=AccountsFixture.Secret;
            var task=f.Vm.Reload();await f.FinishRead(task,AccountListResult.Success(new[]{AccountsFixture.Summary(11,31,89,"server-name","Server Full")}));
            Check(f.Vm.SelectedUser!.Id==11 && f.Vm.SelectedUser.Stamp==new AccountStamp(11,31,89));
            Check(f.Vm.FullName=="Server Full" && f.Vm.UserName=="server-name" && f.Vm.Password=="" && !f.Vm.CanAktualisieren);
        });
        await Case("refresh clears disappeared selection",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            await f.FinishRead(f.Vm.Reload(),AccountListResult.Success(new[]{AccountsFixture.Summary(29)}));
            Check(f.Vm.SelectedUser==null && f.Vm.UserName=="" && f.Vm.Password=="");
        });
        await Case("new draft while read is pending is not cleared or moved to new stamp",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();var old=f.Vm.Users;var task=f.Vm.Reload();await f.Directory.Wait(2);
            f.Vm.Password="New read draft";f.Vm.FullName="New read full";
            f.Directory.Calls[1].Result.TrySetResult(AccountListResult.Success(new[]{AccountsFixture.Summary(11,99,99)}));await task;
            Check(f.Vm.Password=="New read draft" && f.Vm.FullName=="New read full" && ReferenceEquals(old,f.Vm.Users) && !f.Vm.IsListCurrent);
            Check(f.Vm.StatusMessage=="");
        });
        foreach(var kind in new[]{StaffAccountWriteKind.Create,StaffAccountWriteKind.Profile,StaffAccountWriteKind.Password,StaffAccountWriteKind.ProfileAndPassword})
        foreach(var warning in new[]{false,true})
        await Case("confirmed atomic mutation uses actual stamp and rereads",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();
            if(kind==StaffAccountWriteKind.Create)f.NewDraft();else{f.Select();if(kind!=StaffAccountWriteKind.Password)f.Vm.FullName="Edited full";if(kind!=StaffAccountWriteKind.Profile)f.Vm.Password=AccountsFixture.Secret;}
            var task=kind==StaffAccountWriteKind.Create?f.Vm.Hinzufügen():f.Vm.Aktualisieren();
            Check(f.Vm.IsBusy && !f.Vm.CanHinzufügen && !f.Vm.CanAktualisieren && !f.Vm.CanLöschen);
            await f.Management.Wait(1);var call=f.Management.Calls[0];Check(call.Kind==kind);
            if(kind==StaffAccountWriteKind.Create)Check(call.Create!.Password==AccountsFixture.Secret && call.Stamp==null);
            else
            {
                Check(call.Edit!.Expected==new AccountStamp(11,3,8));
                Check((call.Edit.Profile==null)==(kind==StaffAccountWriteKind.Password));
                Check(call.Edit.PasswordChange.Kind==(kind==StaffAccountWriteKind.Profile?PasswordChangeKind.KeepExisting:PasswordChangeKind.Replace));
                Check(call.Edit.PasswordChange.Password==(kind==StaffAccountWriteKind.Profile?null:AccountsFixture.Secret));
            }
            var outcome=warning?StoreOutcome.CommittedWithCleanupFailure:StoreOutcome.Success;
            call.Result.TrySetResult(new(outcome));await f.Directory.Wait(2);
            Check(f.Vm.Password=="" && f.Vm.IsBusy && !task.IsCompleted);
            f.Directory.Calls[1].Result.TrySetResult(AccountListResult.Success(new[]{AccountsFixture.Summary(11,30,80),AccountsFixture.Summary(73,1,1,"synthetic-new")}));await task;
            Check(f.Management.Calls.Count==1 && f.Journal.Receipts.Count==1 && f.Vm.IsListCurrent);
            if(kind==StaffAccountWriteKind.Create)Check(f.Vm.SelectedUser==null && f.Journal.Receipts[0].Context.Expected==null,"no inferred created identity");
            else Check(f.Vm.SelectedUser!.Stamp==new AccountStamp(11,30,80),"server revisions only");
            Check(f.Vm.StatusMessage.Contains("gespeichert") && f.Vm.StatusMessage.Contains("Ressourcen")==warning);
            Check(f.Vm.CompletedWrites[0].Outcome==outcome);
        });
        foreach(var blank in new string?[]{null,""," ","\t\r\n"})
        await Case("empty keep-existing versus whitespace rejection",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.FullName="Edited";f.Vm.Password=blank;
            if(string.IsNullOrEmpty(blank))
            { Check(f.Vm.CanAktualisieren);var task=f.Vm.Aktualisieren();await f.Management.Wait(1);Check(f.Management.Calls[0].Edit!.PasswordChange.Kind==PasswordChangeKind.KeepExisting);await Refuse(f,task,StoreOutcome.Rejected); }
            else { Check(!f.Vm.CanAktualisieren && !f.Vm.IsPasswordDraftValid);await f.Vm.Aktualisieren();Check(f.Management.Calls.Count==0); }
            f.NewDraft();f.Vm.Password=blank;await f.Vm.Hinzufügen();Check(!f.Vm.CanHinzufügen && f.Management.Calls.Count==(string.IsNullOrEmpty(blank)?1:0));
        });
        foreach(var outcome in new[]{StoreOutcome.Rejected,StoreOutcome.ConcurrencyConflict,StoreOutcome.TechnicalFailure,StoreOutcome.Cancelled,
            StoreOutcome.CommitUncertain,StoreOutcome.UncertainOutcome,StoreOutcome.Unknown,(StoreOutcome)999})
        await Case("all mutation outcomes and uncertainty latch",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            await Refuse(f,f.Vm.Aktualisieren(),outcome);
            Check(f.Vm.Password==AccountsFixture.Secret && f.Management.Calls.Count==1 && f.Directory.Calls.Count==1);
            var uncertain=outcome is StoreOutcome.CommitUncertain or StoreOutcome.UncertainOutcome or StoreOutcome.Unknown || (int)outcome==999;
            Check(f.Vm.HasUnresolvedWrite==uncertain);
            if(uncertain)
            {
                Check(!f.Vm.CanAktualisieren && !f.Vm.CanLöschen);await f.FinishRead(f.Vm.Reload(),AccountsFixture.Rows());
                f.NewDraft();Check(f.Vm.IsListCurrent && !f.Vm.CanHinzufügen && f.Vm.HasUnresolvedWrite);
                await f.Vm.Hinzufügen();Check(f.Management.Calls.Count==1,"read/clear never authorize retry");
            }
            if(outcome==StoreOutcome.ConcurrencyConflict)Check(!f.Vm.IsSelectionCurrent && !f.Vm.CanAktualisieren);
            if(outcome==StoreOutcome.TechnicalFailure)Check(f.Vm.StatusMessage.Contains("nicht gespeichert") && f.Vm.CanAktualisieren);
        });
        foreach(var throwResult in new[]{false,true})
        await Case("null or throwing mutation is uncertain without retry",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.NewDraft();var task=f.Vm.Hinzufügen();await f.Management.Wait(1);
            if(throwResult)f.Management.Calls[0].Result.TrySetException(new Exception("synthetic-private"+AccountsFixture.Secret));else f.Management.Calls[0].Result.TrySetResult(null!);
            await task;Check(f.Vm.HasUnresolvedWrite && f.Vm.CompletedWrites[0].Outcome==StoreOutcome.UncertainOutcome && f.Vm.Password==AccountsFixture.Secret);
            Check(f.Vm.CompletedWrites[0].Context.Expected==null && !f.Vm.StatusMessage.Contains("synthetic-private"));
        });
        foreach(var warning in new[]{false,true})
        await Case("saved mutation and failed reload are separate results",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;var old=f.Vm.Users;var task=f.Vm.Aktualisieren();
            await f.Management.Wait(1);f.Management.Calls[0].Result.TrySetResult(new(warning?StoreOutcome.CommittedWithCleanupFailure:StoreOutcome.Success));await f.Directory.Wait(2);
            f.Directory.Calls[1].Result.TrySetResult(AccountListResult.Failure(AccountReadOutcome.TechnicalFailure));await task;
            Check(f.Vm.Password=="" && ReferenceEquals(old,f.Vm.Users) && !f.Vm.IsSelectionCurrent && !f.Vm.CanAktualisieren && f.Vm.CanReload);
            Check(f.Vm.StatusMessage.Contains("gespeichert") && f.Vm.StatusMessage.Contains("nicht aktuell") && f.Management.Calls.Count==1);
            var reload=f.Vm.Reload();await f.Directory.Wait(3);f.Directory.Calls[2].Result.TrySetResult(AccountsFixture.Rows());await reload;
            Check(f.Management.Calls.Count==1 && f.Vm.IsSelectionCurrent);
        });
        await Case("activation cancellation token is observed until the read actually finishes",async()=>
        {
            await using var f=new AccountsFixture();using var cancellation=new CancellationTokenSource();
            var task=((IActivate)f.Vm).ActivateAsync(cancellation.Token);await f.Directory.Wait(1);cancellation.Cancel();
            Check(f.Directory.Calls[0].Token.IsCancellationRequested && f.Vm.IsBusy && !task.IsCompleted);
            f.Directory.Calls[0].Result.TrySetResult(AccountsFixture.Rows());await task;
            Check(f.Vm.ReadState==StaffAccountReadState.Cancelled && !f.Vm.IsListCurrent && f.Vm.Users.Count==0);
        });
        await DeletionAndLifetime();
    }
    private static async Task DeletionAndLifetime()
    {
        foreach(var choice in new[]{"yes","no","selection","draft","cancel","deactivate","throw"})
        await Case("delete confirmation binds immutable selected stamp and context: "+choice,async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Confirmation.Throw=choice=="throw";var task=f.Vm.Löschen();
            await f.Confirmation.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check((choice=="throw" || f.Vm.IsBusy) && f.Confirmation.Context!.Expected==new AccountStamp(11,3,8) && f.Management.Calls.Count==0,"captured context before confirmation/admission");
            if(choice=="selection")f.Select(1);
            if(choice=="draft")f.Vm.FullName="New deletion draft";
            if(choice=="cancel")await f.Vm.Cancel();
            if(choice=="deactivate")await f.Vm.DeactivateAsync(false);
            f.Confirmation.Result.TrySetResult(choice!="no");
            if(choice=="yes")
            {
                await f.Management.Wait(1);Check(f.Management.Calls[0].Kind==StaffAccountWriteKind.SoftDelete && f.Management.Calls[0].Stamp==new AccountStamp(11,3,8));
                f.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));await f.Directory.Wait(2);
                f.Directory.Calls[1].Result.TrySetResult(AccountListResult.Success(new[]{AccountsFixture.Summary(29)}));
            }
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(f.Management.Calls.Count==(choice=="yes"?1:0));
            if(choice=="yes")Check(f.Vm.SelectedUser==null && f.Vm.Password=="");
            if(choice=="cancel")Check(f.Vm.StatusMessage.Contains("keine Änderung freigegeben") && !f.Vm.StatusMessage.Contains("abgewartet"));
            if(choice=="selection")Check(f.Vm.SelectedUser!.Id==29 && f.Vm.StatusMessage=="");
        });
        await Case("duplicate and competing actions are guarded inside methods",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            var task=f.Vm.Aktualisieren();await f.Management.Wait(1);
            await f.Vm.Aktualisieren();await f.Vm.Hinzufügen();await f.Vm.Löschen();await f.Vm.Reload();
            Check(f.Management.Calls.Count==1 && f.Directory.Calls.Count==1 && f.Confirmation.Calls==0 && f.Vm.IsBusy);
            await Refuse(f,task,StoreOutcome.Rejected);
        });
        await Case("cancel before scheduled service begins has no admission",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            var task=f.Vm.Aktualisieren();await f.Vm.Cancel();await task;
            Check(f.Management.Calls.Count==0 && f.Journal.Pending.Count==0 && f.Vm.Password==AccountsFixture.Secret && !f.Vm.IsBusy);
            Check(f.Vm.StatusMessage.Contains("keine Änderung freigegeben") && !f.Vm.StatusMessage.Contains("abgewartet"),"terminal cancellation before admission");
        });
        foreach(var outcome in new[]{StoreOutcome.Success,StoreOutcome.CommittedWithCleanupFailure,StoreOutcome.Rejected,StoreOutcome.CommitUncertain})
        await Case("cancel after admission observes actual result",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            var task=f.Vm.Aktualisieren();await f.Management.Wait(1);await f.Vm.Cancel();
            Check(f.Vm.IsBusy && !task.IsCompleted && f.Management.Calls[0].Token.IsCancellationRequested);
            f.Management.Calls[0].Result.TrySetResult(new(outcome));await task;
            Check(f.Vm.CompletedWrites.Count==1 && f.Vm.CompletedWrites[0].Outcome==outcome && !f.Vm.IsBusy);
            Check(f.Vm.Password==(AccountRules.Committed(outcome)?"":AccountsFixture.Secret) && f.Directory.Calls.Count==1);
            if(AccountRules.Committed(outcome))Check(f.Vm.StatusMessage.Contains("gespeichert"));
        });
        foreach(var change in new[]{"password","selection","clear"})
        await Case("late committed result preserves a new draft",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            var task=f.Vm.Aktualisieren();await f.Management.Wait(1);
            if(change=="selection")f.Select(1);else if(change=="clear")f.Vm.ClearForm();
            f.Vm.Password="New pending draft";f.Vm.FullName="New pending full";
            f.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));await task;
            Check(f.Vm.Password=="New pending draft" && f.Vm.FullName=="New pending full" && f.Vm.StatusMessage=="");
            Check(f.Vm.CompletedWrites[0].Outcome==StoreOutcome.Success && !f.Vm.IsListCurrent && f.Directory.Calls.Count==1);
        });
        foreach(var outcome in new[]{StoreOutcome.Success,StoreOutcome.CommitUncertain})
        await Case("deactivated write is journaled without stale UI or resetting a new busy operation",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            var old=f.Vm.Aktualisieren();await f.Management.Wait(1);await f.Vm.DeactivateAsync(false);
            Check(f.Vm.Password=="" && f.Vm.PendingOperations==1);
            var newer=f.Vm.ActivateAsync();await f.Directory.Wait(2);
            f.Management.Calls[0].Result.TrySetResult(new(outcome));await old;
            Check(f.Vm.IsBusy && !newer.IsCompleted && f.Vm.CompletedWrites[0].Outcome==outcome && f.Journal.Receipts.Count==1);
            Check(f.Vm.Password=="" && f.Vm.StatusMessage=="");
            f.Directory.Calls[1].Result.TrySetResult(AccountsFixture.Rows());await newer;
            Check(!f.Vm.IsListCurrent,"read preceding write completion cannot certify freshness");
        });
        await Case("uncertain result blocks a replacement screen through the owner journal",async()=>
        {
            var journal=new AccountJournalFake();
            await using(var f=new AccountsFixture(journal:journal))
            {await f.Start();f.NewDraft();await Refuse(f,f.Vm.Hinzufügen(),StoreOutcome.UncertainOutcome);}
            await using(var f=new AccountsFixture(journal:journal))
            {await f.Start();f.NewDraft();Check(f.Vm.HasUnresolvedWrite && !f.Vm.CanHinzufügen);await f.Vm.Hinzufügen();Check(f.Management.Calls.Count==0);}
        });
        foreach(var failure in new[]{"begin-throw","begin-refuse","complete-throw","complete-refuse"})
        await Case("result owner failure is fail-closed with retained receipt",async()=>
        {
            await using var f=new AccountsFixture();await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;
            f.Journal.ThrowBegin=failure=="begin-throw";f.Journal.RefuseBegin=failure=="begin-refuse";
            f.Journal.ThrowComplete=failure=="complete-throw";f.Journal.RefuseComplete=failure=="complete-refuse";
            var task=f.Vm.Aktualisieren();
            if(failure.StartsWith("complete",StringComparison.Ordinal))
            {
                await f.Management.Wait(1);f.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));await f.Directory.Wait(2);
                f.Directory.Calls[1].Result.TrySetResult(AccountsFixture.Rows());
            }
            await task;Check(!f.Vm.StatusMessage.Contains("synthetic-journal"));
            if(failure.StartsWith("complete",StringComparison.Ordinal))Check(f.Vm.CompletedWrites.Count==1 && f.Vm.HasUnresolvedWrite && !f.Vm.CanLöschen);
            else Check(f.Management.Calls.Count==0 && f.Vm.Password==AccountsFixture.Secret);
        });
    }
}
