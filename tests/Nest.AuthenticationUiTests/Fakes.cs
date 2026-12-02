using Caliburn.Micro;
using Nest.Security;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal sealed class AuthCall(LoginRequest request, CancellationToken token)
{
    internal LoginRequest Request { get; } = request;
    internal CancellationToken Token { get; } = token;
    internal TaskCompletionSource<AuthenticationResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
internal sealed class FakeAuthentication : IStaffAuthentication
{
    internal readonly List<AuthCall> Calls = new();
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request,CancellationToken token)
    {
        var call = new AuthCall(request,token); Calls.Add(call);
        var previous = changed; changed = new(TaskCreationOptions.RunContinuationsAsynchronously); previous.TrySetResult();
        return call.Result.Task; // Intentionally can finish after cancellation, as admitted work can.
    }
    internal async Task WaitForCalls(int count)
    { while (Calls.Count < count) await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    internal void Release() { foreach(var call in Calls) call.Result.TrySetResult(new(AuthenticationOutcome.UncertainOutcome)); }
}
internal sealed class FakeNavigation : IStaffNavigation
{
    internal readonly List<AuthenticatedUser> Staff = new();
    internal int Customers;
    internal StaffLoginNavigation? LastStaff;
    internal StaffUiContext? LastCustomer;
    internal bool ThrowBefore, ThrowEffect, ClaimWithoutApply, HoldStaff, HoldCustomer, ThrowAfter, FalseAfter, PartialEffect, HoldAfter;
    internal readonly List<StaffNavigationCompletion> Completions = new();
    internal bool ExecutingObserved;
    internal TaskCompletionSource AppliedEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource AppliedRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool RequiresRecovery => Completions.Any(c=>c.State==StaffNavigationState.Uncertain);
    public bool TryRecordCompletion(StaffNavigationCompletion completion) { Completions.Add(completion);return true; }
    internal TaskCompletionSource StaffEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource CustomerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource StaffRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource CustomerRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<bool> EnterStaffAsync(StaffLoginNavigation request,CancellationToken token)
    {
        LastStaff = request; StaffEntered.TrySetResult();
        if (HoldStaff) await StaffRelease.Task;
        if (ThrowBefore) throw new InvalidOperationException("synthetic-navigation-secret-marker");
        if (ClaimWithoutApply) return true;
        var applied = request.TryApply(user =>
        {
            ExecutingObserved=request.Context.State==StaffNavigationState.Executing;
            if(ThrowEffect)throw new InvalidOperationException("synthetic-navigation-secret-marker");
            Staff.Add(user);if(PartialEffect)throw new InvalidOperationException("synthetic-navigation-secret-marker");
        });
        AppliedEntered.TrySetResult();if(HoldAfter)await AppliedRelease.Task;
        if(ThrowAfter)throw new InvalidOperationException("synthetic-navigation-secret-marker");
        return applied && !FalseAfter;
    }
    public async Task<bool> EnterCustomerAsync(StaffUiContext context,CancellationToken token)
    {
        LastCustomer = context; CustomerEntered.TrySetResult();
        if (HoldCustomer) await CustomerRelease.Task;
        if (ThrowBefore) throw new InvalidOperationException("synthetic-navigation-secret-marker");
        var applied=context.TryApply(() =>
        {
            ExecutingObserved=context.State==StaffNavigationState.Executing;
            if(ThrowEffect)throw new InvalidOperationException("synthetic-navigation-secret-marker");
            Customers++;if(PartialEffect)throw new InvalidOperationException("synthetic-navigation-secret-marker");
        });
        AppliedEntered.TrySetResult();if(HoldAfter)await AppliedRelease.Task;
        if(ThrowAfter)throw new InvalidOperationException("synthetic-navigation-secret-marker");
        return applied && !FalseAfter;
    }
    internal void Release() { StaffRelease.TrySetResult(); CustomerRelease.TrySetResult(); AppliedRelease.TrySetResult(); }
}
internal sealed class FakeMessages : IStaffMessages
{
    internal readonly List<StaffLoginNotice> Notices = new();
    internal readonly List<(StaffLoginNotice Notice,StaffUiContext Context)> Deferred = new();
    internal bool Throw, Defer;
    public void Show(StaffLoginNotice notice,StaffUiContext context)
    {
        if (Throw) throw new InvalidOperationException("synthetic-message-secret-marker");
        if (Defer) Deferred.Add((notice,context));
        else context.TryApply(() => Notices.Add(notice));
    }
}
internal sealed class Fixture : IAsyncDisposable
{
    internal const string Secret = "Synthetic password ! Кириллица Äß  ";
    internal readonly FakeAuthentication Authentication = new();
    internal readonly FakeNavigation Navigation = new();
    internal readonly FakeMessages Messages = new();
    internal StaffLoginViewModel Vm { get; }
    internal Fixture(IStaffAuthentication? authentication = null) =>
        Vm = new(authentication ?? Authentication,Navigation,Messages);
    internal async Task Start()
    { await Vm.ActivateAsync(); Vm.UserName = "synthetic-input"; Vm.Password = Secret; }
    internal static AuthenticationResult Success(StaffRole role = StaffRole.Admin, bool warning = false) =>
        new(warning ? AuthenticationOutcome.CommittedWithCleanupFailure : AuthenticationOutcome.Success,
            new(42,"canonical-offline",role,7),
            warning ? StoreOutcome.CommittedWithCleanupFailure : StoreOutcome.Success);
    public async ValueTask DisposeAsync()
    {
        await Vm.DeactivateAsync(true);
        Authentication.Release(); Navigation.Release();
        await Vm.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(Vm.PendingOperations == 0 && !Vm.IsBusy && Vm.Password == "", "fixture drains tasks and clears draft");
        Check(Messages.Notices.All(n => !StaffLoginText.For(n).Contains(Secret,StringComparison.Ordinal)));
        Authentication.Calls.Clear();
    }
}
internal sealed class FakeStore : IAuthenticationStore
{
    internal AuthenticationSnapshot? Snapshot = new(42,"canonical-offline",StaffRole.Admin,StaffStatus.Active,null,
        "synthetic-opaque-value",PasswordFormat.Pbkdf2Sha256V1,4,7);
    internal int Finds, Finalizes;
    internal AuthenticationStamp? ReceivedStamp;
    internal TaskCompletionSource FinalizeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<AuthenticationFinalizeResult> FinalizeResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<AuthenticationSnapshot?> FindAsync(string userName,CancellationToken token)
    { Finds++; return Task.FromResult(Snapshot); }
    public Task<AuthenticationFinalizeResult> FinalizeAsync(AuthenticationStamp stamp,PreparedCredential? rehash)
    { Finalizes++; ReceivedStamp = stamp; FinalizeEntered.TrySetResult(); return FinalizeResult.Task; }
}
internal sealed class FakeCryptography : IPasswordCryptography
{
    internal TaskCompletionSource VerifyEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<PasswordVerificationResult> Verification = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string? ReceivedPassword;
    public Task<PasswordVerificationResult> VerifyAsync(string password,string? credential,CancellationToken token)
    { ReceivedPassword = password; VerifyEntered.TrySetResult(); return Verification.Task; }
    public Task<PreparedCredential> PrepareAsync(string password,CancellationToken token) =>
        throw new InvalidOperationException("UI tests do not repeat password hashing.");
}