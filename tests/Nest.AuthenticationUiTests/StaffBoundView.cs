using Caliburn.Micro;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Nest.ViewModels.Admin;
using Nest.ViewModels.Authentication;
using Nest.Views.Admin;
using Nest.Views.Authentication;
namespace AuthenticationUiTests;
// Staff-only presentation. Existing Views and legacy ViewModels need no busy/status properties.
internal sealed class StaffBoundView : UserControl,IDisposable
{
    internal UserControl View { get; }
    internal Screen Model { get; }
    internal Button CancelButton { get; }=new(){Content="Abbrechen",Margin=new Thickness(6),Padding=new Thickness(10,5,10,5)};
    internal Button? ReloadButton { get; }
    private readonly List<Task> commands=new();
    private bool disposed;
    internal StaffBoundView(Screen model)
    {
        Model=model;View=model is StaffLoginViewModel?new LoginView():model is StaffAccountsViewModel?new BenutzerView():throw new ArgumentException("Unsupported offline staff view.");
        DataContext=model;var root=new DockPanel();var chrome=new StackPanel{Background=System.Windows.Media.Brushes.LightYellow};
        var controls=new WrapPanel();controls.Children.Add(CancelButton);
        CancelButton.SetBinding(IsEnabledProperty,new Binding("CanCancel"));CancelButton.Click+=Cancel;
        if(model is StaffAccountsViewModel)
        {
            ReloadButton=new(){Content="Neu laden (verwirft Entwurf)",Margin=new Thickness(6),Padding=new Thickness(10,5,10,5)};
            ReloadButton.SetBinding(IsEnabledProperty,new Binding("CanReload"));ReloadButton.Click+=Reload;controls.Children.Add(ReloadButton);
            var state=new TextBlock{Margin=new Thickness(6)};state.SetBinding(TextBlock.TextProperty,new Binding("ReadState"){StringFormat="Lesestatus: {0}"});controls.Children.Add(state);
            var uncertain=new TextBlock{Text="Unbestätigte Änderung: weitere Änderungen bleiben gesperrt.",Margin=new Thickness(6),TextWrapping=TextWrapping.Wrap};
            uncertain.SetBinding(VisibilityProperty,new Binding("HasUnresolvedWrite"){Converter=new BooleanToVisibilityConverter()});chrome.Children.Add(uncertain);
        }
        var busy=new TextBlock{Margin=new Thickness(6)};busy.SetBinding(TextBlock.TextProperty,new Binding("IsBusy"){StringFormat="Beschäftigt: {0}"});controls.Children.Add(busy);chrome.Children.Add(controls);
        var status=new TextBlock{Margin=new Thickness(6),TextWrapping=TextWrapping.Wrap};status.SetBinding(TextBlock.TextProperty,new Binding("StatusMessage"));chrome.Children.Add(status);
        DockPanel.SetDock(chrome,Dock.Top);root.Children.Add(chrome);root.Children.Add(View);Content=root;
        ViewModelBinder.Bind(model,View,null); // Explicit existing View, never type-name inference.
    }
    private void Cancel(object sender,RoutedEventArgs e)=>Start(()=>Model is StaffLoginViewModel l?l.Cancel():((StaffAccountsViewModel)Model).Cancel());
    private void Reload(object sender,RoutedEventArgs e)=>Start(()=>((StaffAccountsViewModel)Model).Reload());
    private void Start(Func<Task> operation)
    {if(disposed)return;commands.RemoveAll(t=>t.IsCompleted);var task=Observe(operation);commands.Add(task);}
    private static async Task Observe(Func<Task> operation){try{await operation();}catch{/* Safe test UI: no arbitrary exception/request output. */}}
    internal Task DrainAsync()=>Task.WhenAll(commands.ToArray());
    public void Dispose()
    {
        if(disposed)return;disposed=true;CancelButton.Click-=Cancel;if(ReloadButton!=null)ReloadButton.Click-=Reload;
        Caliburn.Micro.Action.SetTargetWithoutContext(View,null);View.DataContext=null;DataContext=null;Content=null;
    }
}
