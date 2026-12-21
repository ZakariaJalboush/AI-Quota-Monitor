using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class AccountStoreTests
{
    [Fact]
    public void Load_MissingFile_ReturnsEmpty()
    {
        using var temp = new TempDirectory();
        var store = new AccountStore(temp.File("accounts.json"));

        Assert.Empty(store.Load());
    }

    [Fact]
    public void SaveThenLoad_RoundTripsAllFields()
    {
        using var temp = new TempDirectory();
        var store = new AccountStore(temp.File("accounts.json"));
        var account = TestAccounts.Create();

        store.Save(new[] { account });
        var loaded = Assert.Single(store.Load());

        Assert.Equal(account.Id, loaded.Id);
        Assert.Equal(account.DisplayName, loaded.DisplayName);
        Assert.Equal(account.ProviderId, loaded.ProviderId);
        Assert.Equal(account.ProfileDirectoryName, loaded.ProfileDirectoryName);
        Assert.Equal(account.IdentityFingerprint, loaded.IdentityFingerprint);
        Assert.Equal(AccountIdentityState.Verified, loaded.IdentityState);
        Assert.Equal(account.RegistrationState, loaded.RegistrationState);
        Assert.Equal(account.CreatedUtc, loaded.CreatedUtc);
        Assert.Equal(account.LastVerifiedUtc, loaded.LastVerifiedUtc);
        Assert.True(loaded.IsEnabled);
    }

    [Fact]
    public void Save_CreatesMissingDirectoryAndLeavesNoTempFiles()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "nested", "deeper", "accounts.json");
        var store = new AccountStore(path);

        store.Save(new[] { TestAccounts.Create() });

        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void Load_CorruptJson_ThrowsAndDoesNotModifyFile()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        File.WriteAllText(path, "{ this is not json");
        var store = new AccountStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Equal("{ this is not json", File.ReadAllText(path));
    }

    [Fact]
    public void Load_OversizedFile_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        File.WriteAllText(path, new string(' ', 1024 * 1024 + 1));
        var store = new AccountStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Fact]
    public void Load_DuplicateIds_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        var first = TestAccounts.Create();
        var second = TestAccounts.Create(
            profileDirectoryName: "fedcba9876543210fedcba9876543210",
            fingerprint: TestFingerprints.B);
        File.WriteAllText(path, TestJson.Serialize(new[] { first, second }));
        var store = new AccountStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Fact]
    public void Load_DuplicateProfileDirectories_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        var first = TestAccounts.Create(id: Guid.Parse("00000001-0000-0000-0000-000000000001"));
        var second = TestAccounts.Create(
            id: Guid.Parse("00000002-0000-0000-0000-000000000002"),
            fingerprint: TestFingerprints.B);
        File.WriteAllText(path, TestJson.Serialize(new[] { first, second }));
        var store = new AccountStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Fact]
    public void Load_DuplicateIdentityFingerprints_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        var first = TestAccounts.Create(id: Guid.Parse("00000001-0000-0000-0000-000000000001"));
        var second = TestAccounts.Create(
            id: Guid.Parse("00000002-0000-0000-0000-000000000002"),
            profileDirectoryName: "fedcba9876543210fedcba9876543210");
        File.WriteAllText(path, TestJson.Serialize(new[] { first, second }));
        var store = new AccountStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Fact]
    public void Load_RejectsPathTraversalProfileName()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        File.WriteAllText(path, """
            [
              {
                "id": "11111111-1111-1111-1111-111111111111",
                "displayName": "Bad",
                "providerId": "antigravity",
                "profileDirectoryName": "..\\evil",
                "identityState": "unverified",
                "createdUtc": "2026-12-13T15:00:00+00:00",
                "isEnabled": true
              }
            ]
            """);
        var store = new AccountStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Fact]
    public void Save_RejectsVerifiedAccountWithoutFingerprint()
    {
        using var temp = new TempDirectory();
        var store = new AccountStore(temp.File("accounts.json"));
        var account = TestAccounts.Create(
            fingerprint: null,
            identityState: AccountIdentityState.Verified);

        Assert.Throws<InvalidDataException>(() => store.Save(new[] { account }));
    }

    [Fact]
    public void Save_InvalidSet_LeavesExistingFileIntact()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        var store = new AccountStore(path);
        store.Save(new[] { TestAccounts.Create() });
        var before = File.ReadAllText(path);

        var invalid = TestAccounts.Create(
            fingerprint: null,
            identityState: AccountIdentityState.Verified);

        Assert.Throws<InvalidDataException>(() => store.Save(new[] { invalid }));
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void Load_EmptyArray_ReturnsEmpty()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        File.WriteAllText(path, "[]");
        var store = new AccountStore(path);

        Assert.Empty(store.Load());
    }

    [Fact]
    public void Load_NullEntry_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        File.WriteAllText(path, "[null]");
        var store = new AccountStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Fact]
    public async Task ConcurrentReadsAndWrites_AlwaysYieldAValidFile()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        var store = new AccountStore(path);
        store.Save(new[] { TestAccounts.Create() });

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                store.Save(new[] { TestAccounts.Create() });
            }
        });

        var reader = Task.Run(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                Assert.Single(store.Load());
            }
        });

        await Task.WhenAll(writer, reader);
    }

    [Fact]
    public async Task ConcurrentUpdates_DoNotLoseAccounts()
    {
        using var temp = new TempDirectory();
        var store = new AccountStore(temp.File("accounts.json"));
        var existing = TestAccounts.Create(id: Guid.Parse("10000000-0000-0000-0000-000000000000"));
        store.Save(new[] { existing });

        var updates = Enumerable.Range(1, 24).Select(number => Task.Run(() =>
            store.Update(current => current
                .Append(TestAccounts.CreateSecondary(
                    Guid.Parse($"{number:x8}-0000-0000-0000-000000000000"),
                    number))
                .ToArray())));

        await Task.WhenAll(updates);

        var loaded = store.Load();

        Assert.Equal(25, loaded.Count);
        Assert.Contains(loaded, account => account.Id == existing.Id);
        Assert.Equal(25, loaded.Select(account => account.Id).Distinct().Count());
    }

    [Fact]
    public void Load_UnverifiedAccountWithoutFingerprint_IsAllowed()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        var account = TestAccounts.Create(
            fingerprint: null,
            identityState: AccountIdentityState.Unverified);
        File.WriteAllText(path, TestJson.Serialize(new[] { account }));
        var store = new AccountStore(path);

        var loaded = Assert.Single(store.Load());
        Assert.Null(loaded.IdentityFingerprint);
        Assert.Equal(AccountIdentityState.Unverified, loaded.IdentityState);
    }

    [Fact]
    public void Load_LegacyAccountWithoutRegistrationState_DefaultsToActive()
    {
        using var temp = new TempDirectory();
        var path = temp.File("accounts.json");
        File.WriteAllText(path, """
            [
              {
                "id": "11111111-1111-1111-1111-111111111111",
                "displayName": "Legacy account",
                "providerId": "antigravity",
                "profileDirectoryName": "0123456789abcdef0123456789abcdef",
                "identityFingerprint": "1111111111111111111111111111111111111111111111111111111111111111",
                "identityState": "verified",
                "createdUtc": "2026-12-13T15:00:00+00:00",
                "lastVerifiedUtc": "2026-12-13T15:54:00+00:00",
                "isEnabled": true
              }
            ]
            """);
        var store = new AccountStore(path);

        var loaded = Assert.Single(store.Load());

        Assert.Equal(AccountRegistrationState.Active, loaded.RegistrationState);
        Assert.Equal(AccountIdentityState.Verified, loaded.IdentityState);
        Assert.True(loaded.IsEnabled);
    }
}
