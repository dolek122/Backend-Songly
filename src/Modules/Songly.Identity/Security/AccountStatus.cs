namespace Songly.Identity.Security;

/// <summary>The state of an account that authorization needs: administrator, suspended.</summary>
internal sealed record AccountStatus(bool IsAdmin, bool IsSuspended);
