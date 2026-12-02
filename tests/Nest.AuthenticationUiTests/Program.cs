using System.Windows.Threading;
using Nest.Data;

namespace AuthenticationUiTests;

internal sealed class CheckFailure(string label) : Exception { internal string Label { get; } = label; }
internal static class Program
{
    internal static int Scenarios, Assertions;
    internal static void Check(bool value, string label = "invariant")
    { Assertions++; if (!value) throw new CheckFailure(label); }
    internal static async Task Case(string label, Func<Task> test)
    {
        try { await test(); Scenarios++; }
        catch (CheckFailure failure) { throw new CheckFailure(label + ": " + failure.Label); }
        catch (Exception error) { throw new CheckFailure(label + ": unexpected " + error.GetType().Name + "/" + error.GetBaseException().GetType().Name + " at " + string.Join(" > ",new System.Diagnostics.StackTrace(error,false).GetFrames().Take(5).Select(f=>f.GetMethod()?.DeclaringType?.Name+"."+f.GetMethod()?.Name)) + " (values redacted)"); }
    }
    [STAThread]
    internal static int Main(string[] args)
    {
        // Process only. Never read a connection string, Credential Manager, App or Bootstrapper.
        Environment.SetEnvironmentVariable(IntegrationConnectionSettings.ModeVariable,"invalid-offline-staff-ui");
        Environment.SetEnvironmentVariable(IntegrationConnectionSettings.ConnectionVariable,null);
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        if(args.Length!=0)
        {
            if(args.Length!=1 || args[0]!="--manual-ui")return 2;
            try
            {
                OfflineUiEnvironment.Prepare();
                System.Windows.Application.Current.ShutdownMode=System.Windows.ShutdownMode.OnMainWindowClose;
                return System.Windows.Application.Current.Run(new ManualUiHost());
            }
            catch {Console.Error.WriteLine("FAIL: offline manual host initialization (details redacted).");return 1;}
        }
        var suite = dispatcher.InvokeAsync(async () =>
        {
            Check(typeof(Nest.ViewModels.Authentication.StaffLoginViewModel).Assembly == typeof(Nest.Views.Authentication.LoginView).Assembly,
                "actual compiled production ViewModel");
            await StaffLoginChecks.Run();
            await RealServiceChecks.Run();
            await NavigationFixChecks.Run();
            Console.WriteLine($"PASS: login including navigation fixes: {Scenarios} scenarios; {Assertions} assertions.");
            var loginScenarios = Scenarios; var loginAssertions = Assertions;
            Check(typeof(Nest.ViewModels.Admin.StaffAccountsViewModel).Assembly == typeof(Nest.Views.Admin.BenutzerView).Assembly,
                "actual compiled account ViewModel");
            await StaffAccountsChecks.Run();
            await AccountsServiceChecks.Run();
            await SharedJournalChecks.Run();
            Console.WriteLine($"PASS: accounts: {Scenarios-loginScenarios} scenarios; {Assertions-loginAssertions} assertions.");
            var compositionStart=Scenarios;var compositionAssertions=Assertions;
            await ProductionJournalChecks.Run();
            await CompositionChecks.Run();
            Console.WriteLine($"PASS: production journal/composition: {Scenarios-compositionStart} scenarios; {Assertions-compositionAssertions} assertions.");
            var reviewStart=Scenarios;var reviewAssertions=Assertions;
            await ShutdownReviewChecks.Run();
            Console.WriteLine($"PASS: shutdown investigation protocol: {Scenarios-reviewStart} scenarios; {Assertions-reviewAssertions} assertions.");
            var viewStart=Scenarios;var viewAssertions=Assertions;
            await ViewBindingSmoke.Run();
            await ManualHostSmoke.Run();
            Console.WriteLine($"PASS: compiled Views + offline host smoke: {Scenarios-viewStart} scenarios; {Assertions-viewAssertions} assertions.");
        }).Task.Unwrap();
        var stop = suite.ContinueWith(_ => { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); },
            CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        Dispatcher.Run();
        try
        {
            suite.GetAwaiter().GetResult(); stop.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {Scenarios} scenarios; {Assertions} assertions. Compiled StaffLoginViewModel/StaffAccountsViewModel + isolated Dispatcher/fakes. No App, Shell, database or Credential Manager.");
            return 0;
        }
        catch (CheckFailure failure) { Console.Error.WriteLine("FAIL: " + failure.Label); return 1; }
        catch { Console.Error.WriteLine("FAIL: isolated UI host (details redacted)."); return 1; }
    }
}