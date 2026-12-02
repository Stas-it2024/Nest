using System.Buffers;
using System.Data;
using System.Text;
using Nest.Security.Authentication;

namespace Nest.Data.Authentication;

// Read-only data access; SET SESSION/preflight/restore are owned by AccountStoreSession.
// No transaction is started and no schema/account data is mutated. Not wired into WPF.
internal sealed class SqlAccountDirectory : IAccountDirectory
{
    internal const int PageSize = 50;
    internal const int MaximumAccounts = 10000;
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private const string Projection = "id, benutzername, vollstaendiger_name, rolle, status, hinzugefuegt_am, geloescht_am, credential_revision, account_revision";
    private readonly Func<AccountStoreSession> open;
    private readonly TimeProvider clock;
    internal SqlAccountDirectory() : this(AccountStoreSession.OpenDefault) { }
    internal SqlAccountDirectory(Func<AccountStoreSession> open, TimeProvider? clock = null)
    { this.open = open ?? throw new ArgumentNullException(nameof(open)); this.clock = clock ?? TimeProvider.System; }

    public Task<AccountListResult> GetAllAsync(CancellationToken cancellationToken) => RunAsync((session, checkpoint) =>
    {
        checkpoint();
        var bounds = session.Read("SELECT MIN(id) AS first_id, MAX(id) AS last_id FROM benutzer WHERE geloescht_am IS NULL");
        checkpoint();
        Require(bounds.Count == 1 && bounds[0].Count == 2);
        var first = bounds[0]["first_id"]; var last = bounds[0]["last_id"];
        if (first is null && last is null) return AccountListResult.Success(Array.Empty<AccountSummary>());
        Require(first is int min && min > 0 && last is int max && max >= min);
        var ceiling = (int)last!; var after = 0;
        var accounts = new List<AccountSummary>();
        while (after < ceiling)
        {
            checkpoint();
            var rows = session.Read("SELECT " + Projection +
                " FROM benutzer WHERE geloescht_am IS NULL AND id>@after AND id<=@ceiling ORDER BY id LIMIT @take",
                ("@after", DbType.Int32, after), ("@ceiling", DbType.Int32, ceiling), ("@take", DbType.Int32, PageSize));
            checkpoint(); Require(rows.Count <= PageSize);
            foreach (var raw in rows)
            {
                checkpoint(); var row = Map(raw);
                Require(row.Id > after && row.Id <= ceiling && accounts.Count < MaximumAccounts);
                accounts.Add(row); after = row.Id; // Strict progress rejects duplicate/out-of-order/looping pages.
            }
            if (rows.Count < PageSize) break;
        }
        checkpoint();
        return AccountListResult.Success(accounts);
    }, AccountListResult.Failure, cancellationToken);

    public Task<AccountResult> GetByIdAsync(int id, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(AccountResult.Failure(AccountReadOutcome.Cancelled));
        if (id <= 0) return Task.FromResult(AccountResult.Failure(AccountReadOutcome.InvalidRequest));
        return RunAsync((session, checkpoint) =>
        {
            checkpoint();
            var rows = session.Read("SELECT " + Projection + " FROM benutzer WHERE id=@id AND geloescht_am IS NULL",
                ("@id", DbType.Int32, id));
            checkpoint(); Require(rows.Count <= 1);
            if (rows.Count == 0) return AccountResult.Failure(AccountReadOutcome.NotFound);
            var row = Map(rows[0]); Require(row.Id == id);
            return AccountResult.Success(row);
        }, AccountResult.Failure, cancellationToken);
    }

