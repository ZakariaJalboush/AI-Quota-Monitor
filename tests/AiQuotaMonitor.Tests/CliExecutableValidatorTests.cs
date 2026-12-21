using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class CliExecutableValidatorTests
{
    [Fact]
    public void Inspect_RealTestHost_ReturnsCanonicalInfo()
    {
        var info = CliExecutableValidator.Inspect(
            TestCliHost.ExecutablePath,
            new Version(1, 0, 0));

        Assert.True(Path.IsPathFullyQualified(info.FullPath));
        Assert.Equal(new Version(1, 0, 0, 0), info.Version);
        Assert.Equal(64, info.Sha256.Length);
        Assert.Matches("^[0-9a-f]{64}$", info.Sha256);
        Assert.True(info.LengthBytes > 0);
    }

    [Fact]
    public void Inspect_DefaultMinimum_RejectsOlderTestHost()
    {
        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Inspect(TestCliHost.ExecutablePath));
    }

    [Fact]
    public void Validate_ExactApprovalSucceeds()
    {
        var approved = CliExecutableValidator.Validate(TestCliHost.ExecutablePath, TestCliHost.Approval);

        Assert.Equal(TestCliHost.Candidate.Version, approved.Version);
        Assert.Equal(TestCliHost.Candidate.Sha256, approved.Sha256);
        Assert.Equal(TestCliHost.ExecutablePath, approved.FullPath, ignoreCase: true);
    }

    [Fact]
    public void Validate_PinnedHashMismatchThrows()
    {
        var approval = new CliExecutableApproval(
            TestCliHost.Candidate.Version,
            new string('0', 64));

        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Validate(TestCliHost.ExecutablePath, approval));
    }

    [Fact]
    public void Validate_NewerVersionIsNotAutomaticallyApproved()
    {
        var approval = new CliExecutableApproval(
            new Version(1, 0, 1),
            TestCliHost.Candidate.Sha256);

        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Validate(TestCliHost.ExecutablePath, approval));
    }

    [Fact]
    public void Validate_OlderVersionIsNotApproved()
    {
        var approval = new CliExecutableApproval(
            new Version(0, 9, 0),
            TestCliHost.Candidate.Sha256);

        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Validate(TestCliHost.ExecutablePath, approval));
    }

    [Fact]
    public void Validate_AfterBinaryChange_RequiresANewApproval()
    {
        using var temp = new TempDirectory();
        var copy = temp.File("testcli-copy.exe");
        File.Copy(TestCliHost.ExecutablePath, copy);

        var candidate = CliExecutableValidator.Inspect(copy, new Version(1, 0, 0));
        var approval = new CliExecutableApproval(candidate.Version, candidate.Sha256);
        var approved = CliExecutableValidator.Validate(copy, approval);

        File.AppendAllText(copy, "changed-after-approval");

        Assert.Throws<CliExecutableValidationException>(approved.Revalidate);
        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Validate(copy, approval));
    }

    [Fact]
    public void Approval_RejectsShortOrUppercaseHash()
    {
        Assert.Throws<ArgumentException>(() =>
            new CliExecutableApproval(new Version(1, 5, 30), "277d2e6d"));

        Assert.Throws<ArgumentException>(() =>
            new CliExecutableApproval(new Version(1, 5, 30), new string('A', 64)));
    }

    [Fact]
    public void Inspect_RelativePathThrows()
    {
        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Inspect("testcli\\AiQuotaMonitor.TestCli.exe"));
    }

    [Fact]
    public void Inspect_MissingFileThrows()
    {
        using var temp = new TempDirectory();

        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Inspect(temp.File("missing.exe")));
    }

    [Fact]
    public void Inspect_NonExeExtensionThrows()
    {
        using var temp = new TempDirectory();
        var copy = temp.File("copy.txt");
        File.Copy(TestCliHost.ExecutablePath, copy);

        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Inspect(copy, new Version(1, 0, 0)));
    }

    [Fact]
    public void Inspect_FileWithoutMzSignatureThrows()
    {
        using var temp = new TempDirectory();
        var fake = temp.File("fake.exe");
        File.WriteAllText(fake, "this is not a Windows executable");

        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Inspect(fake, new Version(1, 0, 0)));
    }

    [Fact]
    public void Inspect_DirectoryThrows()
    {
        using var temp = new TempDirectory();
        var directory = temp.File("directory.exe");
        Directory.CreateDirectory(directory);

        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Inspect(directory));
    }

    [Fact]
    public void Inspect_EmptyPathThrows()
    {
        Assert.Throws<CliExecutableValidationException>(() =>
            CliExecutableValidator.Inspect("   "));
    }
}
