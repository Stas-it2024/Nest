using System.Collections;
using System.Data;
using System.Reflection;
using Nest.Data.Authentication;
using Nest.Security.Authentication;
using static AccountStoreTests.Program;

namespace AccountStoreTests;

internal static class AccountDirectoryChecks
{
    private const string PageFragment = "id>@after";
    private static FakeDb Fixture(int count)
    {
        var db = new FakeDb();
        for (var i = 1; i <= count; i++) db.DirectoryRows.Add(Row(i));
        return db;
    }
    private static Dictionary<string, object?> Row(int id) => FakeDb.D(
        ("id", id), ("benutzername", "synthetic-" + id), ("vollstaendiger_name", "Offline account"),
        ("rolle", "Rezeptionist"), ("status", "Aktiv"), ("hinzugefuegt_am", new DateTime(2026, 1, 2, 3, 4, 5)),
        ("geloescht_am", null), ("credential_revision", 4L), ("account_revision", 9L),
        ("passwort", "synthetic-storage-secret-not-selected"), ("password_format", (byte)1));
    private static List<Call> DataCalls(FakeDb db) => db.Calls.Where(c => c.Sql.Contains("FROM benutzer", StringComparison.Ordinal)).ToList();
    private static void ClosedRead(FakeDb db)
    {
        Check(db.Writes == 0 && !db.Trace.Any(t => t is "begin" or "commit" or "rollback"), "directory never mutates or starts transaction");
        Check(DataCalls(db).All(c => !c.Sql.Contains("passwort", StringComparison.OrdinalIgnoreCase) &&
            !c.Sql.Contains("password_format", StringComparison.OrdinalIgnoreCase) && !c.Sql.Contains('*')), "safe explicit data projection");
        Check(DataCalls(db).Count == 0 || db.Mode == "NO_ENGINE_SUBSTITUTION" || db.FailRestore, "mode restored after successful preparation");
        Check(DataCalls(db).Count == 0 || (db.RowWait == 50 && db.MetadataWait == 86400) || db.FailRestore || db.IgnoreSettings, "timeouts restored after successful preparation");
        Closed(db);
    }
    private static void Failed(AccountListResult r, AccountReadOutcome outcome = AccountReadOutcome.TechnicalFailure) =>
        Check(r.Outcome == outcome && r.Accounts == null, "no partial list on failure");
    private static void Failed(AccountResult r, AccountReadOutcome outcome = AccountReadOutcome.TechnicalFailure) =>
        Check(r.Outcome == outcome && r.Account == null, "no account on failure");

