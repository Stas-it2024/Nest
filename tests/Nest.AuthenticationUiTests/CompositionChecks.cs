using Caliburn.Micro;
using Nest.Composition;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal static class CompositionChecks
{
    private static async Task<Task> Navigate(CompositionFixture f,StaffLoginViewModel login,bool customer)
    {
        if(customer)return login.ShowCustomer();
        var count=f.Authentication.Calls.Count+1;var task=login.Login();await f.Authentication.WaitForCalls(count);
        f.Authentication.Calls[count-1].Result.TrySetResult(Fixture.Success());return task;
    }
    private static async Task<StaffLoginViewModel> Login(CompositionFixture f)
    {var login=f.Scope.CreateLogin();await f.Scope.ActivateAsync(login);login.UserName="synthetic-source";login.Password=Fixture.Secret;return login;}
    internal static async Task Run()
    {
        await Case("composition constructor/factories perform no I/O and finished screens are pruned",async()=>
        {
            await using var f=new CompositionFixture();
            for(var n=0;n<12;n++)
            {
                var login=f.Scope.CreateLogin();var accounts=f.Scope.CreateAccounts();
                Check(f.Scope.RetainedScreenCount==2 && f.Directory.Calls.Count==0 && f.Authentication.Calls.Count==0 && f.Management.Calls.Count==0 && f.Host.Prepares==0);
                Check((await f.Scope.ReleaseAsync(login)).Completed && (await f.Scope.ReleaseAsync(accounts)).Completed && f.Scope.RetainedScreenCount==0);
                Check((await f.Scope.ReleaseAsync(login)).Completed,"repeat release uses weak completed result");
            }
        });
        await Case("close joins pending Caliburn activation before allowing Dispatcher stop",async()=>
        {
            await using var f=new CompositionFixture();var accounts=f.Scope.CreateAccounts();var activation=f.Scope.ActivateAsync(accounts);
            await f.Directory.Wait(1);var close=f.Scope.CloseAsync();Check(!activation.IsCompleted && !close.IsCompleted);
            f.Directory.Calls[0].Result.TrySetResult(AccountsFixture.Rows());await activation;
            var result=await close.WaitAsync(TimeSpan.FromSeconds(5));
            Check(result.CanStopDispatcher && !accounts.IsActive && accounts.Password=="" && f.Scope.RetainedScreenCount==0);
            Check(f.Scope.Journal.SubscriberCount==0 && f.Directory.Calls.Count==1);
        });
        await Case("failed activation safely retires its registered instance",async()=>
        {
            await using var f=new CompositionFixture();var login=f.Scope.CreateLogin();var thrown=false;
            login.PropertyChanged+=(_,_)=>{if(!thrown){thrown=true;throw new InvalidOperationException("synthetic activation detail");}};
            var observed=false;try{await f.Scope.ActivateAsync(login);}catch(InvalidOperationException e){observed=!e.Message.Contains("synthetic");}
            Check(thrown && observed && f.Scope.RetainedScreenCount==0 && f.Scope.IsAccepting);
            Check(f.Authentication.Calls.Count==0 && f.Directory.Calls.Count==0);
        });
        await Case("raw STA entry establishes Dispatcher context for activation release and close",async()=>
        {
            await using var f=new CompositionFixture();var accounts=f.Scope.CreateAccounts();var original=SynchronizationContext.Current;Task activation;
            try{SynchronizationContext.SetSynchronizationContext(null);activation=f.Scope.ActivateAsync(accounts);}finally{SynchronizationContext.SetSynchronizationContext(original);}
            await f.Directory.Wait(1);f.Directory.Calls[0].Result.TrySetResult(AccountsFixture.Rows());await activation;
            Check(accounts.IsListCurrent && accounts.IsActive);
            Task<StaffUiCloseResult> close;
            try{SynchronizationContext.SetSynchronizationContext(null);close=f.Scope.CloseAsync();}finally{SynchronizationContext.SetSynchronizationContext(original);}
            Check(!f.Scope.IsAccepting && !f.Scope.Journal.TryBegin(ProductionJournalChecks.Context(),f.Scope.Journal.State.DataVersion));
            var result=await close.WaitAsync(TimeSpan.FromSeconds(5));Check(result.CanStopDispatcher && !accounts.IsActive && f.Scope.RetainedScreenCount==0);
        });
        await Case("composition service constructor uses existing adapters without reads or hashing",async()=>
        {
            var authStore=new FakeStore();var managementStore=new ManagementStoreFake();var crypto=new FakeCryptography();var directory=new AccountDirectoryFake();
            var scope=new StaffUiComposition(new AuthenticationService(authStore,crypto),new UserManagementService(managementStore,crypto),directory,new FakeMessages(),new AccountConfirmationFake(),new CompositionHost());
            var login=scope.CreateLogin();var accounts=scope.CreateAccounts();
            Check(authStore.Finds==0 && managementStore.Calls==0 && directory.Calls.Count==0 && crypto.ReceivedPassword==null);
            Check((await scope.ReleaseAsync(login)).Completed && (await scope.ReleaseAsync(accounts)).Completed);
            Check((await scope.CloseAsync()).CanStopDispatcher);await scope.DisposeAsync();
        });
        await Case("two Accounts share the actual production journal and reject crossing read",async()=>
        {
            await using var f=new CompositionFixture();var a=await f.Accounts();var b=await f.Accounts();
            a.SelectedUser=a.Users[0];a.FullName="A edit";b.SelectedUser=b.Users[0];b.FullName="B unsaved";b.Password="B password";
            var write=a.Aktualisieren();await f.Management.Wait(1);var old=f.Scope.Journal.State;
            Check(old.HasPendingWrites && !b.IsListCurrent && f.Scope.Journal.SubscriberCount==2);
            var read=b.Reload();await f.Directory.Wait(3);
            f.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));await f.Directory.Wait(4);
            f.Directory.Calls[2].Result.TrySetResult(AccountsFixture.Rows());f.Directory.Calls[3].Result.TrySetResult(AccountListResult.Success(new[]{AccountsFixture.Summary(11,30,80)}));
            await Task.WhenAll(write,read);await b.DrainNotificationsAsync();
            Check(!b.IsListCurrent && b.Password=="B password" && b.FullName=="B unsaved" && f.Scope.Journal.State.DataVersion!=old.DataVersion);
            await b.Aktualisieren();Check(f.Management.Calls.Count==1);
            var fresh=b.Reload();await f.Directory.Wait(5);f.Directory.Calls[4].Result.TrySetResult(AccountListResult.Success(new[]{AccountsFixture.Summary(11,30,80)}));await fresh;
            Check(b.IsSelectionCurrent && b.SelectedUser!.Stamp==new AccountStamp(11,30,80) && b.Password=="");
        });
        await Case("replacement screen can be created while old admitted write remains owned",async()=>
        {
            await using var f=new CompositionFixture();var old=await f.Accounts();old.SelectedUser=old.Users[0];old.Password=AccountsFixture.Secret;
            var write=old.Aktualisieren();await f.Management.Wait(1);await f.Scope.DeactivateAsync(old);
            Check(old.Password=="" && f.Scope.RetainedScreenCount==1 && !write.IsCompleted);
            var replacement=await f.Accounts();replacement.Password="Replacement draft";
            Check(!replacement.IsListCurrent && f.Scope.RetainedScreenCount==2);
            f.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));await write;
            Check((await f.Scope.ReleaseAsync(old)).Completed && f.Scope.RetainedScreenCount==1 && replacement.Password=="Replacement draft");
            Check(f.Scope.Journal.Receipts.Single().Outcome==StoreOutcome.Success && f.Scope.Journal.PendingCount==0);
        });
        await Case("close freezes factories/admission and waits replaced screen's actual write",async()=>
        {
            await using var f=new CompositionFixture();var old=await f.Accounts();old.SelectedUser=old.Users[0];old.FullName="Edit before closing";
            var write=old.Aktualisieren();await f.Management.Wait(1);await f.Scope.DeactivateAsync(old);var replacement=await f.Accounts();
            var close=f.Scope.CloseAsync();Check(!close.IsCompleted && !f.Scope.IsAccepting);
            var refused=false;try{f.Scope.CreateLogin();}catch(InvalidOperationException){refused=true;}Check(refused);
            refused=false;try{f.Scope.CreateAccounts();}catch(InvalidOperationException){refused=true;}Check(refused);
            Check(!f.Scope.Journal.TryBegin(ProductionJournalChecks.Context(),f.Scope.Journal.State.DataVersion));
            await old.Aktualisieren();await replacement.Löschen();Check(f.Management.Calls.Count==1);
            f.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.Success));await write;
            var result=await close.WaitAsync(TimeSpan.FromSeconds(5));
            Check(result.Outcome==StaffUiCloseOutcome.Completed && result.CanStopDispatcher && result.RetainedScreens==0 && result.PendingWrites==0);
            Check(f.Scope.Journal.Receipts.Single().Outcome==StoreOutcome.Success && f.Scope.Journal.SubscriberCount==0);
            Check(ReferenceEquals(result,await f.Scope.CloseAsync()),"repeat shutdown returns the recorded terminal result");
        });
        foreach(var outcome in new[]{StoreOutcome.CommitUncertain,StoreOutcome.UncertainOutcome,(StoreOutcome)999})
        await Case("uncertain write persists across replacement and yields explicit shutdown result",async()=>
        {
            await using var f=new CompositionFixture();var a=await f.Accounts();a.SelectedUser=a.Users[0];a.FullName="Edit";
            var task=a.Aktualisieren();await f.Management.Wait(1);f.Management.Calls[0].Result.TrySetResult(new(outcome));await task;
            Check((await f.Scope.ReleaseAsync(a)).Completed && f.Scope.RetainedScreenCount==0);
            var replacement=await f.Accounts();replacement.ClearForm();replacement.UserName="synthetic-new";replacement.FullName="New";replacement.Role="Admin";replacement.Status="Aktiv";replacement.Password=Fixture.Secret;
            await replacement.Hinzufügen();Check(replacement.HasUnresolvedWrite && !replacement.CanHinzufügen && f.Management.Calls.Count==1);
            var result=await f.Scope.CloseAsync();Check(result.Outcome==StaffUiCloseOutcome.InvestigationRequired && !result.CanStopDispatcher && result.UncertainWrites==1 && result.RetainedScreens==0);
            Check(ReferenceEquals(result,await f.Scope.CloseAsync()));
            var rejected=false;try{await f.Scope.DisposeAsync();}catch(InvalidOperationException){rejected=true;}Check(rejected,"Dispose cannot silently discard unresolved outcome");
        });
        foreach(var customer in new[]{false,true})
        await Case("production navigation applies once and automatically retires the source",async()=>
        {
            await using var f=new CompositionFixture();var login=await Login(f);var task=await Navigate(f,login,customer);await task;
            Check((await f.Scope.ReleaseAsync(login)).Completed && f.Scope.RetainedScreenCount==0);
            Check(f.Host.Applies==1 && f.Host.Cleanups==1 && login.Password=="" && !login.CanLogin);
            Check(f.Scope.Navigation.Receipts.Single().State==StaffNavigationState.Applied && f.Scope.Navigation.PendingCount==0);
            await login.Login();await login.ShowCustomer();Check(f.Host.Applies==1);
        });
        foreach(var customer in new[]{false,true})
        foreach(var fault in new[]{"prepare","before","partial","cleanup"})
        await Case("production navigation host exception "+fault+" customer="+customer,async()=>
        {
            await using var f=new CompositionFixture();f.Host.ThrowPrepare=fault=="prepare";f.Host.ThrowBeforeApply=fault=="before";
            f.Host.ThrowAfterApply=fault=="partial";f.Host.ThrowCleanup=fault=="cleanup";f.ExpectIncomplete=fault=="cleanup";
            var login=await Login(f);var task=await Navigate(f,login,customer);await task.WaitAsync(TimeSpan.FromSeconds(5));
            var state=f.Scope.Navigation.Receipts.Single().State;
            Check(state==(fault=="prepare"?StaffNavigationState.NotApplied:fault=="cleanup"?StaffNavigationState.Applied:StaffNavigationState.Uncertain));
            Check(!login.StatusMessage.Contains("synthetic",StringComparison.Ordinal));
            if(state==StaffNavigationState.Applied)
                        {
                Check((await f.Scope.ReleaseAsync(login)).Completed);Check(!f.Messages.Notices.Contains(StaffLoginNotice.NavigationFailure) && f.Host.Applies==1);
                var close=await f.Scope.CloseAsync();Check(close.Outcome==StaffUiCloseOutcome.Incomplete && close.CleanupFailures==1 && close.UncertainNavigations==0 && !close.CanStopDispatcher);
                Check(f.Scope.Navigation.Receipts.Single().State==StaffNavigationState.Applied && !f.Scope.IsAccepting);
            }
            else if(state==StaffNavigationState.Uncertain)
            {
                Check(login.HasNavigationUncertainty && !login.CanLogin && f.Scope.Navigation.RequiresRecovery);
                Check((await f.Scope.ReleaseAsync(login)).Completed);var replacement=await Login(f);
                await replacement.Login();await replacement.ShowCustomer();Check(replacement.HasNavigationUncertainty && f.Host.Prepares==1);
            }
            else Check(login.CanLogin && !f.Scope.Navigation.RequiresRecovery && f.Host.Applies==0);
        });
        foreach(var customer in new[]{false,true})
        await Case("host generation prevents late preparation from navigating a replacement",async()=>
        {
            await using var f=new CompositionFixture();f.Host.HoldPrepare=true;var old=await Login(f);var task=await Navigate(f,old,customer);
            await f.Host.PrepareEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));await f.Scope.DeactivateAsync(old);
            var newer=await Login(f);newer.Password="New host generation draft";f.Host.PrepareRelease.TrySetResult();await task;
            Check((await f.Scope.ReleaseAsync(old)).Completed && f.Host.Applies==0 && newer.Password=="New host generation draft" && newer.CanLogin);
            Check(f.Scope.Navigation.Receipts.Single().State==StaffNavigationState.NotApplied);
        });
        await Case("close waits cleanup of an already applied transition without undoing it",async()=>
        {
            await using var f=new CompositionFixture();f.Host.HoldCleanup=true;var login=await Login(f);var task=await Navigate(f,login,false);
            await f.Host.CleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));Check(f.Host.Applies==1 && !task.IsCompleted);
            var close=f.Scope.CloseAsync();Check(!close.IsCompleted);f.Host.CleanupRelease.TrySetResult();await task;
            var result=await close;Check(result.CanStopDispatcher && f.Scope.Navigation.Receipts.Single().State==StaffNavigationState.Applied && f.Host.Applies==1);
        });
        await Case("unacknowledged navigation produces Incomplete rather than false successful close",async()=>
        {
            await using var f=new CompositionFixture();f.ExpectIncomplete=true;
            var source=Guid.NewGuid();var endpoint=f.Scope.Navigation.CreateEndpoint(source);f.Scope.Navigation.SetSource(source);
            using var operation=new StaffUiOperation(Guid.NewGuid(),Guid.NewGuid());var context=new StaffUiContext(operation,System.Windows.Threading.Dispatcher.CurrentDispatcher,()=>true);
            Check(await endpoint.EnterCustomerAsync(context,CancellationToken.None));
            var result=await f.Scope.CloseAsync();Check(result.Outcome==StaffUiCloseOutcome.Incomplete && !result.CanStopDispatcher && result.PendingNavigations==1);
            var receipt=new StaffNavigationCompletion(operation.Id,operation.Generation,operation.DraftVersion,StaffNavigationTarget.Customer,context.Seal());
            Check(endpoint.TryRecordCompletion(receipt) && f.Scope.Navigation.PendingCount==0);
            Check(ReferenceEquals(result,await f.Scope.CloseAsync()),"no automatic shutdown retry after an incomplete result");
        });
        await Case("navigation investigation checks inspected generation and keeps original receipt",async()=>
        {
            await using var f=new CompositionFixture();f.Host.ThrowAfterApply=true;var login=await Login(f);var task=await Navigate(f,login,true);await task;
            Check((await f.Scope.ReleaseAsync(login)).Completed);var original=f.Scope.Navigation.Receipts.Single();
            Check(!f.Scope.Navigation.TryResolveAfterInvestigation(new(Guid.NewGuid(),original,Guid.NewGuid(),StaffNavigationState.Applied)));
            Check(f.Scope.Navigation.TryResolveAfterInvestigation(new(Guid.NewGuid(),original,f.Scope.Navigation.HostGeneration,StaffNavigationState.Applied)));
            Check(!f.Scope.Navigation.RequiresRecovery && f.Scope.Navigation.Receipts.Single()==original);
            var newer=await Login(f);Check(newer.CanLogin && newer.NavigationCompletions.Count==0);
        });
    }
}
