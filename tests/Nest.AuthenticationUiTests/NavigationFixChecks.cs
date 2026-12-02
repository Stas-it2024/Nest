using Caliburn.Micro;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal static class NavigationFixChecks
{
    private static async Task<Task> Begin(Fixture f,bool customer)
    {
        if(customer)return f.Vm.ShowCustomer();
        var task=f.Vm.Login();await f.Authentication.WaitForCalls(1);
        f.Authentication.Calls[0].Result.TrySetResult(Fixture.Success());return task;
    }
    internal static async Task Run()
    {
        foreach(var customer in new[]{false,true})
        foreach(var path in new[]{"success","after-throw","after-false","before","inside-before","partial"})
        await Case("navigation states "+(customer?"customer ":"staff ")+path,async()=>
        {
            await using var f=new Fixture();await f.Start();
            f.Navigation.ThrowAfter=path=="after-throw";f.Navigation.FalseAfter=path=="after-false";
            f.Navigation.ThrowBefore=path=="before";f.Navigation.ThrowEffect=path=="inside-before";f.Navigation.PartialEffect=path=="partial";
            var task=await Begin(f,customer);await task.WaitAsync(TimeSpan.FromSeconds(5));
            var context=customer?f.Navigation.LastCustomer!:f.Navigation.LastStaff!.Context;
            var expected=path=="before"?StaffNavigationState.NotApplied:path is "inside-before" or "partial"?StaffNavigationState.Uncertain:StaffNavigationState.Applied;
            Check(context.State==expected && context.WasApplied==(expected==StaffNavigationState.Applied));
            Check(f.Navigation.ExecutingObserved==(path!="before"),"effect sees Executing state");
            var effects=customer?f.Navigation.Customers:f.Navigation.Staff.Count;
            Check(effects==(path is "before" or "inside-before"?0:1));
            Check(f.Navigation.Completions.Single().State==expected && f.Vm.NavigationCompletions.Single().State==expected);
            Check(!context.TryApply(()=>throw new CheckFailure("context replay")),"all terminal states are one-shot");
            Check(!f.Vm.StatusMessage.Contains("synthetic-navigation",StringComparison.Ordinal));
            if(expected==StaffNavigationState.Applied)
            {
                Check(!f.Vm.IsBusy && !f.Vm.CanLogin && !f.Vm.CanShowCustomer && !f.Vm.HasNavigationUncertainty);
                Check(!f.Messages.Notices.Contains(StaffLoginNotice.NavigationFailure) && !f.Messages.Notices.Contains(StaffLoginNotice.NavigationUncertain));
                var calls=f.Authentication.Calls.Count;await f.Vm.Login();await f.Vm.ShowCustomer();
                Check(f.Authentication.Calls.Count==calls && (customer?f.Navigation.Customers:f.Navigation.Staff.Count)==effects);
            }
            else if(expected==StaffNavigationState.Uncertain)
            {
                Check(f.Vm.HasNavigationUncertainty && !f.Vm.CanLogin && !f.Vm.CanShowCustomer);
                Check(f.Messages.Notices[^1]==StaffLoginNotice.NavigationUncertain && !f.Messages.Notices.Contains(StaffLoginNotice.NavigationFailure));
                await f.Vm.DeactivateAsync(false);await f.Vm.ActivateAsync();f.Vm.Password="New recovery draft";
                await f.Vm.Login();await f.Vm.ShowCustomer();
                Check(f.Vm.HasNavigationUncertainty && f.Vm.Password=="New recovery draft" && f.Vm.NavigationCompletions.Count==1);
                Check(f.Vm.StatusMessage==StaffLoginText.For(StaffLoginNotice.NavigationUncertain),"editing cannot hide unresolved navigation");
                // A replacement screen with the SAME injected owner is also blocked.
                var replacement=new StaffLoginViewModel(f.Authentication,f.Navigation,f.Messages);
                try
                {
                    await replacement.ActivateAsync();replacement.UserName="synthetic-new";replacement.Password="Replacement draft";
                    var calls=f.Authentication.Calls.Count;await replacement.Login();await replacement.ShowCustomer();
                    Check(replacement.HasNavigationUncertainty && !replacement.IsBusy && f.Authentication.Calls.Count==calls);
                }
                finally { await replacement.DeactivateAsync(true);await replacement.DrainAsync(); }
            }
            else Check(f.Vm.CanLogin && f.Messages.Notices[^1]==StaffLoginNotice.NavigationFailure);
        });
        foreach(var customer in new[]{false,true})
        foreach(var afterApply in new[]{false,true})
        await Case("late navigation completion after lifecycle replacement",async()=>
        {
            await using var f=new Fixture();await f.Start();
            f.Navigation.HoldAfter=afterApply;f.Navigation.HoldStaff=!afterApply;f.Navigation.HoldCustomer=!afterApply;
            var task=await Begin(f,customer);
            await (afterApply?f.Navigation.AppliedEntered.Task:customer?f.Navigation.CustomerEntered.Task:f.Navigation.StaffEntered.Task).WaitAsync(TimeSpan.FromSeconds(5));
            await f.Vm.DeactivateAsync(false);await f.Vm.ActivateAsync();f.Vm.Password="New lifecycle draft";
            f.Navigation.Release();await task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(f.Vm.Password=="New lifecycle draft" && f.Vm.CanLogin && !f.Vm.IsBusy && f.Messages.Notices.Count==0);
            Check((customer?f.Navigation.Customers:f.Navigation.Staff.Count)==(afterApply?1:0));
            Check(f.Vm.NavigationCompletions.Single().State==(afterApply?StaffNavigationState.Applied:StaffNavigationState.NotApplied));
        });
        await Case("unused executing and terminal one-shot state machine",async()=>
        {
            using var operation=new StaffUiOperation(Guid.NewGuid(),Guid.NewGuid());
            var context=new StaffUiContext(operation,System.Windows.Threading.Dispatcher.CurrentDispatcher,()=>true);
            Check(context.State==StaffNavigationState.Unused && context.IsCurrent);
            var observed=false;var replayRan=false;
            Check(context.TryApply(()=>{observed=context.State==StaffNavigationState.Executing;Check(!context.TryApply(()=>replayRan=true));}));
            Check(observed && !replayRan && context.State==StaffNavigationState.Applied && context.Seal()==StaffNavigationState.Applied);
            await Task.CompletedTask;
        });
    }
}
