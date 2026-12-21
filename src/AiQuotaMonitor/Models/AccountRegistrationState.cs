namespace AiQuotaMonitor.Models;

/// <summary>
/// Where one local account stands in the link flow. Only <see cref="Active"/> accounts are
/// eligible for automatic quota refresh. The first member is intentionally <see cref="Active"/>
/// so account files written before this property existed keep their previous meaning.
/// </summary>
public enum AccountRegistrationState
{
    Active = 0,
    PendingAuthentication = 1,
    PendingVerification = 2,
    RemovalPending = 3
}
