using System.Data;
using Nest.Data.Authentication;
using Nest.Security.Authentication;

internal static class AccountDirectoryScenario
{
    internal static readonly string[] Names={"directory-preflight-projection","directory-types-unicode-null-dates-revisions","directory-account-states","directory-keyset-50-51-101","directory-allowed-isolation","directory-reject-read-uncommitted","directory-cancel-in-flight","directory-admission-cancel-and-release","directory-final-cleanup-and-baseline"};
    internal static async Task<int> RunAsync(AccountDatabaseGuard guard)
    {
        var run=Guid.NewGuid();AccountDirectoryFixture? fixture=null;Console.WriteLine($"DIRECTORY RUN {run:N}");
        try
        {
            var originals=guard.Preflight();fixture=new(run,originals);
            var baseline=await ReadAll(guard,new AccountDirectoryProbe());
            AccountDatabaseGuard.Require(baseline.Outcome==AccountReadOutcome.Success && baseline.Accounts!=null && baseline.Accounts.Count<=3 && baseline.Accounts.All(x=>originals.Contains(x.Id)));
            var source=baseline.Accounts!;Console.WriteLine("PASS "+Names[0]);
            var a=await fixture.CreateAsync(guard);var b=await fixture.CreateAsync(guard);var c=await fixture.CreateAsync(guard);
            fixture.Seed(guard,a,0,0,StaffStatus.Active,null);
            fixture.Seed(guard,b,4,9,StaffStatus.Inactive,new DateTime(2026,1,2,3,4,5));
            fixture.Seed(guard,c,long.MaxValue,long.MaxValue,StaffStatus.Active,new DateTime(2026,2,3,4,5,6));
            var typed=new AccountDirectoryProbe();fixture.VerifyList(await ReadAll(guard,typed),source);typed.VerifyClosed(requireTypes:true);
            foreach(var row in new[]{a,b,c})
            {var probe=new AccountDirectoryProbe();var found=await guard.Directory(probe).GetByIdAsync(row.Id,default);AccountDatabaseGuard.Require(found.Account!=null && found.Outcome==AccountReadOutcome.Success && AccountDirectoryFixture.Same(found.Account,row.Summary()));probe.VerifyClosed(true);}
            Console.WriteLine("PASS "+Names[1]);
            var deleted=await fixture.CreateAsync(guard);fixture.Seed(guard,deleted,1,1,StaffStatus.Active,null,true);
            var missing=1;var known=originals.Concat(fixture.Rows.Select(r=>r.Id)).ToHashSet();while(known.Contains(missing))missing++;
            var check=guard.Open();try{AccountDatabaseGuard.Require(check.Read("SELECT id FROM benutzer WHERE id=@id",("@id",DbType.Int32,missing)).Count==0);}finally{AccountDatabaseGuard.Require(!check.Close());}
            foreach(var id in new[]{deleted.Id,missing}){var probe=new AccountDirectoryProbe();var r=await guard.Directory(probe).GetByIdAsync(id,default);AccountDatabaseGuard.Require(r.Outcome==AccountReadOutcome.NotFound && r.Account==null);probe.VerifyClosed();}
            fixture.VerifyList(await ReadAll(guard,new AccountDirectoryProbe()),source);Console.WriteLine("PASS "+Names[2]);
            foreach(var count in new[]{50,51,101})
            {
                await fixture.EnsureVisibleAsync(guard,count,source.Count);var probe=new AccountDirectoryProbe();var result=await ReadAll(guard,probe);
                fixture.VerifyList(result,source);AccountDatabaseGuard.Require(result.Accounts!.Count==count && probe.Traces.Single().Pages==(count+49)/50);
                AccountDatabaseGuard.Require(result.Accounts.Any(x=>x.Id<deleted.Id) && result.Accounts.Any(x=>x.Id>deleted.Id));
            }
            Console.WriteLine("PASS "+Names[3]);
            foreach(var isolation in new[]{DirectoryIsolation.ReadCommitted,DirectoryIsolation.RepeatableRead,DirectoryIsolation.Serializable})
            {
                var probe=new AccountDirectoryProbe();fixture.VerifyList(await ReadAll(guard,probe,isolation),source);
                var one=new AccountDirectoryProbe();var result=await guard.Directory(one,isolation).GetByIdAsync(a.Id,default);AccountDatabaseGuard.Require(result.Account!=null && AccountDirectoryFixture.Same(result.Account,a.Summary()));one.VerifyClosed(true);
                var expected=isolation==DirectoryIsolation.ReadCommitted?"READ-COMMITTED":isolation==DirectoryIsolation.RepeatableRead?"REPEATABLE-READ":"SERIALIZABLE";
                AccountDatabaseGuard.Require(probe.Traces.Single().Isolation==expected && one.Traces.Single().Isolation==expected);
            }
            Console.WriteLine("PASS "+Names[4]);
            foreach(var single in new[]{false,true})
            {
                var probe=new AccountDirectoryProbe();var directory=guard.Directory(probe,DirectoryIsolation.ReadUncommitted);
                if(single){var r=await directory.GetByIdAsync(a.Id,default);AccountDatabaseGuard.Require(r.Outcome==AccountReadOutcome.TechnicalFailure && r.Account==null);}
                else{var r=await directory.GetAllAsync(default);AccountDatabaseGuard.Require(r.Outcome==AccountReadOutcome.TechnicalFailure && r.Accounts==null);}
                probe.VerifyClosed();var trace=probe.Traces.Single();AccountDatabaseGuard.Require(trace.Isolation=="READ-UNCOMMITTED" && trace.IsolationReads==1 && trace.Pages+trace.Points+trace.Bounds==0);
            }
            Console.WriteLine("PASS "+Names[5]);
            await CancelRead(guard,fixture);Console.WriteLine("PASS "+Names[6]);
            await Admission(guard,fixture,a);Console.WriteLine("PASS "+Names[7]);
            fixture.VerifyList(await ReadAll(guard,new AccountDirectoryProbe()),source);
            await guard.AssertConnectionsReleasedAsync();guard.DirectoryFixtureProbe.VerifyClosed();fixture.Verified=true;fixture.Cleanup(guard);
            var final=await ReadAll(guard,new AccountDirectoryProbe());fixture.VerifyList(final,source);
            var s=guard.Open();try{AccountDatabaseGuard.Require(s.Read("SELECT id FROM benutzer").Select(x=>checked((int)AccountDatabaseGuard.Number(x,"id"))).ToHashSet().SetEquals(originals));}finally{AccountDatabaseGuard.Require(!s.Close());}
            await guard.AssertConnectionsReleasedAsync();guard.DirectoryFixtureProbe.VerifyClosed();AccountDatabaseGuard.Require(AccountSqlAdmission.Snapshot==(0,0));
            Console.WriteLine("PASS "+Names[8]);Console.WriteLine("PASS: Directory scenarios; own fixtures removed; original IDs and visible safe projection retained.");
            Console.WriteLine("Original passwords and hidden deleted-account profiles were NOT selected or compared. Original visible profile values stayed in memory only.");return 0;
        }
        catch(Exception error)
        {
            fixture?.MarkUnreliable();AccountDatabaseGuard.ReportFailure(error);Console.WriteLine("NOT VERIFIED: STOP. No automatic cleanup or retry.");
            if(fixture!=null)foreach(var line in fixture.Diagnostics())Console.WriteLine(line);return 2;
        }
    }
    private static async Task<AccountListResult> ReadAll(AccountDatabaseGuard guard,AccountDirectoryProbe probe,DirectoryIsolation isolation=DirectoryIsolation.Default)
    {var result=await guard.Directory(probe,isolation).GetAllAsync(default);probe.VerifyClosed();return result;}
    private static async Task CancelRead(AccountDatabaseGuard guard,AccountDirectoryFixture fixture)
    {
        using var barrier=new AccountDirectoryProbe.Barrier(1);using var cancel=new CancellationTokenSource();var probe=new AccountDirectoryProbe{HoldProjection=barrier};
        fixture.ParticipantsFinished=false;var task=guard.Directory(probe).GetAllAsync(cancel.Token);
        try{await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(10));cancel.Cancel();AccountDatabaseGuard.Require(!task.IsCompleted && AccountSqlAdmission.Snapshot==(1,0));}
        finally{barrier.Release();await Join(new Task[]{task},fixture);}
        var result=await task;AccountDatabaseGuard.Require(result.Outcome==AccountReadOutcome.Cancelled && result.Accounts==null);probe.VerifyClosed();
    }
    private static async Task Admission(AccountDatabaseGuard guard,AccountDirectoryFixture fixture,AccountDirectoryFixture.Row row)
    {
        using var barrier=new AccountDirectoryProbe.Barrier(4);using var cancel=new CancellationTokenSource();var probes=Enumerable.Range(0,4).Select(_=>new AccountDirectoryProbe{HoldProjection=barrier}).ToArray();
        fixture.ParticipantsFinished=false;var tasks=new List<Task<AccountResult>>();Task<AccountResult>? queued=null;var fifth=new AccountDirectoryProbe();
        try
        {
            foreach(var probe in probes)tasks.Add(guard.Directory(probe).GetByIdAsync(row.Id,default));
            await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(10));queued=guard.Directory(fifth).GetByIdAsync(row.Id,cancel.Token);
            AccountDatabaseGuard.Require(AccountSqlAdmission.Snapshot==(4,1) && fifth.Traces.Count==0);cancel.Cancel();
            var r=await queued;AccountDatabaseGuard.Require(r.Outcome==AccountReadOutcome.Cancelled && r.Account==null && fifth.Traces.Count==0 && AccountSqlAdmission.Snapshot==(4,0));
        }
        finally{barrier.Release();await Join(tasks.Cast<Task>().Concat(queued==null?Array.Empty<Task>():new Task[]{queued}).ToArray(),fixture);}
        foreach(var task in tasks)AccountDatabaseGuard.Require((await task).Outcome==AccountReadOutcome.Success && (await task).Account?.Stamp==row.Summary().Stamp);
        foreach(var p in probes)p.VerifyClosed(true);await guard.AssertConnectionsReleasedAsync();
    }
    private static async Task Join(Task[] tasks,AccountDirectoryFixture fixture)
    {
        var all=Task.WhenAll(tasks);
        try{await all.WaitAsync(TimeSpan.FromSeconds(30));fixture.ParticipantsFinished=true;}
        catch{fixture.MarkUnreliable();Console.WriteLine("NOT VERIFIED: participant completion needs investigation; fixtures retained.");try{await all;}finally{fixture.ParticipantsFinished=all.IsCompleted;}throw;}
    }
}
