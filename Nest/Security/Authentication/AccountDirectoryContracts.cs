namespace Nest.Security.Authentication;

// Unknown/default is never success. NotFound applies only to GetById; an empty list is Success.
internal enum AccountReadOutcome
{
    Unknown = 0, Success = 1, NotFound = 2, Cancelled = 3, TechnicalFailure = 4, InvalidRequest = 5
}
internal interface IAccountDirectory
{
    // Nondeleted accounts, including inactive ones. Ordered by ID. No credential data.
    // NOT a transactionally consistent snapshot: each page observes its own committed state.
    // Inserted IDs above the initial ceiling are excluded; concurrent updates/deletions and
    // inserts below that ceiling may affect later pages. Every edit must use its read Stamp.
    // Both methods use a cooperative 30-second read budget starting INSIDE the worker.
    // Waiting for AccountSqlAdmission and Task.Run scheduling delay are excluded.
    // Session opening/preparation, isolation verification and data reads are included.
    // Cleanup elapsed time is checked before returning Success/NotFound; synchronous
    // commands and cleanup are never forcibly interrupted. This is NOT a maximum
    // duration guarantee for the entire call.
    // Cancellation, overload, resource limits, read/validation/cleanup errors return NO partial list.
    Task<AccountListResult> GetAllAsync(CancellationToken cancellationToken);
    // Missing and soft-deleted accounts both produce NotFound. Invalid/nonpositive IDs are InvalidRequest.
    Task<AccountResult> GetByIdAsync(int id, CancellationToken cancellationToken);
}
internal sealed class AccountSummary
{
    internal AccountSummary(int id, string userName, string fullName, StaffRole role, StaffStatus status,
        DateTime? dateAdded, DateTime? dateDeleted, long credentialRevision, long accountRevision)
    {
        if (id <= 0 || userName is null || fullName is null || !AccountRules.RoleAllowed(role) ||
            !AccountRules.StatusAllowed(status) || credentialRevision < 0 || accountRevision < 0)
            throw new ArgumentException("Invalid account summary.");
        Id = id; UserName = userName; FullName = fullName; Role = role; Status = status;
        DateAdded = dateAdded; DateDeleted = dateDeleted;
        CredentialRevision = credentialRevision; AccountRevision = accountRevision;
    }
    internal int Id { get; }
    internal string UserName { get; }
    internal string FullName { get; }
    internal StaffRole Role { get; }
    internal StaffStatus Status { get; }
    internal DateTime? DateAdded { get; }
    internal DateTime? DateDeleted { get; }
    internal long CredentialRevision { get; }
    internal long AccountRevision { get; }
    internal AccountStamp Stamp => new(Id, CredentialRevision, AccountRevision);
    public override string ToString() => "AccountSummary [redacted]";
}
internal abstract class AccountReadResult
{
    private protected AccountReadResult(AccountReadOutcome outcome) { Outcome = outcome; }
    internal AccountReadOutcome Outcome { get; }
}
internal sealed class AccountListResult : AccountReadResult
{
    private AccountListResult(AccountReadOutcome outcome, IReadOnlyList<AccountSummary>? accounts = null) : base(outcome)
    { Accounts = accounts; }
    internal IReadOnlyList<AccountSummary>? Accounts { get; }
    internal static AccountListResult Success(IEnumerable<AccountSummary> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var copy = accounts.ToArray();
        if (copy.Any(x => x is null)) throw new ArgumentException("Invalid account list.");
        return new(AccountReadOutcome.Success, Array.AsReadOnly(copy));
    }
    internal static AccountListResult Failure(AccountReadOutcome outcome) => outcome switch
    {
        AccountReadOutcome.Cancelled or AccountReadOutcome.TechnicalFailure => new(outcome),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };
    public override string ToString() => "AccountListResult [" + Outcome + "]";
}
internal sealed class AccountResult : AccountReadResult
{
    private AccountResult(AccountReadOutcome outcome, AccountSummary? account = null) : base(outcome) { Account = account; }
    internal AccountSummary? Account { get; }
    internal static AccountResult Success(AccountSummary account)
    { ArgumentNullException.ThrowIfNull(account); return new(AccountReadOutcome.Success, account); }
    internal static AccountResult Failure(AccountReadOutcome outcome) => outcome switch
    {
        AccountReadOutcome.NotFound or AccountReadOutcome.Cancelled or AccountReadOutcome.TechnicalFailure or
            AccountReadOutcome.InvalidRequest => new(outcome),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };
    public override string ToString() => "AccountResult [" + Outcome + "]";
}