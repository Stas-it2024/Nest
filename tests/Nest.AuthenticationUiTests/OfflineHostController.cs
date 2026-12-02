using Caliburn.Micro;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nest.Composition;
using Nest.ViewModels.Authentication;
namespace AuthenticationUiTests;
// Closed, test-only dependency graph. No constructor accepts an arbitrary Repository/SQL service.
internal sealed class OfflineHostController : IStaffMessages,IStaffAccountConfirmation
{
    internal DockPanel Presentation { get; }=new();
    internal ContentControl Frame { get; }=new();
    internal TextBlock Notice { get; }=new(){Margin=new Thickness(6),TextWrapping=TextWrapping.Wrap};
    internal OfflineSyntheticServices Services { get; private set; }=null!;
    internal OfflineNavigationHost Navigator { get; private set; }=null!;
    internal StaffUiComposition Scope { get; private set; }=null!;
    internal StaffBoundView? Bound { get; private set; }
    internal bool CanExit { get; private set; }
    internal bool Closing { get; private set; }
    internal bool WindowExitRequested { get; private set; }
    internal bool InteractiveConfirmation;
    internal bool ConfirmDelete=true;
    internal event System.Action? ShutdownVerified;
    private Screen? current;
    private long displayGeneration;
    private Task<bool>? closeTask;
    private readonly List<Task> commands=new(),presentations=new();
    private bool cleanupFailed;
    private readonly List<(StaffUiCloseResult Original,StaffAccountWriteReceipt[] Accounts,StaffNavigationCompletion[] Navigation)> history=new();
    private CheckBox hold=null!,applyUncertain=null!;
    private bool resetting;
    private TextBlock pending=null!;
    private Button complete=null!;
    private readonly List<ComboBox> selectors=new();
    internal OfflineHostController()
    {
        OfflineUiEnvironment.VerifyGuard();NewScope();
        var top=new StackPanel{Background=Brushes.LightGoldenrodYellow};
        top.Children.Add(new TextBlock{Text="NEST — OFFLINE AUTHENTICATION TEST",FontSize=20,FontWeight=FontWeights.Bold,Margin=new Thickness(6)});
        top.Children.Add(new TextBlock{Text="Nur erfundene Konten. Keine Datenbank. Keine reale Autorisierung. Ergebnisse werden ausschließlich im Testspeicher erzeugt.",Margin=new Thickness(6),TextWrapping=TextWrapping.Wrap});
        var settings=new WrapPanel();AddSelector<OfflineLoginResult>(settings,"Login",v=>Services.NextLogin=v);AddSelector<OfflineReadResult>(settings,"Lesen",v=>Services.NextRead=v);
        AddSelector<OfflineWriteResult>(settings,"Schreiben",v=>Services.NextWrite=v);AddSelector<OfflineNavigationMode>(settings,"Navigation",v=>Navigator.Next=v);
        hold=new(){Content="Nächste Service-Operation anhalten",Margin=new Thickness(6)};hold.Checked+=(_,_)=>Services.HoldNext=true;hold.Unchecked+=(_,_)=>Services.HoldNext=false;settings.Children.Add(hold);
        applyUncertain=new CheckBox{Content="Unbestätigte Teständerung tatsächlich anwenden",IsChecked=true,Margin=new Thickness(6)};applyUncertain.Checked+=(_,_)=>Services.ApplyUncertain=true;applyUncertain.Unchecked+=(_,_)=>Services.ApplyUncertain=false;settings.Children.Add(applyUncertain);
        top.Children.Add(settings);var buttons=new WrapPanel();
        AddButton(buttons,"Login",ShowLoginAsync);AddButton(buttons,"Accounts (nur Testnavigation)",ShowAccountsAsync);
        complete=AddButton(buttons,"Angehaltene Operationen abschließen",()=>{Services.CompletePending();return Task.CompletedTask;});
        AddButton(buttons,"Offline-Szenario prüfen und beenden",async()=>{if(await EndSyntheticScenarioAsync())ShutdownVerified?.Invoke();});
        AddButton(buttons,"Neue isolierte Offline-Sitzung",NewSessionAsync);
        pending=new TextBlock{Margin=new Thickness(6)};buttons.Children.Add(pending);top.Children.Add(buttons);top.Children.Add(Notice);
        DockPanel.SetDock(top,Dock.Top);Presentation.Children.Add(top);Presentation.Children.Add(Frame);UpdatePanel();
    }
    private void NewScope()
    {
        Services=new();Navigator=new(Services,ApplyDestination);Scope=new(Services,Services,Services,this,this,Navigator);Services.Attach(Scope);Navigator.Attach(Scope);Services.Changed+=UpdatePanel;
    }
    private void AddSelector<T>(Panel panel,string label,System.Action<T> selected) where T:struct,Enum
    {
        panel.Children.Add(new TextBlock{Text=label,Margin=new Thickness(6),VerticalAlignment=VerticalAlignment.Center});
        var box=new ComboBox{ItemsSource=Enum.GetValues<T>(),SelectedIndex=0,MinWidth=130,Margin=new Thickness(4)};
        box.SelectionChanged+=(_,_)=>{if(box.SelectedItem is T value)selected(value);};selectors.Add(box);panel.Children.Add(box);
    }
    private Button AddButton(Panel panel,string label,Func<Task> action)
    {var button=new Button{Content=label,Padding=new Thickness(8,5,8,5),Margin=new Thickness(4)};button.Click+=(_,_)=>Run(action);panel.Children.Add(button);return button;}
    private void Run(Func<Task> action){commands.RemoveAll(t=>t.IsCompleted);commands.Add(Observe(action));}
    private async Task Observe(Func<Task> action){try{await action();}catch{Notice.Text="Die Offline-Testaktion konnte nicht abgeschlossen werden. Der Zustand bleibt zur Prüfung erhalten.";}}
    private void UpdatePanel()
    {if(pending==null)return;pending.Text="Angehalten: "+Services.PendingCount;complete.IsEnabled=Services.PendingCount!=0;if(hold.IsChecked!=Services.HoldNext)hold.IsChecked=Services.HoldNext;}
    internal Task ShowLoginAsync()=>ShowAsync(true);
    internal Task ShowAccountsAsync()=>ShowAsync(false);
    private async Task ShowAsync(bool login)
    {
        if(Closing)return;var version=++displayGeneration;var previous=current;
        if(previous!=null)await Scope.DeactivateAsync(previous);
        if(Closing || version!=displayGeneration)return;
        RetireBound();current=null;Frame.Content=null;
        var screen=login?(Screen)Scope.CreateLogin():Scope.CreateAccounts();current=screen;
        await Scope.ActivateAsync(screen);
        if(Closing || version!=displayGeneration){await Scope.ReleaseAsync(screen);return;}
        Bound=new(screen);Frame.Content=login?new ScrollViewer{Content=Bound,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled}:Bound;
    }
    private void ApplyDestination(string destination)
    {
        RetireBound();current=null;displayGeneration++;
        var marker=new StackPanel{Margin=new Thickness(24)};
        marker.Children.Add(new TextBlock{Text="OFFLINE — "+destination,FontSize=26});
        marker.Children.Add(new TextBlock{Text="Isolierter Testbildschirm. Kein Dashboard, Repository oder echte Sitzung.",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,12,0,12)});
        AddButton(marker,"Zurück zu Login",ShowLoginAsync);if(destination=="Admin")AddButton(marker,"Benutzerverwaltung",ShowAccountsAsync);Frame.Content=marker;
    }
    public void Show(StaffLoginNotice notice,StaffUiContext context)=>context.TryApply(()=>Notice.Text=StaffLoginText.For(notice));
    public Task<bool> ConfirmDeleteAsync(StaffAccountWriteContext context,StaffUiContext validity,CancellationToken token)
    {
        if(!validity.IsCurrent || token.IsCancellationRequested)return Task.FromResult(false);
        return Task.FromResult(InteractiveConfirmation?MessageBox.Show("Diesen synthetischen Benutzer wirklich logisch löschen?","OFFLINE — Bestätigung",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes:ConfirmDelete);
    }
    internal Task<bool> RequestWindowCloseAsync(){WindowExitRequested=true;return RequestCloseAsync();}
    internal Task<bool> RequestCloseAsync()=>CanExit?Task.FromResult(true):closeTask??=CloseCoreAsync();
    private async Task<bool> CloseCoreAsync()
    {
        Closing=true;displayGeneration++;if(Bound!=null)Bound.View.IsEnabled=false;
        var result=await Scope.CloseAsync();CanExit=await SafeDetachAsync(result.CanStopDispatcher);
        Notice.Text=CanExit?"Offline-Sitzung sicher abgeschlossen.":"Abschluss: "+result.Outcome+". Dispatcher bleibt aktiv. Keine automatische Auflösung oder Wiederholung. Für absichtlich unbestätigte Testfälle kann der isolierte Controller die synthetischen Fakten prüfen.";
        return CanExit;
    }
    internal async Task<bool> EndSyntheticScenarioAsync()
    {
        if(await RequestCloseAsync())return true;
        if(Services.PendingCount!=0)return false;
        // The operator cannot choose a resolution. Exact evidence comes ONLY from this run's
        // authoritative fake state and host facts. No production operation is investigated here.
        var review=await Scope.ReassessShutdownAsync(Services.Investigate(Scope),Navigator.Investigate(Scope));
        CanExit=await SafeDetachAsync(review.CanStopDispatcher);
        Notice.Text=CanExit?"Nur dieser synthetische Lauf wurde anhand seiner Testfakten abgeschlossen; ursprüngliche Receipts bleiben erhalten.":"Der Abschluss ist weiterhin nicht bestätigt. Kein erzwungenes Beenden.";
        return CanExit;
    }
    private void RetireBound()
    {
        var previous=Bound;Bound=null;if(previous==null)return;
        try{previous.Dispose();presentations.RemoveAll(t=>t.IsCompletedSuccessfully);presentations.Add(previous.DrainAsync());}
        catch{cleanupFailed=true;throw;}
    }
    private async Task<bool> SafeDetachAsync(bool allowed)
    {
        if(!allowed || cleanupFailed)return false;
        try{RetireBound();await Task.WhenAll(presentations.ToArray());current=null;Frame.Content=null;return true;}
        catch{cleanupFailed=true;return false;}
    }
    internal async Task NewSessionAsync()
    {
        if(resetting || WindowExitRequested)return;resetting=true;
        try {
        if(!await EndSyntheticScenarioAsync() || WindowExitRequested)return;
        history.Add((await Scope.CloseAsync(),Scope.Journal.Receipts.ToArray(),Scope.Navigation.Receipts.ToArray()));
        Services.Changed-=UpdatePanel;Services.Clear();NewScope();CanExit=false;Closing=false;closeTask=null;
        foreach(var selector in selectors)selector.SelectedIndex=0;hold.IsChecked=false;applyUncertain.IsChecked=true;
        Notice.Text="Neue unabhängige Offline-Sitzung. Dies ist kein Zurücksetzen einer production-Operation.";await ShowLoginAsync();UpdatePanel();
        } finally { resetting=false; }
    }
    internal async Task FinishAsync(){if(!await RequestCloseAsync())throw new InvalidOperationException("Offline host is not safe to close.");await Task.WhenAll(commands.ToArray());Services.Changed-=UpdatePanel;Services.Clear();}
}
