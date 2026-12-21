using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Presentation;

internal abstract class ObservableView : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(property);
    }

    protected void Notify(string? property) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

internal sealed class BucketView(QuotaBucket bucket, string groupName) : ObservableView
{
    private BucketDisplay _display = new(null, "N/A", "", "Neutral");
    private string _shortReset = "—";
    private bool _hasActiveReset;
    public string Model => groupName switch
    {
        "Gemini Models" => "Gemini",
        "Claude and GPT models" => "Claude + GPT",
        _ => groupName
    };
    public DateTimeOffset? Deadline => bucket.Disabled ? null : bucket.ResetUtc;
    public bool Weekly => string.Equals(Label, "weekly", StringComparison.OrdinalIgnoreCase);
    public string Caption => $"{Model} ({(Weekly ? "Weekly" : Label)})";
    public string Label => bucket.Window ?? bucket.Name ?? bucket.Id;
    public BucketDisplay Display { get => _display; private set => Set(ref _display, value); }
    public string ShortReset { get => _shortReset; private set => Set(ref _shortReset, value); }
    public bool HasActiveReset { get => _hasActiveReset; private set => Set(ref _hasActiveReset, value); }
    public void Update(DateTimeOffset now, bool stale, bool arabic)
    {
        var display = QuotaPresentation.Bucket(bucket, now, stale, arabic);
        Display = arabic && bucket.Disabled ? display with { Text = "معطلة" } : display;
        if (bucket.Disabled || bucket.ResetUtc is not { } deadline)
        {
            ShortReset = display.Reset;
            HasActiveReset = false;
        }
        else if (deadline <= now)
        {
            ShortReset = display.Reset;
            HasActiveReset = false;
        }
        else
        {
            ShortReset = QuotaPresentation.ShortCountdown(deadline - now);
            HasActiveReset = true;
        }
    }
}

internal sealed class GroupView(QuotaGroup group)
{
    public string Name => group.Name;
    public string Title => Buckets[0].Model;
    public bool Shared => Title == "Claude + GPT";
    public IReadOnlyList<BucketView> Buckets { get; } = group.Buckets.Select(b => new BucketView(b, group.Name)).OrderBy(b => b.Weekly).ToArray();
}

internal sealed class AccountView(Account account) : ObservableView
{
    // OWNER AUTHORIZATION 2026-12-16: a linked account is eligible for display and refresh
    // before the verification handshake completes, so a signed-in profile is actually shown.
    public static bool IsEligible(Account a) => a.RegistrationState is AccountRegistrationState.Active
        or AccountRegistrationState.PendingAuthentication
        or AccountRegistrationState.PendingVerification;
    private Account _account = account;
    private string _status = "بانتظار أول قراءة";
    private string _lastRead = "—";
    private string _age = "—";
    private string _localizedAge = "—";
    public string LocalizedAge { get => _localizedAge; private set => Set(ref _localizedAge, value); }
    private QuotaSnapshot? _snapshot;
    private IReadOnlyList<GroupView> _groups = Array.Empty<GroupView>();
    private IReadOnlyList<BucketView> _meters = Array.Empty<BucketView>();
    private IReadOnlyList<BucketView?> _compact = new BucketView?[2];
    public IReadOnlyList<BucketView?> CompactMeters { get => _compact; private set => Set(ref _compact, value); }
    private string _weeklyReset = "—";
    private string _fiveHourReset = "—";
    private string _fiveHourResetTooltip = "—";
    private bool _hasFiveHourReset;
    private int _position;
    public int Position
    {
        get => _position;
        set { Set(ref _position, value); }
    }
    public string WeeklyReset { get => _weeklyReset; private set => Set(ref _weeklyReset, value); }
    public string FiveHourReset { get => _fiveHourReset; private set => Set(ref _fiveHourReset, value); }
    public string FiveHourResetTooltip { get => _fiveHourResetTooltip; private set => Set(ref _fiveHourResetTooltip, value); }
    public bool HasFiveHourReset { get => _hasFiveHourReset; private set => Set(ref _hasFiveHourReset, value); }
    public IReadOnlyList<BucketView> Meters { get => _meters; private set => Set(ref _meters, value); }
    public Account Account
    {
        get => _account;
        set
        {
            if (EqualityComparer<Account>.Default.Equals(_account, value)) return;
            _account = value;
            Notify(nameof(Account));
            Notify(nameof(HasAddress));
            Notify(nameof(PlanLabel));
            Notify(nameof(HasPlan));
            Notify(nameof(PlanShortLabel));
        }
    }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string LastRead { get => _lastRead; private set => Set(ref _lastRead, value); }
    public string Age { get => _age; private set => Set(ref _age, value); }
    public IReadOnlyList<GroupView> Groups { get => _groups; private set => Set(ref _groups, value); }

