using System.Data;
using Nest.Data.Authentication;
using Nest.Security.Authentication;

// Directory-only ledger. No Find/Finalize/Edit/SoftDelete methods that select a credential.
internal sealed class AccountDirectoryFixture(Guid run,IReadOnlySet<int> originals)
{
    internal sealed class Row(Guid run,Guid token)
    {
        internal Guid Token {get;}=token;
        internal string Name {get;}=" ndi_"+token.ToString("N")+"_Я🙂 ";
        internal string Marker {get;}="NestDirectoryIT/"+run.ToString("N")+"/"+token.ToString("N")+" ЯÄßΩ🙂";
        internal int Id;internal bool Created,Cleaned,Deleted,CreationCommitAcknowledged;
        internal long Cr=1,Ar=1;internal StaffStatus Status=StaffStatus.Active;internal DateTime? Added;
        internal AccountSummary Summary()=>new(Id,Name,Marker,StaffRole.Receptionist,Status,Added,null,Cr,Ar);
        public override string ToString()=>"Directory fixture row [redacted]";
    }
    private readonly List<Row> rows=new();private PreparedCredential? prepared;
    internal Guid Run=>run;internal IReadOnlyList<Row> Rows=>rows.AsReadOnly();
    internal bool Reliable {get;private set;}=true;
    internal bool ParticipantsFinished=true,Verified;
    internal static int Needed(int total,int baseline,int ownVisible)
    {AccountDatabaseGuard.Require(total is 50 or 51 or 101 && baseline is >=0 and <=3 && ownVisible>=0 && baseline+ownVisible<=total);return total-baseline-ownVisible;}
    internal static bool Owns(Guid run,Guid token,int id,string name,string marker,IReadOnlySet<int> originals)=>
        run!=Guid.Empty && token!=Guid.Empty && id>0 && id<int.MaxValue && !originals.Contains(id) &&
        name==" ndi_"+token.ToString("N")+"_Я🙂 " && marker=="NestDirectoryIT/"+run.ToString("N")+"/"+token.ToString("N")+" ЯÄßΩ🙂";
    internal static bool MayClean(bool created,bool finished,bool reliable,bool verified,bool owned)=>created&&finished&&reliable&&verified&&owned;
    internal static bool CreationAllowsProgress(StoreOutcome outcome)=>outcome==StoreOutcome.Success;
    internal static void AcknowledgeCleanup(IEnumerable<Row> targets,bool commitAcknowledged)
    {AccountDatabaseGuard.Require(commitAcknowledged);foreach(var row in targets)row.Cleaned=true;}
    internal void MarkUnreliable()=>Reliable=false;
    internal string[] Diagnostics()=>Describe(run,rows,ParticipantsFinished,Reliable);
    internal static string[] Describe(Guid run,IReadOnlyList<Row> entries,bool finished,bool reliable)=>new[]{ $"SUMMARY run={run:N}; creation_commits_ack={entries.Count(r=>r.CreationCommitAcknowledged)}; cleanup_rows_ack={entries.Count(r=>r.Cleaned)}; finished={finished}; reliable={reliable}" }
        .Concat(entries.Where(r=>!r.Cleaned).Select(r=>$"RETAIN run={run:N} token={r.Token:N} id={r.Id}; created={r.Created}; creation_commit_ack={r.CreationCommitAcknowledged}")).ToArray();
    internal async Task<Row> CreateAsync(AccountDatabaseGuard guard)
    {
        AccountDatabaseGuard.Require(Reliable && rows.Count<102 && run!=Guid.Empty);
        var row=new Row(run,Guid.NewGuid());rows.Add(row);
        var s=guard.Open();
        try
        {
            var next=AccountDatabaseGuard.Number(s.Read("SELECT AUTO_INCREMENT AS next_id FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='benutzer'").Single(),"next_id");
            AccountDatabaseGuard.Require(next>0 && next<=int.MaxValue-102);
            AccountDatabaseGuard.Require(s.Read("SELECT id FROM benutzer WHERE benutzername=@name",("@name",DbType.String,row.Name)).Count==0);
        }
        finally{AccountDatabaseGuard.Require(!s.Close());}
        prepared??=await PreparedCredential.CreateAsync("Synthetic Directory Fixture only! Ω 42");
        var result=await guard.Store().CreateAsync(new(row.Name,row.Marker,StaffRole.Receptionist,StaffStatus.Active),prepared);
        row.CreationCommitAcknowledged=AccountRules.Committed(result.Outcome);
        if(!CreationAllowsProgress(result.Outcome)){Reliable=false;throw new InvalidOperationException("Fixture creation not fully acknowledged.");}
        s=guard.Open();
        try
        {
            var found=s.Read("SELECT id,hinzugefuegt_am FROM benutzer WHERE BINARY benutzername=BINARY @name AND BINARY vollstaendiger_name=BINARY @marker",("@name",DbType.String,row.Name),("@marker",DbType.String,row.Marker));
            AccountDatabaseGuard.Require(found.Count==1 && found[0]["id"] is int && found[0]["hinzugefuegt_am"] is DateTime);
            row.Id=(int)found[0]["id"]!;row.Added=(DateTime)found[0]["hinzugefuegt_am"]!;
            AccountDatabaseGuard.Require(Owns(run,row.Token,row.Id,row.Name,row.Marker,originals));row.Created=true;
        }
        finally{AccountDatabaseGuard.Require(!s.Close());}
        return row;
    }
    private void AssertOwn(AccountStoreSession session,Row row)
    {
        AccountDatabaseGuard.Require(row.Created && !row.Cleaned && Owns(run,row.Token,row.Id,row.Name,row.Marker,originals));
        var found=session.Read("SELECT id,benutzername,vollstaendiger_name,credential_revision,account_revision FROM benutzer WHERE id=@id FOR UPDATE",("@id",DbType.Int32,row.Id));
        AccountDatabaseGuard.Require(found.Count==1 && AccountDatabaseGuard.Number(found[0],"id")==row.Id &&
            AccountDatabaseGuard.Text(found[0],"benutzername")==row.Name && AccountDatabaseGuard.Text(found[0],"vollstaendiger_name")==row.Marker &&
            AccountDatabaseGuard.Number(found[0],"credential_revision")==row.Cr && AccountDatabaseGuard.Number(found[0],"account_revision")==row.Ar);
    }
    private void Transaction(AccountDatabaseGuard guard,IReadOnlyList<Row> targets,Action<AccountStoreSession> body,Action acknowledged)
    {
        AccountDatabaseGuard.Require(Reliable && ParticipantsFinished && targets.Count>0);
        var s=guard.Open();var attempted=false;
        try
        {
            s.Begin();foreach(var row in targets)AssertOwn(s,row);body(s);
            attempted=true;s.Commit();acknowledged(); // Record acknowledged cleanup even if later disposal fails.
        }
        catch
        {
            Reliable=false;
            if(!attempted && s.Transaction!=null){try{s.Rollback();}catch{s.Unusable=true;}}
            if(attempted)s.Unusable=true;throw;
        }
        finally
        {
            var bad=!s.DisposeTransaction();bad|=s.Close();
            if(bad){Reliable=false;throw new InvalidOperationException("Fixture transaction cleanup unverified; never retry.");}
        }
    }
    internal void Seed(AccountDatabaseGuard guard,Row row,long cr,long ar,StaffStatus status,DateTime? added,bool deleted=false)
    {
        AccountDatabaseGuard.Require(cr>=0 && ar>=0 && AccountRules.StatusAllowed(status));
        Transaction(guard,new[]{row},s=>AccountDatabaseGuard.Require(s.Execute(
            "UPDATE benutzer SET credential_revision=@cr,account_revision=@ar,status=@status,hinzugefuegt_am=@added,geloescht_am=@deleted WHERE id=@id AND BINARY benutzername=BINARY @name AND BINARY vollstaendiger_name=BINARY @marker",
            ("@cr",DbType.Int64,cr),("@ar",DbType.Int64,ar),("@status",DbType.String,status==StaffStatus.Active?"Aktiv":"Inaktiv"),
            ("@added",DbType.DateTime,added),("@deleted",DbType.DateTime,deleted?new DateTime(2026,1,2):null),
            ("@id",DbType.Int32,row.Id),("@name",DbType.String,row.Name),("@marker",DbType.String,row.Marker))==1),
            ()=>{row.Cr=cr;row.Ar=ar;row.Status=status;row.Added=added;row.Deleted=deleted;});
    }
    internal async Task EnsureVisibleAsync(AccountDatabaseGuard guard,int target,int baseline)
    {var needed=Needed(target,baseline,rows.Count(r=>r.Created&&!r.Cleaned&&!r.Deleted));for(var i=0;i<needed;i++)await CreateAsync(guard);}
    internal static bool Same(AccountSummary a,AccountSummary b)=>a.Id==b.Id && a.UserName==b.UserName && a.FullName==b.FullName && a.Role==b.Role && a.Status==b.Status && a.DateAdded==b.DateAdded && a.DateDeleted==b.DateDeleted && a.Stamp==b.Stamp;
    internal void VerifyList(AccountListResult result,IReadOnlyList<AccountSummary> baseline)
    {
        AccountDatabaseGuard.Require(result.Outcome==AccountReadOutcome.Success && result.Accounts!=null);
        var expected=baseline.Concat(rows.Where(r=>r.Created&&!r.Cleaned&&!r.Deleted).Select(r=>r.Summary())).OrderBy(x=>x.Id).ToArray();
        AccountDatabaseGuard.Require(result.Accounts!.Count==expected.Length && result.Accounts.Select(x=>x.Id).Distinct().Count()==expected.Length);
        for(var i=0;i<expected.Length;i++)AccountDatabaseGuard.Require(Same(result.Accounts[i],expected[i]));
    }
    internal void Cleanup(AccountDatabaseGuard guard)
    {
        var targets=rows.Where(r=>!r.Cleaned).ToArray();
        AccountDatabaseGuard.Require(targets.All(r=>MayClean(r.Created,ParticipantsFinished,Reliable,Verified,Owns(run,r.Token,r.Id,r.Name,r.Marker,originals))));
        Transaction(guard,targets,s=>
        {
            foreach(var row in targets)AccountDatabaseGuard.Require(s.Execute(
                "DELETE FROM benutzer WHERE id=@id AND BINARY benutzername=BINARY @name AND BINARY vollstaendiger_name=BINARY @marker AND credential_revision=@cr AND account_revision=@ar",
                ("@id",DbType.Int32,row.Id),("@name",DbType.String,row.Name),("@marker",DbType.String,row.Marker),("@cr",DbType.Int64,row.Cr),("@ar",DbType.Int64,row.Ar))==1);
        },()=>AcknowledgeCleanup(targets,true));
        prepared=null;
    }
}
