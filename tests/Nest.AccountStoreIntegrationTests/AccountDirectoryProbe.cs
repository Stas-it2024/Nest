using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Nest.Data.Authentication;

internal enum DirectoryIsolation { Default, ReadCommitted, RepeatableRead, Serializable, ReadUncommitted }
// Test instrumentation only. Native SQL/readers/results are delegated unchanged. No account values retained.
internal sealed class AccountDirectoryProbe(bool fixtureTransport=false)
{
    private readonly bool fixtureCommands=fixtureTransport;
    internal static readonly string[] Columns={"id","benutzername","vollstaendiger_name","rolle","status","hinzugefuegt_am","geloescht_am","credential_revision","account_revision"};
    internal sealed class Barrier(int participants,TimeSpan? timeout=null) : IDisposable
    {
        private readonly int required=participants>0?participants:throw new ArgumentOutOfRangeException(nameof(participants));
        private readonly TimeSpan limit=timeout??TimeSpan.FromSeconds(15);
        private readonly ManualResetEventSlim release=new();private int arrived;
        private readonly TaskCompletionSource entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Entered=>entered.Task;
        internal void Arrive(){if(Interlocked.Increment(ref arrived)==required)entered.TrySetResult();if(!release.Wait(limit))throw new TimeoutException("Directory test barrier expired.");}
        internal void Release()=>release.Set();
        public void Dispose(){release.Set();release.Dispose();}
    }
    internal sealed class ConnectionTrace
    {
        internal long Id;internal int Pages,Points,Bounds,IsolationReads,Commands,Readers,ReaderDisposals,CommandDisposals,Closes,Disposals;
        internal bool ResourceFailure,DataTypesVerified;
        internal string? Isolation;
        internal readonly Dictionary<string,object> FirstState=new(),LastState=new();
        internal bool Restored=>FirstState.Count==3 && LastState.Count==3 && FirstState.All(x=>LastState.TryGetValue(x.Key,out var value) && Equals(value,x.Value));
        public override string ToString()=>"Directory connection trace [redacted]";
    }
    private readonly object sync=new();private readonly List<ConnectionTrace> traces=new();
    internal Barrier? HoldProjection;
    internal IReadOnlyList<ConnectionTrace> Traces {get{lock(sync)return traces.ToArray();}}
    internal ObservedConnection Wrap(DbConnection native){var trace=new ConnectionTrace();lock(sync)traces.Add(trace);return new(native,trace,this);}
    internal static string? IsolationSql(DirectoryIsolation isolation)=>isolation switch
    {
        DirectoryIsolation.Default=>null,
        DirectoryIsolation.ReadCommitted=>"SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED",
        DirectoryIsolation.RepeatableRead=>"SET SESSION TRANSACTION ISOLATION LEVEL REPEATABLE READ",
        DirectoryIsolation.Serializable=>"SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE",
        DirectoryIsolation.ReadUncommitted=>"SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED",
        _=>throw new InvalidOperationException("Unsupported test isolation.")
    };
    internal static void SetIsolation(DbConnection c,DirectoryIsolation isolation)
    {var sql=IsolationSql(isolation);if(sql==null)return;using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=10;cmd.ExecuteNonQuery();}
    internal void VerifyClosed(bool requireTypes=false)
    {
        var all=Traces;AccountDatabaseGuard.Require(all.Count>0);
        foreach(var t in all)AccountDatabaseGuard.Require(!t.ResourceFailure && t.Closes==1 && t.Disposals==1 && t.Commands==t.CommandDisposals && t.Readers==t.ReaderDisposals && t.Restored && (!requireTypes || t.DataTypesVerified));
        AccountDatabaseGuard.Require(AccountSqlAdmission.Snapshot==(0,0));
    }
    private enum Kind { State, Metadata, Identity, Isolation, Bounds, Page, Point, Setting, FixtureRead, FixtureWrite }
    private static Kind Classify(DbCommand command,bool fixture)
    {
        var sql=command.CommandText;AccountDatabaseGuard.Require(command.CommandTimeout==10 && (fixture || command.Transaction==null));
        var projection="SELECT "+string.Join(", ",Columns);
        if(sql=="SELECT @@SESSION.tx_isolation AS isolation"){AccountDatabaseGuard.Require(command.Parameters.Count==0);return Kind.Isolation;}
        if(sql=="SELECT MIN(id) AS first_id, MAX(id) AS last_id FROM benutzer WHERE geloescht_am IS NULL"){AccountDatabaseGuard.Require(command.Parameters.Count==0);return Kind.Bounds;}
        if(sql==projection+" FROM benutzer WHERE id=@id AND geloescht_am IS NULL")
        {AccountDatabaseGuard.Require(command.Parameters.Count==1 && command.Parameters["@id"].DbType==DbType.Int32 && command.Parameters["@id"].Value is int id && id>0);return Kind.Point;}
        if(sql==projection+" FROM benutzer WHERE geloescht_am IS NULL AND id>@after AND id<=@ceiling ORDER BY id LIMIT @take")
        {AccountDatabaseGuard.Require(command.Parameters.Count==3 && command.Parameters.Cast<DbParameter>().All(p=>p.DbType==DbType.Int32) && command.Parameters["@take"].Value is int take && take==50 && command.Parameters["@after"].Value is int after && after>=0 && command.Parameters["@ceiling"].Value is int ceiling && ceiling>after);return Kind.Page;}
        if(sql=="SELECT DATABASE() AS db, CURRENT_USER() AS who, @@port AS port, CONNECTION_ID() AS cid")return Kind.Identity;
        if(sql=="SELECT @@SESSION.sql_mode AS sql_mode, @@SESSION.check_constraint_checks AS checks_enabled, @@SESSION.autocommit AS autocommit, @@SESSION.in_transaction AS in_transaction, @@SESSION.innodb_lock_wait_timeout AS row_wait, @@SESSION.lock_wait_timeout AS metadata_wait, @@SESSION.character_set_connection AS character_set")return Kind.State;
        var schemaReads=new[]{
            "SELECT ENGINE, TABLE_COLLATION FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='benutzer' AND TABLE_TYPE='BASE TABLE'",
            "SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT, EXTRA, CHARACTER_SET_NAME, COLLATION_NAME, GENERATION_EXPRESSION FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='benutzer'",
            "SELECT INDEX_NAME, NON_UNIQUE, SEQ_IN_INDEX, COLUMN_NAME, SUB_PART, INDEX_TYPE FROM information_schema.STATISTICS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='benutzer'",
            "SELECT CONSTRAINT_NAME, CHECK_CLAUSE FROM information_schema.CHECK_CONSTRAINTS WHERE CONSTRAINT_SCHEMA=DATABASE() AND TABLE_NAME='benutzer'"
        };
        if(schemaReads.Contains(sql,StringComparer.Ordinal))return Kind.Metadata;
        if(sql=="SET SESSION sql_mode=@mode, innodb_lock_wait_timeout=@row_wait, lock_wait_timeout=@metadata_wait")return Kind.Setting;
        if(Enum.GetValues<DirectoryIsolation>().Select(IsolationSql).Where(x=>x!=null).Contains(sql,StringComparer.Ordinal))return Kind.Setting;
        if(fixture)
        {
            var reads=new[]{
                "SHOW GRANTS",
                "SELECT COUNT(*) AS n FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=DATABASE() AND EVENT_OBJECT_TABLE='benutzer'",
                "SELECT COUNT(*) AS n FROM information_schema.KEY_COLUMN_USAGE WHERE (TABLE_SCHEMA=DATABASE() AND TABLE_NAME='benutzer' AND REFERENCED_TABLE_NAME IS NOT NULL) OR (REFERENCED_TABLE_SCHEMA=DATABASE() AND REFERENCED_TABLE_NAME='benutzer')",
                "SELECT COUNT(*) AS n FROM information_schema.EVENTS WHERE EVENT_SCHEMA=DATABASE() AND STATUS='ENABLED'",
                "SELECT ID FROM information_schema.PROCESSLIST WHERE USER='nest_test_runner' AND DB=DATABASE() AND ID=CONNECTION_ID()",
                "SELECT ID FROM information_schema.PROCESSLIST WHERE USER='nest_test_runner' AND ID=@id",
                "SELECT AUTO_INCREMENT AS next_id FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='benutzer'",
                "SELECT VERSION() AS version, @@session.sql_mode AS mode, @@session.check_constraint_checks AS checks",
                "SELECT @@global.event_scheduler AS scheduler", "SELECT CONNECTION_ID() AS cid",
                "SELECT id FROM benutzer", "SELECT id FROM benutzer WHERE id=@id", "SELECT id FROM benutzer WHERE id=@metadataProbe",
                "SELECT id FROM benutzer WHERE benutzername=@name",
                "SELECT id,hinzugefuegt_am FROM benutzer WHERE BINARY benutzername=BINARY @name AND BINARY vollstaendiger_name=BINARY @marker",
                "SELECT id,benutzername,vollstaendiger_name,credential_revision,account_revision FROM benutzer WHERE id=@id FOR UPDATE"
            };
            if(reads.Contains(sql,StringComparer.Ordinal))return Kind.FixtureRead;
            var writes=new[]{
                "INSERT INTO benutzer (benutzername, vollstaendiger_name, rolle, status, passwort, password_format, credential_revision, account_revision, hinzugefuegt_am, geloescht_am) VALUES (@name, @fullName, @role, @status, @credential, @format, @initialCredential, @initialAccount, CURRENT_TIMESTAMP, NULL)",
                "UPDATE benutzer SET credential_revision=@cr,account_revision=@ar,status=@status,hinzugefuegt_am=@added,geloescht_am=@deleted WHERE id=@id AND BINARY benutzername=BINARY @name AND BINARY vollstaendiger_name=BINARY @marker",
                "DELETE FROM benutzer WHERE id=@id AND BINARY benutzername=BINARY @name AND BINARY vollstaendiger_name=BINARY @marker AND credential_revision=@cr AND account_revision=@ar"
            };
            if(writes.Contains(sql,StringComparer.Ordinal))return Kind.FixtureWrite;
        }
        // An unknown account projection (including wildcard/credential) is refused BEFORE execution.
        throw new InvalidOperationException("Unapproved Directory transport command.");
    }
    private static void Value(ConnectionTrace trace,Kind kind,string name,object value)
    {
        if(kind==Kind.State && name is "sql_mode" or "row_wait" or "metadata_wait")
        {var v=name=="sql_mode"?value:Convert.ToInt64(value,System.Globalization.CultureInfo.InvariantCulture);trace.FirstState.TryAdd(name,v);trace.LastState[name]=v;}
        if(kind==Kind.Isolation)trace.Isolation=value as string;
        if(kind is Kind.Page or Kind.Point)
        {
            var valid=name switch {"id"=>value is int,"credential_revision" or "account_revision"=>value is long,"hinzugefuegt_am"=>value is DateTime,"geloescht_am"=>false,_=>value is string};
            AccountDatabaseGuard.Require(valid);trace.DataTypesVerified=true;
        }
        if(kind==Kind.Bounds)AccountDatabaseGuard.Require(value is int);
    }
    internal sealed class ObservedConnection(DbConnection native,ConnectionTrace trace,AccountDirectoryProbe owner) : DbConnection
    {
        internal ConnectionTrace Trace=>trace;
        [AllowNull] public override string ConnectionString {get=>native.ConnectionString;set=>throw new InvalidOperationException("Observed configuration is immutable.");}
        public override string Database=>native.Database;public override string DataSource=>native.DataSource;public override string ServerVersion=>native.ServerVersion;public override ConnectionState State=>native.State;
        public override void Open()=>throw new InvalidOperationException("Use registered native DB.OpenConnection only.");
        public override void ChangeDatabase(string name)=>throw new InvalidOperationException("Database switching is forbidden.");
        protected override DbTransaction BeginDbTransaction(IsolationLevel level)
        {AccountDatabaseGuard.Require(owner.fixtureCommands && level==IsolationLevel.ReadCommitted);return native.BeginTransaction(level);}
        protected override DbCommand CreateDbCommand(){var cmd=native.CreateCommand();trace.Commands++;return new ObservedCommand(cmd,trace,owner);}
        public override void Close(){try{native.Close();trace.Closes++;}catch{trace.ResourceFailure=true;throw;}}
        protected override void Dispose(bool disposing){if(!disposing)return;try{native.Dispose();trace.Disposals++;}catch{trace.ResourceFailure=true;throw;}}
    }
    private sealed class ObservedCommand(DbCommand native,ConnectionTrace trace,AccountDirectoryProbe owner) : DbCommand
    {
        [AllowNull] public override string CommandText {get=>native.CommandText;set=>native.CommandText=value;}
        public override int CommandTimeout {get=>native.CommandTimeout;set=>native.CommandTimeout=value;}
        public override CommandType CommandType {get=>native.CommandType;set=>native.CommandType=value;}
        public override bool DesignTimeVisible {get=>native.DesignTimeVisible;set=>native.DesignTimeVisible=value;}
        public override UpdateRowSource UpdatedRowSource {get=>native.UpdatedRowSource;set=>native.UpdatedRowSource=value;}
        protected override DbConnection? DbConnection {get=>native.Connection;set=>throw new NotSupportedException();}
        protected override DbTransaction? DbTransaction {get=>native.Transaction;set=>native.Transaction=value;}
        protected override DbParameterCollection DbParameterCollection=>native.Parameters;
        public override void Cancel()=>native.Cancel();public override void Prepare()=>native.Prepare();
        protected override DbParameter CreateDbParameter()=>native.CreateParameter();
        public override object? ExecuteScalar()=>throw new InvalidOperationException("Directory uses readers only.");
        public override int ExecuteNonQuery(){AccountDatabaseGuard.Require(Classify(native,owner.fixtureCommands) is Kind.Setting or Kind.FixtureWrite);return native.ExecuteNonQuery();}
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            var kind=Classify(native,owner.fixtureCommands);AccountDatabaseGuard.Require(kind is not (Kind.Setting or Kind.FixtureWrite));
            var reader=native.ExecuteReader(behavior);trace.Readers++;
            try
            {
                if(kind is Kind.Page or Kind.Point)AccountDatabaseGuard.Require(Enumerable.Range(0,reader.FieldCount).Select(reader.GetName).SequenceEqual(Columns));
                if(kind==Kind.Page)trace.Pages++;if(kind==Kind.Point)trace.Points++;if(kind==Kind.Bounds)trace.Bounds++;if(kind==Kind.Isolation)trace.IsolationReads++;
                if(kind is Kind.Page or Kind.Point)owner.HoldProjection?.Arrive();
                return new ObservedReader(reader,trace,kind);
            }
            catch{try{reader.Dispose();trace.ReaderDisposals++;}catch{trace.ResourceFailure=true;}throw;}
        }
        protected override void Dispose(bool disposing){if(!disposing)return;try{native.Dispose();trace.CommandDisposals++;}catch{trace.ResourceFailure=true;throw;}}
    }
    private sealed class ObservedReader(DbDataReader native,ConnectionTrace trace,Kind kind) : DbDataReader
    {
        public override int Depth=>native.Depth;public override int FieldCount=>native.FieldCount;public override bool HasRows=>native.HasRows;public override bool IsClosed=>native.IsClosed;public override int RecordsAffected=>native.RecordsAffected;
        public override object this[int ordinal]=>GetValue(ordinal);public override object this[string name]=>GetValue(GetOrdinal(name));
        public override bool GetBoolean(int i)=>native.GetBoolean(i);public override byte GetByte(int i)=>native.GetByte(i);
        public override long GetBytes(int i,long o,byte[]? b,int bo,int l)=>native.GetBytes(i,o,b,bo,l);public override char GetChar(int i)=>native.GetChar(i);
        public override long GetChars(int i,long o,char[]? b,int bo,int l)=>native.GetChars(i,o,b,bo,l);public override DateTime GetDateTime(int i)=>native.GetDateTime(i);
        public override decimal GetDecimal(int i)=>native.GetDecimal(i);public override double GetDouble(int i)=>native.GetDouble(i);public override float GetFloat(int i)=>native.GetFloat(i);
        public override Guid GetGuid(int i)=>native.GetGuid(i);public override short GetInt16(int i)=>native.GetInt16(i);public override int GetInt32(int i)=>native.GetInt32(i);public override long GetInt64(int i)=>native.GetInt64(i);
        public override string GetString(int i)=>native.GetString(i);public override string GetDataTypeName(int i)=>native.GetDataTypeName(i);public override Type GetFieldType(int i)=>native.GetFieldType(i);public override string GetName(int i)=>native.GetName(i);public override int GetOrdinal(string name)=>native.GetOrdinal(name);
        public override object GetValue(int i){var v=native.GetValue(i);Value(trace,kind,native.GetName(i),v);return v;}
        public override int GetValues(object[] values){var n=native.GetValues(values);for(var i=0;i<n;i++)Value(trace,kind,native.GetName(i),values[i]);return n;}
        public override bool IsDBNull(int i)=>native.IsDBNull(i);public override bool NextResult()=>native.NextResult();public override bool Read()=>native.Read();public override IEnumerator GetEnumerator()=>((IEnumerable)native).GetEnumerator();
        public override void Close()=>native.Close();
        protected override void Dispose(bool disposing){if(!disposing)return;try{native.Dispose();trace.ReaderDisposals++;}catch{trace.ResourceFailure=true;throw;}}
    }
}