    /// <summary>Masked address for display, or empty when the provider recorded none.</summary>
    public string MaskedAddress { get => _maskedAddress; private set => Set(ref _maskedAddress, value); }
    private string _maskedAddress = string.Empty;

    /// <summary>Swaps between the masked and the full address. Never persisted.</summary>
    public void RevealAddress(bool revealed)
    {
        IsAddressRevealed = revealed;
        MaskedAddress = revealed
            ? Account.AccountAddress ?? string.Empty
            : QuotaPresentation.MaskAddress(Account.AccountAddress);
    }

    public bool IsAddressRevealed { get; private set; }
    public bool HasAddress => !string.IsNullOrEmpty(Account.AccountAddress);

    /// <summary>Plan label recorded by the provider, or empty when it recorded none.</summary>
    public string PlanLabel => Account.PlanLabel ?? string.Empty;
    public bool HasPlan => !string.IsNullOrEmpty(Account.PlanLabel);

    /// <summary>
    /// Short form of the plan label for the chip beside the name: recognizes known Google AI
    /// tiers (Free, Pro, Plus, Ultra) as whole words in title case, or falls back to a short
    /// trailing word. Never invents a tier when the provider recorded none; the full text stays
    /// in the tooltip.
    /// </summary>
    public string PlanShortLabel
    {
        get
        {
            var label = Account.PlanLabel;
            if (string.IsNullOrWhiteSpace(label)) return string.Empty;

            var words = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in words)
            {
                var token = raw.Trim('(', ')', '[', ']', ',', '.', '-', ':');
                if (string.Equals(token, "Free", StringComparison.OrdinalIgnoreCase)) return "Free";
                if (string.Equals(token, "Pro", StringComparison.OrdinalIgnoreCase)) return "Pro";
                if (string.Equals(token, "Plus", StringComparison.OrdinalIgnoreCase)) return "Plus";
                if (string.Equals(token, "Ultra", StringComparison.OrdinalIgnoreCase)) return "Ultra";
            }

            var last = words[^1];

            return last.Length <= 6
                ? char.ToUpperInvariant(last[0]) + last[1..].ToLowerInvariant()
                : label;
        }
    }
    public void Update(CachedQuota? cache, DateTimeOffset now, bool arabic = true)
    {
        Status = QuotaPresentation.Status(Account, cache, arabic);
        LastRead = cache?.LastSuccessUtc is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";
        Age = cache?.LastSuccessUtc is { } last
            ? (now < last ? (arabic ? "وقت القراءة غير متسق" : "Clock mismatch") : "Age: " + QuotaPresentation.Countdown(now - last))
            : "—";
        LocalizedAge = cache?.LastSuccessUtc is { } lastShort
            ? (now < lastShort
                ? (arabic ? "وقت القراءة غير متسق" : "Clock mismatch")
                : (arabic ? "منذ " : "Age: ") + QuotaPresentation.ShortCountdown(now - lastShort))
            : "—";
        var snapshot = cache?.Snapshot;
        if (!ReferenceEquals(snapshot, _snapshot))
        {
            _snapshot = snapshot;
            Groups = snapshot?.Groups.Select(g => new GroupView(g)).ToArray() ?? Array.Empty<GroupView>();
            // Keep each Google window distinct, including both shared Claude + GPT limits.
            Meters = Groups.SelectMany(g => g.Buckets).ToArray();
            // Preserve column positions even when a Google window is absent.
            CompactMeters = new[]
            {
                Meters.FirstOrDefault(b => b.Model == "Gemini" && b.Label == "5h"),
                Meters.FirstOrDefault(b => b.Model == "Gemini" && b.Weekly)
            };
        }
        foreach (var group in Groups)
            foreach (var bucket in group.Buckets)
                bucket.Update(now, cache?.IsStale == true || !AccountView.IsEligible(Account), arabic);
        WeeklyReset = Meters.FirstOrDefault(b => b.Weekly && b.Model == "Gemini")?.Display.Reset ?? "—";

        var geminiFiveHour = Meters.FirstOrDefault(b => b.Model == "Gemini" && string.Equals(b.Label, "5h", StringComparison.OrdinalIgnoreCase));
        if (geminiFiveHour is null)
        {
            FiveHourReset = "—";
            FiveHourResetTooltip = "—";
            HasFiveHourReset = false;
        }
        else
        {
            FiveHourResetTooltip = geminiFiveHour.Display.Reset;
            var isFull = geminiFiveHour.Display.Percent is double pct && pct >= 100.0;
            if (isFull || geminiFiveHour.Deadline is not { } deadline)
            {
                FiveHourReset = "—";
                HasFiveHourReset = false;
            }
            else if (deadline <= now)
            {
                FiveHourReset = arabic ? "بانتظار قراءة" : "Pending";
                HasFiveHourReset = true;
            }
            else
            {
                FiveHourReset = QuotaPresentation.ShortCountdown(deadline - now);
                HasFiveHourReset = true;
            }
        }
    }
}

