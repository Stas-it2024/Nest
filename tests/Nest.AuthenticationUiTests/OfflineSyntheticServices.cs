using System.Windows.Threading;
using Nest.Composition;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
namespace AuthenticationUiTests;
internal enum OfflineLoginResult { SuccessAdmin, SuccessReceptionist, Rejected, ConcurrencyConflict, TechnicalFailure, CommitUncertain, UncertainOutcome, CommittedWithCleanupFailure, Cancelled }
internal enum OfflineReadResult { Success, Empty, TechnicalFailure }
internal enum OfflineWriteResult { Success, Rejected, ConcurrencyConflict, TechnicalFailure, CommitUncertain, UncertainOutcome, CommittedWithCleanupFailure, SuccessThenReadFailure }
internal sealed class OfflineSyntheticServices : IStaffAuthentication,IStaffAccountManagement,IAccountDirectory
{
    internal const string TestPassword="OfflineOnly!42";
    private readonly Dispatcher dispatcher=Dispatcher.CurrentDispatcher;
    private readonly Dictionary<int,Row> rows=new();
    private readonly List<WriteFact> facts=new();
    private readonly Dictionary<Guid,StaffAccountInvestigation> evidence=new();
    private readonly List<TaskCompletionSource> pending=new();
    private readonly Guid run=Guid.NewGuid();
    private StaffUiComposition? owner;
    private int nextId=1000;
    private bool failNextRead;
    internal OfflineLoginResult NextLogin=OfflineLoginResult.SuccessAdmin;
    internal OfflineReadResult NextRead=OfflineReadResult.Success;
    internal OfflineWriteResult NextWrite=OfflineWriteResult.Success;
    internal bool HoldNext, ApplyUncertain=true;
    internal int WriteCalls,ReadCalls,LoginCalls;
    internal event System.Action? Changed;
    internal int PendingCount=>pending.Count;
    private sealed record Row(int Id,UserProfile Profile,string Password,long Cr,long Ar,DateTime? Deleted=null)
    { internal AccountStamp Stamp=>new(Id,Cr,Ar);internal AccountSummary Summary()=>new(Id,Profile.UserName,Profile.FullName,Profile.Role,Profile.Status,new DateTime(2026,11,30),Deleted,Cr,Ar); }
    private sealed record WriteFact(Guid Run,StaffAccountWriteKind Kind,AccountStamp? Expected,StoreOutcome Returned,bool Applied,int? CreatedId);
    internal OfflineSyntheticServices()
    {
        Add(11,"offline-admin","Synthetic Admin",StaffRole.Admin,StaffStatus.Active);
        Add(29,"offline-reception","Synthetic Reception",StaffRole.Receptionist,StaffStatus.Active);
        Add(31,"offline-inactive","Synthetic Inactive",StaffRole.Receptionist,StaffStatus.Inactive);
        for(var i=0;i<12;i++)Add(40+i,"offline-extra-"+i,"Synthetic Row "+i,StaffRole.Receptionist,StaffStatus.Active);
    }
    private void Add(int id,string name,string full,StaffRole role,StaffStatus status)=>rows.Add(id,new(id,new(name,full,role,status),TestPassword,3,8));
    internal void Attach(StaffUiComposition scope){if(owner!=null)throw new InvalidOperationException("Offline scope already attached.");owner=scope;}
    internal async Task PauseAsync(bool hold)
    {
        if(!hold)return;var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);pending.Add(gate);Changed?.Invoke();
        try{await gate.Task;}finally{pending.Remove(gate);Changed?.Invoke();}
    }
    private bool TakeHold(){var hold=HoldNext;HoldNext=false;return hold;}
    internal void CompletePending(){dispatcher.VerifyAccess();foreach(var gate in pending.ToArray())gate.TrySetResult();}
    public async Task<AuthenticationResult> AuthenticateAsync(LoginRequest request,CancellationToken token)
    {
        dispatcher.VerifyAccess();LoginCalls++;var mode=NextLogin;await PauseAsync(TakeHold());
        if(mode is OfflineLoginResult.SuccessAdmin or OfflineLoginResult.SuccessReceptionist or OfflineLoginResult.CommittedWithCleanupFailure)
        {
            var row=rows.Values.SingleOrDefault(r=>r.Deleted==null && r.Profile.UserName==request.UserName);
            var expectedRole=mode==OfflineLoginResult.SuccessReceptionist?StaffRole.Receptionist:StaffRole.Admin;
            if(row==null || row.Profile.Status!=StaffStatus.Active || row.Profile.Role!=expectedRole || !string.Equals(row.Password,request.Password,StringComparison.Ordinal))return new(AuthenticationOutcome.Rejected);
            var warning=mode==OfflineLoginResult.CommittedWithCleanupFailure;
            return new(warning?AuthenticationOutcome.CommittedWithCleanupFailure:AuthenticationOutcome.Success,
                new(row.Id,row.Profile.UserName,row.Profile.Role,row.Ar),warning?StoreOutcome.CommittedWithCleanupFailure:StoreOutcome.Success);
        }
        return new(mode switch
        {
            OfflineLoginResult.ConcurrencyConflict=>AuthenticationOutcome.ConcurrencyConflict,OfflineLoginResult.TechnicalFailure=>AuthenticationOutcome.TechnicalFailure,
            OfflineLoginResult.CommitUncertain=>AuthenticationOutcome.CommitUncertain,OfflineLoginResult.UncertainOutcome=>AuthenticationOutcome.UncertainOutcome,
            OfflineLoginResult.Cancelled=>AuthenticationOutcome.Cancelled,_=>AuthenticationOutcome.Rejected
        },FinalizationOutcome:mode==OfflineLoginResult.CommitUncertain?StoreOutcome.CommitUncertain:mode==OfflineLoginResult.UncertainOutcome?StoreOutcome.UncertainOutcome:null);
    }
    public async Task<AccountListResult> GetAllAsync(CancellationToken token)
    {
        dispatcher.VerifyAccess();ReadCalls++;var mode=failNextRead?OfflineReadResult.TechnicalFailure:NextRead;failNextRead=false;
        await PauseAsync(TakeHold());if(token.IsCancellationRequested)return AccountListResult.Failure(AccountReadOutcome.Cancelled);
        return mode switch{OfflineReadResult.Empty=>AccountListResult.Success(Array.Empty<AccountSummary>()),OfflineReadResult.TechnicalFailure=>AccountListResult.Failure(AccountReadOutcome.TechnicalFailure),
            _=>AccountListResult.Success(rows.Values.Where(r=>r.Deleted==null).OrderBy(r=>r.Id).Select(r=>r.Summary()))};
    }
    public async Task<AccountResult> GetByIdAsync(int id,CancellationToken token)
    {if(id<=0)return AccountResult.Failure(AccountReadOutcome.InvalidRequest);var list=await GetAllAsync(token);if(list.Outcome!=AccountReadOutcome.Success)return AccountResult.Failure(list.Outcome);var row=list.Accounts!.FirstOrDefault(r=>r.Id==id);return row==null?AccountResult.Failure(AccountReadOutcome.NotFound):AccountResult.Success(row);}
    public Task<UserWriteResult> CreateAsync(CreateUserRequest request,CancellationToken token)=>Write(StaffAccountWriteKind.Create,null,request.Profile,PasswordChange.Replace(request.Password),token);
    public Task<UserWriteResult> EditAsync(EditUserRequest request,CancellationToken token)=>Write(request.Profile==null?StaffAccountWriteKind.Password:
        request.PasswordChange.Kind==PasswordChangeKind.Replace?StaffAccountWriteKind.ProfileAndPassword:StaffAccountWriteKind.Profile,request.Expected,request.Profile,request.PasswordChange,token);
    public Task<UserWriteResult> DeleteAsync(AccountStamp expected,CancellationToken token)=>Write(StaffAccountWriteKind.SoftDelete,expected,null,PasswordChange.KeepExisting(),token);
    private async Task<UserWriteResult> Write(StaffAccountWriteKind kind,AccountStamp? expected,UserProfile? profile,PasswordChange change,CancellationToken token)
    {
        dispatcher.VerifyAccess();if(token.IsCancellationRequested)return new(StoreOutcome.Cancelled);
        WriteCalls++;var mode=NextWrite;var applyUnknown=ApplyUncertain;await PauseAsync(TakeHold());
        var returned=mode switch{OfflineWriteResult.Rejected=>StoreOutcome.Rejected,OfflineWriteResult.ConcurrencyConflict=>StoreOutcome.ConcurrencyConflict,
            OfflineWriteResult.TechnicalFailure=>StoreOutcome.TechnicalFailure,OfflineWriteResult.CommitUncertain=>StoreOutcome.CommitUncertain,
            OfflineWriteResult.UncertainOutcome=>StoreOutcome.UncertainOutcome,OfflineWriteResult.CommittedWithCleanupFailure=>StoreOutcome.CommittedWithCleanupFailure,_=>StoreOutcome.Success};
        var shouldApply=AccountRules.Committed(returned) || applyUnknown && returned is StoreOutcome.CommitUncertain or StoreOutcome.UncertainOutcome;
        int? created=null;var applied=shouldApply && Apply(kind,expected,profile,change,out created);
        if(shouldApply && !applied && AccountRules.Committed(returned))returned=StoreOutcome.Rejected;
        if(applied && mode==OfflineWriteResult.SuccessThenReadFailure)failNextRead=true;
        facts.Add(new(run,kind,expected,returned,applied,created));Changed?.Invoke();return new(returned);
    }
    private bool Apply(StaffAccountWriteKind kind,AccountStamp? expected,UserProfile? profile,PasswordChange change,out int? created)
    {
        created=null;
        if(profile!=null && (string.IsNullOrWhiteSpace(profile.UserName)||string.IsNullOrWhiteSpace(profile.FullName)||!AccountRules.RoleAllowed(profile.Role)||!AccountRules.StatusAllowed(profile.Status)))return false;
        if(change.Kind==PasswordChangeKind.Replace && string.IsNullOrWhiteSpace(change.Password))return false;
        if(profile!=null && rows.Values.Any(r=>r.Deleted==null && r.Id!=expected?.UserId && r.Profile.UserName==profile.UserName))return false;
        if(kind==StaffAccountWriteKind.Create)
        {if(profile==null || change.Kind!=PasswordChangeKind.Replace || nextId==int.MaxValue)return false;var id=nextId++;rows.Add(id,new(id,profile,change.Password!,1,1));created=id;return true;}
        if(expected is not {} stamp || !rows.TryGetValue(stamp.UserId,out var row) || row.Deleted!=null || row.Stamp!=stamp || !AccountRules.TryNext(row.Ar,out var ar))return false;
        var cr=row.Cr;if(change.Kind==PasswordChangeKind.Replace && !AccountRules.TryNext(cr,out cr))return false;
        rows[row.Id]=row with{Profile=profile??row.Profile,Password=change.Kind==PasswordChangeKind.Replace?change.Password!:row.Password,Cr=cr,Ar=ar,
            Deleted=kind==StaffAccountWriteKind.SoftDelete?new DateTime(2026,11,30):row.Deleted};return true;
    }
    internal IReadOnlyList<StaffAccountInvestigation> Investigate(StaffUiComposition scope)
    {
        dispatcher.VerifyAccess();if(!ReferenceEquals(scope,owner)||pending.Count!=0)throw new InvalidOperationException("Offline investigation is unavailable.");
        var result=new List<StaffAccountInvestigation>();
        foreach(var receipt in scope.Journal.Receipts.Where(r=>r.Outcome is StoreOutcome.CommitUncertain or StoreOutcome.UncertainOutcome))
        {
            if(evidence.TryGetValue(receipt.Context.OperationId,out var previous)){if(previous.Expected!=receipt)throw new InvalidOperationException("Offline receipt mismatch.");result.Add(previous);continue;}
            var candidates=facts.Where(f=>f.Run==run && f.Kind==receipt.Context.Kind && f.Expected==receipt.Context.Expected && f.Returned==receipt.Outcome).ToArray();
            if(candidates.Length!=1)throw new InvalidOperationException("Offline fact is not uniquely verified.");var fact=candidates[0];
            var resolution=new StaffAccountInvestigation(Guid.NewGuid(),receipt,fact.Applied?StoreOutcome.Success:StoreOutcome.Rejected,fact.CreatedId);
            evidence.Add(receipt.Context.OperationId,resolution);result.Add(resolution);
        }
        return result.AsReadOnly();
    }
    internal void Clear(){if(pending.Count!=0)throw new InvalidOperationException("Offline work is pending.");rows.Clear();facts.Clear();evidence.Clear();owner=null;}
}