    private async Task<T> RunAsync<T>(Func<AccountStoreSession, Action, T> read, Func<AccountReadOutcome, T> failure,
        CancellationToken token) where T : AccountReadResult
    {
        try
        {
            // Reuse the SAME four-active/sixteen-waiting admission as SqlAccountStore.
            // Acquire before scheduling or constructing a connection; retain through real cleanup.
            using var admission = await AccountSqlAdmission.AcquireAsync(token).ConfigureAwait(false);
            if (admission == null) return failure(AccountReadOutcome.TechnicalFailure);
            token.ThrowIfCancellationRequested();
            return await Task.Run(() => Read(read, failure, token), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return failure(AccountReadOutcome.Cancelled); }
        catch { return failure(AccountReadOutcome.TechnicalFailure); }
    }
    private T Read<T>(Func<AccountStoreSession, Action, T> read, Func<AccountReadOutcome, T> failure,
        CancellationToken token) where T : AccountReadResult
    {
        AccountStoreSession? session = null;
        var result = failure(AccountReadOutcome.TechnicalFailure);
        var started = clock.GetTimestamp();
        void Checkpoint()
        {
            token.ThrowIfCancellationRequested();
            // Cooperative budget, NOT a hard wall-clock guarantee: a synchronous driver command
            // and mandatory cleanup must finish first (existing command timeout = 10 seconds).
            Require(clock.GetElapsedTime(started) < ReadBudget);
        }
        try
        {
            Checkpoint(); session = open(); Checkpoint();
            VerifyIsolation(session); Checkpoint();
            result = read(session, Checkpoint); Checkpoint();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { result = failure(AccountReadOutcome.Cancelled); }
        catch { result = failure(AccountReadOutcome.TechnicalFailure); }
        finally
        {
            // Cleanup failure takes priority even over cancellation; never report a clean success.
            if (session?.Close() == true) result = failure(AccountReadOutcome.TechnicalFailure);
        }
        if (result.Outcome is AccountReadOutcome.Success or AccountReadOutcome.NotFound)
        {
            if (token.IsCancellationRequested) return failure(AccountReadOutcome.Cancelled);
            if (clock.GetElapsedTime(started) >= ReadBudget) return failure(AccountReadOutcome.TechnicalFailure);
        }
        return result;
    }
    private static void VerifyIsolation(AccountStoreSession session)
    {
        // Same prepared connection as every subsequent SELECT. No SET, Begin or long transaction.
        // Autocommit alone does not exclude dirty reads if the server default is READ UNCOMMITTED.
        var rows = session.Read("SELECT @@SESSION.tx_isolation AS isolation");
        Require(rows.Count == 1 && rows[0].Count == 1 &&
            rows[0]["isolation"] is string mode &&
            mode is "READ-COMMITTED" or "REPEATABLE-READ" or "SERIALIZABLE");
    }
    private static AccountSummary Map(Dictionary<string, object?> row)
    {
        Require(row.Count == 9);
        Require(row["id"] is int id && id > 0);
        Require(row["credential_revision"] is long cr && cr >= 0 && row["account_revision"] is long ar && ar >= 0);
        var name = row["benutzername"] as string; var full = row["vollstaendiger_name"] as string;
        Require(Fits(name, 50) && Fits(full, 100));
        var role = (row["rolle"] as string) switch
        { "Admin" => StaffRole.Admin, "Rezeptionist" => StaffRole.Receptionist, _ => StaffRole.Unknown };
        var status = (row["status"] as string) switch
        { "Aktiv" => StaffStatus.Active, "Inaktiv" => StaffStatus.Inactive, _ => StaffStatus.Unknown };
        Require(AccountRules.RoleAllowed(role) && AccountRules.StatusAllowed(status));
        Require(row["hinzugefuegt_am"] is null or DateTime && row["geloescht_am"] is null);
        return new((int)row["id"]!, name!, full!, role, status, (DateTime?)row["hinzugefuegt_am"], null,
            (long)row["credential_revision"]!, (long)row["account_revision"]!);
    }
    private static bool Fits(string? value, int maximum)
    {
        if (value is null) return false;
        var text = value.AsSpan(); var count = 0;
        while (!text.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(text, out _, out var consumed) != OperationStatus.Done || ++count > maximum) return false;
            text = text[consumed..];
        }
        return true;
    }
    private static void Require(bool valid)
    { if (!valid) throw new InvalidOperationException("Account directory read could not be verified."); }
}