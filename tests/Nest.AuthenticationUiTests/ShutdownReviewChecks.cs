using Nest.Composition;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;
namespace AuthenticationUiTests;
internal static class ShutdownReviewChecks
{
    private static async Task<StaffAccountWriteReceipt> Write(CompositionFixture f)
    {
        var a=await f.Accounts();a.SelectedUser=a.Users[0];a.FullName="Changed";var task=a.Aktualisieren();
        await f.Management.Wait(1);f.Management.Calls[0].Result.TrySetResult(new(StoreOutcome.CommitUncertain));await task;return f.Scope.Journal.Receipts.Single();
    }
    private static async Task<StaffNavigationCompletion> Navigation(CompositionFixture f,bool applied)
    {
        f.Host.ThrowAfterApply=applied;f.Host.ThrowBeforeApply=!applied;
        var login=f.Scope.CreateLogin();await f.Scope.ActivateAsync(login);login.UserName="synthetic";await login.ShowCustomer();return f.Scope.Navigation.Receipts.Single();
    }
    internal static async Task Run()
    {
        foreach(var applied in new[]{false,true})
        await Case("post-seal account investigation applied="+applied,async()=>
        {
            await using var f=new CompositionFixture();var receipt=await Write(f);var actual=applied?"Changed":"Original";
            var original=await f.Scope.CloseAsync();Check(original.Outcome==StaffUiCloseOutcome.InvestigationRequired);
            var evidence=new StaffAccountInvestigation(Guid.NewGuid(),receipt,actual=="Changed"?StoreOutcome.Success:StoreOutcome.Rejected);
            var review=await f.Scope.ReassessShutdownAsync(new[]{evidence});Check(review.CanStopDispatcher && review.ResolutionsAccepted);
            var state=f.Scope.Journal.State;Check((await f.Scope.ReassessShutdownAsync(new[]{evidence})).CanStopDispatcher && f.Scope.Journal.State==state);
            Check(ReferenceEquals(original,await f.Scope.CloseAsync()) && f.Scope.Journal.Receipts.Single()==receipt && f.Scope.Journal.Investigations.Single()==evidence);
            Check(f.Management.Calls.Count==1 && !f.Scope.IsAccepting && !f.Scope.Journal.TryBegin(ProductionJournalChecks.Context(),state.DataVersion));
            var denied=false;try{f.Scope.CreateLogin();}catch(InvalidOperationException){denied=true;}Check(denied);
        });
        foreach(var applied in new[]{false,true})
        await Case("post-seal navigation investigation applied="+applied,async()=>
        {
            await using var f=new CompositionFixture();var receipt=await Navigation(f,applied);var original=await f.Scope.CloseAsync();
            var evidence=new StaffNavigationInvestigation(Guid.NewGuid(),receipt,f.Scope.Navigation.HostGeneration,f.Host.Applies==0?StaffNavigationState.NotApplied:StaffNavigationState.Applied);
            Check((await f.Scope.ReassessShutdownAsync(navigations:new[]{evidence})).CanStopDispatcher);
            Check((await f.Scope.ReassessShutdownAsync(navigations:new[]{evidence})).CanStopDispatcher && f.Scope.Navigation.Receipts.Single()==receipt);
            Check(ReferenceEquals(original,await f.Scope.CloseAsync()) && f.Host.Applies==(applied?1:0) && f.Host.Cleanups==1);
        });
        await Case("partial investigation cannot release multiple unresolved domains",async()=>
        {
            await using var f=new CompositionFixture();var a=await Write(f);var n=await Navigation(f,true);var original=await f.Scope.CloseAsync();
            Check(original.UncertainWrites==1 && original.UncertainNavigations==1);
            var ar=new StaffAccountInvestigation(Guid.NewGuid(),a,StoreOutcome.Success);var partial=await f.Scope.ReassessShutdownAsync(new[]{ar});
            Check(partial.ResolutionsAccepted && !partial.CanStopDispatcher && partial.Assessment.UncertainNavigations==1);
            var nr=new StaffNavigationInvestigation(Guid.NewGuid(),n,f.Scope.Navigation.HostGeneration,StaffNavigationState.Applied);
            Check((await f.Scope.ReassessShutdownAsync(new[]{ar},new[]{nr})).CanStopDispatcher);
        });
        foreach(var fault in new[]{"foreign","stamp","reference","outcome","null-context"})
        await Case("invalid shutdown investigation "+fault,async()=>
        {
            await using var f=new CompositionFixture();var receipt=await Write(f);await f.Scope.CloseAsync();var r=new StaffAccountInvestigation(Guid.NewGuid(),receipt,StoreOutcome.Rejected);
            r=fault switch{"foreign"=>r with{Expected=receipt with{Context=receipt.Context with{OperationId=Guid.NewGuid()}}},
                "stamp"=>r with{Expected=receipt with{Context=receipt.Context with{Expected=new AccountStamp(99,3,8)}}},
                "reference"=>r with{Reference=Guid.Empty},"null-context"=>r with{Expected=receipt with{Context=null!}},_=>r with{EstablishedOutcome=StoreOutcome.UncertainOutcome}};
            var before=f.Scope.Journal.State;var result=await f.Scope.ReassessShutdownAsync(new[]{r});
            Check(!result.ResolutionsAccepted && !result.CanStopDispatcher && f.Scope.Journal.State==before && f.Scope.Journal.Investigations.Count==0);
        });
        await Case("contradictory and concurrent review do not repeat mutations",async()=>
        {
            await using var f=new CompositionFixture();var receipt=await Write(f);await f.Scope.CloseAsync();var r=new StaffAccountInvestigation(Guid.NewGuid(),receipt,StoreOutcome.Success);
            var results=await Task.WhenAll(Task.Run(()=>f.Scope.ReassessShutdownAsync(new[]{r})),Task.Run(()=>f.Scope.ReassessShutdownAsync(new[]{r})));
            Check(results.All(x=>x.CanStopDispatcher) && f.Scope.Journal.Investigations.Count==1 && f.Management.Calls.Count==1);
            var before=f.Scope.Journal.State;var bad=await f.Scope.ReassessShutdownAsync(new[]{r with{EstablishedOutcome=StoreOutcome.Rejected}});
            Check(!bad.ResolutionsAccepted && !bad.CanStopDispatcher && f.Scope.Journal.State==before && f.Scope.Journal.Investigations.Single()==r);
        });
        await Case("cleanup failure remains Incomplete after investigation",async()=>
        {
            await using var f=new CompositionFixture();f.ExpectIncomplete=true;var receipt=await Write(f);f.Host.ThrowCleanup=true;
            var login=f.Scope.CreateLogin();await f.Scope.ActivateAsync(login);login.UserName="synthetic";await login.ShowCustomer();var original=await f.Scope.CloseAsync();
            Check(original.Outcome==StaffUiCloseOutcome.Incomplete && original.CleanupFailures==1);
            var review=await f.Scope.ReassessShutdownAsync(new[]{new StaffAccountInvestigation(Guid.NewGuid(),receipt,StoreOutcome.Success)});
            Check(review.ResolutionsAccepted && !review.CanStopDispatcher && review.Assessment.Outcome==StaffUiCloseOutcome.Incomplete && review.Assessment.CleanupFailures==1);
            Check(f.Host.Applies==1 && f.Host.Cleanups==1);
        });
        foreach(var fault in new[]{"foreign","generation","reference","outcome"})
        await Case("invalid navigation shutdown investigation "+fault,async()=>
        {
            await using var f=new CompositionFixture();var receipt=await Navigation(f,true);await f.Scope.CloseAsync();
            var r=new StaffNavigationInvestigation(Guid.NewGuid(),receipt,f.Scope.Navigation.HostGeneration,StaffNavigationState.Applied);
            r=fault switch{"foreign"=>r with{Expected=receipt with{AttemptId=Guid.NewGuid()}},"generation"=>r with{InspectedHostGeneration=Guid.NewGuid()},
                "reference"=>r with{Reference=Guid.Empty},_=>r with{EstablishedState=StaffNavigationState.Uncertain}};
            var result=await f.Scope.ReassessShutdownAsync(navigations:new[]{r});Check(!result.ResolutionsAccepted && !result.CanStopDispatcher && f.Scope.Navigation.Investigations.Count==0);
        });
        await Case("resolved closed source cannot activate or navigate again",async()=>
        {
            await using var f=new CompositionFixture();var receipt=await Navigation(f,false);var screen=f.Scope.CreateLogin();var original=await f.Scope.CloseAsync();
            var r=new StaffNavigationInvestigation(Guid.NewGuid(),receipt,f.Scope.Navigation.HostGeneration,StaffNavigationState.NotApplied);
            Check((await f.Scope.ReassessShutdownAsync(navigations:new[]{r})).CanStopDispatcher);
            var bad=await f.Scope.ReassessShutdownAsync(navigations:new[]{r with{EstablishedState=StaffNavigationState.Applied}});
            Check(!bad.CanStopDispatcher && !bad.ResolutionsAccepted && f.Scope.Navigation.Receipts.Single()==receipt && f.Host.Applies==0 && f.Host.Cleanups==1);
            var denied=false;
            try{await f.Scope.ActivateAsync(screen);}catch(InvalidOperationException){denied=true;}
            Check(denied && ReferenceEquals(await f.Scope.CloseAsync(),original));
        });
        await Case("review before initial close does not start closing",async()=>
        {
            await using var f=new CompositionFixture();var result=await f.Scope.ReassessShutdownAsync();Check(!result.CanStopDispatcher && !result.ResolutionsAccepted && f.Scope.IsAccepting);
        });
    }
}
