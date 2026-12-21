using System.IO;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Presentation;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class P4PresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    private static QuotaBucket Bucket(double? fraction, DateTimeOffset? reset = null, bool disabled = false) =>
        new("sample", "Sample", "5h", fraction,
            fraction is null ? QuotaValueState.Missing : QuotaValueState.Valid, reset, disabled);

    private static Account Account() => new()
    {
        Id = Guid.NewGuid(), DisplayName = "Demo sample", ProviderId = ProviderIds.Antigravity,
        ProfileDirectoryName = Guid.NewGuid().ToString("N"), CreatedUtc = Now
    };

    [Theory]
    [InlineData(0.0, "0%", "Low")]
    [InlineData(0.123, "12.3%", "Low")]
    [InlineData(0.20, "20%", "Medium")]
    [InlineData(0.60, "60%", "High")]
    [InlineData(1.0, "100%", "High")]
    [InlineData(0.0001, "<0.1%", "Low")]
    [InlineData(0.9999, ">99.9%", "High")]
    public void ValidQuota_IsNotConfusedWithUnknown(double fraction, string label, string tone)
    {
        var result = QuotaPresentation.Bucket(Bucket(fraction), Now, false);
        Assert.Equal(fraction * 100, result.Percent!.Value, 9);
        Assert.Equal(label, result.Text);
        Assert.Equal(tone, result.Tone);
        Assert.Equal("موعد التجديد غير متاح", result.Reset);
    }

    [Fact]
    public void MissingAndDisabled_AreNotZero()
    {
        var missing = QuotaPresentation.Bucket(Bucket(null), Now, false);
        var disabled = QuotaPresentation.Bucket(Bucket(1, disabled: true), Now, false);
        Assert.Null(missing.Percent);
        Assert.Equal("N/A", missing.Text);
        Assert.Null(disabled.Percent);
        Assert.Equal("Disabled", disabled.Text);
        Assert.Equal("Neutral", disabled.Tone);
    }

    [Fact]
    public void ExpiryDoesNotInventNewQuota_AndStaleIsNeutral()
    {
        var expired = QuotaPresentation.Bucket(Bucket(.15, Now), Now, false);
        Assert.Equal("15%", expired.Text);
        Assert.Equal("Neutral", expired.Tone);
        Assert.Contains("بانتظار قراءة", expired.Reset);
        var stale = QuotaPresentation.Bucket(Bucket(.85, Now.AddDays(1)), Now, true);
        Assert.Equal("85%", stale.Text);
        Assert.Equal("Neutral", stale.Tone);
    }

    [Fact]
    public void Countdown_RoundsUpUntilDeadline_AndHandlesMultipleDays()
    {
        Assert.Equal("0d 00:00:01", QuotaPresentation.Countdown(TimeSpan.FromMilliseconds(1)));
        Assert.Equal("2d 03:04:05", QuotaPresentation.Countdown(new TimeSpan(2, 3, 4, 5)));
        Assert.Equal("00:00:00", QuotaPresentation.Countdown(TimeSpan.Zero));
    }

    [Fact]
    public void FailedRead_RetainsSnapshotAndReportsStale()
    {
        var account = Account();
        var snapshot = new QuotaSnapshot(account.Id, Now, QuotaStatus.Success,
            new[] { new QuotaGroup("Demo", new[] { Bucket(.25) }) });
        var cache = new CachedQuota(account.Id, snapshot, QuotaStatus.Failed, Now, Now, 1,
            "test", true, false);
        Assert.Contains("فشل", QuotaPresentation.Status(account, cache));
        Assert.Contains("قديمة", QuotaPresentation.Status(account, cache));
        var row = new AccountView(account);
        row.Update(cache, Now);
        var display = Assert.Single(Assert.Single(row.Groups).Buckets).Display;
        Assert.Equal("25%", display.Text);
        Assert.Equal("Neutral", display.Tone);
    }

    [Fact]
    public void DynamicGroups_KeepRowsAndBucketViewsBetweenTicks()
    {
        var account = Account();
        var snapshot = new QuotaSnapshot(account.Id, Now, QuotaStatus.Success,
            new[] { new QuotaGroup("Custom group", new[] { Bucket(.5, Now.AddHours(1)) }) });
        var cache = new CachedQuota(account.Id, snapshot, QuotaStatus.Success, Now, Now, 0, null, false, false);
        var row = new AccountView(account);
        row.Update(cache, Now);
        var group = Assert.Single(row.Groups);
        var bucket = Assert.Single(group.Buckets);
        Assert.Equal("Custom group", group.Name);
        Assert.Equal("50%", bucket.Display.Text);
        row.Update(cache, Now.AddSeconds(1));
        Assert.Same(group, Assert.Single(row.Groups));
        Assert.Same(bucket, Assert.Single(group.Buckets));
        Assert.Equal("0d 00:59:59", bucket.Display.Reset);
        Assert.Equal("Age: 0d 00:00:01", row.Age);
        row.Update(null, Now);
        Assert.Empty(row.Groups);
    }

    [Fact]
    public async Task DemoSession_SeedsOnce_RefreshesAndRetainsProfilesOnRemoval()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        var session = await DemoSession.OpenAsync(paths, CancellationToken.None);
        var accounts = session.Reload();
        Assert.Equal(8, accounts.Count);
        Assert.All(accounts, a => Assert.Equal(AccountRegistrationState.Active, a.RegistrationState));
        Assert.Equal(8, await session.RefreshAllAsync(CancellationToken.None));
        Assert.Equal(8, session.Cache.GetAll().Count);
        foreach (var account in accounts)
        {
            Assert.Equal(AccountLifecycleOutcome.Removed, await session.RemoveAsync(account.Id, CancellationToken.None));
            Assert.True(Directory.Exists(Path.Combine(paths.ProfilesDirectory, account.ProfileDirectoryName)));
        }
        Assert.Empty(session.Reload());
        Assert.Empty(session.Cache.GetAll());
        var reopened = await DemoSession.OpenAsync(paths, CancellationToken.None);
        Assert.Empty(reopened.Reload()); // Empty is intentional, not a first launch.
        Assert.Equal(AccountLifecycleOutcome.Verified, await reopened.AddAsync("Demo added", CancellationToken.None));
        Assert.Single(reopened.Reload());
    }

    [Fact]
    public async Task DemoSession_SettingsAreSavedButAppliedOnReopen()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        new AccountStore(paths.AccountsFile).Save(Array.Empty<Account>());
        new SettingsStore(paths.SettingsFile).Save(new AppSettings { AlwaysOnTop = true });
        var session = await DemoSession.OpenAsync(paths, CancellationToken.None);
        Assert.Equal(5, session.ActiveInterval);
        session.SaveInterval(1);
        Assert.Equal(5, session.ActiveInterval);
        Assert.Equal(1, session.Settings.RefreshIntervalMinutes);
        Assert.True(session.Settings.AlwaysOnTop);
        Assert.Throws<ArgumentOutOfRangeException>(() => session.SaveInterval(0));
        Assert.Equal(1, (await DemoSession.OpenAsync(paths, CancellationToken.None)).ActiveInterval);
    }

    [Fact]
    public async Task DemoSession_CorruptMetadataIsNotOverwritten()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        const string corrupt = "{broken";
        File.WriteAllText(paths.AccountsFile, corrupt);
        await Assert.ThrowsAsync<InvalidDataException>(() => DemoSession.OpenAsync(paths, CancellationToken.None));
        Assert.Equal(corrupt, File.ReadAllText(paths.AccountsFile));
        Assert.False(Directory.Exists(paths.ProfilesDirectory));
    }

    [Fact]
    public async Task DemoSession_RejectsNonDemoMetadataBeforeAnyMutation()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        var id = Guid.NewGuid();
        new AccountStore(paths.AccountsFile).Save(new[] { new Account
        {
            Id = id, DisplayName = "Other account", ProviderId = ProviderIds.Antigravity,
            ProfileDirectoryName = id.ToString("N"), CreatedUtc = Now
        }});
        var before = File.ReadAllText(paths.AccountsFile);
        await Assert.ThrowsAsync<InvalidDataException>(() => DemoSession.OpenAsync(paths, CancellationToken.None));
        Assert.Equal(before, File.ReadAllText(paths.AccountsFile));
    }

    [Theory]
    [InlineData("Google AI Free", "Free")]
    [InlineData("Google AI Pro", "Pro")]
    [InlineData("Google AI Plus", "Plus")]
    [InlineData("Google AI Ultra", "Ultra")]
    [InlineData("Google AI Ultra Plan", "Ultra")]
    [InlineData("PRO", "Pro")]
    [InlineData(null, "")]
    public void PlanShortLabel_FormatsKnownTiersWithoutGuessing(string? planLabel, string expected)
    {
        var account = new Account
        {
            Id = Guid.NewGuid(),
            DisplayName = "Demo sample",
            ProviderId = ProviderIds.Antigravity,
            ProfileDirectoryName = Guid.NewGuid().ToString("N"),
            PlanLabel = planLabel,
            CreatedUtc = Now
        };

        var row = new AccountView(account);
        Assert.Equal(!string.IsNullOrEmpty(planLabel), row.HasPlan);
        Assert.Equal(expected, row.PlanShortLabel);
    }

    [Fact]
    public void Sync_NotifiesPlanAndAddressPropertiesWhenAccountLinks()
    {
        var id = Guid.NewGuid();
        var unlinked = new Account
        {
            Id = id,
            DisplayName = "Z-Ai",
            ProviderId = ProviderIds.Antigravity,
            ProfileDirectoryName = id.ToString("N"),
            RegistrationState = AccountRegistrationState.PendingAuthentication,
            CreatedUtc = Now
        };

        var view = new DashboardView();
        view.Sync(new[] { unlinked });
        var row = Assert.Single(view.Accounts);

        var changed = new HashSet<string>(StringComparer.Ordinal);
        row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null) changed.Add(args.PropertyName);
        };

        var linked = new Account
        {
            Id = id,
            DisplayName = "Z-Ai",
            ProviderId = ProviderIds.Antigravity,
            ProfileDirectoryName = id.ToString("N"),
            AccountAddress = "sample.user@example.invalid",
            PlanLabel = "Google AI Ultra",
            RegistrationState = AccountRegistrationState.Active,
            CreatedUtc = Now
        };

        view.Sync(new[] { linked });

        Assert.True(row.HasPlan);
        Assert.Equal("Ultra", row.PlanShortLabel);
        Assert.True(row.HasAddress);
        Assert.Contains(nameof(AccountView.HasPlan), changed);
        Assert.Contains(nameof(AccountView.PlanLabel), changed);
        Assert.Contains(nameof(AccountView.PlanShortLabel), changed);
        Assert.Contains(nameof(AccountView.HasAddress), changed);
    }

    [Fact]
    public void NeonResourceDictionary_ResolvesEveryDeferredStyleWithoutMissingStaticResources()
    {
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try
            {
                var path = Path.Combine(TestRepository.ProductionSourceDirectory, "Resources", "Neon.xaml");
                var xaml = File.ReadAllText(path).Replace(
                    "clr-namespace:AiQuotaMonitor.Presentation\"",
                    $"clr-namespace:AiQuotaMonitor.Presentation;assembly={typeof(QuotaRing).Assembly.GetName().Name}\"",
                    StringComparison.Ordinal);
                var dictionary = (System.Windows.ResourceDictionary)System.Windows.Markup.XamlReader.Parse(xaml);
                foreach (var key in dictionary.Keys)
                {
                    // Force WPF deferred resource resolution for every style/template in Neon.xaml.
                    _ = dictionary[key];
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }

    [Fact]
    public void DashboardSummary_ComputesLowestQuotaAndFullAccountCount()
    {
        var fullAccount = new Account
        {
            Id = Guid.NewGuid(),
            DisplayName = "Z-Ai",
            ProviderId = ProviderIds.Antigravity,
            ProfileDirectoryName = Guid.NewGuid().ToString("N"),
            CreatedUtc = Now
        };
        var partialAccount = new Account
        {
            Id = Guid.NewGuid(),
            DisplayName = "Z-Ai-5",
            ProviderId = ProviderIds.Antigravity,
            ProfileDirectoryName = Guid.NewGuid().ToString("N"),
            CreatedUtc = Now
        };

        var cache = new SnapshotCache(new FixedTimeProvider(Now));
        var view = new DashboardView();
        view.Sync(new[] { fullAccount, partialAccount });

        // Before any readings: no full accounts and lowest quota shows placeholder.
        view.Tick(cache, Now);
        Assert.Equal("—", view.LowestQuota);
        Assert.Equal(0, view.FullCount);

        cache.RecordSuccess(new QuotaSnapshot(fullAccount.Id, Now, QuotaStatus.Success,
            new[] { new QuotaGroup("Gemini Models", new[] { Bucket(1.0, Now.AddHours(3)) }) }));
        cache.RecordSuccess(new QuotaSnapshot(partialAccount.Id, Now, QuotaStatus.Success,
            new[] { new QuotaGroup("Gemini Models", new[] { Bucket(0.812, Now.AddHours(3)) }) }));

        view.Tick(cache, Now);
        Assert.Equal("81.2%", view.LowestQuota);
        Assert.Contains("Z-Ai-5", view.LowestQuotaDetail);
        Assert.Equal(1, view.FullCount);
    }

    [Fact]
    public void FiveHourReset_ShowsDashWhenFull_AndShortCountdownWhenConsumed_ForGeminiOnly()
    {
        var account = Account();
        var row = new AccountView(account);

        QuotaSnapshot MakeSnapshot(double gemini5h, DateTimeOffset? gemini5hReset, double claude5h = 1.0) =>
            new(account.Id, Now, QuotaStatus.Success, new[]
            {
                new QuotaGroup("Gemini Models", new[]
                {
                    new QuotaBucket("g5", "5h Limit", "5h", gemini5h, QuotaValueState.Valid, gemini5hReset, false),
                    new QuotaBucket("gw", "Weekly Limit", "weekly", 1.0, QuotaValueState.Valid, Now.AddDays(6), false)
                }),
                new QuotaGroup("Claude and GPT models", new[]
                {
                    new QuotaBucket("c5", "5h Limit", "5h", claude5h, QuotaValueState.Valid, Now.AddHours(2), false)
                })
            });

        // 100% Gemini 5h (even if Claude 5h is consumed and Gemini has a rolling reset): shows "—".
        var fullCache = new CachedQuota(account.Id, MakeSnapshot(1.0, Now.AddHours(5), claude5h: 0.5),
            QuotaStatus.Success, Now, Now, 0, null, false, false);
        row.Update(fullCache, Now, arabic: false);
        Assert.Equal("—", row.FiveHourReset);
        Assert.False(row.HasFiveHourReset);
        Assert.Equal("6d 00:00:00", row.WeeklyReset);

        // Consumed (99.9%) with future deadline: shows clean HH:mm:ss without "0d ".
        var activeCache = new CachedQuota(account.Id, MakeSnapshot(0.999, Now + new TimeSpan(4, 59, 12)),
            QuotaStatus.Success, Now, Now, 0, null, false, false);
        row.Update(activeCache, Now, arabic: false);
        Assert.Equal("04:59:12", row.FiveHourReset);
        Assert.True(row.HasFiveHourReset);
        Assert.Equal("04:59:12", row.Groups[0].Buckets[0].ShortReset);
        Assert.True(row.Groups[0].Buckets[0].HasActiveReset);
        Assert.Equal("Age: 00:00:00", row.LocalizedAge);

        // Consumed with missing deadline: shows "—" honestly.
        var noResetCache = new CachedQuota(account.Id, MakeSnapshot(0.75, null),
            QuotaStatus.Success, Now, Now, 0, null, false, false);
        row.Update(noResetCache, Now, arabic: false);
        Assert.Equal("—", row.FiveHourReset);
        Assert.False(row.HasFiveHourReset);

        // Consumed with expired deadline: marks pending in EN and AR.
        var expiredCache = new CachedQuota(account.Id, MakeSnapshot(0.5, Now),
            QuotaStatus.Success, Now, Now, 0, null, false, false);
        row.Update(expiredCache, Now, arabic: false);
        Assert.Equal("Pending", row.FiveHourReset);
        Assert.True(row.HasFiveHourReset);
        row.Update(expiredCache, Now, arabic: true);
        Assert.Equal("بانتظار قراءة", row.FiveHourReset);
    }

    [Fact]
    public void PixelWordmark_ResolvesAndLocksZackCodeLeftToRight()
    {
        const string word = "ZACKCODE";
        int total = PixelWordmark.TotalSteps(word);
        Assert.Equal(PixelWordmark.BaseSteps + (word.Length - 1) * PixelWordmark.LockGap, total);

        // Every glyph in ZACKCODE has a valid 5x4 pixel matrix.
        foreach (char ch in word)
        {
            var rows = PixelWordmark.GlyphFor(ch);
            Assert.Equal(5, rows.Length);
            Assert.All(rows, r => Assert.Equal(4, r.Length));
        }

        // At step 0, letters are still scrambling with downward drop offset.
        var initial = PixelWordmark.ResolveGlyph(word, 0, 0);
        Assert.False(initial.Locked);
        Assert.True(initial.VerticalOffset < 0);

        // At BaseSteps, first letter locks while last letter is still scrambling.
        var firstLocked = PixelWordmark.ResolveGlyph(word, 0, PixelWordmark.BaseSteps);
        var lastScrambling = PixelWordmark.ResolveGlyph(word, word.Length - 1, PixelWordmark.BaseSteps);
        Assert.True(firstLocked.Locked);
        Assert.Equal('Z', firstLocked.Glyph);
        Assert.Equal(0, firstLocked.VerticalOffset);
        Assert.False(lastScrambling.Locked);

        // At TotalSteps, every letter is locked to its exact final character.
        for (int i = 0; i < word.Length; i++)
        {
            var settled = PixelWordmark.ResolveGlyph(word, i, total);
            Assert.True(settled.Locked);
            Assert.Equal(word[i], settled.Glyph);
            Assert.Equal(0, settled.VerticalOffset);
        }
    }

    [Fact]
    public void PixelWordmark_MeasuresAndStopsCleanlyOnStaThread()
    {
        Exception? failure = null;
        System.Windows.Size measured = System.Windows.Size.Empty;
        bool animatingAfterStop = true;

        var thread = new Thread(() =>
        {
            try
            {
                var control = new PixelWordmark { Text = "ZACKCODE", SplitIndex = 4, CellSize = 6, LetterGap = 8 };
                control.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                measured = control.DesiredSize;
                control.Play();
                control.Stop();
                animatingAfterStop = control.IsAnimating;
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
        Assert.Equal(260, measured.Width);
        Assert.Equal(42, measured.Height);
        Assert.False(animatingAfterStop);
    }
}
