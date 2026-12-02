using System.ComponentModel;
using System.Windows;
namespace AuthenticationUiTests;
// Not Nest.App. Only Program's explicit --manual-ui branch shows this Window.
internal sealed class ManualUiHost : Window
{
    private readonly OfflineHostController controller=new(){InteractiveConfirmation=true};
    internal OfflineHostController Controller=>controller;
    private Task initialization=Task.CompletedTask;
    private bool checking,allowClose,loaded;
    internal ManualUiHost()
    {
        Title="NEST — OFFLINE AUTHENTICATION TEST";Width=1400;Height=1000;MinWidth=800;MinHeight=650;
        Content=controller.Presentation;Loaded+=OnLoaded;Closing+=OnClosing;Closed+=OnClosed;
        controller.ShutdownVerified+=OnShutdownVerified;
    }
    private async void OnLoaded(object sender,RoutedEventArgs e)
    {
        if(loaded)return;loaded=true;
        initialization=InitializeAsync();await initialization;
    }
    private async Task InitializeAsync()
    {
        try{await controller.ShowLoginAsync();}
        catch{controller.Notice.Text="Der isolierte Testbildschirm konnte nicht geöffnet werden. Keine Datenbank wurde verwendet.";}
    }
    private async void OnClosing(object? sender,CancelEventArgs e)
    {
        if(allowClose)return;e.Cancel=true;
        if(checking)return;await TryCloseAsync();
    }
    private async void OnShutdownVerified()
    {if(controller.WindowExitRequested && !checking)await TryCloseAsync();}
    private async Task TryCloseAsync()
    {
        if(checking || allowClose)return;checking=true;
        try
        {
            if(!await controller.RequestWindowCloseAsync())return;
            await initialization;await controller.FinishAsync();
            allowClose=true;Close(); // ShutdownMode is reached only through this verified path.
        }
        catch{controller.Notice.Text="Sicheres Beenden ist nicht bestätigt. Das Fenster und der Dispatcher bleiben geöffnet.";}
        finally{checking=false;}
    }
    private void OnClosed(object? sender,EventArgs e)
    {
        Loaded-=OnLoaded;Closing-=OnClosing;Closed-=OnClosed;controller.ShutdownVerified-=OnShutdownVerified;
        Content=null;
    }
}
