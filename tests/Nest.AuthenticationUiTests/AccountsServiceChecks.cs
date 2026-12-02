using Nest.Security;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal sealed class ManagementStoreFake : IUserManagementStore
{
    internal int Calls;
    internal string? Method;
    internal AccountStamp? Stamp;
    internal UserProfile? Profile;
    internal PreparedCredential? Prepared;
    internal TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<UserWriteResult> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<UserWriteResult> Record(string method,AccountStamp? stamp,UserProfile? profile,PreparedCredential? prepared)
    { Calls++;Method=method;Stamp=stamp;Profile=profile;Prepared=prepared;Entered.TrySetResult();return Result.Task; }
    public Task<UserWriteResult> CreateAsync(UserProfile profile,PreparedCredential credential)=>Record("create",null,profile,credential);
    public Task<UserWriteResult> UpdateProfileAsync(AccountStamp stamp,UserProfile profile)=>Record("profile",stamp,profile,null);
    public Task<UserWriteResult> ChangeCredentialAsync(AccountStamp stamp,PreparedCredential credential)=>Record("password",stamp,null,credential);
    public Task<UserWriteResult> UpdateProfileAndCredentialAsync(AccountStamp stamp,UserProfile profile,PreparedCredential credential)=>Record("combined",stamp,profile,credential);
    public Task<UserWriteResult> SoftDeleteAsync(AccountStamp stamp)=>Record("delete",stamp,null,null);
}
internal sealed class ManagementCryptoFake(PreparedCredential prepared) : IPasswordCryptography
{
    internal int Prepares;
    internal string? Received;
    internal bool Hold;
    internal TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<PreparedCredential> PrepareAsync(string password,CancellationToken token)
    { Prepares++;Received=password;Entered.TrySetResult();if(Hold)await Release.Task;return prepared; }
    public Task<PasswordVerificationResult> VerifyAsync(string password,string? credential,CancellationToken token)=>throw new CheckFailure("unexpected verification");
}
internal static class AccountsServiceChecks
{
    internal static async Task Run()
    {
        // One synthetic fixture built through the existing factory, no reflection bypass of its
        // private constructor. Algorithms, vectors/work factors and SQL are NOT tested here.
        var prepared=await PreparedCredential.CreateAsync("Synthetic fixture only - not a real account");
        foreach(var kind in new[]{"create","profile","password","combined","delete"})
        await Case("real management service routes one atomic store operation",async()=>
        {
            var store=new ManagementStoreFake();var crypto=new ManagementCryptoFake(prepared);
            await using var f=new AccountsFixture(new StaffAccountManagementAdapter(new UserManagementService(store,crypto)));
            try
            {
                await f.Start();if(kind=="create")f.NewDraft();else
                { f.Select();if(kind is "profile" or "combined")f.Vm.FullName="Edited exact Ä";if(kind is "password" or "combined")f.Vm.Password=AccountsFixture.Secret; }
                Task task;
                if(kind=="create")task=f.Vm.Hinzufügen();else if(kind=="delete"){f.Confirmation.Result.TrySetResult(true);task=f.Vm.Löschen();}else task=f.Vm.Aktualisieren();
                await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(store.Calls==1 && store.Method==kind && store.Stamp==(kind=="create"?null:new AccountStamp(11,3,8)));
                Check(crypto.Prepares==(kind is "create" or "password" or "combined"?1:0));
                if(crypto.Prepares>0)Check(crypto.Received==AccountsFixture.Secret && ReferenceEquals(store.Prepared,prepared));
                if(kind is "profile" or "combined")Check(store.Profile!.FullName=="Edited exact Ä");
                store.Result.TrySetResult(new(StoreOutcome.Success));await f.Directory.Wait(2);
                f.Directory.Calls[1].Result.TrySetResult(AccountsFixture.Rows());await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(f.Vm.CompletedWrites.Single().Outcome==StoreOutcome.Success && f.Vm.Password=="" && store.Calls==1);
            }
            finally { crypto.Release.TrySetResult();store.Result.TrySetResult(new(StoreOutcome.UncertainOutcome)); }
        });
        await Case("real service cancellation before store admission",async()=>
        {
            var store=new ManagementStoreFake();var crypto=new ManagementCryptoFake(prepared){Hold=true};
            await using var f=new AccountsFixture(new StaffAccountManagementAdapter(new UserManagementService(store,crypto)));
            try
            {
                await f.Start();f.Select();f.Vm.Password=AccountsFixture.Secret;var task=f.Vm.Aktualisieren();
                await crypto.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));await f.Vm.Cancel();
                Check(f.Vm.IsBusy && !task.IsCompleted);crypto.Release.TrySetResult();await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(store.Calls==0 && f.Vm.CompletedWrites.Single().Outcome==StoreOutcome.Cancelled && f.Vm.Password==AccountsFixture.Secret);
            }
            finally { crypto.Release.TrySetResult();store.Result.TrySetResult(new(StoreOutcome.UncertainOutcome)); }
        });
        foreach(var result in new[]{"success-after-cancel","uncertain","null","throw"})
        await Case("real service preserves admitted outcome without abandoned write",async()=>
        {
            var store=new ManagementStoreFake();var crypto=new ManagementCryptoFake(prepared);
            await using var f=new AccountsFixture(new StaffAccountManagementAdapter(new UserManagementService(store,crypto)));
            try
            {
                await f.Start();f.Select();f.Vm.FullName="Edited";var task=f.Vm.Aktualisieren();await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if(result=="success-after-cancel")await f.Vm.Cancel();
                if(result=="throw")store.Result.TrySetException(new Exception("synthetic-store-private"));
                else store.Result.TrySetResult(result=="null"?null!:new(result=="success-after-cancel"?StoreOutcome.Success:StoreOutcome.CommitUncertain));
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                var outcome=f.Vm.CompletedWrites.Single().Outcome;
                Check(store.Calls==1 && outcome==(result=="success-after-cancel"?StoreOutcome.Success:result=="uncertain"?StoreOutcome.CommitUncertain:StoreOutcome.UncertainOutcome));
                Check(!f.Vm.StatusMessage.Contains("synthetic-store-private"));
                if(result!="success-after-cancel")Check(f.Vm.HasUnresolvedWrite && !f.Vm.CanAktualisieren);
                else Check(f.Vm.StatusMessage.Contains("gespeichert"));
            }
            finally { crypto.Release.TrySetResult();store.Result.TrySetResult(new(StoreOutcome.UncertainOutcome)); }
        });
    }
}
