using Caliburn.Micro;
using Nest.Security.Authentication;
using Nest.ViewModels.Authentication;
using System.Windows.Threading;

namespace Nest.ViewModels.Admin;

// Prepared path only: no application composition or legacy/WPF activation is changed.
internal sealed class StaffAccountsViewModel : Screen
{
    private readonly IAccountDirectory directory;
    private readonly IStaffAccountManagement management;
    private readonly IStaffAccountConfirmation confirmation;
    private readonly IStaffAccountWriteJournal journal;
    private readonly Dispatcher dispatcher;
    private readonly StaffUiNotifications notifications;
    private System.Action? journalChanged;
    private readonly HashSet<StaffUiOperation> pending = new();
    private readonly List<StaffAccountWriteReceipt> receipts = new();
    private StaffUiOperation? active;
    private Guid generation, draftVersion = Guid.NewGuid(), listVersion;
    private bool open, listCurrent, selectionCurrent, unresolved, deliveryFailed;
    private IReadOnlyList<StaffAccountRow> users = Array.AsReadOnly(Array.Empty<StaffAccountRow>());
    private StaffAccountRow? selected;
    private string? userName = "", fullName = "", password = "", role = "", status = "";
    private string message = "";
    private StaffAccountReadState readState;

    internal StaffAccountsViewModel(IAccountDirectory directory, IStaffAccountManagement management,
        IStaffAccountConfirmation confirmation, IStaffAccountWriteJournal journal)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Staff accounts requires its owning STA Dispatcher.");
        this.directory = directory ?? throw new ArgumentNullException(nameof(directory));
        this.management = management ?? throw new ArgumentNullException(nameof(management));
        this.confirmation = confirmation ?? throw new ArgumentNullException(nameof(confirmation));
        this.journal = journal ?? throw new ArgumentNullException(nameof(journal));
        dispatcher = Dispatcher.CurrentDispatcher; notifications = new(dispatcher);
    }
    public IReadOnlyList<StaffAccountRow> Users => users;
    public StaffAccountRow? SelectedUser
    {
        get => selected;
        set
        {
            dispatcher.VerifyAccess();
            if (ReferenceEquals(selected, value)) return;
            if (value != null && !users.Contains(value)) return; // Never accept a fabricated/detached stamp.
            SetSelection(value); SetStatus(HasUnresolvedWrite ? UncertainText : "");
        }
    }
    public string? UserName { get => userName; set => SetField(ref userName, value, nameof(UserName)); }
    public string? FullName { get => fullName; set => SetField(ref fullName, value, nameof(FullName)); }
    public string? Password { get => password; set => SetField(ref password, value, nameof(Password)); }
    public string? Role { get => role; set => SetField(ref role, value, nameof(Role)); }
    public string? Status { get => status; set => SetField(ref status, value, nameof(Status)); }
    public bool IsBusy => active != null;
    public bool IsListCurrent => listCurrent && TryJournalState(out var state) &&
        state.DataVersion == listVersion && !state.HasPendingWrites;
    public StaffAccountReadState ReadState => readState is StaffAccountReadState.Loaded or StaffAccountReadState.Empty && !IsListCurrent
        ? StaffAccountReadState.Stale : readState;
    public bool IsSelectionCurrent => selected != null && IsListCurrent && selectionCurrent;
    public bool IsPasswordReplacement => !string.IsNullOrEmpty(password);
    public bool IsPasswordDraftValid => !IsPasswordReplacement || !string.IsNullOrWhiteSpace(password);
    public bool HasUnresolvedWrite => unresolved || deliveryFailed || JournalUncertain();
    public string StatusMessage => message;
    public bool CanReload => open && !IsBusy;
    public bool CanCancel => open && active is { IsCancelled: false };
    private bool CanWrite => open && !IsBusy && IsListCurrent && !HasUnresolvedWrite && !JournalBlocks();
    public bool CanHinzufügen => CanWrite && selected == null && ProfileValid() && !string.IsNullOrWhiteSpace(password);
    public bool CanAktualisieren => CanWrite && IsSelectionCurrent && ProfileValid() && IsPasswordDraftValid &&
        (ProfileChanged() || IsPasswordReplacement);
    public bool CanLöschen => CanWrite && IsSelectionCurrent;
    public IReadOnlyList<StaffAccountWriteReceipt> CompletedWrites => receipts.AsReadOnly();
    internal int PendingOperations => pending.Count;

    // Successful explicit Reload discards the old draft and rereads the selected ID. Failed or
    // stale Reload never upgrades an old draft onto a new stamp. No constructor I/O.
    public Task Reload()
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(Reload).Task.Unwrap();
        if (!CanReload) return Task.CompletedTask;
        listCurrent = selectionCurrent = false; readState = StaffAccountReadState.Stale;
        return Start(op => ReadCore(op, selected?.Id, null));
    }
    public Task Hinzufügen()
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(Hinzufügen).Task.Unwrap();
        if (!CanHinzufügen) return Task.CompletedTask;
        var request = new CreateUserRequest(Profile(), password); var version = listVersion;
        return Start(op => WriteCore(op, StaffAccountWriteKind.Create, null, version,
            () => management.CreateAsync(request, op.Token)));
    }
    public Task Aktualisieren()
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(Aktualisieren).Task.Unwrap();
        if (!CanAktualisieren) return Task.CompletedTask;
        var expected = selected!.Stamp; var version = listVersion;
        var profile = ProfileChanged() ? Profile() : null;
        var change = IsPasswordReplacement ? PasswordChange.Replace(password) : PasswordChange.KeepExisting();
        var request = new EditUserRequest(expected, profile, change);
        var kind = profile == null ? StaffAccountWriteKind.Password : IsPasswordReplacement
            ? StaffAccountWriteKind.ProfileAndPassword : StaffAccountWriteKind.Profile;
        return Start(op => WriteCore(op, kind, expected, version, () => management.EditAsync(request, op.Token)));
    }
    public Task Löschen()
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(Löschen).Task.Unwrap();
        if (!CanLöschen) return Task.CompletedTask;
        var expected = selected!.Stamp; var version = listVersion;
        return Start(op => WriteCore(op, StaffAccountWriteKind.SoftDelete, expected, version,
            () => management.DeleteAsync(expected, op.Token)));
    }
    public void ClearForm()
    {
        dispatcher.VerifyAccess(); SetSelection(null); // Explicit discard, including while an old operation is pending.
        SetStatus(HasUnresolvedWrite ? UncertainText : "");
    }
    public Task Cancel()
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(Cancel).Task.Unwrap();
        if (CanCancel) { active!.Cancel(); SetStatus("Abbruch angefordert. Der technische Abschluss wird noch abgewartet."); NotifyState(); }
        return Task.CompletedTask;
    }
    protected override Task OnActivatedAsync(CancellationToken token)
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(() => OnActivatedAsync(token)).Task.Unwrap();
        EndLifecycle(); generation = Guid.NewGuid(); open = true; StartJournalNotifications();
        // Caliburn activation must observe the load task; cancellation is cooperative, not abandonment.
        var task = Reload(); return AwaitActivation(task, active, token);
    }
    private static async Task AwaitActivation(Task load, StaffUiOperation? operation, CancellationToken token)
    {
        using var registration = token.Register(() => operation?.Cancel());
        await load;
    }
    protected override Task OnDeactivateAsync(bool close, CancellationToken token)
    {
        if (!dispatcher.CheckAccess()) return dispatcher.InvokeAsync(() => OnDeactivateAsync(close, token)).Task.Unwrap();
        EndLifecycle(); return Task.CompletedTask;
    }
    private void EndLifecycle()
    {
        open = false; StopJournalNotifications(); generation = Guid.NewGuid(); draftVersion = Guid.NewGuid();
        var previous = active; active = null; previous?.Cancel();
        listCurrent = selectionCurrent = false; readState = users.Count == 0 ? StaffAccountReadState.NotLoaded : StaffAccountReadState.Stale; SetSelection(null); SetStatus(""); NotifyState();
        // Pending writes retain their observer/journal and are drained by the future owner.
    }
    private void SetField(ref string? field, string? value, string property)
    {
        dispatcher.VerifyAccess(); if (string.Equals(field, value, StringComparison.Ordinal)) return;
        field = value; draftVersion = Guid.NewGuid(); active?.Cancel();
        SetStatus(HasUnresolvedWrite ? UncertainText : ""); NotifyOfPropertyChange(property); NotifyState();
    }
    private void SetSelection(StaffAccountRow? value)
    {
        selected = value; selectionCurrent = value != null && IsListCurrent;
        draftVersion = Guid.NewGuid(); active?.Cancel();
        userName = value?.UserName ?? ""; fullName = value?.FullName ?? "";
        role = value?.Role ?? ""; status = value?.Status ?? ""; password = "";
        NotifyOfPropertyChange(() => SelectedUser);
        foreach (var property in new[] { nameof(UserName), nameof(FullName), nameof(Role), nameof(Status), nameof(Password) })
            NotifyOfPropertyChange(property);
        NotifyState();
    }
    private bool ProfileValid() => !string.IsNullOrWhiteSpace(userName) && !string.IsNullOrWhiteSpace(fullName) &&
        role is "Admin" or "Rezeptionist" && status is "Aktiv" or "Inaktiv";
    private UserProfile Profile() => new(userName!, fullName!, role == "Admin" ? StaffRole.Admin : StaffRole.Receptionist,
        status == "Aktiv" ? StaffStatus.Active : StaffStatus.Inactive);
    private bool ProfileChanged() => selected != null && (userName != selected.UserName || fullName != selected.FullName ||
        role != selected.Role || status != selected.Status);
    private bool TryJournalState(out StaffAccountJournalState state)
    { try { state = journal.State; return state.IsValid; } catch { state = default; return false; } }
    private bool JournalUncertain() => !TryJournalState(out var state) || state.HasUncertainResult;
    private bool JournalBlocks() => !TryJournalState(out var state) || state.BlocksWrites;
    private void StartJournalNotifications()
    {
        var subscription = generation; notifications.Open(subscription);
        journalChanged = () => notifications.Post(subscription, () => { if (open && generation == subscription) NotifyState(); });
        try { journal.Changed += journalChanged; } catch { deliveryFailed = true; }
    }
    private void StopJournalNotifications()
    {
        notifications.Close(); var handler = journalChanged; journalChanged = null;
        if (handler != null) try { journal.Changed -= handler; } catch { deliveryFailed = true; }
    }
    private bool Current(StaffUiOperation op) => open && generation == op.Generation && ReferenceEquals(active, op);
    private bool DraftCurrent(StaffUiOperation op) => Current(op) && draftVersion == op.DraftVersion;
    private void NotifyState()
    {
        foreach (var p in new[] { nameof(IsBusy), nameof(ReadState), nameof(IsListCurrent), nameof(IsSelectionCurrent), nameof(CanReload),
            nameof(CanCancel), nameof(CanHinzufügen), nameof(CanAktualisieren), nameof(CanLöschen),
            nameof(IsPasswordReplacement), nameof(IsPasswordDraftValid), nameof(HasUnresolvedWrite) }) NotifyOfPropertyChange(p);
    }
    private void SetStatus(string text) { message = text; NotifyOfPropertyChange(() => StatusMessage); }
    private const string NotStartedCancelled = "Die Aktion wurde abgebrochen. Es wurde keine Änderung freigegeben.";
    private const string UncertainText = "Das Ergebnis einer Änderung ist nicht eindeutig bestätigt. Änderungen können gespeichert sein. Weitere Änderungen sind bis zur Klärung gesperrt; Neuladen klärt keine Passwortänderung.";
    private async Task ReadCore(StaffUiOperation op, int? selectedId, StoreOutcome? saved)
    {
        if (!DraftCurrent(op)) return;
        var initialKnown = TryJournalState(out var initial);
        AccountListResult? result; bool readThrew = false;
        try { result = await directory.GetAllAsync(op.Token); }
        catch { result = null; readThrew = true; }
        if (!DraftCurrent(op)) return;
        var finalKnown = TryJournalState(out var final);
        var stable = initialKnown && finalKnown && !initial.HasPendingWrites && !final.HasPendingWrites &&
            initial.DataVersion == final.DataVersion && initial.ActivityVersion == final.ActivityVersion;
        var valid = !op.IsCancelled && stable && result?.Outcome == AccountReadOutcome.Success && result.Accounts != null;
        StaffAccountRow[]? rows = null;
        if (valid)
        {
            try
            {
                var accounts = result!.Accounts!;
                valid = accounts.Count <= 10000 && accounts.All(a => a != null && a.DateDeleted == null) &&
                    accounts.Select(a => a.Id).Distinct().Count() == accounts.Count;
                if (valid) rows = accounts.Select(a => new StaffAccountRow(a)).ToArray();
            }
            catch { valid = false; }
        }
        if (!valid)
        {
            listCurrent = selectionCurrent = false;
            readState = op.IsCancelled ? StaffAccountReadState.Cancelled : !stable ? StaffAccountReadState.Stale :
                readThrew ? StaffAccountReadState.TechnicalFailure : result?.Outcome == AccountReadOutcome.Cancelled && result.Accounts == null
                ? StaffAccountReadState.Cancelled : result?.Outcome == AccountReadOutcome.TechnicalFailure && result.Accounts == null
                ? StaffAccountReadState.TechnicalFailure : StaffAccountReadState.InvalidResult;
            NotifyState();
            var readText = readState == StaffAccountReadState.Cancelled
                ? "Das Neuladen wurde abgebrochen. Die angezeigte Liste ist nicht aktuell."
                : "Die Benutzerliste konnte nicht verlässlich geladen werden. Die angezeigte Liste ist nicht aktuell.";
            SetStatus(saved.HasValue ? SavedText(saved.Value) + " " + readText : HasUnresolvedWrite ? UncertainText + " " + readText : readText);
            return;
        }
        users = Array.AsReadOnly(rows!); listVersion = final.DataVersion; listCurrent = true;
        readState = users.Count == 0 ? StaffAccountReadState.Empty : StaffAccountReadState.Loaded;
        // This is deliberate rereading, not retry/rebase of an old write request.
        var newSelection = selectedId.HasValue ? users.FirstOrDefault(x => x.Id == selectedId.Value) : null;
        // SetSelection invalidates the old draft; no new edit made DURING the read reaches here.
        SetSelection(newSelection); NotifyOfPropertyChange(() => Users);
        SetStatus(saved.HasValue ? SavedText(saved.Value) : HasUnresolvedWrite ? UncertainText :
            users.Count == 0 ? "Keine Benutzer vorhanden." : "Benutzerliste geladen. Der vorherige Entwurf wurde verworfen.");
    }
    private string SavedText(StoreOutcome outcome) => (outcome == StoreOutcome.CommittedWithCleanupFailure
        ? "Die Änderung wurde gespeichert. Beim Freigeben technischer Ressourcen ist ein Fehler aufgetreten."
        : "Die Änderung wurde gespeichert.") + (deliveryFailed
        ? " Die Übernahme des Ergebnisses muss geprüft werden; weitere Änderungen bleiben gesperrt." : "");
    private async Task WriteCore(StaffUiOperation op, StaffAccountWriteKind kind, AccountStamp? stamp, Guid expectedVersion, Func<Task<UserWriteResult>> write)
    {
        if (!DraftCurrent(op)) return;
        if (op.IsCancelled) { SetStatus(NotStartedCancelled); return; }
        var context = new StaffAccountWriteContext(op.Id, op.Generation, op.DraftVersion, kind, stamp);
        if (kind == StaffAccountWriteKind.SoftDelete)
        {
            bool confirmed;
            try { confirmed = await confirmation.ConfirmDeleteAsync(context,
                new StaffUiContext(op, dispatcher, () => DraftCurrent(op) && !op.IsCancelled), op.Token); }
            catch { if (DraftCurrent(op)) SetStatus(op.IsCancelled ? NotStartedCancelled : "Die Bestätigung konnte nicht abgeschlossen werden."); return; }
            if (!DraftCurrent(op)) return;
            if (op.IsCancelled) { SetStatus(NotStartedCancelled); return; }
            if (!confirmed) return;
        }
        if (JournalBlocks()) { SetStatus(HasUnresolvedWrite ? UncertainText : "Eine andere Änderung läuft. Bitte warten Sie und laden Sie die Liste neu."); return; }
        bool admitted;
        try { admitted = journal.TryBegin(context, expectedVersion); }
        catch { deliveryFailed = true; NotifyState(); SetStatus("Die Änderung wurde nicht gestartet. Die Ergebnisübernahme muss geprüft werden."); return; }
        if (!admitted) { NotifyState(); SetStatus("Die Änderung wurde nicht gestartet. Bitte laden Sie die Liste neu."); return; }
        UserWriteResult? result;
        try { result = await write(); } // Once invoked, never abandon through WaitAsync/cancellation.
        catch { result = null; }
        var outcome = Normalize(result);
        var receipt = new StaffAccountWriteReceipt(context, outcome); receipts.Add(receipt);
        if (outcome is StoreOutcome.CommitUncertain or StoreOutcome.UncertainOutcome) unresolved = true;
        try { if (!journal.TryComplete(receipt)) deliveryFailed = true; }
        catch { deliveryFailed = true; }
        // Journal completion atomically publishes global invalidation BEFORE unblocking writes.
        if (AccountRules.Committed(outcome) || outcome is StoreOutcome.ConcurrencyConflict or StoreOutcome.CommitUncertain or StoreOutcome.UncertainOutcome)
        { listCurrent = selectionCurrent = false; readState = StaffAccountReadState.Stale; }
        NotifyOfPropertyChange(() => CompletedWrites); NotifyState();
        if (!DraftCurrent(op)) return;
        if (AccountRules.Committed(outcome))
        {
            password = ""; NotifyOfPropertyChange(() => Password); NotifyState();
            if (!DraftCurrent(op)) return;
            if (!op.IsCancelled) await ReadCore(op, stamp?.UserId, outcome);
            else SetStatus(SavedText(outcome) + " Bitte laden Sie die Liste neu.");
            return;
        }
        SetStatus(outcome switch
        {
            StoreOutcome.Rejected => "Die Änderung wurde abgelehnt. Bitte prüfen Sie Ihre Eingaben.",
            StoreOutcome.ConcurrencyConflict => "Die Daten wurden inzwischen geändert. Bitte laden Sie die Liste neu; der bisherige Entwurf wird nicht automatisch übernommen.",
            StoreOutcome.TechnicalFailure => "Die Änderung wurde wegen eines technischen Fehlers nicht gespeichert. Der Entwurf bleibt erhalten.",
            StoreOutcome.Cancelled => "Die Änderung wurde vor ihrer Freigabe abgebrochen.",
            _ => UncertainText
        });
    }
    private static StoreOutcome Normalize(UserWriteResult? result) => result?.Outcome switch
    {
        StoreOutcome.Success or StoreOutcome.CommittedWithCleanupFailure or StoreOutcome.Rejected or StoreOutcome.ConcurrencyConflict or
        StoreOutcome.TechnicalFailure or StoreOutcome.CommitUncertain or StoreOutcome.UncertainOutcome or StoreOutcome.Cancelled => result.Outcome,
        _ => StoreOutcome.UncertainOutcome
    };
    private Task Start(Func<StaffUiOperation, Task> body)
    {
        var op = new StaffUiOperation(generation, draftVersion); active = op; pending.Add(op); NotifyState();
        var worker = dispatcher.InvokeAsync(async () =>
        {
            try { await body(op); }
            finally { if (ReferenceEquals(active, op)) { active = null; NotifyState(); } }
        }).Task.Unwrap();
        op.Completion = Observe(worker, op); return op.Completion;
    }
    private async Task Observe(Task worker, StaffUiOperation op)
    {
        try { await worker.ConfigureAwait(false); }
        catch { /* Observe UI/Dispatcher failures; never expose requests or arbitrary diagnostics. */ }
        finally
        {
            op.Dispose();
            try { await dispatcher.InvokeAsync(() =>
            {
                pending.Remove(op);
                if (ReferenceEquals(active, op)) { active = null; NotifyState(); }
            }).Task.ConfigureAwait(false); }
            catch { /* Future owner must drain before shutting down its Dispatcher. */ }
        }
    }
    internal Task DrainNotificationsAsync() { dispatcher.VerifyAccess(); return notifications.DrainAsync(); }
    internal Task DrainAsync()
    { dispatcher.VerifyAccess(); return Task.WhenAll(pending.Select(x => x.Completion).Append(notifications.DrainAsync()).ToArray()); }
}
