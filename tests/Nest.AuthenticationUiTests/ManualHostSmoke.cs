using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Nest.Composition;
using Nest.Security.Authentication;
using Nest.ViewModels.Admin;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;
namespace AuthenticationUiTests;
internal static class ManualHostSmoke
{
    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly OfflineHostController Host=new();
        private readonly BindingFailureProbe probe=new();
        private readonly Window window;
        internal Fixture(double width=1400){window=new(){Content=Host.Presentation,Width=width,Height=1000,Opacity=0,ShowActivated=false,ShowInTaskbar=false};window.Show();}
        public async ValueTask DisposeAsync()
        {
            Host.Services.CompletePending();
            try
            {
                Check(await Host.EndSyntheticScenarioAsync().WaitAsync(TimeSpan.FromSeconds(10)),"synthetic teardown is verified");
                await Host.FinishAsync();await ViewBindingSmoke.Pump();Check(probe.Errors==0,"no binding errors in composed views");
            }
            finally{window.Close();probe.Dispose();}
        }
    }
    private static IEnumerable<T> Find<T>(DependencyObject root) where T:DependencyObject
    {if(root is T match)yield return match;for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)foreach(var c in Find<T>(VisualTreeHelper.GetChild(root,i)))yield return c;}
    private static void Click(StaffBoundView bound,string name)=>((Button)bound.View.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    private static async Task Until(Func<bool> predicate)
    {var limit=System.Diagnostics.Stopwatch.StartNew();while(!predicate()){if(limit.Elapsed>TimeSpan.FromSeconds(5))throw new CheckFailure("controlled operation did not arrive");await ViewBindingSmoke.Pump();}}
    private static void SetText(StaffBoundView bound,string property,string value)=>Find<TextBox>(bound.View).Single(t=>BindingOperations.GetBindingExpression(t,TextBox.TextProperty)?.ParentBinding.Path.Path==property).Text=value;
    private static StaffAccountsViewModel Accounts(OfflineHostController h)=>(StaffAccountsViewModel)h.Bound!.Model;
    private static async Task Select(OfflineHostController h,int id)
    {await ViewBindingSmoke.Pump();var grid=(DataGrid)h.Bound!.View.FindName("CrudGrid");grid.SelectedItem=Accounts(h).Users.Single(r=>r.Id==id);await ViewBindingSmoke.Pump();Check(Accounts(h).SelectedUser?.Id==id && Accounts(h).IsSelectionCurrent,"real grid selection established before edit");}
    private static bool Marker(OfflineHostController h,string destination)=>h.Frame.Content is StackPanel p && p.Children.OfType<TextBlock>().Any(t=>t.Text=="OFFLINE — "+destination);
    private static void FillNewDraft(StaffBoundView view,string name)
    {
        SetText(view,"UserName",name);SetText(view,"FullName","Synthetic New Entry");
        var choices=Find<ComboBox>(view.View).ToArray();
        choices.Single(c=>BindingOperations.GetBindingExpression(c,ComboBox.SelectedValueProperty)?.ParentBinding.Path.Path=="Role").SelectedValue="Rezeptionist";
        choices.Single(c=>BindingOperations.GetBindingExpression(c,ComboBox.SelectedValueProperty)?.ParentBinding.Path.Path=="Status").SelectedValue="Aktiv";
        ((PasswordBox)view.View.FindName("PasswordDraftBox")).Password=OfflineSyntheticServices.TestPassword;
    }
    private static void CheckNewDraft(StaffBoundView view,StaffAccountsViewModel vm)
    {
        Check(vm.SelectedUser==null && !vm.IsSelectionCurrent,"new entry has no selected account/stamp");
        Check(((DataGrid)view.View.FindName("CrudGrid")).SelectedItem==null,"real grid selection cleared");
        Check(vm.UserName=="" && vm.FullName=="" && vm.Password=="" && vm.Role=="" && vm.Status=="","all draft fields cleared without defaults");
        Check(Find<TextBox>(view.View).Where(t=>BindingOperations.GetBindingExpression(t,TextBox.TextProperty)?.ParentBinding.Path.Path is "UserName" or "FullName").All(t=>t.Text==""));
        Check(((PasswordBox)view.View.FindName("PasswordDraftBox")).Password=="" && !vm.IsPasswordReplacement);
        Check(Find<ComboBox>(view.View).All(c=>c.SelectedIndex==-1),"role/status controls contain no inherited choice");
        Check(!vm.CanAktualisieren && !vm.CanLöschen && !vm.CanHinzufügen);
        Check(!((Button)view.View.FindName("Aktualisieren")).IsEnabled && !((Button)view.View.FindName("Löschen")).IsEnabled && !((Button)view.View.FindName("Hinzufügen")).IsEnabled);
    }
    private static async Task NewEntryChecks()
    {
        foreach(var width in new[]{900d,1400d})
        await Case("UI-01 real Bearbeiten then Neue Eingabe width="+width,async()=>
        {
            await using var f=new Fixture(width);var h=f.Host;await h.ShowAccountsAsync();await Select(h,51);var b=h.Bound!;var vm=Accounts(h);var old=vm.SelectedUser!;
            ((PasswordBox)b.View.FindName("PasswordDraftBox")).Password="Invented old draft";
            Click(b,"OpenEditForm");await ViewBindingSmoke.Pump();Check(vm.SelectedUser==old && vm.UserName==old.UserName && vm.Password=="Invented old draft","edit opens existing draft");
            Check(((ScrollViewer)b.View.FindName("CrudForm")).Visibility==Visibility.Visible);
            Click(b,"OpenNewForm");await ViewBindingSmoke.Pump();CheckNewDraft(b,vm);
            Check(vm.Users.Single(r=>r.Id==old.Id).Stamp==old.Stamp && old.Stamp==new AccountStamp(51,3,8));
            if(width<960)Check(((FrameworkElement)b.View.FindName("CrudPaneChoices")).Visibility==Visibility.Visible && ((DataGrid)b.View.FindName("CrudGrid")).Visibility==Visibility.Collapsed);
            Check(((ScrollViewer)b.View.FindName("CrudForm")).Visibility==Visibility.Visible);
            await vm.Aktualisieren();await vm.Löschen();Check(h.Services.WriteCalls==0 && h.Scope.Journal.Receipts.Count==0,"former account cannot be updated/deleted");
            SetText(b,"UserName","offline-ui01-new");SetText(b,"FullName","Synthetic New Entry");await ViewBindingSmoke.Pump();Check(!vm.CanHinzufügen,"mandatory role/status/password remain required");
            FillNewDraft(b,"offline-ui01-new");await ViewBindingSmoke.Pump();Check(vm.CanHinzufügen && ((Button)b.View.FindName("Hinzufügen")).IsEnabled && !vm.CanAktualisieren && !vm.CanLöschen);
            Click(b,"Hinzufügen");await vm.DrainAsync();await ViewBindingSmoke.Pump();var receipt=h.Scope.Journal.Receipts.Single();
            Check(receipt.Context.Kind==StaffAccountWriteKind.Create && receipt.Context.Expected==null && receipt.Outcome==StoreOutcome.Success,"new operation carries no old AccountStamp");
            Check(h.Services.WriteCalls==1 && vm.Users.Any(r=>r.UserName=="offline-ui01-new" && r.Id==1000));
            Check(vm.Users.Single(r=>r.Id==old.Id).Stamp==old.Stamp && vm.Users.Single(r=>r.Id==old.Id).FullName==old.FullName);
        });
        foreach(var outcome in new[]{OfflineWriteResult.CommitUncertain,OfflineWriteResult.UncertainOutcome})
        await Case("UI-01 new entry and clear retain global block "+outcome,async()=>
        {
            await using var f=new Fixture(900);var h=f.Host;await h.ShowAccountsAsync();await Select(h,51);var b=h.Bound!;var vm=Accounts(h);
            vm.FullName="Synthetic Unconfirmed Entry";h.Services.NextWrite=outcome;await vm.Aktualisieren();await ViewBindingSmoke.Pump();
            var receipt=h.Scope.Journal.Receipts.Single();var epoch=h.Scope.Journal.State;Check(vm.HasUnresolvedWrite);
            Click(b,"OpenEditForm");Click(b,"OpenNewForm");await ViewBindingSmoke.Pump();CheckNewDraft(b,vm);
            FillNewDraft(b,"offline-ui01-blocked");await ViewBindingSmoke.Pump();Check(vm.HasUnresolvedWrite && !vm.CanHinzufügen && !vm.CanAktualisieren && !vm.CanLöschen);
            await vm.Hinzufügen();await vm.Aktualisieren();await vm.Löschen();Check(h.Services.WriteCalls==1 && h.Scope.Journal.State==epoch && h.Scope.Journal.Receipts.Single()==receipt);
            Click(b,"ClearForm");await ViewBindingSmoke.Pump();CheckNewDraft(b,vm);Check(vm.HasUnresolvedWrite);
            await vm.Reload();await Select(h,29);Click(b,"OpenNewForm");await ViewBindingSmoke.Pump();FillNewDraft(b,"offline-ui01-still-blocked");await ViewBindingSmoke.Pump();
            Check(vm.HasUnresolvedWrite && !vm.CanHinzufügen && h.Scope.Journal.State==epoch && h.Services.WriteCalls==1 && h.Scope.Journal.Receipts.Single()==receipt);
        });
        await Case("UI-01 new entry retains new draft while admitted old write completes",async()=>
        {
            await using var f=new Fixture(900);var h=f.Host;await h.ShowAccountsAsync();await Select(h,51);var b=h.Bound!;var vm=Accounts(h);var old=vm.SelectedUser!.Stamp;
            vm.FullName="Synthetic Old Operation";h.Services.HoldNext=true;var save=vm.Aktualisieren();await Until(()=>h.Services.PendingCount==1);
            Click(b,"OpenNewForm");await ViewBindingSmoke.Pump();CheckNewDraft(b,vm);FillNewDraft(b,"offline-ui01-newer");await ViewBindingSmoke.Pump();Check(!vm.CanHinzufügen && vm.IsBusy);
            h.Services.CompletePending();await save;await ViewBindingSmoke.Pump();
            Check(vm.SelectedUser==null && vm.UserName=="offline-ui01-newer" && vm.FullName=="Synthetic New Entry" && vm.Password==OfflineSyntheticServices.TestPassword,"late save cannot clear/reselect newer draft");
            Check(!vm.CanAktualisieren && !vm.CanLöschen && !vm.CanHinzufügen && !vm.IsBusy && !vm.IsListCurrent);
            var receipt=h.Scope.Journal.Receipts.Single();Check(receipt.Context.Expected==old && receipt.Outcome==StoreOutcome.Success && h.Services.WriteCalls==1,"old admitted operation observed exactly once");
            await vm.Reload();await ViewBindingSmoke.Pump();CheckNewDraft(b,vm);Check(vm.Users.Single(r=>r.Id==old.UserId).FullName=="Synthetic Old Operation");
        });
        await Case("UI-01 late reload cannot restore old selection after new entry",async()=>
        {
            await using var f=new Fixture(900);var h=f.Host;await h.ShowAccountsAsync();await Select(h,51);var b=h.Bound!;var vm=Accounts(h);
            h.Services.HoldNext=true;var reload=vm.Reload();await Until(()=>h.Services.PendingCount==1);
            Click(b,"OpenNewForm");await ViewBindingSmoke.Pump();CheckNewDraft(b,vm);FillNewDraft(b,"offline-ui01-during-read");
            h.Services.CompletePending();await reload;await ViewBindingSmoke.Pump();
            Check(vm.SelectedUser==null && ((DataGrid)b.View.FindName("CrudGrid")).SelectedItem==null && vm.UserName=="offline-ui01-during-read" && vm.Password==OfflineSyntheticServices.TestPassword);
            Check(!vm.CanHinzufügen && !vm.CanAktualisieren && !vm.CanLöschen && h.Services.WriteCalls==0 && h.Scope.Journal.Receipts.Count==0);
        });
    }
    internal static async Task Run()
    {
        OfflineUiEnvironment.Prepare();
        await NewEntryChecks();
        await Case("manual dependency guard fails closed without offline marker",()=>
        {
            var variable=Nest.Data.IntegrationConnectionSettings.ModeVariable;var old=Environment.GetEnvironmentVariable(variable);var denied=false;
            try{Environment.SetEnvironmentVariable(variable,null);try{_ = new OfflineHostController();}catch(InvalidOperationException){denied=true;}}
            finally{Environment.SetEnvironmentVariable(variable,old);}
            Check(denied);return Task.CompletedTask;
        });
        foreach(var destination in new[]{"Admin","Receptionist","Kundenportal"})
        await Case("real action to isolated "+destination,async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowLoginAsync();await ViewBindingSmoke.Pump();var bound=h.Bound!;var vm=(StaffLoginViewModel)bound.Model;
            h.Services.NextLogin=destination=="Receptionist"?OfflineLoginResult.SuccessReceptionist:OfflineLoginResult.SuccessAdmin;
            ((TextBox)bound.View.FindName("UserNameBox")).Text=destination=="Receptionist"?"offline-reception":"offline-admin";
            ((PasswordBox)bound.View.FindName("PasswordBox")).Password=OfflineSyntheticServices.TestPassword;await ViewBindingSmoke.Pump();
            Click(bound,destination=="Kundenportal"?"ShowCustomer":"Login");await vm.DrainAsync();await ViewBindingSmoke.Pump();
            Check(Marker(h,destination) && h.Bound==null && vm.Password=="");
            Check(h.Scope.Navigation.Receipts.Single().State==StaffNavigationState.Applied && h.Scope.Journal.Receipts.Count==0);
            Check(h.Services.LoginCalls==(destination=="Kundenportal"?0:1));
        });
        await Case("real account actions mutate synthetic state and clear password",async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowAccountsAsync();await ViewBindingSmoke.Pump();var b=h.Bound!;var vm=Accounts(h);var baseline=vm.Users.Count;
            Check(baseline==15 && vm.Users.Any(u=>u.Status=="Inaktiv"));
            SetText(b,"UserName","offline-created");SetText(b,"FullName","Synthetic Created");vm.Role="Rezeptionist";vm.Status="Aktiv";
            var password=(PasswordBox)b.View.FindName("PasswordDraftBox");password.Password=OfflineSyntheticServices.TestPassword;await ViewBindingSmoke.Pump();
            Check(((Button)b.View.FindName("Hinzufügen")).IsEnabled);Click(b,"Hinzufügen");await vm.DrainAsync();await ViewBindingSmoke.Pump();
            var added=vm.Users.Single(u=>u.UserName=="offline-created");Check(vm.Users.Count==baseline+1 && added.Id==1000 && password.Password=="");
            await Select(h,added.Id);SetText(b,"FullName","Synthetic Edited");password.Password="Replacement invented Ω";await ViewBindingSmoke.Pump();Click(b,"Aktualisieren");await vm.DrainAsync();await ViewBindingSmoke.Pump();
            Check(vm.SelectedUser?.FullName=="Synthetic Edited" && vm.SelectedUser.Stamp==new AccountStamp(1000,2,2) && password.Password=="");
            Click(b,"Löschen");await vm.DrainAsync();await ViewBindingSmoke.Pump();Check(vm.Users.Count==baseline && vm.Users.All(u=>u.Id!=1000) && vm.SelectedUser==null);
            Check(h.Services.WriteCalls==3 && h.Scope.Journal.Receipts.Count==3 && h.Scope.Journal.Receipts.All(r=>r.Outcome==StoreOutcome.Success));
        });
        await Case("read replacement preserves newer actual WPF draft",async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowAccountsAsync();await Select(h,11);var b=h.Bound!;var vm=Accounts(h);var selected=vm.SelectedUser;
            h.Services.HoldNext=true;var reload=vm.Reload();await Until(()=>h.Services.PendingCount==1);
            SetText(b,"FullName","Newer synthetic draft");((PasswordBox)b.View.FindName("PasswordDraftBox")).Password="Newer invented secret";await ViewBindingSmoke.Pump();
            h.Services.CompletePending();await reload;await ViewBindingSmoke.Pump();
            Check(ReferenceEquals(vm.SelectedUser,selected) && vm.FullName=="Newer synthetic draft" && vm.Password=="Newer invented secret");
            Check(ReferenceEquals(((DataGrid)b.View.FindName("CrudGrid")).SelectedItem,selected) && !vm.CanAktualisieren);
        });
        await Case("held login cancel and late result cannot replace newer real View",async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowLoginAsync();var b=h.Bound!;var vm=(StaffLoginViewModel)b.Model;
            vm.UserName="offline-admin";vm.Password=OfflineSyntheticServices.TestPassword;h.Services.HoldNext=true;var login=vm.Login();await Until(()=>h.Services.PendingCount==1);await ViewBindingSmoke.Pump();
            Check(vm.IsBusy && b.CancelButton.IsEnabled);b.CancelButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));await b.DrainAsync();
            await h.ShowAccountsAsync();var newer=h.Bound;h.Services.CompletePending();await login;await ViewBindingSmoke.Pump();
            Check(ReferenceEquals(h.Bound,newer) && h.Bound!.Model is StaffAccountsViewModel && h.Scope.Navigation.Receipts.Count==0);
        });
        await Case("held navigation preparation has no effect and stale Apply is rejected",async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowLoginAsync();var vm=(StaffLoginViewModel)h.Bound!.Model;
            h.Navigator.Next=OfflineNavigationMode.HoldPreparation;var transition=vm.ShowCustomer();await Until(()=>h.Services.PendingCount==1);
            Check(h.Bound?.Model==vm && !Marker(h,"Kundenportal"));await h.ShowAccountsAsync();var newer=h.Bound;
            h.Services.CompletePending();await transition;Check(ReferenceEquals(h.Bound,newer) && h.Scope.Navigation.Receipts.Single().State==StaffNavigationState.NotApplied);
        });
        await Case("confirmed synthetic save survives failed reread",async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowAccountsAsync();await Select(h,11);var vm=Accounts(h);vm.FullName="Committed Synthetic";vm.Password="Invented replacement";
            h.Services.NextWrite=OfflineWriteResult.SuccessThenReadFailure;Check(vm.CanAktualisieren,"confirmed save admitted");await vm.Aktualisieren();
            Check(h.Scope.Journal.Receipts.Count==1,"confirmed save has one receipt");
            Check(h.Scope.Journal.Receipts.Single().Outcome==StoreOutcome.Success && vm.Password=="" && vm.ReadState==StaffAccountReadState.TechnicalFailure);
            await vm.Reload();Check(vm.SelectedUser?.FullName=="Committed Synthetic" && vm.SelectedUser.Stamp==new AccountStamp(11,4,9) && h.Services.WriteCalls==1);
        });
        foreach(var applied in new[]{false,true})
        await Case("closed manual scenario resolves actual synthetic write applied="+applied,async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowAccountsAsync();await Select(h,11);var vm=Accounts(h);vm.FullName="Uncertain Synthetic";
            h.Services.NextWrite=OfflineWriteResult.CommitUncertain;h.Services.ApplyUncertain=applied;h.Services.HoldNext=true;
            var save=vm.Aktualisieren();await Until(()=>h.Services.PendingCount==1);h.Services.ApplyUncertain=!applied;h.Services.NextWrite=OfflineWriteResult.Success;
            h.Services.CompletePending();await save;var data=await h.Services.GetByIdAsync(11,CancellationToken.None);
            Check(data.Account?.FullName==(applied?"Uncertain Synthetic":"Synthetic Admin") && vm.HasUnresolvedWrite);
            var receipt=h.Scope.Journal.Receipts.Single();Check(!await h.RequestCloseAsync());var original=await h.Scope.CloseAsync();
            Check(original.Outcome==StaffUiCloseOutcome.InvestigationRequired && !h.Scope.IsAccepting);
            Check(await h.EndSyntheticScenarioAsync() && h.CanExit && ReferenceEquals(original,await h.Scope.CloseAsync()));
            Check(h.Scope.Journal.Investigations.Single().EstablishedOutcome==(applied?StoreOutcome.Success:StoreOutcome.Rejected));
            Check(h.Scope.Journal.Receipts.Single()==receipt && h.Services.WriteCalls==1);
            await h.ShowAccountsAsync();Check(h.Bound==null,"closed composition cannot be reopened");
            var old=h.Scope;await h.NewSessionAsync();Check(!ReferenceEquals(old,h.Scope) && !old.IsAccepting && h.Bound?.Model is StaffLoginViewModel);
            await h.ShowAccountsAsync();Check(Accounts(h).Users.Count==15);
            Check(Accounts(h).Users.Single(u=>u.Id==11).FullName=="Synthetic Admin" && h.Scope.Journal.Receipts.Count==0);
        });
        foreach(var applied in new[]{false,true})
        await Case("uncertain synthetic create requires authoritative created ID applied="+applied,async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowAccountsAsync();var vm=Accounts(h);
            vm.UserName="offline-uncertain-create";vm.FullName="Synthetic Uncertain Create";vm.Role="Rezeptionist";vm.Status="Aktiv";vm.Password=OfflineSyntheticServices.TestPassword;
            h.Services.NextWrite=OfflineWriteResult.UncertainOutcome;h.Services.ApplyUncertain=applied;await vm.Hinzufügen();
            Check(h.Services.WriteCalls==1 && h.Scope.Journal.Receipts.Single().Outcome==StoreOutcome.UncertainOutcome);
            Check(await h.EndSyntheticScenarioAsync());var proof=h.Scope.Journal.Investigations.Single();
            Check(proof.EstablishedOutcome==(applied?StoreOutcome.Success:StoreOutcome.Rejected) && proof.ConfirmedCreatedId==(applied?1000:null));
            Check(h.Services.WriteCalls==1 && h.Scope.Journal.Receipts.Single()==proof.Expected);
        });
        foreach(var applied in new[]{false,true})
        await Case("closed manual scenario resolves actual host effect applied="+applied,async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowLoginAsync();var vm=(StaffLoginViewModel)h.Bound!.Model;
            h.Navigator.Next=applied?OfflineNavigationMode.UncertainAfterEffect:OfflineNavigationMode.UncertainBeforeEffect;
            await vm.ShowCustomer();Check(Marker(h,"Kundenportal")==applied);
            var receipt=h.Scope.Navigation.Receipts.Single();Check(receipt.State==StaffNavigationState.Uncertain && !await h.RequestCloseAsync());
            Check(await h.EndSyntheticScenarioAsync());Check(h.Scope.Navigation.Investigations.Single().EstablishedState==(applied?StaffNavigationState.Applied:StaffNavigationState.NotApplied));
            Check(h.Scope.Navigation.Receipts.Single()==receipt && (await h.Scope.CloseAsync()).Outcome==StaffUiCloseOutcome.InvestigationRequired);
        });
        await Case("unshown manual Window defers repeated close until write is drained",async()=>
        {
            var window=new ManualUiHost();var h=window.Controller;var closed=false;window.Closed+=(_,_)=>closed=true;
            try
            {
                Check(!window.IsVisible && window.Title=="NEST — OFFLINE AUTHENTICATION TEST");await h.ShowAccountsAsync();var vm=Accounts(h);
                vm.SelectedUser=vm.Users[0];vm.FullName="Synthetic Window Close";h.Services.HoldNext=true;var save=vm.Aktualisieren();await Until(()=>h.Services.PendingCount==1);
                window.Close();window.Close();await ViewBindingSmoke.Pump();Check(!closed && h.WindowExitRequested && !h.CanExit);
                h.Services.CompletePending();await save;await Until(()=>closed);Check(h.CanExit && h.Scope.Journal.PendingCount==0 && h.Scope.RetainedScreenCount==0);
            }
            finally{h.Services.CompletePending();if(!closed){await h.EndSyntheticScenarioAsync();window.Close();await Until(()=>closed);}}
        });
        await Case("unshown manual Window stays open for investigation and accepts only synthetic proof",async()=>
        {
            var window=new ManualUiHost();var h=window.Controller;var closed=false;window.Closed+=(_,_)=>closed=true;
            try
            {
                await h.ShowAccountsAsync();var vm=Accounts(h);vm.SelectedUser=vm.Users[0];vm.FullName="Unconfirmed Window Change";
                h.Services.NextWrite=OfflineWriteResult.CommitUncertain;await vm.Aktualisieren();var receipt=h.Scope.Journal.Receipts.Single();
                window.Close();var original=await h.Scope.CloseAsync();await ViewBindingSmoke.Pump();
                Check(!closed && !h.CanExit && original.Outcome==StaffUiCloseOutcome.InvestigationRequired);
                window.Close();await ViewBindingSmoke.Pump();Check(!closed && ReferenceEquals(original,await h.Scope.CloseAsync()));
                Find<Button>(h.Presentation).Single(b=>Equals(b.Content,"Offline-Szenario prüfen und beenden")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Until(()=>closed);Check(h.CanExit && h.Scope.Journal.Receipts.Single()==receipt && h.Scope.Journal.Investigations.Count==1);
                Check(ReferenceEquals(original,await h.Scope.CloseAsync()));
            }
            finally{h.Services.CompletePending();if(!closed){await h.EndSyntheticScenarioAsync();window.Close();await Until(()=>closed);}}
        });
        await Case("window close joins pending operation and cannot start new session",async()=>
        {
            await using var f=new Fixture();var h=f.Host;await h.ShowAccountsAsync();await Select(h,11);var vm=Accounts(h);vm.FullName="Held committed synthetic";
            h.Services.HoldNext=true;var save=vm.Aktualisieren();await Until(()=>h.Services.PendingCount==1);
            var close=h.RequestWindowCloseAsync();await ViewBindingSmoke.Pump();Check(!close.IsCompleted && h.Closing && h.WindowExitRequested);
            Check(ReferenceEquals(close,h.RequestCloseAsync()));var scope=h.Scope;await h.NewSessionAsync();Check(ReferenceEquals(h.Scope,scope));
            h.Services.CompletePending();await save;Check(await close && h.CanExit && h.Services.WriteCalls==1 && h.Scope.Journal.Receipts.Single().Outcome==StoreOutcome.Success);
        });
    }
}
