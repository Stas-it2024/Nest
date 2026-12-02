using Caliburn.Micro;
using System.Windows;
using System.Windows.Threading;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal static class StaffLoginChecks
{
    private static async Task Finish(Fixture f,Task task,AuthenticationResult? result)
    {
        await f.Authentication.WaitForCalls(1);
        f.Authentication.Calls[^1].Result.TrySetResult(result!);
        await task.WaitAsync(TimeSpan.FromSeconds(5));
    }
    internal static async Task Run()
    {
        foreach (var role in new[] { StaffRole.Admin, StaffRole.Receptionist })
        foreach (var warning in new[] { false,true })
        await Case("confirmed role and cleanup warning",async () =>
        {
            await using var f = new Fixture(); await f.Start();
            Check(f.Vm.CanLogin && !f.Vm.IsBusy && f.Vm.CanShowCustomer && !f.Vm.CanCancel);
            f.Vm.ShowPassword = true;
            var task = f.Vm.Login();
            Check(f.Vm.IsBusy && !f.Vm.CanLogin && f.Vm.CanCancel,"busy synchronously before first await");
            await Finish(f,task,Fixture.Success(role,warning));
            Check(f.Navigation.Staff.Count == 1 && f.Navigation.Staff[0].Role == role &&
                f.Navigation.Staff[0].UserName == "canonical-offline");
            Check(f.Vm.Password == "" && !f.Vm.ShowPassword && !f.Vm.IsBusy && !f.Vm.CanLogin);
            Check(f.Navigation.LastStaff is { WasApplied: true } && f.Navigation.LastStaff.CleanupWarning == warning);
            Check(!f.Navigation.LastStaff!.TryApply(_ => throw new CheckFailure("navigation replay")),"one-shot navigation");
            Check(f.Messages.Notices.Contains(StaffLoginNotice.CleanupWarning) == warning);
        });
        var cases = new (AuthenticationResult? Result,StaffLoginNotice Notice)[]
        {
            (new(AuthenticationOutcome.Rejected),StaffLoginNotice.Failure),
            (new(AuthenticationOutcome.Rejected,FinalizationOutcome:StoreOutcome.Rejected),StaffLoginNotice.Failure),
            (new(AuthenticationOutcome.ConcurrencyConflict,FinalizationOutcome:StoreOutcome.ConcurrencyConflict),StaffLoginNotice.Failure),
            (new(AuthenticationOutcome.TechnicalFailure),StaffLoginNotice.Failure),
            (new(AuthenticationOutcome.TechnicalFailure,FinalizationOutcome:StoreOutcome.TechnicalFailure),StaffLoginNotice.Failure),
            (new(AuthenticationOutcome.CommitUncertain,FinalizationOutcome:StoreOutcome.CommitUncertain),StaffLoginNotice.Uncertain),
            (new(AuthenticationOutcome.UncertainOutcome,FinalizationOutcome:StoreOutcome.UncertainOutcome),StaffLoginNotice.Uncertain),
            (new(AuthenticationOutcome.Cancelled),StaffLoginNotice.Cancelled),
            (new(AuthenticationOutcome.Cancelled,FinalizationOutcome:StoreOutcome.Success),StaffLoginNotice.FinalizationConfirmed),
            (new(AuthenticationOutcome.TechnicalFailure,FinalizationOutcome:StoreOutcome.Success),StaffLoginNotice.FinalizationConfirmed),
            (new(),StaffLoginNotice.Uncertain),
            (new((AuthenticationOutcome)999),StaffLoginNotice.Uncertain),
            (new(AuthenticationOutcome.Rejected,FinalizationOutcome:StoreOutcome.Unknown),StaffLoginNotice.Uncertain),
            (new(AuthenticationOutcome.Rejected,FinalizationOutcome:(StoreOutcome)999),StaffLoginNotice.Uncertain),
            (new(AuthenticationOutcome.Rejected,FinalizationOutcome:StoreOutcome.Cancelled),StaffLoginNotice.Uncertain),
            (new(AuthenticationOutcome.Success,FinalizationOutcome:StoreOutcome.Success),StaffLoginNotice.FinalizationConfirmed),
            (new(AuthenticationOutcome.CommittedWithCleanupFailure,FinalizationOutcome:StoreOutcome.CommittedWithCleanupFailure),StaffLoginNotice.FinalizationConfirmed),
            (Fixture.Success() with { FinalizationOutcome = null },StaffLoginNotice.Uncertain),
            (Fixture.Success() with { FinalizationOutcome = StoreOutcome.TechnicalFailure },StaffLoginNotice.Uncertain),
            (Fixture.Success() with { Outcome = AuthenticationOutcome.Rejected,FinalizationOutcome=StoreOutcome.Rejected },StaffLoginNotice.Uncertain),
            (null,StaffLoginNotice.Uncertain)
        };
        foreach (var item in cases)
        await Case("typed refusal and finalization semantics",async () =>
        {
            await using var f = new Fixture(); await f.Start();
            await Finish(f,f.Vm.Login(),item.Result);
            Check(f.Navigation.Staff.Count == 0 && f.Navigation.Customers == 0);
            Check(f.Vm.Password == Fixture.Secret && f.Vm.CanLogin && !f.Vm.IsBusy);
            Check(f.Messages.Notices.SequenceEqual(new[] {item.Notice}));
            Check(f.Vm.StatusMessage == StaffLoginText.For(item.Notice));
            Check(!f.Vm.StatusMessage.Contains(Fixture.Secret,StringComparison.Ordinal) &&
                !f.Vm.StatusMessage.Contains("synthetic",StringComparison.OrdinalIgnoreCase));
        });
        foreach (var user in new[]
        {
            new AuthenticatedUser(0,"canonical-offline",StaffRole.Admin,7),
            new AuthenticatedUser(-1,"canonical-offline",StaffRole.Admin,7),
            new AuthenticatedUser(42,null!,StaffRole.Admin,7),
            new AuthenticatedUser(42,"",StaffRole.Admin,7),
            new AuthenticatedUser(42,"canonical-offline",StaffRole.Unknown,7),
            new AuthenticatedUser(42,"canonical-offline",(StaffRole)999,7),
            new AuthenticatedUser(42,"canonical-offline",StaffRole.Admin,-1)
        })
        await Case("invalid confirmed identity never navigates",async () =>
        {
            await using var f = new Fixture(); await f.Start();
            await Finish(f,f.Vm.Login(),Fixture.Success() with {User=user});
            Check(f.Navigation.Staff.Count == 0 && f.Vm.Password == Fixture.Secret);
            Check(f.Messages.Notices.SequenceEqual(new[] {StaffLoginNotice.FinalizationConfirmed}));
        });
        await Case("input snapshot and method-level duplicate guard",async () =>
        {
            await using var f = new Fixture(); await f.Start();
            f.Vm.UserName = "  Synthetic Name Äß  "; f.Vm.Password = "  Ω кириллица Ä \t  ";
            var first = f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            await f.Vm.Login(); await f.Vm.Login();
            Check(f.Authentication.Calls.Count == 1 && f.Vm.IsBusy);
            Check(f.Authentication.Calls[0].Request.UserName == "  Synthetic Name Äß  " &&
                f.Authentication.Calls[0].Request.Password == "  Ω кириллица Ä \t  ");
            f.Vm.Password = f.Vm.Password; f.Vm.ShowPassword = true; f.Vm.ShowPassword = false;
            Check(!f.Authentication.Calls[0].Token.IsCancellationRequested,"same draft/visibility change does not invalidate input");
            f.Authentication.Calls[0].Result.TrySetResult(new(AuthenticationOutcome.Rejected));
            await first; Check(f.Vm.Password == "  Ω кириллица Ä \t  ");
        });
        foreach (var password in new string?[] { "", null, "  " })
        await Case("no added password normalization or complexity policy",async () =>
        {
            await using var f = new Fixture(); await f.Start(); f.Vm.Password=password;
            var task=f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            Check(f.Authentication.Calls[0].Request.Password == password);
            f.Authentication.Calls[0].Result.TrySetResult(new(AuthenticationOutcome.Rejected)); await task;
            Check(f.Vm.Password == password);
        });
        await Case("dependent notifications and dispatcher responsiveness",async () =>
        {
            await using var f=new Fixture(); await f.Start();
            var owner=Environment.CurrentManagedThreadId; var properties=new List<string?>(); var threads=new List<int>();
            f.Vm.PropertyChanged += (_,args)=> { properties.Add(args.PropertyName);threads.Add(Environment.CurrentManagedThreadId); };
            f.Vm.UserName=""; Check(!f.Vm.CanLogin); f.Vm.UserName="synthetic-again"; Check(f.Vm.CanLogin);
            f.Vm.ShowPassword=true; Check(f.Vm.TextBoxVisibility==Visibility.Visible && f.Vm.PasswordBoxVisibility==Visibility.Collapsed);
            var task=f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            var ping=false; await Dispatcher.CurrentDispatcher.InvokeAsync(()=>ping=true,DispatcherPriority.Input);
            Check(ping && !task.IsCompleted && f.Vm.IsBusy,"UI processes input while authentication awaits");
            f.Authentication.Calls[0].Result.TrySetResult(new(AuthenticationOutcome.Rejected)); await task;
            Check(new[]{"UserName","ShowPassword","TextBoxVisibility","PasswordBoxVisibility","IsBusy","CanLogin","CanCancel"}.All(properties.Contains));
            Check(threads.Count>0 && threads.All(t=>t==owner),"all WPF property notifications on owning Dispatcher");
        });
        await Case("login called from background is marshalled to owner",async () =>
        {
            await using var f=new Fixture(); await f.Start();
            var owner=Environment.CurrentManagedThreadId; var threads=new List<int>();
            f.Vm.PropertyChanged+=(_,_)=>threads.Add(Environment.CurrentManagedThreadId);
            var task=Task.Run(()=>f.Vm.Login());
            await f.Authentication.WaitForCalls(1);
            f.Authentication.Calls[0].Result.TrySetResult(new(AuthenticationOutcome.Rejected)); await task;
            Check(threads.Count>0 && threads.All(t=>t==owner));
        });
        await CancellationAndLifetime();
        await NavigationChecks();
    }
    private static async Task CancellationAndLifetime()
    {
        await Case("cancel before scheduled authentication starts",async () =>
        {
            await using var f=new Fixture(); await f.Start();
            var task=f.Vm.Login(); await f.Vm.Cancel();
            Check(f.Vm.IsBusy && !f.Vm.CanCancel);
            await task;
            Check(f.Authentication.Calls.Count==0 && !f.Vm.IsBusy && f.Vm.CanLogin && f.Vm.Password==Fixture.Secret);
            Check(f.Vm.StatusMessage==StaffLoginText.For(StaffLoginNotice.Cancelled));
        });
        foreach(var final in new StoreOutcome?[]{null,StoreOutcome.Success,StoreOutcome.CommitUncertain})
        await Case("cancel does not abandon admitted authentication",async () =>
        {
            await using var f=new Fixture(); await f.Start(); var task=f.Vm.Login();
            await f.Authentication.WaitForCalls(1); await f.Vm.Cancel();
            Check(!task.IsCompleted && f.Vm.IsBusy && !f.Vm.CanLogin && f.Authentication.Calls[0].Token.IsCancellationRequested);
            f.Authentication.Calls[0].Result.TrySetResult(new(AuthenticationOutcome.Cancelled,FinalizationOutcome:final)); await task;
            var expected=final==StoreOutcome.Success?StaffLoginNotice.FinalizationConfirmed:
                final==StoreOutcome.CommitUncertain?StaffLoginNotice.Uncertain:StaffLoginNotice.Cancelled;
            Check(f.Navigation.Staff.Count==0 && f.Vm.Password==Fixture.Secret && !f.Vm.IsBusy);
            Check(f.Messages.Notices[^1]==expected);
        });
        foreach(var changeName in new[]{false,true})
        await Case("input edit suppresses old success and preserves new draft",async () =>
        {
            await using var f=new Fixture(); await f.Start(); var task=f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            if(changeName) f.Vm.UserName="another-synthetic"; else f.Vm.Password="New synthetic password";
            var retained=f.Vm.Password;
            Check(f.Authentication.Calls[0].Token.IsCancellationRequested && f.Vm.IsBusy);
            f.Authentication.Calls[0].Result.TrySetResult(Fixture.Success()); await task;
            Check(f.Navigation.Staff.Count==0 && f.Messages.Notices.Count==0 && f.Vm.Password==retained && f.Vm.CanLogin);
        });
        foreach(var close in new[]{false,true})
        await Case("deactivation clears and retires pending attempt",async () =>
        {
            await using var f=new Fixture(); await f.Start(); var task=f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            await f.Vm.DeactivateAsync(close);
            Check(f.Vm.Password=="" && !f.Vm.CanLogin && !f.Vm.IsBusy && f.Authentication.Calls[0].Token.IsCancellationRequested);
            f.Authentication.Calls[0].Result.TrySetResult(Fixture.Success()); await task;
            Check(f.Navigation.Staff.Count==0 && f.Messages.Notices.Count==0);
        });
        await Case("old generation cannot reset busy of newer attempt",async () =>
        {
            await using var f=new Fixture(); await f.Start(); var old=f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            await f.Vm.DeactivateAsync(false); await f.Vm.ActivateAsync();
            f.Vm.UserName="new-generation"; f.Vm.Password="New generation password";
            var newer=f.Vm.Login(); await f.Authentication.WaitForCalls(2);
            f.Authentication.Calls[0].Result.TrySetResult(Fixture.Success()); await old;
            Check(f.Vm.IsBusy && !f.Vm.CanLogin && !newer.IsCompleted && f.Vm.Password=="New generation password");
            Check(f.Navigation.Staff.Count==0 && f.Messages.Notices.Count==0);
            f.Authentication.Calls[1].Result.TrySetResult(new(AuthenticationOutcome.Rejected)); await newer;
            Check(!f.Vm.IsBusy && f.Vm.CanLogin && f.Vm.Password=="New generation password");
        });
        await Case("customer transition invalidates login before late result",async () =>
        {
            await using var f=new Fixture(); await f.Start(); var old=f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            Check(f.Vm.CanShowCustomer);
            await f.Vm.ShowCustomer();
            Check(f.Navigation.Customers==1 && f.Vm.Password=="" && !f.Vm.CanLogin);
            f.Authentication.Calls[0].Result.TrySetResult(Fixture.Success()); await old;
            Check(f.Navigation.Staff.Count==0 && f.Navigation.Customers==1 && f.Messages.Notices.Count==0);
        });
        await Case("authentication task exception is observed and redacted",async () =>
        {
            await using var f=new Fixture(); await f.Start(); var task=f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            f.Authentication.Calls[0].Result.TrySetException(new InvalidOperationException("synthetic-secret-marker"+Fixture.Secret)); await task;
            Check(f.Messages.Notices.SequenceEqual(new[]{StaffLoginNotice.Uncertain}) && f.Vm.Password==Fixture.Secret);
            Check(!f.Vm.StatusMessage.Contains("synthetic-secret",StringComparison.Ordinal));
        });
        await Case("deferred notice expires across lifecycle",async () =>
        {
            await using var f=new Fixture(); await f.Start(); f.Messages.Defer=true;
            await Finish(f,f.Vm.Login(),new(AuthenticationOutcome.Rejected));
            Check(f.Messages.Deferred.Count==1);
            await f.Vm.DeactivateAsync(false); await f.Vm.ActivateAsync(); f.Vm.Password="New draft";
            Check(!f.Messages.Deferred[0].Context.TryApply(()=>throw new CheckFailure("stale message delivered")));
            Check(f.Vm.Password=="New draft" && f.Vm.StatusMessage=="");
        });
    }
    private static async Task NavigationChecks()
    {
        foreach(var duringEffect in new[]{false,true})
        await Case("navigation exception is observed without automatic retry",async () =>
        {
            await using var f=new Fixture(); await f.Start();
            f.Navigation.ThrowBefore=!duringEffect; f.Navigation.ThrowEffect=duringEffect;
            await Finish(f,f.Vm.Login(),Fixture.Success());
            Check(f.Navigation.Staff.Count==0 && f.Authentication.Calls.Count==1 && f.Vm.Password=="" && !f.Vm.IsBusy && f.Vm.CanLogin==!duringEffect);
            Check(f.Messages.Notices[^1]==(duringEffect?StaffLoginNotice.NavigationUncertain:StaffLoginNotice.NavigationFailure) &&
                !f.Vm.StatusMessage.Contains("synthetic-navigation",StringComparison.Ordinal));
        });
        foreach(var change in new[]{"draft","lifecycle","cancel"})
        await Case("navigation adapter rechecks after asynchronous preparation",async () =>
        {
            await using var f=new Fixture(); await f.Start(); f.Navigation.HoldStaff=true;
            var task=f.Vm.Login(); await f.Authentication.WaitForCalls(1);
            f.Authentication.Calls[0].Result.TrySetResult(Fixture.Success()); await f.Navigation.StaffEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(f.Vm.Password=="" && f.Navigation.LastStaff!.Context.AttemptId!=Guid.Empty);
            if(change=="draft") f.Vm.Password="New navigation draft";
            if(change=="lifecycle") { await f.Vm.DeactivateAsync(false); await f.Vm.ActivateAsync(); f.Vm.Password="New navigation draft"; }
            if(change=="cancel") await f.Vm.Cancel();
            f.Navigation.StaffRelease.TrySetResult(); await task;
            Check(f.Navigation.Staff.Count==0 && !f.Navigation.LastStaff!.WasApplied);
            if(change!="cancel") Check(f.Vm.Password=="New navigation draft");
        });
        await Case("adapter true without guarded effect is not accepted",async () =>
        {
            await using var f=new Fixture(); await f.Start(); f.Navigation.ClaimWithoutApply=true;
            await Finish(f,f.Vm.Login(),Fixture.Success());
            Check(f.Navigation.Staff.Count==0 && f.Vm.CanLogin && f.Messages.Notices[^1]==StaffLoginNotice.NavigationFailure);
        });
        await Case("customer navigation failure leaves usable empty form",async () =>
        {
            await using var f=new Fixture(); await f.Start(); f.Navigation.ThrowBefore=true;
            await f.Vm.ShowCustomer();
            Check(f.Vm.Password=="" && !f.Vm.IsBusy && f.Vm.CanLogin && f.Navigation.Customers==0);
            Check(f.Messages.Notices[^1]==StaffLoginNotice.NavigationFailure);
        });
        await Case("old customer transition cannot enter after reactivation",async () =>
        {
            await using var f=new Fixture(); await f.Start(); f.Navigation.HoldCustomer=true;
            var task=f.Vm.ShowCustomer(); await f.Navigation.CustomerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await f.Vm.DeactivateAsync(false); await f.Vm.ActivateAsync(); f.Vm.Password="New draft";
            f.Navigation.CustomerRelease.TrySetResult(); await task;
            Check(f.Navigation.Customers==0 && f.Vm.Password=="New draft" && f.Messages.Notices.Count==0);
        });
        await Case("warning remains in navigation payload when message adapter fails",async () =>
        {
            await using var f=new Fixture(); await f.Start(); f.Messages.Throw=true;
            await Finish(f,f.Vm.Login(),Fixture.Success(warning:true));
            Check(f.Navigation.Staff.Count==1 && f.Navigation.LastStaff!.CleanupWarning && f.Vm.Password=="");
        });
        await Case("unopened screen cannot start actions",async () =>
        {
            await using var f=new Fixture(); f.Vm.UserName="not-active"; f.Vm.Password=Fixture.Secret;
            await f.Vm.Login(); await f.Vm.ShowCustomer(); await f.Vm.Cancel();
            Check(!f.Vm.CanLogin && !f.Vm.IsBusy && f.Authentication.Calls.Count==0 && f.Navigation.Customers==0);
            // A never-activated Screen may skip OnDeactivate, so explicit activation owns its first clear.
            await f.Vm.ActivateAsync(); Check(f.Vm.Password=="");
        });
    }
}