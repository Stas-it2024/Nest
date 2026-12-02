using Nest.Security;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using static AuthenticationUiTests.Program;

namespace AuthenticationUiTests;

internal static class RealServiceChecks
{
    private static async Task Verify(FakeCryptography crypto)
    {
        await crypto.VerifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        crypto.Verification.TrySetResult(PasswordVerificationResult.Success);
    }
    private static void Release(FakeStore store, FakeCryptography crypto)
    {
        crypto.Verification.TrySetResult(PasswordVerificationResult.Failed);
        store.FinalizeResult.TrySetResult(new(StoreOutcome.UncertainOutcome));
    }
    internal static async Task Run()
    {
        foreach (var role in new[] { StaffRole.Admin, StaffRole.Receptionist })
        foreach (var warning in new[] { false, true })
        await Case("real service adapter with confirmed identity", async () =>
        {
            var store = new FakeStore(); var crypto = new FakeCryptography();
            store.Snapshot = new(42, "canonical-offline", role, StaffStatus.Active, null,
                "synthetic-opaque-value", PasswordFormat.Pbkdf2Sha256V1, 4, 7);
            await using var f = new Fixture(new StaffAuthenticationAdapter(new AuthenticationService(store, crypto)));
            try
            {
                await f.Start(); var task = f.Vm.Login();
                await Verify(crypto); await store.FinalizeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(crypto.ReceivedPassword == Fixture.Secret && f.Vm.IsBusy && !task.IsCompleted);
                Check(store.ReceivedStamp == new AuthenticationStamp(42, 4, 7));
                store.FinalizeResult.TrySetResult(new(warning ? StoreOutcome.CommittedWithCleanupFailure : StoreOutcome.Success,
                    new(42, "canonical-offline", role, 7)));
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(store.Finds == 1 && store.Finalizes == 1 && f.Navigation.Staff.Count == 1);
                Check(f.Navigation.Staff[0].Role == role && f.Navigation.LastStaff!.CleanupWarning == warning);
                Check(f.Vm.Password == "" && !f.Vm.IsBusy);
            }
            finally { Release(store, crypto); }
        });
        await Case("real service cancellation during verification admits no finalization", async () =>
        {
            var store = new FakeStore(); var crypto = new FakeCryptography();
            await using var f = new Fixture(new StaffAuthenticationAdapter(new AuthenticationService(store, crypto)));
            try
            {
                await f.Start(); var task = f.Vm.Login();
                await crypto.VerifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await f.Vm.Cancel(); Check(f.Vm.IsBusy && !task.IsCompleted);
                crypto.Verification.TrySetResult(PasswordVerificationResult.Success);
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(store.Finalizes == 0 && f.Navigation.Staff.Count == 0 && f.Vm.Password == Fixture.Secret);
                Check(f.Messages.Notices[^1] == StaffLoginNotice.Cancelled);
            }
            finally { Release(store, crypto); }
        });
        foreach (var outcome in new[] { StoreOutcome.Success, StoreOutcome.CommittedWithCleanupFailure,
            StoreOutcome.CommitUncertain, StoreOutcome.UncertainOutcome })
        await Case("real service cancellation while finalization is in flight", async () =>
        {
            var store = new FakeStore(); var crypto = new FakeCryptography();
            await using var f = new Fixture(new StaffAuthenticationAdapter(new AuthenticationService(store, crypto)));
            try
            {
                await f.Start(); var task = f.Vm.Login(); await Verify(crypto);
                await store.FinalizeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await f.Vm.Cancel(); Check(f.Vm.IsBusy && !task.IsCompleted);
                store.FinalizeResult.TrySetResult(new(outcome, AccountRules.Committed(outcome) ? new(42, "canonical-offline", StaffRole.Admin, 7) : null));
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(store.Finalizes == 1 && f.Navigation.Staff.Count == 0 && f.Vm.Password == Fixture.Secret);
                Check(f.Messages.Notices[^1] == (AccountRules.Committed(outcome) ? StaffLoginNotice.FinalizationConfirmed : StaffLoginNotice.Uncertain));
            }
            finally { Release(store, crypto); }
        });
        await Case("real service preserves confirmed finalization with invalid authoritative identity", async () =>
        {
            var store = new FakeStore(); var crypto = new FakeCryptography();
            await using var f = new Fixture(new StaffAuthenticationAdapter(new AuthenticationService(store, crypto)));
            try
            {
                await f.Start(); var task = f.Vm.Login(); await Verify(crypto);
                await store.FinalizeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                store.FinalizeResult.TrySetResult(new(StoreOutcome.Success, new(43, "canonical-offline", StaffRole.Admin, 7)));
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(f.Navigation.Staff.Count == 0 && f.Vm.Password == Fixture.Secret);
                Check(f.Messages.Notices[^1] == StaffLoginNotice.FinalizationConfirmed && store.Finalizes == 1);
            }
            finally { Release(store, crypto); }
        });
        foreach (var outcome in new[] { StoreOutcome.CommitUncertain, StoreOutcome.UncertainOutcome,
            StoreOutcome.Unknown, (StoreOutcome)999 })
        await Case("real service uncertain finalization is not retried", async () =>
        {
            var store = new FakeStore(); var crypto = new FakeCryptography();
            await using var f = new Fixture(new StaffAuthenticationAdapter(new AuthenticationService(store, crypto)));
            try
            {
                await f.Start(); var task = f.Vm.Login(); await Verify(crypto);
                await store.FinalizeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                store.FinalizeResult.TrySetResult(new(outcome)); await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(store.Finalizes == 1 && f.Navigation.Staff.Count == 0 && !f.Vm.IsBusy && f.Vm.Password == Fixture.Secret);
                Check(f.Messages.Notices[^1] == StaffLoginNotice.Uncertain);
            }
            finally { Release(store, crypto); }
        });
    }
}
