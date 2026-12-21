using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Tests;

public class TrayRecoveryTests
{
    [Theory]
    [InlineData(false, false, false, "Exit")]
    [InlineData(false, true, true, "Exit")]
    [InlineData(true, false, false, "Minimize")]
    [InlineData(true, true, false, "Minimize")]
    [InlineData(true, false, true, "Minimize")]
    [InlineData(true, true, true, "Hide")]
    public void CloseHasSamePolicyInEveryMode(bool preference, bool initialized, bool recovery, string expected)
    {
        Assert.Equal(expected, ShellPolicy.Close(preference, initialized, recovery).ToString());
    }
}
