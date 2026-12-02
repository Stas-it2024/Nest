using Caliburn.Micro;
using Nest.Security.Authentication;
using Nest.ViewModels.Admin;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal sealed class DirectoryCall(CancellationToken token)
{
    internal CancellationToken Token = token;
    internal TaskCompletionSource<AccountListResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
internal sealed class AccountDirectoryFake : IAccountDirectory
{
    internal readonly List<DirectoryCall> Calls = new();
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<AccountListResult> GetAllAsync(CancellationToken token)
    {
        var call = new DirectoryCall(token); Calls.Add(call);
        var old = changed; changed = new(TaskCreationOptions.RunContinuationsAsynchronously); old.TrySetResult();
        return call.Result.Task;
    }
    public Task<AccountResult> GetByIdAsync(int id, CancellationToken token) => throw new CheckFailure("unexpected GetById");
    internal async Task Wait(int count) { while (Calls.Count < count) await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    internal void Release() { foreach(var c in Calls) c.Result.TrySetResult(AccountListResult.Failure(AccountReadOutcome.Cancelled)); }
}
internal sealed class ManagementCall(StaffAccountWriteKind kind, CreateUserRequest? create, EditUserRequest? edit, AccountStamp? stamp, CancellationToken token)
{
    internal StaffAccountWriteKind Kind = kind;
    internal CreateUserRequest? Create = create;
    internal EditUserRequest? Edit = edit;
    internal AccountStamp? Stamp = stamp;
    internal CancellationToken Token = token;
    internal TaskCompletionSource<UserWriteResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
internal sealed class AccountManagementFake : IStaffAccountManagement
{
    internal readonly List<ManagementCall> Calls = new();
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<UserWriteResult> Add(ManagementCall call)
    { Calls.Add(call); var old=changed;changed=new(TaskCreationOptions.RunContinuationsAsynchronously);old.TrySetResult();return call.Result.Task; }
    public Task<UserWriteResult> CreateAsync(CreateUserRequest request,CancellationToken token) => Add(new(StaffAccountWriteKind.Create,request,null,null,token));
    public Task<UserWriteResult> EditAsync(EditUserRequest request,CancellationToken token) => Add(new(
        request.Profile == null ? StaffAccountWriteKind.Password : request.PasswordChange.Kind == PasswordChangeKind.Replace ? StaffAccountWriteKind.ProfileAndPassword : StaffAccountWriteKind.Profile,
        null,request,request.Expected,token));
    public Task<UserWriteResult> DeleteAsync(AccountStamp stamp,CancellationToken token) => Add(new(StaffAccountWriteKind.SoftDelete,null,null,stamp,token));
    internal async Task Wait(int count) { while(Calls.Count<count) await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    internal void Release() { foreach(var c in Calls)c.Result.TrySetResult(new(StoreOutcome.UncertainOutcome)); }
}
internal sealed class AccountConfirmationFake : IStaffAccountConfirmation
{
    internal int Calls;
    internal StaffAccountWriteContext? Context;
    internal StaffUiContext? Validity;
    internal bool Throw;
    internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<bool> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> ConfirmDeleteAsync(StaffAccountWriteContext context,StaffUiContext validity,CancellationToken token)
    {
        Calls++;Context=context;Validity=validity;Entered.TrySetResult();
        if(Throw)throw new InvalidOperationException("synthetic-confirmation-private");
        return Result.Task;
    }
}
internal sealed class AccountsFixture : IAsyncDisposable
{
    internal const string Secret="  Synthetic account пароль Äß !  ";
    internal readonly AccountDirectoryFake Directory=new();
    internal readonly AccountManagementFake Management=new();
    internal readonly AccountJournalFake Journal;
    internal readonly AccountConfirmationFake Confirmation=new();
    internal StaffAccountsViewModel Vm;
    internal AccountsFixture(IStaffAccountManagement? management=null,AccountJournalFake? journal=null)
    { Journal=journal??new();Vm=new(Directory,management??Management,Confirmation,Journal); }
    internal static AccountSummary Summary(int id=11,long cr=3,long ar=8,string name="synthetic-one",string full="Synthetic One",StaffStatus status=StaffStatus.Active) =>
        new(id,name,full,StaffRole.Admin,status,new DateTime(2026,1,1),null,cr,ar);
    internal static AccountListResult Rows() => AccountListResult.Success(new[]{Summary(),Summary(29,6,17,"synthetic-two","Synthetic Two",StaffStatus.Inactive)});
    internal async Task Start()
    { var task=Vm.ActivateAsync();await Directory.Wait(1);Directory.Calls[0].Result.TrySetResult(Rows());await task.WaitAsync(TimeSpan.FromSeconds(5)); }
    internal void Select(int index=0) => Vm.SelectedUser=Vm.Users[index];
    internal void NewDraft()
    { Vm.ClearForm();Vm.UserName="synthetic-new";Vm.FullName="Synthetic New";Vm.Role="Rezeptionist";Vm.Status="Aktiv";Vm.Password=Secret; }
    internal async Task FinishRead(Task task, AccountListResult? result)
    { await Directory.Wait(2);Directory.Calls[^1].Result.TrySetResult(result!);await task.WaitAsync(TimeSpan.FromSeconds(5)); }
    public async ValueTask DisposeAsync()
    {
        var expectedSubscribers=Journal.SubscriberCount-(Vm.IsActive?1:0);
        await Vm.DeactivateAsync(true); Directory.Release();Management.Release();Confirmation.Result.TrySetResult(false);
        await Vm.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(Vm.PendingOperations==0 && !Vm.IsBusy && Vm.Password=="","account fixture drains all tasks and clears password");
        Check(!Vm.StatusMessage.Contains(Secret,StringComparison.Ordinal),"no password in status");
        Check(Journal.SubscriberCount==expectedSubscribers,"account screen unsubscribes from journal");
        Journal.VerifyNoViolations();
        Management.Calls.Clear();
    }
}
