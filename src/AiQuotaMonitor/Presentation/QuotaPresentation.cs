using System.Globalization;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Presentation;

internal sealed record BucketDisplay(double? Percent, string Text, string Reset, string Tone);

internal static class QuotaPresentation
{
    public static BucketDisplay Bucket(QuotaBucket bucket, DateTimeOffset now, bool stale, bool arabic = true)
    {
        string L(string ar, string en) => arabic ? ar : en;
        if (bucket.Disabled) return new(null, "Disabled", L("معطلة", "Disabled"), "Neutral");
        var reset = bucket.ResetUtc is { } deadline
            ? deadline <= now ? L("انتهى العداد · بانتظار قراءة", "Reset passed · pending update") : Countdown(deadline - now)
            : L("موعد التجديد غير متاح", "Reset unavailable");
        if (bucket.ValueState != QuotaValueState.Valid || bucket.RemainingFraction is not double fraction)
            return new(null, "N/A", reset, "Neutral");
        var p = fraction * 100;
        var label = p is > 0 and < 0.1 ? "<0.1%" : p is > 99.9 and < 100 ? ">99.9%"
            : p.ToString("0.#", CultureInfo.InvariantCulture) + "%";
        var tone = stale || bucket.ResetUtc is { } r && r <= now ? "Neutral"
            : p < 20 ? "Low" : p < 60 ? "Medium" : "High";
        return new(p, label, reset, tone);
    }

    public static string Status(Account account, CachedQuota? cache, bool arabic = true)
    {
        string L(string ar, string en) => arabic ? ar : en;
        // OWNER AUTHORIZATION 2026-12-16: a linked account shows its real reading before the
        // verification handshake completes. Only a removal-pending account is held back.
        if (account.RegistrationState == AccountRegistrationState.RemovalPending)
            return L("إزالة معلّقة", "Removal pending");
        if (!account.IsEnabled) return L("معطّل", "Disabled");
        if (cache is null) return L("بانتظار أول قراءة", "Waiting for first reading");
        var status = cache.EffectiveStatus switch
        {
            QuotaStatus.Success => L("محدّثة", "Up to date"),
            QuotaStatus.Stale => L("قراءة قديمة", "Stale reading"),
            QuotaStatus.UnverifiedAfterReset => L("التجديد غير مؤكد", "Reset unverified"),
            QuotaStatus.AuthRequired => L("يتطلب ربطًا", "Sign-in needed"),
            QuotaStatus.RateLimited => L("محدود مؤقتًا", "Rate limited"),
            QuotaStatus.Unsupported => L("غير مدعوم", "Unsupported"),
            QuotaStatus.IdentityUnverified => L("الهوية غير مؤكدة", "Unverified identity"),
            _ => L("فشل التحديث", "Refresh failed")
        };

        // Surface the provider's own diagnostic code next to a failed state. It is a short
        // internal identifier, never credential material, and it is the only way to tell a
        // timeout apart from a refused CLI or a missing profile.
        if (cache.EffectiveStatus != QuotaStatus.Success
            && cache.EffectiveStatus != QuotaStatus.Stale
            && !string.IsNullOrWhiteSpace(cache.DiagnosticCode))
        {
            status += " · " + cache.DiagnosticCode;
        }
        return cache.IsStale && cache.EffectiveStatus != QuotaStatus.Stale ? status + L(" · بيانات قديمة", " · stale data") : status;
    }

    /// <summary>
    /// Hides the middle of an address so a screenshot does not leak the full account, keeping
    /// the first and last two characters of the local part and the whole domain. A value that
    /// does not look like one address is replaced entirely rather than partially revealed.
    /// </summary>
    public static string MaskAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return string.Empty;

        var at = address.IndexOf('@', StringComparison.Ordinal);

        // Require a plain single '@' with something on both sides.
        if (at <= 0 || at == address.Length - 1 || address.IndexOf('@', at + 1) >= 0)
        {
            return "…";
        }

        var local = address[..at];
        var domain = address[(at + 1)..];
        var visible = local.Length <= 2 ? 1 : 2;
        var masked = new string('*', Math.Max(3, local.Length - visible));

        return local[..visible] + masked + "@" + domain;
    }

    public static string Countdown(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return "00:00:00";
        // Round up: do not display zero until the deadline has actually passed.
        var seconds = (long)Math.Ceiling(remaining.TotalSeconds);
        return FormattableString.Invariant($"{seconds / 86400}d {seconds / 3600 % 24:00}:{seconds / 60 % 60:00}:{seconds % 60:00}");
    }

    /// <summary>
    /// Omits the leading "0d " when less than 24 hours remain, so 5h windows read cleanly as "04:58:12".
    /// </summary>
    public static string ShortCountdown(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return "00:00:00";
        var seconds = (long)Math.Ceiling(remaining.TotalSeconds);
        var days = seconds / 86400;
        return days > 0
            ? FormattableString.Invariant($"{days}d {seconds / 3600 % 24:00}:{seconds / 60 % 60:00}:{seconds % 60:00}")
            : FormattableString.Invariant($"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}");
    }
}