internal sealed class DashboardView : ObservableView
{
    private string _message = "Loading accounts…";
    private bool _ready;
    private int _activeCount, _readCount, _dayCount, _weekCount, _fullCount;
    private string _lowestQuota = "—";
    private string _lowestQuotaDetail = string.Empty;
    public bool Arabic { get; set; }
    public int DayCount { get => _dayCount; private set => Set(ref _dayCount, value); }
    public int WeekCount { get => _weekCount; private set => Set(ref _weekCount, value); }
    public int FullCount { get => _fullCount; private set => Set(ref _fullCount, value); }
    public string LowestQuota { get => _lowestQuota; private set => Set(ref _lowestQuota, value); }
    public string LowestQuotaDetail { get => _lowestQuotaDetail; private set => Set(ref _lowestQuotaDetail, value); }
    private string _interval = "—";
    public ObservableCollection<AccountView> Accounts { get; } = new();
    public string Message { get => _message; set => Set(ref _message, value); }
    public bool Ready { get => _ready; set => Set(ref _ready, value); }
    public int ActiveCount { get => _activeCount; private set => Set(ref _activeCount, value); }
    public int ReadCount { get => _readCount; private set => Set(ref _readCount, value); }
    public string Interval { get => _interval; set => Set(ref _interval, value); }

    public void Sync(IReadOnlyList<Account> accounts)
    {
        var ids = accounts.Select(a => a.Id).ToHashSet();
        foreach (var old in Accounts.Where(a => !ids.Contains(a.Account.Id)).ToArray()) Accounts.Remove(old);
        foreach (var account in accounts)
        {
            var existing = Accounts.FirstOrDefault(a => a.Account.Id == account.Id);
            if (existing is null)
            {
                var added = new AccountView(account);
                added.RevealAddress(false);
                Accounts.Add(added);
            }
            else
            {
                existing.Account = account;
                // Keep whatever the owner last chose for each row.
                existing.RevealAddress(existing.IsAddressRevealed);
            }
        }
        for (int i = 0; i < Accounts.Count; i++) Accounts[i].Position = i + 1;
    }

    public void Tick(SnapshotCache cache, DateTimeOffset now)
    {
        var active = 0;
        var fresh = 0;
        int day = 0, week = 0, full = 0;
        double? minPercent = null;
        string lowestText = "—";
        string lowestDetail = string.Empty;
        foreach (var row in Accounts)
        {
            var item = cache.Get(row.Account.Id);
            row.Update(item, now, Arabic);
            if (!AccountView.IsEligible(row.Account)) continue;
            active++;
            if (item is { EffectiveStatus: QuotaStatus.Success, IsStale: false })
            {
                fresh++;
                // Count accounts once per horizon, irrespective of bucket count.
                if (row.Meters.Any(b => b.Deadline > now && b.Deadline <= now.AddDays(1))) day++;
                if (row.Meters.Any(b => b.Deadline > now && b.Deadline <= now.AddDays(7))) week++;

                var hasValidMeter = false;
                var allFull = true;
                foreach (var bucket in row.Meters)
                {
                    if (bucket.Display.Percent is not double p) continue;
                    hasValidMeter = true;
                    if (p < 100.0) allFull = false;
                    if (minPercent is null || p < minPercent.Value)
                    {
                        minPercent = p;
                        lowestText = bucket.Display.Text;
                        lowestDetail = $"{row.Account.DisplayName} · {bucket.Caption} ({bucket.Display.Text})";
                    }
                }
                if (hasValidMeter && allFull) full++;
            }
        }
        DayCount = day;
        WeekCount = week;
        FullCount = full;
        LowestQuota = lowestText;
        LowestQuotaDetail = lowestDetail;
        ActiveCount = active;
        ReadCount = fresh;
    }
}
