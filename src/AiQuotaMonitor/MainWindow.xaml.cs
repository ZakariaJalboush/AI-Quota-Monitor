using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Presentation;
using AiQuotaMonitor.Providers;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor;

public partial class MainWindow : Window
{
    private readonly DashboardView _view = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatcherTimer _presentationTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private AccountSession? _session;
    private Task _operation = Task.CompletedTask;
    private readonly ShutdownCoordinator _exit = new();
    private Task _appearanceLoad = Task.CompletedTask;
    private bool _started, _allowClose;

    private readonly Lazy<AppPaths> _storage;
    private int? _savedMinutes, _requestedMinutes;
    private bool _cliApproved, _cliDetected;
    private Version? _cliVersion;

    public MainWindow() : this(AppPaths.CreateDefault) { }

    internal MainWindow(Func<AppPaths> location)
    {
        _storage = new Lazy<AppPaths>(location);
        InterfaceText.Apply(Application.Current.Resources, false);
        InitializeComponent();
        InitializeShell();
        CliSetupCommand.Text = OfficialCliLink.OfficialInstallCommand;
        DataContext = _view;
        _presentationTimer.Tick += (_, _) => Tick();
        IsVisibleChanged += (_, _) => UpdatePresentationTimer();
        StateChanged += (_, _) => UpdatePresentationTimer();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_started || _closing) return;
        _started = true;
        ApplyAppearance(false, false, true);
        _appearanceLoad = LoadAppearanceAsync();
        _operation = InitializeAsync();
        await _operation;
    }

    private async Task InitializeAsync()
    {
        try
        {
            var data = await Task.Run(() =>
            {
                _stop.Token.ThrowIfCancellationRequested();
                var session = new AccountSession(_storage.Value);
                var (_, accounts) = session.SyncAccountMetadata();
                return (Session: session, Accounts: accounts);
            });
            _session = data.Session;
            if (_closing || _stop.IsCancellationRequested) return;

            // Register the persisted accounts and start the automatic refresh loop. Without
            // this the scheduler holds no accounts and no quota read would ever run.
            _session.Start(data.Accounts, _stop.Token);

            _view.Sync(data.Accounts);
            _view.Message = string.Empty;
            _view.Ready = true;
            Tick();
            UpdatePresentationTimer();

            // Ask once, on the UI thread, before any quota read is attempted.
            OfferCliApprovalIfNeeded();
            await RefreshCliStatusAsync();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            App.Log.Record(Operation.AccountsOpen, error);
            if (_closing) return;
            _stop.Cancel();
            _presentationTimer.Stop();
            _view.Ready = false;
            _view.Message = Label("LoadFailed");
        }
    }

    /// <summary>
    /// Tells the owner what is missing instead of failing silently. The CLI is a declared
    /// prerequisite: the app never downloads it, bundles it, or searches for it by running
    /// anything. When an installation exists but has not been accepted yet, the owner approves
    /// that exact file and its SHA-256.
    /// </summary>
    private void OfferCliApprovalIfNeeded()
    {
        if (_closing) return;

        try
        {
            var store = new CliApprovalStore(_storage.Value);

            if (store.IsApproved()) return;

            var located = AgyCliLocator.Locate();

            if (located.Info is null)
            {
                ShowMissingCliPrompt(located);
                return;
            }

            var candidate = located.Info;

            var question = string.Format(
                CultureInfo.CurrentCulture,
                "{0}\n\nVersion {1}\nSHA-256 {2}\n\n{3}",
                candidate.FullPath,
                candidate.Version,
                candidate.Sha256,
                T(
                    "Allow AI QUOTA MONITOR to run this exact file to read quotas?",
                    "هل تسمح لـ AI QUOTA MONITOR بتشغيل هذا الملف تحديداً لقراءة الحصص؟"));

            var answer = MessageBox.Show(
                this,
                question,
                "AI QUOTA MONITOR",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);

            if (answer != MessageBoxResult.Yes) return;

            store.Save(new CliApprovalRecord
            {
                Path = candidate.FullPath,
                Sha256 = candidate.Sha256,
                Version = candidate.Version.ToString(),
                ApprovedUtc = DateTimeOffset.UtcNow
            });

            // Rebuild the session so the newly approved binary is used from now on.
            _session = new AccountSession(_storage.Value);
            _session.Start(_session.Reload(), _stop.Token);
            UpdateCliStatusDisplay(isApproved: true, isDetected: true, candidate.Version);
        }
        catch (InvalidDataException)
        {
            _view.Message = Label("LoadFailed");
        }
        catch (IOException)
        {
            _view.Message = Label("LoadFailed");
        }
        catch (UnauthorizedAccessException)
        {
            _view.Message = Label("LoadFailed");
        }
    }

    private void ShowMissingCliPrompt(AgyCliLocatorResult located)
    {
        if (located.Searched > 0 && located.Rejections.Count > 0)
        {
            var details = new List<string> { $"{T("Inspected", "فُحص")}: {located.Searched}" };
            foreach (var rejection in located.Rejections)
                details.Add($"• {rejection}");
            CliSetupDiagnostics.Text = string.Join(Environment.NewLine, details);
            CliSetupDiagnostics.Visibility = Visibility.Visible;
        }
        else
        {
            CliSetupDiagnostics.Text = string.Empty;
            CliSetupDiagnostics.Visibility = Visibility.Collapsed;
        }

        CliSetupCommand.Text = OfficialCliLink.OfficialInstallCommand;
        CliSetupOverlay.Visibility = Visibility.Visible;
        Header.IsEnabled = Full.IsEnabled = false;
    }

    private void DismissCliSetup()
    {
        if (CliSetupOverlay.Visibility != Visibility.Visible) return;
        CliSetupOverlay.Visibility = Visibility.Collapsed;
        Header.IsEnabled = Full.IsEnabled = true;
    }

    private void DismissCliSetup_Click(object sender, RoutedEventArgs e) => DismissCliSetup();

    private async Task RefreshCliStatusAsync()
    {
        try
        {
            var result = await Task.Run(() =>
            {
                var store = new CliApprovalStore(_storage.Value);
                var approved = store.ResolveApproved();
                if (approved is not null)
                {
                    var version = OfficialCliLink.HasDisplayVersion(approved.Version)
                        ? approved.Version
                        : OfficialCliLink.ReadApprovedCliVersion(approved) ?? approved.Version;
                    return (Approved: true, Detected: true, Version: (Version?)version);
                }

                var located = AgyCliLocator.Locate();
                return (Approved: false, Detected: located.Found, Version: located.Info?.Version);
            });
            if (_closing) return;
            UpdateCliStatusDisplay(result.Approved, result.Detected, result.Version);
        }
        catch (Exception)
        {
            if (!_closing) UpdateCliStatusDisplay(false, false, null);
        }
    }

    private void UpdateCliStatusDisplay(bool isApproved, bool isDetected, Version? version)
    {
        _cliApproved = isApproved;
        _cliDetected = isDetected;
        _cliVersion = version;
        RenderCliStatus();
    }

    private void RenderCliStatus()
    {
        var (label, ready) = OfficialCliLink.FormatStatus(_cliApproved, _cliDetected, _cliVersion, _view.Arabic);
        CliStatusText.Text = label;
        CliStatusDot.Fill = (System.Windows.Media.Brush)FindResource(ready ? "GoodBrush" : "WarnBrush");
        bool missing = !(_cliApproved || _cliDetected);
        CliCopyButton.IsEnabled = missing;
        CliDownloadButton.IsEnabled = missing;
    }

    private void CopyCliCommand_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        try
        {
            Clipboard.SetText(OfficialCliLink.OfficialInstallCommand);
            _view.Message = T(
                "Install command copied. Open PowerShell, paste it, and press Enter.",
                "تم نسخ أمر التثبيت. افتح PowerShell والصق الأمر واضغط Enter.");
        }
        catch (Exception)
        {
            _view.Message = T("Could not copy to clipboard.", "تعذّر النسخ إلى الحافظة.");
        }
    }

    private void OpenCliDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (OfficialCliLink.TryOpenDownloadPage(out _))
        {
            _view.Message = T(
                "Opened the official Antigravity CLI download page.",
                "تم فتح صفحة تنزيل Antigravity CLI الرسمية.");
        }
        else
        {
            _view.Message = T(
                "Could not open the browser. Use Copy Command instead.",
                "تعذّر فتح المتصفح. استخدم زر نسخ الأمر بدلًا من ذلك.");
        }
    }

    private async void CheckCli_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        await RefreshCliStatusAsync();
        if (_closing) return;

        if (_cliApproved)
        {
            DismissCliSetup();
            _view.Message = T("Antigravity CLI is installed and ready.", "أداة Antigravity CLI مثبّتة وجاهزة.");
            return;
        }

        if (_cliDetected)
        {
            DismissCliSetup();
            OfferCliApprovalIfNeeded();
            await RefreshCliStatusAsync();
            return;
        }

        var located = await Task.Run(AgyCliLocator.Locate);
        if (_closing) return;
        ShowMissingCliPrompt(located);
        _view.Message = T("Antigravity CLI was not found yet.", "لم يتم العثور على Antigravity CLI بعد.");
    }

    private void UpdatePresentationTimer()
    {
        if (_session is not null && _view.ActiveCount > 0 && !_closing && !_stop.IsCancellationRequested && IsVisible && WindowState != WindowState.Minimized)
            _presentationTimer.Start();
        else _presentationTimer.Stop();
    }

    private void Tick()
    {
        if (_session is null || _closing || _stop.IsCancellationRequested) return;
        _view.Tick(_session.Cache, DateTimeOffset.UtcNow);
        UpdateConnectionState();
        CompactEmpty.Visibility = _view.Accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Derives the footer connection label from the cache instead of a fixed caption, so the
    /// window reports what actually happened on the last read.
    /// </summary>
    private void UpdateConnectionState()
    {
        if (_session is null) return;

        var snapshots = _session.Cache.GetAll();
        var readings = snapshots.Count;
        var succeeded = snapshots.Count(s => s.EffectiveStatus == QuotaStatus.Success);

        var (text, brush) = readings == 0
            ? (T("Waiting", "بانتظار القراءة"), "NeutralBrush")
            : succeeded > 0
                ? (T("Connected", "متصل"), "GoodBrush")
                : (T("Offline", "غير متصل"), "WarnBrush");

        ConnectionText.Text = text;
        CompactConnectionText.Text = text;
        if (TryFindResource(brush) is System.Windows.Media.Brush fill)
        {
            ConnectionDot.Fill = fill;
            CompactConnectionDot.Fill = fill;
        }

        // Replace the startup placeholder once a real reading exists, so the footer never claims
        // there are no readings while the rows clearly show them.
        if (succeeded > 0)
        {
            if (!_showedReading)
            {
                _showedReading = true;
                _view.Message = T("Quota updated", "تم تحديث الحصة");
            }

            // Persist whatever changed, so a restart can show it straight away.
            if (readings != _savedReadingCount)
            {
                _savedReadingCount = readings;
                _session.SaveCache(_view.Accounts.Select(row => row.Account).ToArray());
            }

            var latestSuccess = snapshots.Max(s => s.LastSuccessUtc ?? DateTimeOffset.MinValue);
            if (latestSuccess > _lastMetadataSyncUtc && !_syncingMetadata)
            {
                _lastMetadataSyncUtc = latestSuccess;
                _ = SyncMetadataFromProfilesAsync(_session);
            }
        }
    }

    private bool _showedReading;
    private int _savedReadingCount;
    private DateTimeOffset _lastMetadataSyncUtc;
    private bool _syncingMetadata;

    private async Task SyncMetadataFromProfilesAsync(AccountSession session)
    {
        _syncingMetadata = true;
        try
        {
            var (changed, accounts) = await Task.Run(session.SyncAccountMetadata).ConfigureAwait(false);
            if (!changed || _closing || _stop.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_closing || _stop.IsCancellationRequested) return;
                _view.Sync(accounts);
                Tick();
            });
        }
        catch (Exception)
        {
            // Optional metadata sync must never interrupt periodic display updates.
        }
        finally
        {
            _syncingMetadata = false;
        }
    }

    private string FormatInterval(int n) =>
        T($"Every {n} min", n == 1 ? "كل دقيقة" : n <= 10 ? $"كل {n} دقائق" : $"كل {n} دقيقة");

    private void UpdateInterval()
    {
        _view.Interval = _savedMinutes is int n ? FormatInterval(n) : "—";
    }

    private async Task RunAsync(Func<AccountSession, CancellationToken, Task<string>> work)
    {
        if (!_view.Ready || _session is null || _closing || _stop.IsCancellationRequested) return;
        _view.Ready = false;
        _view.Message = T("Working…", "جارٍ تنفيذ العملية…");
        _operation = RunCoreAsync(_session, work);
        await _operation;
    }

    private async Task RunCoreAsync(AccountSession session, Func<AccountSession, CancellationToken, Task<string>> work)
    {
        string message;
        try
        {
            message = await Task.Run(() => work(session, _stop.Token));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        catch (Exception error) { App.Log.Record(Operation.AccountWork, error); message = T("Unable to complete the operation.", "تعذّر إكمال العملية."); }
        if (_closing || _stop.IsCancellationRequested) return;
        try
        {
            var accounts = await Task.Run(session.Reload);
            if (_closing || _stop.IsCancellationRequested) return;
            _view.Sync(accounts);
            UpdateInterval();
            Tick();
            _view.Message = message;
            _view.Ready = true;
        }
        catch (Exception error)
        {
            App.Log.Record(Operation.Reload, error);
            if (_closing) return;
            _stop.Cancel();
            _presentationTimer.Stop();
            _view.Ready = false;
            _view.Message = Label("LoadFailed");
        }
    }

    private void AddShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        OpenPage(AccountsTab);
        AccountName.Focus();
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!_view.Ready) return;
        var name = AccountName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || name.Contains('@'))
        {
            _view.Message = T("Enter an account label without an email address.", "أدخل اسمًا صالحًا، دون بريد إلكتروني.");
            return;
        }
        bool added = false;
        await RunAsync(async (session, token) =>
        {
            var result = await session.AddAsync(name, token).ConfigureAwait(false);
            added = result == AccountLifecycleOutcome.PendingAuthentication;
            return result == AccountLifecycleOutcome.PendingAuthentication
                ? T("Saved locally · Google connection pending", "حُفظ محلياً · بانتظار ربط Google")
                : T("Could not add this label. Check the name and storage.", "تعذّرت الإضافة. تحقّق من الاسم والتخزين.");
        });
        if (added && !_closing) AccountName.Clear();
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        if (!_view.Ready || sender is not Button { Tag: Guid id }) return;

        if (MessageBox.Show(this, T(
                "Your browser will open for Google sign-in. Choose the Google account you want for this label, then return here. The app never sees your password.",
                "سيُفتح المتصفح لتسجيل الدخول إلى Google. اختر حساب Google الذي تريده لهذا الاسم، ثم ارجع هنا. التطبيق لا يرى كلمة مرورك."),
                T("Link this account", "ربط هذا الحساب"),
                MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;

        await RunAsync(async (session, token) =>
        {
            var result = await session.LinkAsync(id, token).ConfigureAwait(false);
            if (result is AccountLifecycleOutcome.Verified or AccountLifecycleOutcome.PendingVerification)
            {
                var accounts = session.Reload();
                await Dispatcher.InvokeAsync(() => _view.Sync(accounts));
                session.Start(accounts, _stop.Token);
            }

            return result switch
            {
                AccountLifecycleOutcome.Verified or AccountLifecycleOutcome.PendingVerification
                    => T("Account linked and quota updated.", "تم ربط الحساب وتحديث الحصة."),
                AccountLifecycleOutcome.DuplicateIdentity
                    => T("This Google account is already linked under another label.", "حساب Google هذا مربوط بالفعل تحت اسم آخر."),
                AccountLifecycleOutcome.AuthenticationRequired
                    => T("Sign-in was not completed. Try again and finish the browser step.", "لم يكتمل تسجيل الدخول. أعد المحاولة وأكمل خطوة المتصفح."),
                _ => T("Link failed. Check that the Antigravity CLI is signed in and retry.", "فشل الربط. تحقّق من تسجيل الدخول في أداة Antigravity وحاول مجدداً.")
            };
        });
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || sender is not Button { Tag: AccountView row }) return;
        row.RevealAddress(!row.IsAddressRevealed);
    }

    /// <summary>
    /// Manual refresh: reads every eligible account now instead of waiting for the interval.
    /// The reads still run one at a time through the same scheduler, so this cannot overlap an
    /// automatic cycle or start a second read for an account that is already being read.
    /// </summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_view.Ready || _session is null || _closing) return;
        var ids = _view.Accounts.Where(row => AccountView.IsEligible(row.Account))
            .Select(row => row.Account.Id)
            .ToArray();

        if (ids.Length == 0)
        {
            _view.Message = T("Nothing to refresh yet.", "لا يوجد ما يُحدَّث بعد.");
            return;
        }

        await RunAsync(async (session, token) =>
        {
            // Launch every eligible account into the scheduler so its MaxConcurrentReads gate
            // paces them (3 at a time) instead of waiting for each account sequentially.
            var reads = ids.Select(async id =>
            {
                try
                {
                    await session.Scheduler.RefreshNowAsync(id, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // This account failed; the others are still worth reading.
                }
            }).ToArray();

            await Task.WhenAll(reads).ConfigureAwait(false);
            session.SyncAccountMetadata();
            return T("Refreshed every account.", "تم تحديث كل الحسابات.");
        });
    }

    /// <summary>
    /// Deletes profile folders left behind by an older removal that kept them on purpose. Only
    /// directories that look exactly like an app-owned profile and belong to no stored account
    /// are candidates; the cleanup never runs while accounts are being read.
    /// </summary>
    private async void Cleanup_Click(object sender, RoutedEventArgs e)
    {
        if (!_view.Ready || _session is null || _closing) return;

        if (MessageBox.Show(
                T("Delete leftover profile folders that belong to no account?",
                    "هل تريد حذف مجلدات الملفات المتبقية التي لا تنتمي لأي حساب؟"),
                T("Clean up", "تنظيف"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        await RunAsync(async (session, token) =>
        {
            var removed = await Task.Run(session.PurgeOrphanProfiles, token).ConfigureAwait(false);
            return removed == 0
                ? T("No leftover profile folders.", "لا يوجد مجلدات متبقية.")
                : T($"Removed {removed} leftover profile folder(s).", $"تم حذف {removed} مجلد متبقٍ.");
        });
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (!_view.Ready || sender is not Button { Tag: Guid id }) return;
        if (MessageBox.Show(this, T("Remove this local account and delete its app-owned profile data? Your IDE and other sessions are not affected.", "إزالة هذا الحساب وحذف ملفات البروفايل الخاصة به داخل التطبيق؟ لن تتأثر جلساتك في IDE أو البرامج الأخرى."),
                T("Confirm removal", "تأكيد الإزالة"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunAsync(async (session, token) =>
        {
            var result = await session.RemoveAsync(id, token).ConfigureAwait(false);
            return result == AccountLifecycleOutcome.Removed ? T("Local account label removed.", "أُزيل الاسم المحلي.") : T("Removal incomplete. Check the status and retry.", "الإزالة غير مكتملة؛ راجع الحالة وحاول مجددًا.");
        });
    }

    private void ApplyInterval(int minutes)
    {
        if (_closing || !_settingsLoaded) return;
        _requestedMinutes = minutes;
        _session?.Scheduler.SetRefreshInterval(TimeSpan.FromMinutes(minutes));
        QueueAppearance();
    }

    private void SaveCustomInterval_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || !_settingsLoaded) return;
        if (!int.TryParse(CustomIntervalInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ||
            minutes < AppSettings.MinRefreshIntervalMinutes || minutes > AppSettings.MaxRefreshIntervalMinutes)
        {
            CustomIntervalError.Text = Label("CustomIntervalHint");
            CustomIntervalError.Visibility = Visibility.Visible;
            CustomIntervalInput.Focus();
            CustomIntervalInput.SelectAll();
            return;
        }
        DismissCustomInterval();
        ApplyInterval(minutes);
    }

    private void CancelCustomInterval_Click(object sender, RoutedEventArgs e) => DismissCustomInterval();

    private void CustomInterval_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            SaveCustomInterval_Click(sender, e);
        }
    }

    private Task BeginDrain()
    {
        _presentationTimer.Stop();
        _view.Ready = false;
        Header.IsEnabled = Full.IsEnabled = Compact.IsEnabled = Overlay.IsEnabled = CustomIntervalOverlay.IsEnabled = false;
        if (_menu is not null) _menu.IsOpen = false;
        if (_intervalMenu is not null) _intervalMenu.IsOpen = false;
        _activation?.Stop();
        // Appearance writes already accepted by the UI must finish. No new work can start.
        return Task.WhenAll(_stop.CancelAsync(), _operation, _appearanceLoad,
            _writer?.Drain ?? Task.CompletedTask, _activationWatch, _activationCheck,
            _activation?.Completion ?? Task.CompletedTask);
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_exit.State is ExitState.Draining or ExitState.Finished) return;
        ShutdownPanel.Visibility = Visibility.Visible;
        RetryExit.Visibility = Visibility.Collapsed;
        ShutdownText.Text = Label("Stopping");
        if (!await _exit.TryExitAsync(BeginDrain, TimeSpan.FromSeconds(10), App.Log))
        {
            RestoreWindow();
            SetMode(Mode.Dashboard);
            ShutdownText.Text = Label("ExitTimeout");
            RetryExit.Visibility = Visibility.Visible;
            RetryExit.Focus();
            return;
        }
        DisposeShell();
        _stop.Dispose();
        _allowClose = true;
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }
}

internal enum CloseAction { Hide, Minimize, Exit }
internal static class ShellPolicy
{
    public static CloseAction Close(bool preference, bool initialized, bool recovery) =>
        !preference ? CloseAction.Exit : initialized && recovery ? CloseAction.Hide : CloseAction.Minimize;
}

internal enum ExitState { Running, Draining, Retry, Finished }

// Called only on the dispatcher. A retry rejoins the original work without restarting it.
internal sealed class ShutdownCoordinator
{
    private Task? _drain;
    public ExitState State { get; private set; }

    public async Task<bool> TryExitAsync(Func<Task> begin, TimeSpan timeout, LocalDiagnostics log)
    {
        if (State is ExitState.Draining or ExitState.Finished) return false;
        State = ExitState.Draining;
        try
        {
            _drain ??= begin();
            await _drain.WaitAsync(timeout);
        }
        catch (Exception error)
        {
            log.Record(Operation.Drain, error);
            if (_drain?.IsCompleted != true)
            {
                State = ExitState.Retry;
                return false;
            }
            // WhenAll is terminal, including every failed or cancelled task.
            _ = _drain.Exception;
        }
        State = ExitState.Finished;
        return true;
    }
}
