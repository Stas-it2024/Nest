using Nest.Security.Authentication;

namespace Nest.ViewModels.Admin;

// Confirmed immutable projection only. Editing always happens in a separate ViewModel draft.
internal sealed class StaffAccountRow
{
    internal StaffAccountRow(AccountSummary account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.DateDeleted != null) throw new ArgumentException("Deleted account is not a directory row.");
        Stamp = account.Stamp; UserName = account.UserName; FullName = account.FullName;
        Role = account.Role == StaffRole.Admin ? "Admin" : "Rezeptionist";
        Status = account.Status == StaffStatus.Active ? "Aktiv" : "Inaktiv";
        DateAdded = account.DateAdded;
    }
    public int Id => Stamp.UserId;
    public AccountStamp Stamp { get; }
    public string UserName { get; }
    public string FullName { get; }
    public string Role { get; }
    public string Status { get; }
    public DateTime? DateAdded { get; }
    public override string ToString() => "StaffAccountRow [redacted]";
}
