using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Providers;

/// <summary>
/// Builds the exact child-process environment for one quota read. Implementations must return
/// only fixed, non-secret variables needed to run the CLI in the supplied profile context;
/// they must not include inherited environment variables or credentials.
/// </summary>
public interface IQuotaReadEnvironmentFactory
{
    IReadOnlyDictionary<string, string> Create(
        Account account,
        ProfileContext profile,
        string runNonce);
}
