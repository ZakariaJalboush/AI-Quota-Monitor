using System.IO;
using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Loads and saves account metadata. The file contains no secrets.
/// Every account is validated again on load, so a hand-edited file cannot smuggle in
/// path traversal, duplicate identities, or a forged "verified" state.
/// </summary>
public sealed class AccountStore
{
    private readonly string _filePath;

    public AccountStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Account file path is required.", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath);
    }

    public IReadOnlyList<Account> Load()
    {
        if (!File.Exists(_filePath))
        {
            return Array.Empty<Account>();
        }

        var accounts = AtomicJsonFile.Read<List<Account>>(_filePath);
        ValidateSet(accounts);
        return accounts.ToArray();
    }

    public void Save(IReadOnlyList<Account> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);

        var copy = accounts.ToList();
        ValidateSet(copy);
        AtomicJsonFile.Write(_filePath, copy);
    }

    /// <summary>
    /// Applies a read-modify-write mutation while holding the file lock, so two concurrent
    /// mutations cannot lose each other's changes. The callback must be pure with respect to
    /// the store; validation and the atomic write happen inside the same lock.
    /// </summary>
    public IReadOnlyList<Account> Update(Func<IReadOnlyList<Account>, IReadOnlyList<Account>> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        return AtomicJsonFile.WithLock(_filePath, () =>
        {
            var current = Load();
            var updated = mutation(current)
                ?? throw new InvalidOperationException("The account update returned no list.");

            var copy = updated.ToList();
            ValidateSet(copy);
            AtomicJsonFile.Write(_filePath, copy);

            return (IReadOnlyList<Account>)copy.ToArray();
        });
    }

    private static void ValidateSet(IReadOnlyList<Account> accounts)
    {
        var ids = new HashSet<Guid>();
        var profiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fingerprints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var account in accounts)
        {
            if (account is null)
            {
                throw new InvalidDataException("Account metadata contained an empty entry.");
            }

            try
            {
                account.Validate();
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException("Account metadata failed validation.", ex);
            }

            if (!ids.Add(account.Id))
            {
                throw new InvalidDataException("Duplicate account id.");
            }

            if (!profiles.Add(account.ProviderId + "|" + account.ProfileDirectoryName))
            {
                throw new InvalidDataException("Duplicate profile directory for a provider.");
            }

            if (account.IdentityFingerprint is not null
                && !fingerprints.Add(account.ProviderId + "|" + account.IdentityFingerprint))
            {
                throw new InvalidDataException("Duplicate identity fingerprint for a provider.");
            }
        }
    }
}
