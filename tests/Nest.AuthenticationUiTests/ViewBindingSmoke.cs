using Caliburn.Micro;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;
namespace AuthenticationUiTests;
internal static class ViewBindingSmoke
{
    internal static async Task Pump()=>await Dispatcher.CurrentDispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
    private static IEnumerable<T> Find<T>(DependencyObject root) where T:DependencyObject
    {if(root is T match)yield return match;for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)foreach(var child in Find<T>(VisualTreeHelper.GetChild(root,i)))yield return child;}
    private static Window Host(StaffBoundView view)
    {var window=new Window{Content=view,Width=1150,Height=850,ShowActivated=false,ShowInTaskbar=false,Opacity=0};window.Show();return window;}
    internal static async Task Run()
    {
        OfflineUiEnvironment.Prepare();
        await Case("compiled LoginView binding actions guards password and Cancel",async()=>
        {
            await using var f=new CompositionFixture();var vm=f.Scope.CreateLogin();await f.Scope.ActivateAsync(vm);
            using var probe=new BindingFailureProbe();using var bound=new StaffBoundView(vm);var window=Host(bound);
            try
            {
                await Pump();Check(ReferenceEquals(bound.View.DataContext,vm));
                Check(ReferenceEquals(Caliburn.Micro.Action.GetTargetWithoutContext(bound.View),vm)||ReferenceEquals(Caliburn.Micro.Action.GetTarget(bound.View),vm)||ReferenceEquals(Message.GetHandler(bound.View),vm));
                var name=(TextBox)bound.View.FindName("UserNameBox");var box=(PasswordBox)bound.View.FindName("PasswordBox");var visible=(TextBox)bound.View.FindName("VisiblePasswordBox");
                var login=(Button)bound.View.FindName("Login");var customer=(Button)bound.View.FindName("ShowCustomer");
                Check(!login.IsEnabled && customer.IsEnabled && !bound.CancelButton.IsEnabled);
                name.Text="synthetic-input";box.Password=Fixture.Secret;await Pump();Check(vm.UserName=="synthetic-input" && vm.Password==Fixture.Secret && visible.Text==Fixture.Secret && login.IsEnabled);
                vm.ShowPassword=true;await Pump();Check(visible.Visibility==Visibility.Visible && box.Visibility==Visibility.Collapsed);
                visible.Text="Changed exact Ω  ";await Pump();Check(vm.Password=="Changed exact Ω  " && box.Password==vm.Password);
                login.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));await f.Authentication.WaitForCalls(1);await Pump();
                Check(vm.IsBusy && !login.IsEnabled && bound.CancelButton.IsEnabled && customer.IsEnabled);
                bound.CancelButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));await Pump();Check(f.Authentication.Calls[0].Token.IsCancellationRequested && !bound.CancelButton.IsEnabled);
                f.Authentication.Calls[0].Result.TrySetResult(new(AuthenticationOutcome.Cancelled));await vm.DrainAsync();await bound.DrainAsync();await Pump();
                Check(!vm.IsBusy && login.IsEnabled && probe.Errors==0,"no binding errors in actual LoginView");
            }
            finally{window.Close();await Pump();}
        });
        await Case("compiled BenutzerView rows draft selection and ItemsSource replacement",async()=>
        {
            await using var f=new CompositionFixture();var vm=await f.Accounts();using var probe=new BindingFailureProbe();using var bound=new StaffBoundView(vm);var window=Host(bound);
            try
            {
                await Pump();var grid=(DataGrid)bound.View.FindName("CrudGrid");var box=(PasswordBox)bound.View.FindName("PasswordDraftBox");
                Check(ReferenceEquals(bound.View.DataContext,vm) && ReferenceEquals(grid.ItemsSource,vm.Users) && grid.Columns.Count==5);
                grid.SelectedItem=vm.Users[0];await Pump();Check(ReferenceEquals(vm.SelectedUser,vm.Users[0]));
                var name=Find<TextBox>(bound.View).Single(x=>BindingOperations.GetBindingExpression(x,TextBox.TextProperty)?.ParentBinding.Path.Path=="UserName");
                var full=Find<TextBox>(bound.View).Single(x=>BindingOperations.GetBindingExpression(x,TextBox.TextProperty)?.ParentBinding.Path.Path=="FullName");
                name.Text="Live synthetic name";full.Text="Live synthetic full";box.Password=AccountsFixture.Secret;await Pump();
                Check(vm.UserName==name.Text && vm.FullName==full.Text && vm.Users[0].FullName=="Synthetic One" && vm.Password==AccountsFixture.Secret);
                vm.SelectedUser=vm.Users[1];await Pump();Check(ReferenceEquals(grid.SelectedItem,vm.SelectedUser) && box.Password=="");
                vm.SelectedUser=vm.Users[0];await Pump();var reload=vm.Reload();await f.Directory.Wait(2);
                f.Directory.Calls[1].Result.TrySetResult(AccountListResult.Success(new[]{AccountsFixture.Summary(11,30,80,"server-name","Server Full")}));await reload;await Pump();
                Check(vm.SelectedUser?.Stamp==new AccountStamp(11,30,80) && ReferenceEquals(grid.SelectedItem,vm.SelectedUser),"selection survives real ItemsSource replacement");
                Check(vm.FullName=="Server Full" && box.Password=="" && probe.Errors==0,"real Benutzer bindings have no errors");
            }
            finally{window.Close();await Pump();}
        });
    }
}
