using System.Diagnostics;
using System.Windows;
using Nest.Data;
namespace AuthenticationUiTests;
internal static class OfflineUiEnvironment
{
    internal static void Prepare()
    {
        VerifyGuard();
        // Coroutine Task actions call BuildUp even though all dependencies were constructor-injected.
        Caliburn.Micro.IoC.BuildUp=instance=>{if(instance is not Caliburn.Micro.IResult)throw new InvalidOperationException("Unexpected offline dependency buildup.");};
        Caliburn.Micro.IoC.GetInstance=(_,_)=>throw new InvalidOperationException("Offline service-location is disabled.");
        Caliburn.Micro.IoC.GetAllInstances=_=>throw new InvalidOperationException("Offline service-location is disabled.");
        var application=Application.Current??new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        if(application.GetType()!=typeof(Application))throw new InvalidOperationException("Only the isolated WPF application is permitted.");
        if(application.Resources.MergedDictionaries.Count==0)
            foreach(var name in new[]{"Palette","CommonStyles","ReceptionFormStyles","DataGridStyles","ButtonStyles"})
                application.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Nest;component/Styles/"+name+".xaml")});
    }
    internal static void VerifyGuard()
    {
        if(Environment.GetEnvironmentVariable(IntegrationConnectionSettings.ModeVariable)!="invalid-offline-staff-ui" ||
            Environment.GetEnvironmentVariable(IntegrationConnectionSettings.ConnectionVariable)!=null ||
            typeof(OfflineSyntheticServices).Assembly!=typeof(OfflineUiEnvironment).Assembly)
            throw new InvalidOperationException("Offline isolation guard failed.");
        // No DB factory, Credential Manager, App.xaml, Bootstrapper or real Shell is invoked.
    }
}
internal sealed class BindingFailureProbe : TraceListener,IDisposable
{
    internal int Errors;
    public override void Write(string? message) { }
    public override void WriteLine(string? message) { }
    public override void TraceEvent(TraceEventCache? cache,string source,TraceEventType type,int id,string? message)
    {if(type is TraceEventType.Error or TraceEventType.Critical)Errors++;}
    public override void TraceEvent(TraceEventCache? cache,string source,TraceEventType type,int id,string? format,params object?[]? args)
    {if(type is TraceEventType.Error or TraceEventType.Critical)Errors++;}
    public override void TraceData(TraceEventCache? cache,string source,TraceEventType type,int id,object? data)
    {if(type is TraceEventType.Error or TraceEventType.Critical)Errors++;}
    public override void TraceData(TraceEventCache? cache,string source,TraceEventType type,int id,params object?[]? data)
    {if(type is TraceEventType.Error or TraceEventType.Critical)Errors++;}
    internal BindingFailureProbe(){PresentationTraceSources.DataBindingSource.Listeners.Add(this);}
    protected override void Dispose(bool disposing){PresentationTraceSources.DataBindingSource.Listeners.Remove(this);base.Dispose(disposing);}
}
