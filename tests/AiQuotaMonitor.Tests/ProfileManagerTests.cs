using System.Security.AccessControl;
using System.Security.Principal;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class ProfileManagerTests
{
    private const string ProfileA = "0123456789abcdef0123456789abcdef";
    private const string ProfileB = "fedcba9876543210fedcba9876543210";

    [Fact]
    public void EnsureProfileDirectory_CreatesRestrictedIsolatedDirectory()
    {
        using var temp = new TempDirectory();
        var manager = new ProfileManager(Path.Combine(temp.Path, "profiles"));
        var account = TestAccounts.Create(profileDirectoryName: ProfileA);

        var profile = manager.EnsureProfileDirectory(account);

        Assert.True(Directory.Exists(profile.DirectoryPath));
        Assert.Equal(account.Id, profile.AccountId);
        Assert.Equal(account.ProviderId, profile.ProviderId);
        Assert.Equal(ProfileA, profile.DirectoryName);
        Assert.Equal(
            manager.RootDirectory,
            Path.GetDirectoryName(profile.DirectoryPath),
            StringComparer.OrdinalIgnoreCase);

        var user = WindowsIdentity.GetCurrent().User!;
        AssertRestricted(manager.RootDirectory, user);
        AssertRestricted(profile.DirectoryPath, user);
    }

    [Fact]
    public void EnsureProfileDirectory_IsIdempotent()
    {
        using var temp = new TempDirectory();
        var manager = new ProfileManager(Path.Combine(temp.Path, "profiles"));
        var account = TestAccounts.Create(profileDirectoryName: ProfileA);

        var first = manager.EnsureProfileDirectory(account);
        var second = manager.EnsureProfileDirectory(account);

        Assert.Equal(first.DirectoryPath, second.DirectoryPath);
        Assert.True(Directory.Exists(second.DirectoryPath));
    }

    [Fact]
    public void GetProfilePath_RejectsPathTraversalNames()
    {
        using var temp = new TempDirectory();
        var manager = new ProfileManager(Path.Combine(temp.Path, "profiles"));
        var account = TestAccounts.Create(profileDirectoryName: "..\\evil");

        Assert.Throws<ArgumentException>(() => manager.GetProfilePath(account));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "profiles")));
    }

    [Fact]
    public void GetProfilePath_RejectsNestedAndAbsoluteNames()
    {
        using var temp = new TempDirectory();
        var manager = new ProfileManager(Path.Combine(temp.Path, "profiles"));

        foreach (var name in new[]
                 {
                     "0123456789abcdef0123456789abcdef/child",
                     "0123456789ABCDEF0123456789ABCDEF",
                     "C:\\Windows",
                     "0123456789abcdef"
                 })
        {
            var account = TestAccounts.Create(profileDirectoryName: name);
            Assert.Throws<ArgumentException>(() => manager.GetProfilePath(account));
        }
    }

    [Fact]
    public void OpenProfileDirectory_MissingProfile_ThrowsProfileNotFound()
    {
        using var temp = new TempDirectory();
        var manager = new ProfileManager(Path.Combine(temp.Path, "profiles"));
        var account = TestAccounts.Create(profileDirectoryName: ProfileA);

        Assert.Throws<ProfileNotFoundException>(() => manager.OpenProfileDirectory(account));
    }

    [Fact]
    public void OpenProfileDirectory_UnprotectedProfile_Throws()
    {
        using var temp = new TempDirectory();
        var manager = new ProfileManager(Path.Combine(temp.Path, "profiles"));
        var account = TestAccounts.Create(profileDirectoryName: ProfileA);
        var profile = manager.EnsureProfileDirectory(account);

        Directory.Delete(profile.DirectoryPath, recursive: true);
        Directory.CreateDirectory(profile.DirectoryPath);

        Assert.Throws<ProfilePathException>(() => manager.OpenProfileDirectory(account));
    }

    [Fact]
    public void DeleteProfileDirectory_RemovesOnlyTheOwnedProfile()
    {
        using var temp = new TempDirectory();
        var manager = new ProfileManager(Path.Combine(temp.Path, "profiles"));
        var first = manager.EnsureProfileDirectory(
            TestAccounts.Create(profileDirectoryName: ProfileA));
        var second = manager.EnsureProfileDirectory(
            TestAccounts.Create(
                id: Guid.Parse("22222222-2222-2222-2222-222222222222"),
                profileDirectoryName: ProfileB,
                fingerprint: TestFingerprints.B));

        var externalSession = temp.File("external-ide-session.marker");
        File.WriteAllText(externalSession, "synthetic external session");

        Assert.True(manager.DeleteProfileDirectory(
            TestAccounts.Create(profileDirectoryName: ProfileA)));

        Assert.False(Directory.Exists(first.DirectoryPath));
        Assert.True(Directory.Exists(second.DirectoryPath));
        Assert.True(File.Exists(externalSession));
        Assert.Equal("synthetic external session", File.ReadAllText(externalSession));
    }

    [Fact]
    public void DeleteProfileDirectory_SecondCall_ReturnsFalse()
    {
        using var temp = new TempDirectory();
        var manager = new ProfileManager(Path.Combine(temp.Path, "profiles"));
        var account = TestAccounts.Create(profileDirectoryName: ProfileA);
        manager.EnsureProfileDirectory(account);

        Assert.True(manager.DeleteProfileDirectory(account));
        Assert.False(manager.DeleteProfileDirectory(account));
    }

    [Fact]
    public void ProfilesRootCannotBeAFileSystemRoot()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(Environment.SystemDirectory))!;

        Assert.Throws<ArgumentException>(() => new ProfileManager(root));
    }

    [Fact]
    public void OpenAndDelete_WhenProfilesRootIsReplacedUnprotected_AreRejected()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "profiles");
        var manager = new ProfileManager(root);
        var account = TestAccounts.Create(profileDirectoryName: ProfileA);
        var profile = manager.EnsureProfileDirectory(account);
        var marker = Path.Combine(profile.DirectoryPath, "synthetic-marker.txt");
        File.WriteAllText(marker, "app-owned data");

        Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(profile.DirectoryPath);
        File.WriteAllText(marker, "replacement root");

        Assert.Throws<ProfilePathException>(() => manager.OpenProfileDirectory(account));
        Assert.Throws<ProfilePathException>(() => manager.DeleteProfileDirectory(account));
        Assert.True(File.Exists(marker));
        Assert.Equal("replacement root", File.ReadAllText(marker));
    }

    private static void AssertRestricted(string path, SecurityIdentifier user)
    {
        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);

        Assert.True(security.AreAccessRulesProtected);

        var rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            targetType: typeof(SecurityIdentifier));

        var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules));
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(user, rule.IdentityReference);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights & FileSystemRights.FullControl);
    }
}
