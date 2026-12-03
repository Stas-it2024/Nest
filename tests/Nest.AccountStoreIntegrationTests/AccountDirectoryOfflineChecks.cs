using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Nest.Data;
using Nest.Security.Authentication;

// Synthetic protocol checks only. The immutable offline guard forbids native connection/credential creation.
internal static class AccountDirectoryOfflineChecks
{
    internal static int Scenarios,Assertions;
    private static void Check(bool value){Assertions++;if(!value)throw new InvalidOperationException("Directory offline assertion failed.");}
    private static void Reject(Action action){var rejected=false;try{action();}catch(InvalidOperationException){rejected=true;}Check(rejected);}
    private static void Case(Action action){action();Scenarios++;}
    private static async Task Case(Func<Task> action){await action();Scenarios++;}
    private static Dictionary<string,string?> Allowed(bool directory)=>new(StringComparer.OrdinalIgnoreCase)
    {
        [IntegrationConnectionSettings.ModeVariable]="1",[directory?AccountDatabaseGuard.DirectoryWriteVariable:AccountDatabaseGuard.WriteVariable]=AccountDatabaseGuard.Database,
        [AccountDatabaseGuard.MetadataVariable]=AccountDatabaseGuard.Database
    };
    internal static async Task<int> RunAsync()
    {
        try
        {
            Case(()=>
            {
                foreach(var pair in new[]{("--execute-account-store",AccountRunMode.Store),("--execute-account-directory",AccountRunMode.Directory),("--plan",AccountRunMode.PlanStore),("--plan-account-directory",AccountRunMode.PlanDirectory),("--self-test",AccountRunMode.Offline)})
                    Check(Program.SelectMode(new[]{pair.Item1})==pair.Item2);
                Check(Program.SelectMode(Array.Empty<string>())==AccountRunMode.PlanStore);
                foreach(var bad in new[]{new[]{"--execute-account-store","--execute-account-directory"},new[]{"--execute-account-directory","--self-test"},new[]{"--execute-account-directory","--execute-account-directory"},new[]{"--unknown"}})Reject(()=>Program.SelectMode(bad));
                Check(AccountDirectoryScenario.Names.Length==9 && AccountDirectoryScenario.Names.Distinct().Count()==9 && AccountScenario.Names.Length==11);
            });
            foreach(var directory in new[]{false,true})
            {
                var args=new[]{directory?AccountDatabaseGuard.DirectoryArgument:AccountDatabaseGuard.ExecuteArgument};
                Case(()=>{AccountDatabaseGuard.Authorize(args,Allowed(directory));Check(true);Reject(()=>AccountDatabaseGuard.Authorize(new[]{directory?AccountDatabaseGuard.ExecuteArgument:AccountDatabaseGuard.DirectoryArgument},Allowed(directory)));});
                foreach(var key in Allowed(directory).Keys)
                foreach(var value in new string?[]{null,"","0","hotel","nest_integration_test ","1 "})
                Case(()=>{var env=Allowed(directory);env[key]=value;Reject(()=>AccountDatabaseGuard.Authorize(args,env));env.Remove(key);Reject(()=>AccountDatabaseGuard.Authorize(args,env));});
                foreach(var extra in new[]{directory?AccountDatabaseGuard.WriteVariable:AccountDatabaseGuard.DirectoryWriteVariable,"NEST_ALLOW_EVENT_INTEGRITY_WRITES","NEST_ALLOW_OTHER_WRITES"})
                Case(()=>{var env=Allowed(directory);env[extra]=AccountDatabaseGuard.Database;Reject(()=>AccountDatabaseGuard.Authorize(args,env));});
                foreach(var connection in new[]{"","Database=hotel","synthetic external credential"})
                Case(()=>{var env=Allowed(directory);env[IntegrationConnectionSettings.ConnectionVariable]=connection;Reject(()=>AccountDatabaseGuard.Authorize(args,env));});
                Case(()=>{var calls=0;Reject(()=>AccountDatabaseGuard.Configure(args,Allowed(directory),_=>{calls++;return "never-read";}));Check(calls==0);});
            }
            foreach(var total in new[]{50,51,101})
            foreach(var baseline in Enumerable.Range(0,4))
            Case(()=>{foreach(var own in Enumerable.Range(0,total-baseline+1))Check(AccountDirectoryFixture.Needed(total,baseline,own)==total-baseline-own);Check(AccountDirectoryFixture.Needed(total,baseline,0)+1<=102);});
            foreach(var bad in new[]{(49,2,0),(50,4,0),(50,-1,0),(50,2,-1),(50,2,49),(102,2,0)})
                Case(()=>Reject(()=>AccountDirectoryFixture.Needed(bad.Item1,bad.Item2,bad.Item3)));
            Case(()=>
            {
                var run=Guid.NewGuid();var token=Guid.NewGuid();var row=new AccountDirectoryFixture.Row(run,token){Id=4,Created=true};var originals=new HashSet<int>{1,2,3};
                Check(AccountDirectoryFixture.Owns(run,token,4,row.Name,row.Marker,originals));
                Check(!AccountDirectoryFixture.Owns(run,token,3,row.Name,row.Marker,originals));Check(!AccountDirectoryFixture.Owns(run,token,int.MaxValue,row.Name,row.Marker,originals));
                Check(!AccountDirectoryFixture.Owns(Guid.NewGuid(),token,4,row.Name,row.Marker,originals));Check(!AccountDirectoryFixture.Owns(run,Guid.NewGuid(),4,row.Name,row.Marker,originals));
                Check(!AccountDirectoryFixture.Owns(run,token,4,row.Name.ToUpperInvariant(),row.Marker,originals));Check(!AccountDirectoryFixture.Owns(run,token,4,row.Name,row.Marker+"-foreign",originals));
                Check(row.Name.EnumerateRunes().Count()<=50 && row.Marker.EnumerateRunes().Count()<=100);
                foreach(var value in Enum.GetValues<StoreOutcome>().Concat(new[]{(StoreOutcome)999}))Check(AccountDirectoryFixture.CreationAllowsProgress(value)==(value==StoreOutcome.Success));
                for(var bits=0;bits<32;bits++)Check(AccountDirectoryFixture.MayClean((bits&1)!=0,(bits&2)!=0,(bits&4)!=0,(bits&8)!=0,(bits&16)!=0)==(bits==31));
                Reject(()=>AccountDirectoryFixture.AcknowledgeCleanup(new[]{row},false));Check(!row.Cleaned);
                AccountDirectoryFixture.AcknowledgeCleanup(new[]{row},true);Check(row.Cleaned);
                var fixture=new AccountDirectoryFixture(run,originals);fixture.MarkUnreliable();Check(row.Cleaned && !fixture.Reliable && !AccountDirectoryFixture.MayClean(true,true,fixture.Reliable,true,true));
            });
            await Case(async()=>
            {
                using var barrier=new AccountDirectoryProbe.Barrier(2);var jobs=Enumerable.Range(0,2).Select(_=>Task.Run(barrier.Arrive)).ToArray();
                try{await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(3));Check(jobs.All(t=>!t.IsCompleted));}
                finally{barrier.Release();await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(3));}Check(jobs.All(t=>t.IsCompletedSuccessfully));
            });
            await Case(async()=>
            {
                using var barrier=new AccountDirectoryProbe.Barrier(1);var job=Task.Run(barrier.Arrive);var caught=false;
                try{await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(3));throw new InvalidOperationException("Synthetic participant failure.");}
                catch(InvalidOperationException){caught=true;}finally{barrier.Release();await job.WaitAsync(TimeSpan.FromSeconds(3));}Check(caught && job.IsCompletedSuccessfully);
            });
            await Case(async()=>
            {
                using var barrier=new AccountDirectoryProbe.Barrier(1,TimeSpan.FromMilliseconds(20));var job=Task.Run(barrier.Arrive);var timedOut=false;
                try{await job.WaitAsync(TimeSpan.FromSeconds(3));}catch(TimeoutException){timedOut=true;}finally{barrier.Release();try{await job;}catch(TimeoutException){}}
                Check(timedOut && job.IsCompleted && !AccountDirectoryFixture.MayClean(true,false,true,true,true));
            });
            Case(()=>
            {
                var native=new FakeNative();var probe=new AccountDirectoryProbe();var c=probe.Wrap(native);
                try
                {
                    Read(c,StateSql);var values=Read(c,PointSql);Read(c,StateSql);
                    Check(values[0][0] is int && (string)values[0][1]=="synthetic-private-profile-NEVER-LOG" && values[0][7] is long);
                    Check(native.Executions==3 && native.Opens==0);Reject(c.Open);Reject(()=>c.ChangeDatabase("hotel"));
                }
                finally{c.Close();c.Dispose();}
                probe.VerifyClosed(true);Check(probe.Traces.Single().DataTypesVerified && native.WasDisposed && native.Closed);
                Check(!probe.Traces.Single().ToString().Contains("synthetic-private-profile",StringComparison.Ordinal));
            });
            foreach(var bad in new[]{"SELECT * FROM benutzer","SELECT passwort FROM benutzer","SELECT credential FROM benutzer",PointSql.Replace("@id","1",StringComparison.Ordinal)})
            Case(()=>{var native=new FakeNative();var probe=new AccountDirectoryProbe();var c=probe.Wrap(native);try{Reject(()=>Read(c,bad));Check(native.Executions==0);}finally{c.Close();c.Dispose();}});
            Case(()=>
            {
                var native=new FakeNative{WrongIdType=true};var probe=new AccountDirectoryProbe();var c=probe.Wrap(native);
                try{Reject(()=>Read(c,PointSql));Check(native.Executions==1);}finally{c.Close();c.Dispose();}
                Check(probe.Traces.Single().Readers==probe.Traces.Single().ReaderDisposals);
            });
            // The fixture transport is also observed: credential SELECTs cannot hide in setup/cleanup.
            foreach(var fixtureMode in new[]{false,true})
            foreach(var sql in new[]{"SELECT passwort FROM benutzer","SELECT credential FROM benutzer","SELECT * FROM benutzer",
                "SELECT b.passwort FROM information_schema.TABLES t JOIN benutzer b ON 1=1",
                "SELECT COLUMN_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA='hotel'"})
            Case(()=>
            {
                var native=new FakeNative();var probe=new AccountDirectoryProbe(fixtureMode);var c=probe.Wrap(native);
                try{Reject(()=>Read(c,sql));Check(native.Executions==0);}finally{c.Close();c.Dispose();}
            });
            Case(()=>
            {
                var native=new FakeNative();var probe=new AccountDirectoryProbe(fixtureTransport:true);var c=probe.Wrap(native);
                try
                {
                    Read(c,StateSql);
                    using(var transaction=c.BeginTransaction(IsolationLevel.ReadCommitted))
                    {
                        using var command=c.CreateCommand();command.CommandTimeout=10;command.CommandText="SELECT id FROM benutzer";command.Transaction=transaction;
                        using(var reader=command.ExecuteReader()){Check(reader.Read() && reader.GetValue(0) is int id && id==4 && !reader.Read());}
                        transaction.Commit();
                    }
                    Reject(()=>c.BeginTransaction(IsolationLevel.ReadUncommitted));Read(c,StateSql);
                    Check(native.Begins==1 && native.Commits==1 && native.Rollbacks==0 && native.Opens==0);
                }
                finally{c.Close();c.Dispose();}
                probe.VerifyClosed();Check(probe.Traces.Single().Commands==probe.Traces.Single().CommandDisposals);
            });
            Case(()=>
            {
                var native=new FakeNative();var probe=new AccountDirectoryProbe();var c=probe.Wrap(native);
                try{Reject(()=>c.BeginTransaction(IsolationLevel.ReadCommitted));Check(native.Begins==0);}finally{c.Close();c.Dispose();}
            });
            foreach(var variant in Enumerable.Range(0,5))
            Case(()=>
            {
                var native=new FakeNative();var c=new AccountDirectoryProbe().Wrap(native);
                try
                {
                    using var command=c.CreateCommand();command.CommandText=PointSql;command.CommandTimeout=variant==0?9:10;
                    var parameter=command.CreateParameter();parameter.ParameterName="@id";parameter.DbType=variant==1?DbType.Int64:DbType.Int32;parameter.Value=variant==2?-1:variant==3?4L:(object)4;command.Parameters.Add(parameter);
                    if(variant==4){var extra=command.CreateParameter();extra.ParameterName="@extra";command.Parameters.Add(extra);}
                    Reject(()=>{using var reader=command.ExecuteReader();});Check(native.Executions==0);
                }
                finally{c.Close();c.Dispose();}
            });
            foreach(var dispose in new[]{false,true})
            Case(()=>
            {
                var native=new FakeNative{FailClose=!dispose,FailDispose=dispose};var probe=new AccountDirectoryProbe();var c=probe.Wrap(native);
                Read(c,StateSql);Read(c,StateSql);
                if(dispose){c.Close();Reject(c.Dispose);}else{Reject(c.Close);c.Dispose();}
                Reject(()=>probe.VerifyClosed());Check(probe.Traces.Single().ResourceFailure && native.WasDisposed);
            });
            Case(()=>
            {
                var native=new FakeNative{FailCommandDispose=true};var probe=new AccountDirectoryProbe();var c=probe.Wrap(native);
                try{Reject(()=>Read(c,StateSql));Check(probe.Traces.Single().Readers==probe.Traces.Single().ReaderDisposals);}
                finally{c.Close();c.Dispose();}
                Reject(()=>probe.VerifyClosed());Check(probe.Traces.Single().ResourceFailure && native.WasDisposed);
            });
            Case(()=>
            {
                var run=Guid.NewGuid();var acknowledged=new AccountDirectoryFixture.Row(run,Guid.NewGuid()){Id=4,Created=true,CreationCommitAcknowledged=true};
                var unconfirmed=new AccountDirectoryFixture.Row(run,Guid.NewGuid());
                AccountDirectoryFixture.AcknowledgeCleanup(new[]{acknowledged},true);
                var lines=AccountDirectoryFixture.Describe(run,new[]{acknowledged,unconfirmed},true,false);var text=string.Join('\n',lines);
                Check(acknowledged.Cleaned && lines.Length==2 && lines[0].Contains("creation_commits_ack=1; cleanup_rows_ack=1",StringComparison.Ordinal));
                Check(lines[1].Contains("token="+unconfirmed.Token.ToString("N"),StringComparison.Ordinal) && !lines[1].Contains(acknowledged.Token.ToString("N"),StringComparison.Ordinal));
                Check(!text.Contains(acknowledged.Name,StringComparison.Ordinal) && !text.Contains(acknowledged.Marker,StringComparison.Ordinal) && !text.Contains(unconfirmed.Name,StringComparison.Ordinal));
                Check(!AccountDirectoryFixture.MayClean(true,true,false,true,true));
            });
            Case(()=>
            {
                var original=Console.Out;var output=new StringWriter();
                try{Console.SetOut(output);AccountDatabaseGuard.ReportFailure(new InvalidOperationException("synthetic-private-profile PASSWORD=secret"));}
                finally{Console.SetOut(original);}
                Check(!output.ToString().Contains("synthetic-private-profile",StringComparison.Ordinal) && !output.ToString().Contains("PASSWORD",StringComparison.Ordinal));
                Check(AccountDatabaseGuard.CredentialCalls==0 && AccountDatabaseGuard.ConnectionAttempts==0 && AccountDatabaseGuard.StoreCreations==0 && AccountDatabaseGuard.DirectoryCreations==0);
            });
            Console.WriteLine($"PASS: Directory {Scenarios} offline scenarios; {Assertions} assertions. Synthetic protocol/transport doubles only.");
            Console.WriteLine("Credential Manager calls=0; connection attempts=0; Store/Directory instances=0.");return 0;
        }
        catch{Console.WriteLine($"FAIL: Directory offline scenario={Scenarios+1}; assertions={Assertions}. Details redacted.");return 1;}
    }
    private const string StateSql="SELECT @@SESSION.sql_mode AS sql_mode, @@SESSION.check_constraint_checks AS checks_enabled, @@SESSION.autocommit AS autocommit, @@SESSION.in_transaction AS in_transaction, @@SESSION.innodb_lock_wait_timeout AS row_wait, @@SESSION.lock_wait_timeout AS metadata_wait, @@SESSION.character_set_connection AS character_set";
    private static readonly string PointSql="SELECT "+string.Join(", ",AccountDirectoryProbe.Columns)+" FROM benutzer WHERE id=@id AND geloescht_am IS NULL";
    private static List<object[]> Read(DbConnection c,string sql)
    {
        using var command=c.CreateCommand();command.CommandText=sql;command.CommandTimeout=10;
        if(sql.Contains("@id",StringComparison.Ordinal)){var p=command.CreateParameter();p.ParameterName="@id";p.DbType=DbType.Int32;p.Value=4;command.Parameters.Add(p);}
        using var reader=command.ExecuteReader();var rows=new List<object[]>();while(reader.Read()){var row=new object[reader.FieldCount];for(var i=0;i<row.Length;i++)row[i]=reader.IsDBNull(i)?DBNull.Value:reader.GetValue(i);rows.Add(row);}return rows;
    }
    private sealed class FakeNative : DbConnection
    {
        internal int Executions,Opens,Begins,Commits,Rollbacks;internal bool Closed,WasDisposed,WrongIdType,FailClose,FailDispose,FailCommandDispose;
        [AllowNull] public override string ConnectionString {get;set;}="";public override string Database=>"synthetic";public override string DataSource=>"offline";public override string ServerVersion=>"offline";public override ConnectionState State=>Closed?ConnectionState.Closed:ConnectionState.Open;
        public override void Open(){Opens++;throw new InvalidOperationException("Offline native open forbidden.");}public override void ChangeDatabase(string name)=>throw new InvalidOperationException();public override void Close(){Closed=true;if(FailClose)throw new InvalidOperationException("Synthetic close failure.");}
        protected override void Dispose(bool disposing){if(disposing){WasDisposed=true;if(FailDispose)throw new InvalidOperationException("Synthetic dispose failure.");}}
        protected override DbTransaction BeginDbTransaction(IsolationLevel level){Begins++;return new FakeTransaction(this,level);}
        private sealed class FakeTransaction(FakeNative owner,IsolationLevel level) : DbTransaction
        {public override IsolationLevel IsolationLevel=>level;protected override DbConnection DbConnection=>owner;public override void Commit()=>owner.Commits++;public override void Rollback()=>owner.Rollbacks++;}
        protected override DbCommand CreateDbCommand(){var c=new MySql.Data.MySqlClient.MySqlCommand();return new FakeCommand(this,c);}
        private sealed class FakeCommand(FakeNative owner,DbCommand fields) : DbCommand
        {
            [AllowNull] public override string CommandText {get=>fields.CommandText;set=>fields.CommandText=value;}public override int CommandTimeout {get=>fields.CommandTimeout;set=>fields.CommandTimeout=value;}public override CommandType CommandType {get=>fields.CommandType;set=>fields.CommandType=value;}public override bool DesignTimeVisible {get;set;}public override UpdateRowSource UpdatedRowSource {get;set;}
            protected override DbConnection? DbConnection {get=>owner;set=>throw new NotSupportedException();}protected override DbTransaction? DbTransaction {get;set;}protected override DbParameterCollection DbParameterCollection=>fields.Parameters;protected override DbParameter CreateDbParameter()=>fields.CreateParameter();public override void Cancel()=>throw new NotSupportedException();public override void Prepare()=>throw new NotSupportedException();public override int ExecuteNonQuery()=>throw new NotSupportedException();public override object? ExecuteScalar()=>throw new NotSupportedException();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                owner.Executions++;var table=new DataTable();
                if(CommandText==StateSql){foreach(var name in new[]{"sql_mode","row_wait","metadata_wait"})table.Columns.Add(name,typeof(object));table.Rows.Add("STRICT_ALL_TABLES",5L,5L);}
                else if(CommandText=="SELECT id FROM benutzer"){table.Columns.Add("id",typeof(int));table.Rows.Add(4);}
                else
                {
                    foreach(var name in AccountDirectoryProbe.Columns)table.Columns.Add(name,typeof(object));
                    table.Rows.Add(owner.WrongIdType?4L:(object)4,"synthetic-private-profile-NEVER-LOG","synthetic-private-full","Rezeptionist","Aktiv",new DateTime(2026,1,2),DBNull.Value,4L,9L);
                }
                return table.CreateDataReader();
            }
            protected override void Dispose(bool disposing){if(disposing){fields.Dispose();if(owner.FailCommandDispose)throw new InvalidOperationException("Synthetic command dispose failure.");}}
        }
    }
}