    internal static async Task Run()
    {
        var previousScenarios = Scenarios; var previousAssertions = Assertions;
        foreach (var count in new[] { 0, 1, 49, 50, 51, 64, 65, 100, 101 })
        await Scenario("directory paging count " + count, async () =>
        {
            var db = Fixture(count);
            // Input order must not be treated as SQL ORDER BY.
            db.DirectoryRows.Reverse();
            var r = await db.Directory().GetAllAsync(default);
            Check(r.Outcome == AccountReadOutcome.Success && r.Accounts?.Count == count);
            Check(r.Accounts!.Select(a => a.Id).SequenceEqual(Enumerable.Range(1, count)), "all IDs in stable order");
            Check(r.Accounts!.Select(a => a.Id).Distinct().Count() == count, "no duplicate IDs");
            Check(db.DirectoryPages == (count + 49) / 50);
            var pages = DataCalls(db).Where(c => c.Sql.Contains(PageFragment, StringComparison.Ordinal)).ToArray();
            Check(pages.Select(c => (int)c.Parameters["@after"]!).SequenceEqual(Enumerable.Range(0, pages.Length).Select(i => i * 50)));
            Check(pages.All(c => (int)c.Parameters["@ceiling"]! == count && (int)c.Parameters["@take"]! == 50));
            ClosedRead(db);
        });
        await Scenario("directory gaps and int maximum keyset", async () =>
        {
            var db = Fixture(101);
            for (var i = 0; i < db.DirectoryRows.Count; i++) db.DirectoryRows[i]["id"] = (i + 1) * 7;
            db.DirectoryRows[^1]["id"] = int.MaxValue;
            var r = await db.Directory().GetAllAsync(default);
            Check(r.Outcome == AccountReadOutcome.Success && r.Accounts!.Count == 101);
            Check(r.Accounts!.Select(x => x.Id).SequenceEqual(db.DirectoryRows.Select(x => (int)x["id"]!)));
            Check(r.Accounts![^1].Id == int.MaxValue && db.DirectoryPages == 3); ClosedRead(db);
        });
        await Scenario("directory single exact fields and parameter types", async () =>
        {
            var db = Fixture(1); db.DirectoryRows[0]["benutzername"] = "  Ä Ö Кириллица Ω  ";
            db.DirectoryRows[0]["vollstaendiger_name"] = "Name ' OR 1=1 --";
            var r = await db.Directory().GetByIdAsync(1, default);
            Check(r.Outcome == AccountReadOutcome.Success && r.Account is { Id: 1, CredentialRevision: 4, AccountRevision: 9 });
            Check(r.Account!.Stamp == new AccountStamp(1, 4, 9));
            Check(r.Account.UserName == (string)db.DirectoryRows[0]["benutzername"]! &&
                r.Account.FullName == (string)db.DirectoryRows[0]["vollstaendiger_name"]!, "no trim/case/Unicode normalization");
            Check(r.Account.DateAdded == new DateTime(2026, 1, 2, 3, 4, 5) && r.Account.DateDeleted == null);
            var call = DataCalls(db).Single();
            Check(call.Parameters.Count == 1 && (int)call.Parameters["@id"]! == 1 && call.Types["@id"] == DbType.Int32);
            Check(!call.Sql.Contains(r.Account.FullName, StringComparison.Ordinal)); ClosedRead(db);
        });
        await Scenario("directory missing account is distinct from empty list", async () =>
        {
            var db = Fixture(1); Failed(await db.Directory().GetByIdAsync(99, default), AccountReadOutcome.NotFound); ClosedRead(db);
        });
        await Scenario("directory maximum ID parameter", async () =>
        {
            var db = Fixture(1); db.DirectoryRows[0]["id"] = int.MaxValue;
            var r = await db.Directory().GetByIdAsync(int.MaxValue, default);
            Check(r.Account?.Id == int.MaxValue && DataCalls(db).Single().Parameters["@id"] is int); ClosedRead(db);
        });
        foreach (var id in new[] { 0, -1, int.MinValue })
        await Scenario("directory invalid ID without connection " + id, async () =>
        {
            var db = Fixture(1); Failed(await db.Directory().GetByIdAsync(id, default), AccountReadOutcome.InvalidRequest);
            Check(db.Trace.Count == 0);
        });
        foreach (var single in new[] { false, true })
        await Scenario("directory hides soft deleted but includes inactive " + single, async () =>
        {
            var db = Fixture(2); db.DirectoryRows[0]["geloescht_am"] = new DateTime(2026, 1, 3);
            db.DirectoryRows[1]["status"] = "Inaktiv";
            var d = db.Directory();
            if (single) Failed(await d.GetByIdAsync(1, default), AccountReadOutcome.NotFound);
            else
            {
                var r = await d.GetAllAsync(default);
                Check(r.Accounts is { Count: 1 } && r.Accounts[0].Id == 2 && r.Accounts[0].Status == StaffStatus.Inactive);
            }
            ClosedRead(db);
        });
        foreach (var cr in new[] { 0L, 1L, long.MaxValue - 1, long.MaxValue })
        foreach (var ar in new[] { 0L, 1L, long.MaxValue - 1, long.MaxValue })
        await Scenario("directory exact signed revisions", async () =>
        {
            var db = Fixture(1); db.DirectoryRows[0]["credential_revision"] = cr; db.DirectoryRows[0]["account_revision"] = ar;
            var r = await db.Directory().GetByIdAsync(1, default);
            Check(r.Outcome == AccountReadOutcome.Success && r.Account!.Stamp == new AccountStamp(1, cr, ar));
            ClosedRead(db);
        });
        foreach (var role in new[] { "Admin", "Rezeptionist" })
        foreach (var status in new[] { "Aktiv", "Inaktiv" })
        await Scenario("directory allowed role and status", async () =>
        {
            var db = Fixture(1); db.DirectoryRows[0]["rolle"] = role; db.DirectoryRows[0]["status"] = status;
            db.DirectoryRows[0]["hinzugefuegt_am"] = null;
            var r = await db.Directory().GetByIdAsync(1, default);
            Check(r.Outcome == AccountReadOutcome.Success && r.Account!.DateAdded == null);
            Check(r.Account!.Role == (role == "Admin" ? StaffRole.Admin : StaffRole.Receptionist));
            Check(r.Account.Status == (status == "Aktiv" ? StaffStatus.Active : StaffStatus.Inactive)); ClosedRead(db);
        });
        var corrupt = new (string Key, object? Value)[]
        {
            ("id", 0), ("id", -1), ("id", 1L), ("id", 1U), ("id", "1"), ("id", null), ("id", 2),
            ("credential_revision", -1L), ("credential_revision", 0), ("credential_revision", ulong.MaxValue),
            ("credential_revision", "4"), ("credential_revision", null), ("credential_revision", 1m),
            ("account_revision", -1L), ("account_revision", 9U), ("account_revision", (ulong)long.MaxValue),
            ("account_revision", null), ("benutzername", null), ("benutzername", 7),
            ("benutzername", new string('x',51)), ("benutzername", "\uD800"),
            ("vollstaendiger_name", null), ("vollstaendiger_name", new string('x',101)), ("vollstaendiger_name", "\uDC00"),
            ("rolle", null), ("rolle", "admin"), ("rolle", "Admin "), ("rolle", "Unknown"), ("rolle", 1),
            ("status", null), ("status", "aktiv"), ("status", "Unknown"), ("status", 1),
            ("hinzugefuegt_am", "2026-01-02"), ("hinzugefuegt_am", 0), ("geloescht_am", new DateTime(2026,1,3))
        };
        foreach (var bad in corrupt)
        await Scenario("directory rejects malformed projected field " + bad.Key, async () =>
        {
            var db = Fixture(1);
            db.DirectoryResultFault = c =>
            {
                if (c.Sql.Contains("MIN(id)", StringComparison.Ordinal)) return null;
                var row = FakeDb.DirectoryColumns.ToDictionary(k => k, k => db.DirectoryRows[0][k]);
                row[bad.Key] = bad.Value; return new() { row };
            };
            Failed(await db.Directory().GetByIdAsync(1, default)); ClosedRead(db);
        });
        foreach (var extra in new[] { false, true })
        await Scenario("directory rejects missing or extra field " + extra, async () =>
        {
            var db = Fixture(1);
            db.DirectoryResultFault = _ =>
            {
                var row = FakeDb.DirectoryColumns.ToDictionary(k => k, k => db.DirectoryRows[0][k]);
                if (extra) row["passwort"] = "synthetic-leak"; else row.Remove("account_revision");
                return new() { row };
            };
            Failed(await db.Directory().GetByIdAsync(1, default)); ClosedRead(db);
        });
        await Scenario("directory rejects multiple rows for one ID", async () =>
        {
            var db = Fixture(1); db.DirectoryRows.Add(new(db.DirectoryRows[0]));
            Failed(await db.Directory().GetByIdAsync(1, default)); ClosedRead(db);
        });
        foreach (var fault in new[] { "duplicate", "reverse", "over-ceiling", "oversize", "malformed-second" })
        await Scenario("directory rejects corrupt page " + fault, async () =>
        {
            var db = Fixture(101);
            db.DirectoryResultFault = c =>
            {
                if (!c.Sql.Contains(PageFragment, StringComparison.Ordinal)) return null;
                var row = FakeDb.DirectoryColumns.ToDictionary(k => k, k => db.DirectoryRows[50][k]);
                return fault switch
                {
                    "duplicate" when db.DirectoryPages == 2 => new() { new(row), new(row) },
                    "reverse" when db.DirectoryPages == 2 => new() { row, new(row) { ["id"] = 50 } },
                    "over-ceiling" => new() { new(row) { ["id"] = 102 } },
                    "oversize" => Enumerable.Range(1,51).Select(i => new Dictionary<string,object?>(row) { ["id"] = i }).ToList(),
                    "malformed-second" when db.DirectoryPages == 2 => new() { new(row) { ["rolle"] = "bad" } },
                    _ => null
                };
            };
            Failed(await db.Directory().GetAllAsync(default)); Check(db.DirectoryPages <= 2); ClosedRead(db);
        });
        foreach (var field in new[] { "first_id", "last_id" })
        foreach (var bad in new object?[] { null, "1", 1L, -1, 0 })
        await Scenario("directory rejects malformed bounds", async () =>
        {
            var db = Fixture(1);
            db.DirectoryResultFault = c => c.Sql.Contains("MIN(id)", StringComparison.Ordinal) ?
                new() { FakeDb.D(("first_id", field == "first_id" ? bad : 1), ("last_id", field == "last_id" ? bad : 1)) } : null;
            Failed(await db.Directory().GetAllAsync(default)); Check(db.DirectoryPages == 0); ClosedRead(db);
        });
        await Scenario("directory strict Unicode scalar lengths", async () =>
        {
            var db = Fixture(1); var scalar = char.ConvertFromUtf32(0x1F642);
            db.DirectoryRows[0]["benutzername"] = string.Concat(Enumerable.Repeat(scalar,50));
            db.DirectoryRows[0]["vollstaendiger_name"] = string.Concat(Enumerable.Repeat(scalar,100));
            var r = await db.Directory().GetAllAsync(default);
            Check(r.Outcome == AccountReadOutcome.Success && r.Accounts![0].UserName.Length == 100); ClosedRead(db);
        });
        await IsolationChecks();
        await CancellationChecks();
        await FailureChecks();
        await ConsistencyChecks();
        await ResourceChecks();
        await AdmissionChecks();
        await ExecutionChecks();
        ModelChecks();
        Console.WriteLine($"PASS: Account Directory {Scenarios - previousScenarios} scenarios; {Assertions - previousAssertions} assertions (subset of total).");
    }
    private static async Task IsolationChecks()
    {
        foreach (var mode in new[] { "READ-COMMITTED", "REPEATABLE-READ", "SERIALIZABLE" })
        foreach (var single in new[] { false, true })
        await Scenario("directory committed isolation " + mode + single, async () =>
        {
            var db = Fixture(1); db.DirectoryIsolation = mode; var directory = db.Directory();
            if (single)
            {
                var r = await directory.GetByIdAsync(1, default);
                Check(r.Outcome == AccountReadOutcome.Success && r.Account?.Id == 1);
            }
            else
            {
                var r = await directory.GetAllAsync(default);
                Check(r.Outcome == AccountReadOutcome.Success && r.Accounts is { Count: 1 } && r.Accounts[0].Id == 1);
            }
            var isolation = db.Calls.Single(c => c.Sql == "SELECT @@SESSION.tx_isolation AS isolation");
            var position = db.Calls.IndexOf(isolation);
            Check(db.DirectoryIsolationChecks == 1 && isolation.Parameters.Count == 0);
            Check(position > db.Calls.FindLastIndex(c => c.Sql.Contains("information_schema", StringComparison.Ordinal)));
            Check(DataCalls(db).All(c => db.Calls.IndexOf(c) > position && c.Thread == isolation.Thread));
            Check(db.Trace.Count(x => x == "open") == 1, "isolation and data use one prepared connection");
            Check(!db.Calls.Any(c => c.Sql.StartsWith("SET ", StringComparison.Ordinal) &&
                c.Sql.Contains("isolation", StringComparison.OrdinalIgnoreCase)), "no isolation setting changed");
            Check(AccountSqlAdmission.Snapshot == (0,0)); ClosedRead(db);
        });
        foreach (var mode in new object?[] { "READ-UNCOMMITTED", "UNKNOWN", null, 42, "", "read-committed", "READ-COMMITTED ", true })
        foreach (var single in new[] { false, true })
        await Scenario("directory refuses unverified isolation", async () =>
        {
            var db = Fixture(1); db.DirectoryIsolation = mode; var directory = db.Directory();
            if (single) Failed(await directory.GetByIdAsync(1, default));
            else Failed(await directory.GetAllAsync(default));
            Check(db.DirectoryIsolationChecks == 1 && DataCalls(db).Count == 0);
            Check(AccountSqlAdmission.Snapshot == (0,0)); ClosedRead(db);
        });
        foreach (var shape in new[] { "empty", "multiple", "wrong-alias", "extra-column" })
        foreach (var single in new[] { false, true })
        await Scenario("directory refuses malformed isolation metadata " + shape + single, async () =>
        {
            var db = Fixture(1);
            db.DirectoryIsolationResultFault = () => shape switch
            {
                "empty" => new(),
                "multiple" => new() { FakeDb.D(("isolation", "READ-COMMITTED")), FakeDb.D(("isolation", "SERIALIZABLE")) },
                "wrong-alias" => new() { FakeDb.D(("wrong", "READ-COMMITTED")) },
                _ => new() { FakeDb.D(("isolation", "READ-COMMITTED"), ("extra", 1)) }
            };
            var directory = db.Directory();
            if (single) Failed(await directory.GetByIdAsync(1, default));
            else Failed(await directory.GetAllAsync(default));
            Check(db.DirectoryIsolationChecks == 1 && DataCalls(db).Count == 0);
            Check(AccountSqlAdmission.Snapshot == (0,0)); ClosedRead(db);
        });
        foreach (var single in new[] { false, true })
        await Scenario("directory isolation query transport failure " + single, async () =>
        {
            var db = Fixture(1); db.ThrowSqlContaining = "@@SESSION.tx_isolation";
            var directory = db.Directory();
            if (single) Failed(await directory.GetByIdAsync(1, default));
            else Failed(await directory.GetAllAsync(default));
            Check(db.Calls.Count(c => c.Sql == "SELECT @@SESSION.tx_isolation AS isolation") == 1 &&
                DataCalls(db).Count == 0);
            Check(AccountSqlAdmission.Snapshot == (0,0)); ClosedRead(db);
        });
        foreach (var single in new[] { false, true })
        await Scenario("directory isolation refusal keeps slot until cleanup " + single, async () =>
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var db = Fixture(1); db.DirectoryIsolation = "READ-UNCOMMITTED";
            db.BeforeClose = () => { entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); };
            var directory = db.Directory();
            Task<AccountReadResult> Invoke() => single ? One() : All();
            async Task<AccountReadResult> One() => await directory.GetByIdAsync(1, default);
            async Task<AccountReadResult> All() => await directory.GetAllAsync(default);
            var task = Invoke();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(!task.IsCompleted && DataCalls(db).Count == 0 && AccountSqlAdmission.Snapshot == (1,0));
            }
            finally { release.Set(); await task.WaitAsync(TimeSpan.FromSeconds(20)); }
            var r = await task;
            Check(r.Outcome == AccountReadOutcome.TechnicalFailure &&
                r is AccountResult { Account: null } or AccountListResult { Accounts: null });
            Check(AccountSqlAdmission.Snapshot == (0,0)); ClosedRead(db);
        });
    }
    private static async Task CancellationChecks()
    {
        foreach (var single in new[] { false, true })
        await Scenario("directory cancelled before admission " + single, async () =>
        {
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            var db = Fixture(1); var d = db.Directory();
            if (single) Failed(await d.GetByIdAsync(1, cancel.Token), AccountReadOutcome.Cancelled);
            else Failed(await d.GetAllAsync(cancel.Token), AccountReadOutcome.Cancelled);
            Check(db.Trace.Count == 0);
        });
        foreach (var phase in new[] { "open", "bounds", "page1", "cleanup" })
        await Scenario("directory observes cancellation " + phase, async () =>
        {
            using var cancel = new CancellationTokenSource(); var db = Fixture(101);
            if (phase == "open") db.OnOpen = cancel.Cancel;
            if (phase == "cleanup") db.BeforeClose = cancel.Cancel;
            db.OnCommand = c =>
            {
                if ((phase == "bounds" && c.Sql.Contains("MIN(id)", StringComparison.Ordinal)) ||
                    (phase == "page1" && c.Sql.Contains(PageFragment, StringComparison.Ordinal))) cancel.Cancel();
            };
            Failed(await db.Directory().GetAllAsync(cancel.Token), AccountReadOutcome.Cancelled);
            Check(phase == "cleanup" || db.DirectoryPages <= 1); ClosedRead(db);
        });
        await Scenario("directory cleanup failure has priority over cancellation", async () =>
        {
            using var cancel = new CancellationTokenSource(); var db = Fixture(1);
            db.BeforeClose = cancel.Cancel; db.FailClose = true;
            Failed(await db.Directory().GetAllAsync(cancel.Token)); ClosedRead(db);
        });
        await Scenario("directory foreign cancellation exception is technical failure", async () =>
        {
            var db = Fixture(1); db.ThrowSqlContaining = PageFragment; db.TransportException = new OperationCanceledException();
            Failed(await db.Directory().GetAllAsync(default)); ClosedRead(db);
        });
    }
    private static async Task FailureChecks()
    {
        foreach (var single in new[] { false, true })
        foreach (var phase in new[] { "open", "schema", "bounds", "reader", "command", "restore", "close", "dispose", "close-and-dispose" })
        {
            if (single && phase == "bounds") continue;
            await Scenario("directory technical and cleanup failure " + phase + single, async () =>
            {
                var db = Fixture(1);
                var match = single ? "WHERE id=@id" : PageFragment;
                switch (phase)
                {
                    case "open": db.FailOpen = true; break;
                    case "schema": db.Engine = "MyISAM"; break;
                    case "bounds": db.ThrowSqlContaining = "MIN(id)"; break;
                    case "reader": db.FailReaderDisposeContaining = match; break;
                    case "command": db.FailCommandDisposeContaining = match; break;
                    case "restore": db.FailRestore = true; break;
                    case "close": db.FailClose = true; break;
                    case "dispose": db.FailConnectionDispose = true; break;
                    case "close-and-dispose": db.FailClose = db.FailConnectionDispose = true; break;
                }
                if (single) Failed(await db.Directory().GetByIdAsync(1, default));
                else Failed(await db.Directory().GetAllAsync(default));
                ClosedRead(db);
            });
        }
        await Scenario("directory intermediate page failure discards prefix", async () =>
        {
            var db = Fixture(101);
            db.OnCommand = c => { if (c.Sql.Contains(PageFragment, StringComparison.Ordinal) && (int)c.Parameters["@after"]! == 50) throw new InvalidOperationException("synthetic-storage-secret-not-selected"); };
            var r = await db.Directory().GetAllAsync(default); Failed(r);
            Check(db.DirectoryPages == 1 && !r.ToString().Contains("synthetic-storage-secret", StringComparison.Ordinal)); ClosedRead(db);
        });
        foreach (var invalid in new[] { "checks", "charset", "mode" })
        await Scenario("directory preserves session safety guard " + invalid, async () =>
        {
            var db = Fixture(1);
            if (invalid == "checks") db.ChecksEnabled = 0;
            if (invalid == "charset") db.Charset = "latin1";
            if (invalid == "mode") db.IgnoreSettings = true;
            Failed(await db.Directory().GetAllAsync(default)); Check(DataCalls(db).Count == 0);
            // Rejected session is discarded rather than represented as a successful empty list.
            Check(db.ConnectionReleased && db.CloseAttempts == 1 && db.DisposeAttempts == 1 && db.Writes == 0);
        });
        await Scenario("directory rejects ambient transaction before connection creation", async () =>
        {
            var db = Fixture(1);
            using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
            Failed(await db.Directory().GetAllAsync(default)); Check(db.Trace.Count == 0);
        });
    }
    private static async Task ConsistencyChecks()
    {
        await Scenario("directory fixed ID ceiling excludes later higher insert", async () =>
        {
            var db = Fixture(51);
            db.DirectoryResultFault = c =>
            {
                if (c.Sql.Contains("MIN(id)", StringComparison.Ordinal)) db.DirectoryRows.Add(Row(52));
                return null;
            };
            var r = await db.Directory().GetAllAsync(default);
            Check(r.Accounts is { Count: 51 } && r.Accounts.All(x => x.Id <= 51)); ClosedRead(db);
        });
        await Scenario("directory later page observes committed profile change and deletion", async () =>
        {
            var db = Fixture(101);
            db.OnCommand = c =>
            {
                if (c.Sql.Contains(PageFragment, StringComparison.Ordinal) && (int)c.Parameters["@after"]! == 50)
                { db.DirectoryRows[50]["vollstaendiger_name"] = "Offline later version"; db.DirectoryRows[50]["account_revision"] = 10L; db.DirectoryRows[100]["geloescht_am"] = new DateTime(2026,1,3); }
            };
            var r = await db.Directory().GetAllAsync(default);
            Check(r.Outcome == AccountReadOutcome.Success && r.Accounts is { Count: 100 });
            Check(r.Accounts!.Single(x => x.Id == 51).AccountRevision == 10 && r.Accounts!.Single(x => x.Id == 51).FullName == "Offline later version");
            Check(db.DirectoryPages == 3); ClosedRead(db); // Final empty page after ceiling row disappeared.
        });
    }
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        private int timestampReads;
        internal int TimestampReads => Volatile.Read(ref timestampReads);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { Interlocked.Increment(ref timestampReads); return Interlocked.Read(ref ticks); }
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref ticks, elapsed.Ticks);
    }
    private static async Task ResourceChecks()
    {
        await Scenario("directory budget excludes admission wait", async () =>
        {
            var clock = new Clock(); var db = Fixture(1);
            var leases = new List<AccountSqlAdmission.Lease>();
            Task<AccountListResult>? pending = null;
            try
            {
                for (var i = 0; i < 4; i++)
                {
                    var lease = await AccountSqlAdmission.AcquireAsync(default);
                    Check(lease != null); leases.Add(lease!);
                }
                pending = db.Directory(clock).GetAllAsync(default);
                Check(AccountSqlAdmission.Snapshot == (4,1) && !pending.IsCompleted && db.Trace.Count == 0);
                clock.Advance(TimeSpan.FromMinutes(2));
                Check(clock.TimestampReads == 0 && !pending.IsCompleted && db.Trace.Count == 0,
                    "worker clock has not started during admission wait");
            }
            finally
            {
                foreach (var lease in leases) lease.Dispose();
                if (pending != null) await pending.WaitAsync(TimeSpan.FromSeconds(20));
            }
            Check(pending != null);
            var result = await pending!;
            Check(result.Outcome == AccountReadOutcome.Success && result.Accounts is { Count: 1 },
                "more than 30 seconds of synthetic queue time does not consume worker budget");
            Check(clock.TimestampReads > 0 && AccountSqlAdmission.Snapshot == (0,0)); ClosedRead(db);
        });
        foreach (var count in new[] { 10000, 10001 })
        await Scenario("directory bounded account count " + count, async () =>
        {
            var db = Fixture(count); var r = await db.Directory().GetAllAsync(default);
            if (count == 10000) Check(r.Accounts is { Count: 10000 } && r.Outcome == AccountReadOutcome.Success);
            else Failed(r);
            Check(db.DirectoryPages <= 201); ClosedRead(db);
        });
        foreach (var phase in new[] { "open", "isolation", "page1", "cleanup" })
        await Scenario("directory cooperative time budget " + phase, async () =>
        {
            var clock = new Clock(); var db = Fixture(101);
            if (phase == "open") db.OnOpen = () => clock.Advance(TimeSpan.FromSeconds(30));
            if (phase == "cleanup") db.BeforeClose = () => clock.Advance(TimeSpan.FromSeconds(30));
            db.OnCommand = c => { if ((phase == "page1" && c.Sql.Contains(PageFragment, StringComparison.Ordinal)) ||
                (phase == "isolation" && c.Sql == "SELECT @@SESSION.tx_isolation AS isolation")) clock.Advance(TimeSpan.FromSeconds(30)); };
            Failed(await db.Directory(clock).GetAllAsync(default)); Check(phase == "cleanup" || db.DirectoryPages <= 1); ClosedRead(db);
        });
    }
    private static async Task AdmissionChecks()
    {
        await Scenario("directory shares store admission overload and cancellation", async () =>
        {
            using var release = new ManualResetEventSlim(); using var cancel = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stores = new List<(FakeDb Db, Task<UserWriteResult> Job)>();
            var readers = new List<(FakeDb Db, int Id, Task<AccountResult> Job)>();
            FakeDb? queuedDb = null; Task<AccountListResult>? queued = null; var started = 0;
            try
            {
                for (var i = 0; i < 4; i++)
                {
                    var db = new FakeDb { OnOpen = () => { if (Interlocked.Increment(ref started) == 4) entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException(); } };
                    stores.Add((db, db.Store().UpdateProfileAsync(Stamp, Profile)));
                }
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                queuedDb = Fixture(1); queued = queuedDb.Directory().GetAllAsync(cancel.Token);
                Check(AccountSqlAdmission.Snapshot == (4, 1) && queuedDb.Trace.Count == 0);
                for (var i = 1; i < 16; i++)
                {
                    var db = Fixture(1); var id = 100 + i; db.DirectoryRows[0]["id"] = id;
                    readers.Add((db, id, db.Directory().GetByIdAsync(id, default)));
                }
                Check(AccountSqlAdmission.Snapshot == (4, 16));
                var overflow = Fixture(1); Failed(await overflow.Directory().GetAllAsync(default)); Check(overflow.Trace.Count == 0);
                cancel.Cancel(); Failed(await queued, AccountReadOutcome.Cancelled);
                Check(queuedDb.Trace.Count == 0 && AccountSqlAdmission.Snapshot == (4, 15));
            }
            finally
            {
                release.Set();
                var participants = stores.Select(x => (Task)x.Job).Concat(readers.Select(x => (Task)x.Job));
                if (queued != null) participants = participants.Append(queued);
                await Task.WhenAll(participants).WaitAsync(TimeSpan.FromSeconds(30));
            }
            foreach (var item in stores)
            {
                Check((await item.Job).Outcome == StoreOutcome.Success, "every resumed Store operation succeeded");
                Closed(item.Db);
            }
            foreach (var item in readers)
            {
                var r = await item.Job;
                Check(r.Outcome == AccountReadOutcome.Success && r.Account?.Id == item.Id,
                    "every resumed Directory request succeeded with its own ID");
                ClosedRead(item.Db);
            }
            Check(queued != null && queuedDb != null);
            Failed(await queued!, AccountReadOutcome.Cancelled);
            Check(queuedDb!.Trace.Count == 0 && queuedDb.CloseAttempts == 0 && queuedDb.DisposeAttempts == 0);
            Check(AccountSqlAdmission.Snapshot == (0, 0));
        });
        await Scenario("directory retains slot and waits for real cleanup on cancellation", async () =>
        {
            using var release = new ManualResetEventSlim(); using var cancel = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var db = Fixture(1); db.BeforeClose = () => { entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); };
            var task = db.Directory().GetAllAsync(cancel.Token);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); cancel.Cancel();
                Check(!task.IsCompleted && AccountSqlAdmission.Snapshot == (1,0));
            }
            finally { release.Set(); await task.WaitAsync(TimeSpan.FromSeconds(20)); }
            Failed(await task, AccountReadOutcome.Cancelled); Check(AccountSqlAdmission.Snapshot == (0,0)); ClosedRead(db);
        });
    }
    private static async Task ExecutionChecks()
    {
        await Scenario("directory SQL executes outside the calling thread", async () =>
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var db = Fixture(1); var caller = 0; AccountListResult? result = null; Exception? error = null;
            db.OnOpen = () => { entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); };
            var thread = new Thread(() =>
            {
                caller = Environment.CurrentManagedThreadId;
                try { result = db.Directory().GetAllAsync(default).GetAwaiter().GetResult(); }
                catch (Exception caught) { error = caught; }
            }) { IsBackground = true };
            thread.Start();
            try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { release.Set(); Check(thread.Join(TimeSpan.FromSeconds(20)), "directory caller and worker joined"); }
            Check(error == null && result?.Outcome == AccountReadOutcome.Success);
            Check(db.Calls.All(c => c.Thread != caller)); ClosedRead(db);
        });
        foreach (var fault in new[] { "wildcard", "secret-column", "literal-id", "wrong-type", "cursor" })
        await Scenario("directory FakeDb refuses unapproved query " + fault, async () =>
        {
            var db = Fixture(1); _ = db.Directory();
            var s = AccountStoreSession.Open(() => db, c => c.Open());
            try
            {
                s.Read("SELECT @@SESSION.tx_isolation AS isolation");
                var projection = string.Join(", ", FakeDb.DirectoryColumns);
                var query = "SELECT " + projection + " FROM benutzer WHERE id=@id AND geloescht_am IS NULL";
                var args = new[] { ("@id", DbType.Int32, (object?)1) };
                if (fault == "wildcard") query = "SELECT * FROM benutzer";
                if (fault == "secret-column") query = query.Replace("id, benutzername", "id, passwort, benutzername", StringComparison.Ordinal);
                if (fault == "literal-id") query = query.Replace("id=@id", "id=1", StringComparison.Ordinal);
                if (fault == "wrong-type") args = new[] { ("@id", DbType.String, (object?)"1") };
                if (fault == "cursor")
                {
                    s.Read("SELECT MIN(id) AS first_id, MAX(id) AS last_id FROM benutzer WHERE geloescht_am IS NULL");
                    query = "SELECT " + projection + " FROM benutzer WHERE geloescht_am IS NULL AND id>@after AND id<=@ceiling ORDER BY id LIMIT @take";
                    args = new[] { ("@after", DbType.Int32, (object?)1), ("@ceiling", DbType.Int32, (object?)1), ("@take", DbType.Int32, (object?)50) };
                }
                var rejected = await Error(() => { s.Read(query, args); return Task.CompletedTask; });
                Check(rejected is InvalidOperationException);
            }
            finally { Check(!s.Close() && db.ConnectionReleased && db.Writes == 0); }
        });
    }
    private static void ModelChecks()
    {
        Scenario("directory result and model cannot expose credentials", () =>
        {
            var properties = typeof(AccountSummary).GetProperties(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly);
            Check(properties.Select(p => p.Name).Order().SequenceEqual(new[] { "Id", "UserName", "FullName", "Role", "Status", "DateAdded", "DateDeleted", "CredentialRevision", "AccountRevision", "Stamp" }.Order()));
            Check(properties.All(p => p.SetMethod == null && p.PropertyType != typeof(AuthenticationSnapshot)));
            Check((AccountReadOutcome)0 == AccountReadOutcome.Unknown);
            var summary = new AccountSummary(1,"Synthetic","Private synthetic name",StaffRole.Admin,StaffStatus.Active,null,null,0,long.MaxValue);
            var source = new List<AccountSummary> { summary }; var result = AccountListResult.Success(source); source.Clear();
            Check(result.Accounts is { Count: 1 } && !summary.ToString().Contains(summary.FullName, StringComparison.Ordinal));
            var rejected = false; try { ((IList<AccountSummary>)result.Accounts!).Clear(); } catch (NotSupportedException) { rejected = true; }
            Check(rejected);
            foreach (var bad in new[] { AccountReadOutcome.Unknown, AccountReadOutcome.Success, AccountReadOutcome.NotFound, AccountReadOutcome.InvalidRequest, (AccountReadOutcome)999 })
            { rejected = false; try { AccountListResult.Failure(bad); } catch (ArgumentOutOfRangeException) { rejected = true; } Check(rejected); }
            foreach (var bad in new[] { AccountReadOutcome.Unknown, AccountReadOutcome.Success, (AccountReadOutcome)999 })
            { rejected = false; try { AccountResult.Failure(bad); } catch (ArgumentOutOfRangeException) { rejected = true; } Check(rejected); }
            Check(typeof(AccountListResult).GetConstructors(BindingFlags.Public|BindingFlags.Instance|BindingFlags.NonPublic).All(c => c.IsPrivate));
            Check(typeof(AccountResult).GetConstructors(BindingFlags.Public|BindingFlags.Instance|BindingFlags.NonPublic).All(c => c.IsPrivate));
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();
    }
}