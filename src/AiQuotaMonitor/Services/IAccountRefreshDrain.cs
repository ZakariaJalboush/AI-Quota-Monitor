namespace AiQuotaMonitor.Services;

/// <summary>
/// Coordinates one account removal with refresh activity. The lifecycle service reserves the
/// account before persisting <c>RemovalPending</c>, so no new automatic or manual refresh can
/// start while the removal is being saved. If persistence fails, the reservation is released
/// and the account keeps its previous refresh state.
///
/// <see cref="DrainAsync"/> removes scheduler and cache state, cancels any in-flight read, and
/// waits for that read before the caller deletes app-owned profile data. Implementations must
/// never start a provider read, open a browser, or touch another account.
/// </summary>
public interface IAccountRefreshDrain
{
    /// <summary>
    /// Reserves one account for removal. Returns <see langword="false"/> when another removal
    /// already owns the reservation. Reserving does not cancel an in-flight read; that is
    /// <see cref="DrainAsync"/>'s job after <c>RemovalPending</c> is persisted.
    /// </summary>
    bool TryReserveRemoval(Guid accountId);

    /// <summary>
    /// Releases a removal reservation after persistence failed or the removal ended. Refreshes
    /// become eligible again only when the persisted account state also allows them.
    /// </summary>
    void ReleaseRemovalReservation(Guid accountId);

    /// <summary>
    /// Drops scheduler state and the cached snapshot, cancels the account's in-flight read, and
    /// waits for it to finish. The caller must reserve the account first. Cancellation of the
    /// supplied token stops the wait; it does not prove that a non-cooperative child process has
    /// exited, so the caller must preserve the profile directory for a safe retry.
    /// </summary>
    Task<bool> DrainAsync(Guid accountId, CancellationToken cancellationToken);
}
