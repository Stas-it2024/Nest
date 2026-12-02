using System.Data;
using Nest.Data.Authentication;

namespace AccountStoreTests;

// Limited query fixture, not an alternative repository. It validates the actual commands,
// parameter sets/types, session state and cursor sequence BEFORE selecting synthetic rows.
internal sealed partial class FakeDb
{
    internal readonly List<Dictionary<string, object?>> DirectoryRows = new();
    internal bool DirectoryMode;
    internal object? DirectoryIsolation = "REPEATABLE-READ";
    internal int DirectoryIsolationChecks;
    internal Func<List<Dictionary<string, object?>>>? DirectoryIsolationResultFault;
    internal int DirectoryPages;
    internal Func<Call, List<Dictionary<string, object?>>?>? DirectoryResultFault;
    private int directoryAfter, directoryCeiling;
    private bool directoryBound;
    internal static readonly string[] DirectoryColumns =
    {
        "id", "benutzername", "vollstaendiger_name", "rolle", "status",
        "hinzugefuegt_am", "geloescht_am", "credential_revision", "account_revision"
    };
    internal SqlAccountDirectory Directory(TimeProvider? clock = null)
    {
        DirectoryMode = true;
        return new(() => AccountStoreSession.Open(() => this, c => c.Open()), clock);
    }
    private static void DirectoryRequire(bool condition)
    { if (!condition) throw new InvalidOperationException("Directory fake rejected an unexpected command."); }
    private List<Dictionary<string, object?>> ReadDirectoryIsolation(Call call)
    {
        DirectoryRequire(State == ConnectionState.Open && !call.InTransaction &&
            call.Parameters.Count == 0 && call.Timeout == 10 &&
            Mode.Split(',').Contains("STRICT_ALL_TABLES", StringComparer.Ordinal) &&
            ChecksEnabled == 1 && RowWait == 5 && MetadataWait == 5 &&
            Calls.Count(c => c.Sql.Contains("information_schema", StringComparison.Ordinal)) == 4 &&
            !Calls.Any(c => c.Sql.Contains("FROM benutzer", StringComparison.Ordinal)));
        DirectoryIsolationChecks++;
        // Deliberately return unsafe/malformed modes too: only production may reject them.
        // Otherwise the fake itself could hide a missing production allowlist.
        return DirectoryIsolationResultFault?.Invoke() ?? new() { D(("isolation", DirectoryIsolation)) };
    }
    private List<Dictionary<string, object?>> ReadDirectory(Call call)
    {
        DirectoryRequire(!call.InTransaction && State == ConnectionState.Open &&
            Mode.Split(',').Contains("STRICT_ALL_TABLES", StringComparer.Ordinal) && ChecksEnabled == 1 &&
            RowWait == 5 && MetadataWait == 5 && InTransaction == 0);
        DirectoryRequire(Calls.Count(c => c.Sql.Contains("information_schema", StringComparison.Ordinal)) == 4);
        DirectoryRequire(call.Timeout == 10 && !Trace.Contains("begin") && DirectoryIsolationChecks == 1);
        var table = DirectoryRows.Where(r => r["geloescht_am"] == null).ToArray();
        List<Dictionary<string, object?>> result;
        if (call.Sql == "SELECT MIN(id) AS first_id, MAX(id) AS last_id FROM benutzer WHERE geloescht_am IS NULL")
        {
            DirectoryRequire(!directoryBound && DirectoryPages == 0 && call.Parameters.Count == 0);
            directoryBound = true; directoryAfter = 0;
            directoryCeiling = table.Length == 0 ? 0 : table.Max(r => (int)r["id"]!);
            result = new() { D(("first_id", table.Length == 0 ? null : table.Min(r => (int)r["id"]!)),
                ("last_id", table.Length == 0 ? null : directoryCeiling)) };
        }
        else
        {
            var split = call.Sql.Split(" FROM ", StringSplitOptions.None);
            DirectoryRequire(split.Length == 2 && split[0].StartsWith("SELECT ", StringComparison.Ordinal) &&
                split[0][7..].Split(", ").SequenceEqual(DirectoryColumns));
            IEnumerable<Dictionary<string, object?>> selected;
            if (split[1] == "benutzer WHERE id=@id AND geloescht_am IS NULL")
            {
                DirectoryRequire(!directoryBound && call.Parameters.Count == 1 &&
                    call.Types["@id"] == DbType.Int32 && call.Parameters["@id"] is int id && id > 0);
                selected = table.Where(r => (int)r["id"]! == (int)call.Parameters["@id"]!);
            }
            else
            {
                DirectoryRequire(split[1] == "benutzer WHERE geloescht_am IS NULL AND id>@after AND id<=@ceiling ORDER BY id LIMIT @take");
                DirectoryRequire(directoryBound && call.Parameters.Keys.Order().SequenceEqual(new[] { "@after", "@ceiling", "@take" }) &&
                    call.Types.Values.All(t => t == DbType.Int32) && (int)call.Parameters["@take"]! == 50 &&
                    (int)call.Parameters["@after"]! == directoryAfter && (int)call.Parameters["@ceiling"]! == directoryCeiling);
                selected = table.Where(r => (int)r["id"]! > directoryAfter && (int)r["id"]! <= directoryCeiling)
                    .OrderBy(r => (int)r["id"]!).Take((int)call.Parameters["@take"]!);
                DirectoryPages++;
            }
            // Project explicit columns only. Synthetic secret fields present in storage cannot leak.
            result = selected.Select(r => DirectoryColumns.ToDictionary(k => k, k => r[k], StringComparer.Ordinal)).ToList();
            if (directoryBound && result.Count > 0) directoryAfter = (int)result[^1]["id"]!;
        }
        return DirectoryResultFault?.Invoke(call) ?? result;
    }
}