using System.Collections;
using Nest.Data;

internal enum AccountRunMode { PlanStore, PlanDirectory, Offline, Store, Directory }
internal static class Program
{
    internal static AccountRunMode SelectMode(string[] args)
    {
        if(args.Length==0 || args.SequenceEqual(new[]{"--plan"}))return AccountRunMode.PlanStore;
        if(args.SequenceEqual(new[]{"--plan-account-directory"}))return AccountRunMode.PlanDirectory;
        if(args.SequenceEqual(new[]{"--self-test"}))return AccountRunMode.Offline;
        if(args.SequenceEqual(new[]{AccountDatabaseGuard.ExecuteArgument}))return AccountRunMode.Store;
        if(args.SequenceEqual(new[]{AccountDatabaseGuard.DirectoryArgument}))return AccountRunMode.Directory;
        throw new InvalidOperationException("Unsupported integration mode.");
    }
    internal static async Task<int> Main(string[] args)
    {
        try
        {
            // Dispatch before every credential/configuration/network action. Never run both suites.
            var mode=SelectMode(args);
            if(mode==AccountRunMode.Offline){AccountDatabaseGuard.SealOffline();return await OfflineChecks.RunAsync();}
            if(mode is AccountRunMode.PlanStore or AccountRunMode.PlanDirectory)
            {
                Console.WriteLine("PLAN ONLY: no credentials, connections or fixtures.");
                foreach(var name in mode==AccountRunMode.PlanStore?AccountScenario.Names:AccountDirectoryScenario.Names)Console.WriteLine(name);
                return 0;
            }
            var environment=Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .ToDictionary(x=>(string)x.Key,x=>x.Value?.ToString(),StringComparer.OrdinalIgnoreCase);
            AccountDatabaseGuard.Authorize(args,environment);
            using var guard=AccountDatabaseGuard.Configure(args,environment,WindowsCredentialReader.ReadPassword);
            return mode==AccountRunMode.Directory?await AccountDirectoryScenario.RunAsync(guard):await AccountScenario.RunAsync(guard);
        }
        catch(Exception error)
        {
            AccountDatabaseGuard.ReportFailure(error);
            Console.WriteLine("NOT VERIFIED: admission/preflight/run failed. No automatic retry. Exit 2.");return 2;
        }
    }
}
