namespace AiQuotaMonitor.Models;

/// <summary>
/// A provider-defined family of models with its own quota windows.
/// Groups and buckets are never merged, even when labels look similar.
/// </summary>
public sealed class QuotaGroup
{
    public QuotaGroup(string name, IReadOnlyList<QuotaBucket> buckets)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Group name is required.", nameof(name));
        }

        if (name.Length > 256)
        {
            throw new ArgumentException("Group name is too long.", nameof(name));
        }

        if (name.Any(char.IsControl))
        {
            throw new ArgumentException("Group name must not contain control characters.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(buckets);

        if (buckets.Count == 0)
        {
            throw new ArgumentException("A quota group must contain at least one bucket.", nameof(buckets));
        }

        Name = name;
        Buckets = Array.AsReadOnly(buckets.ToArray());
    }

    public string Name { get; }

    public IReadOnlyList<QuotaBucket> Buckets { get; }
}
