using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AiQuotaMonitor.Presentation;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor;

public partial class MainWindow
{
    private enum Mode { Dashboard, Floating, Mini }
    private Mode _mode;
    private Rect _dashboardBounds;
    private bool _wasMaximized;
    private NotificationIcon? _tray;
    private ContextMenu? _menu;
    private ContextMenu? _intervalMenu;
    private IInputElement? _detailsOpener;

    private string T(string en, string ar) => _view.Arabic ? ar : en;
    private string Label(string key) => (string)FindResource("Ui" + key);

    private void InitializeShell()
    {
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            MaxButton.Content = maximized ? "\uE923" : "\uE922";
            ShellBorder.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(14);
            ShellBorder.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
            Header.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(13, 13, 0, 0);
        };
        SourceInitialized += (_, _) => SetupTray();
        Closed += (_, _) => DisposeShell();
    }

    private SingleInstanceActivation? _activation;
    private bool _trayInitialized, _activationVerified;
    private Task _activationCheck = Task.CompletedTask;
    private bool _closing => _exit.State != ExitState.Running;
    private readonly IStartupRegistration _startup = new WindowsStartupRegistration();
    private bool _syncingChoices;
    private bool _trayPreference = true;
    private bool _startupPreference;
    private bool _settingsLoaded, _languageTouched, _pinTouched, _trayTouched;
    private AppearanceWriter? _writer;
    private System.Windows.Interop.HwndSource? _source;
    private uint _shellRestart;
    private bool _disposedShell;

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    internal static (int X, int Y, int Width, int Height) ComputeMaximizeBounds(
        int monitorLeft, int monitorTop, int workLeft, int workTop, int workRight, int workBottom) =>
        (Math.Abs(workLeft - monitorLeft),
         Math.Abs(workTop - monitorTop),
         Math.Max(0, workRight - workLeft),
         Math.Max(0, workBottom - workTop));

    private static bool ApplyWorkAreaMaximize(IntPtr hwnd, IntPtr lParam)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return false;
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;

        var (x, y, width, height) = ComputeMaximizeBounds(
            info.Monitor.Left, info.Monitor.Top,
            info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
        if (width <= 0 || height <= 0) return false;

        var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<MinMaxInfo>(lParam);
        mmi.MaxPosition.X = x;
        mmi.MaxPosition.Y = y;
        mmi.MaxSize.X = width;
        mmi.MaxSize.Y = height;
        System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
        return true;
    }

    internal void StartActivation(string sid)
    {
        if (_closing) return;
        try
        {
            _activation = new SingleInstanceActivation(sid, () => Dispatcher.InvokeAsync(() =>
            {
                if (_closing) return false;
                RestoreWindow();
                var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                return !_closing && IsVisible && ShowInTaskbar && WindowState != WindowState.Minimized &&
                       handle != IntPtr.Zero && IsWindowVisible(handle) && !IsIconic(handle);
            }).Task, App.Log);
            _activationWatch = WatchActivationAsync(_activation);
            _activationCheck = VerifyActivationAsync(sid);
        }
        catch (Exception error) { App.Log.Record(Operation.Activation, error); }
        UpdateCloseHint();
    }

    private async Task VerifyActivationAsync(string sid)
    {
        _activationVerified = await SingleInstanceActivation.VerifyAsync(
            () => SingleInstanceActivation.RequestAsync(sid, TimeSpan.FromSeconds(3)), App.Log);
        if (!_closing) UpdateCloseHint();
    }

    private Task _activationWatch = Task.CompletedTask;
    private async Task WatchActivationAsync(SingleInstanceActivation listener)
    {
        await listener.Completion;
        if (_closing) return;
        if (!IsVisible) RestoreWindow();
        UpdateCloseHint();
    }

    private readonly System.Windows.Threading.DispatcherTimer _trayCheck = new()
        { Interval = TimeSpan.FromSeconds(3) };

    private void SetupTray()
    {
        try
        {
            _shellRestart = RegisterWindowMessage("TaskbarCreated");
            _source = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            if (_source is null || _shellRestart == 0) throw new InvalidOperationException();
            _source.AddHook(ShellMessage);
            using var stream = Application.GetResourceStream(new Uri("Resources/Monitor.ico", UriKind.Relative)).Stream;
            using var image = new System.Drawing.Icon(stream, 32, 32);
            _tray = new NotificationIcon(_source.Handle, (System.Drawing.Icon)image.Clone(), Title);
            _trayCheck.Tick += (_, _) => CheckTray();
            CheckTray();
        }
        catch (Exception error) { App.Log.Record(Operation.Tray, error); }
    }

    private void CheckTray()
    {
        if (_closing || _disposedShell) return;
        try
        {
            _trayInitialized = _tray?.EnsureRegistered() == true;
            if (!_trayInitialized)
            {
                _trayCheck.Stop();
                if (!IsVisible) RestoreWindow();
            }
            else if (!IsVisible) _trayCheck.Start();
            else _trayCheck.Stop();
        }
        catch (Exception error)
        {
            App.Log.Record(Operation.Tray, error);
            _trayInitialized = false;
            _trayCheck.Stop();
            if (!IsVisible) RestoreWindow();
        }
        UpdateCloseHint();
    }

    private IntPtr ShellMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmGetMinMaxInfo)
        {
            if (ApplyWorkAreaMaximize(hwnd, lParam)) handled = true;
            return IntPtr.Zero;
        }
        if (_closing || _disposedShell) return IntPtr.Zero;
        if (message == _shellRestart)
        {
            _trayInitialized = false;
            App.Log.Record(Operation.ShellRestart);
            _ = Dispatcher.BeginInvoke(new Action(CheckTray));
        }
        else if (message == NotificationIcon.Callback)
        {
            handled = true;
            int action = (int)(lParam.ToInt64() & 0xffff);
            // NOTIFYICON_VERSION_4: NIN_SELECT, NIN_KEYSELECT, WM_CONTEXTMENU.
            if (action is 0x400 or 0x401 or 0x7b || (wParam == (IntPtr)1 && action is 0x202 or 0x205))
                _ = Dispatcher.BeginInvoke(new Action(() => TrayClick(action is 0x7b or 0x205)));
        }
        return IntPtr.Zero;
    }

    private void TrayClick(bool context)
    {
        if (_closing || _disposedShell) return;
        try
        {
            if (context) ShowMenu();
            else RestoreWindow();
        }
        catch (Exception error)
        {
            App.Log.Record(Operation.Tray, error);
            RestoreWindow();
        }
    }

    private void DisposeShell()
    {
        if (_disposedShell) return;
        _disposedShell = true;
        static void Release(Action action)
        {
            try { action(); }
            catch (Exception e) { App.Log.Record(Operation.Cleanup, e); }
        }
        if (_menu is not null) Release(() => _menu.IsOpen = false);
        if (_intervalMenu is not null) Release(() => _intervalMenu.IsOpen = false);
        Release(() => BrandWordmark.Stop());
        if (_source is not null) Release(() => _source.RemoveHook(ShellMessage));
        _trayCheck.Stop();
        if (_tray is not null) Release(_tray.Dispose);
        if (_activation is not null) Release(_activation.Dispose);
    }

    private CloseAction ActionFor(bool hide) =>
        ShellPolicy.Close(hide, _trayInitialized, _activationVerified && _activation?.Ready == true);

    private string TrayFallback => _tray?.AccessDenied == true ? "TrayDenied" : "Fallback";

    private void UpdateCloseHint()
    {
        var fallback = "Ui" + TrayFallback;
        var key = ActionFor(_trayPreference) switch
        {
            CloseAction.Hide => "UiTray",
            CloseAction.Minimize => fallback,
            _ => "UiExit"
        };
        CloseButton.SetResourceReference(ToolTipProperty, key);
        CloseButton.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, key);
        var canHide = ActionFor(true) == CloseAction.Hide;
        TrayButton.SetResourceReference(ToolTipProperty, canHide ? "UiTray" : fallback);
        TrayButton.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, canHide ? "UiTray" : fallback);
        TrayHint.SetResourceReference(TextBlock.TextProperty, canHide ? "UiTrayHint" : fallback);
    }

    private void RestoreWindow()
    {
        _trayCheck.Stop();
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Tick();
    }

    private void ShowMenu()
    {
        if (_menu is not null) _menu.IsOpen = false;
        var menu = new ContextMenu
        {
            Template = (ControlTemplate)FindResource("TraySurface"),
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            Background = (Brush)FindResource("ShellFill"),
            BorderBrush = Brushes.SteelBlue, BorderThickness = new Thickness(1),
            Padding = new Thickness(6), MinWidth = 222, HasDropShadow = true
        };
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(menu, TextRenderingMode.Grayscale);
        _menu = menu;
        void Entry(string glyph, string text, Action run, bool enabled = true)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Width = 194 };
            panel.Children.Add(new TextBlock { Text = glyph, Foreground = Brushes.AliceBlue, Style = (Style)FindResource("Glyph"), Margin = new Thickness(8,0,14,0) });
            panel.Children.Add(new TextBlock { Text = text, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
            var button = new MenuItem { Header = panel, Style = (Style)FindResource("TrayEntry"), IsEnabled = enabled };
            System.Windows.Automation.AutomationProperties.SetName(button, text);
            button.Click += (_, _) => { menu.IsOpen = false; if (!_closing) run(); };
            menu.Items.Add(button);
        }
        Entry("\uE7F4", Title, () => OpenPage(DashboardTab));

        Entry("\uE713", Label("Settings"), () => OpenPage(SettingsTab));
        Entry("\uE946", Label("About"), () => OpenPage(AboutTab));
        Entry("\uE7E8", Label("Exit"), Close);
        menu.IsOpen = true;
    }

    private async Task LoadAppearanceAsync()
    {
        try
        {
            var store = await Task.Run(() => AppearanceStore.ForUser(_storage.Value));
            var saved = await Task.Run(store.Load);
            var startupEnabled = await Task.Run(_startup.IsEnabled);
            _savedMinutes = saved.Minutes;
            _startupPreference = startupEnabled;
            var merged = new Appearance(_languageTouched ? (_view.Arabic ? "ar" : "en") : saved.Language,
                _pinTouched ? Topmost : saved.Pinned, _trayTouched ? _trayPreference : saved.Tray,
                saved.Minutes, startupEnabled);
            if (_closing)
            {
                if (merged != saved) await Task.Run(() => store.Save(merged));
                return;
            }
            _writer = new AppearanceWriter(value => Task.Run(() => store.Save(value)), AppearanceSaved);
            _settingsLoaded = true;
            IntervalButton.IsEnabled = true;
            StartupOn.IsEnabled = StartupOff.IsEnabled = true;
            SyncStartupToggle(_startupPreference);
            UpdateInterval();
            ApplyAppearance(merged.Language == "ar", merged.Pinned, merged.Tray);
            if (merged != saved) QueueAppearance();
        }
        catch (Exception e)
        {
            App.Log.Record(Operation.SettingsRead, e);
            _settingsLoaded = true;
            if (!_closing) AppearanceSaved(e);
        }
    }

    private void AppearanceSaved(Exception? error)
    {
        if (error is not null && _writer is not null) App.Log.Record(Operation.SettingsWrite, error);
        if (_closing) return;
        Unsaved.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        if (error is not null)
        {
            _view.Message = Label("Unsaved");
            return;
        }
        if (_requestedMinutes is int minutes)
        {
            _savedMinutes = minutes;
            _requestedMinutes = null;
            UpdateInterval();
        }
        _view.Message = T("Settings saved.", "حُفظت الإعدادات.");
    }

    private void QueueAppearance()
    {
        if (!_settingsLoaded) return;
        if (_writer is null) { _view.Message = Label("Unsaved"); return; }
        _writer.Submit(new Appearance(_view.Arabic ? "ar" : "en", Topmost, _trayPreference, _requestedMinutes, _startupPreference));
    }

    private void SyncStartupToggle(bool enabled)
    {
        _syncingChoices = true;
        try
        {
            (enabled ? StartupOn : StartupOff).IsChecked = true;
        }
        finally { _syncingChoices = false; }
    }

    private async void Startup_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingChoices || _closing || !_settingsLoaded) return;
        bool desired = sender == StartupOn;
        StartupOn.IsEnabled = StartupOff.IsEnabled = false;
        try
        {
            var result = await Task.Run(() =>
            {
                bool ok = _startup.TrySetEnabled(desired, out var error);
                return (ok, error);
            });
            if (_closing) return;
            if (!result.ok)
            {
                if (result.error is not null) App.Log.Record(Operation.StartupRegistration, result.error);
                SyncStartupToggle(_startupPreference);
                _view.Message = T("Could not update Windows startup setting.", "تعذّر تحديث إعداد التشغيل التلقائي مع ويندوز.");
                return;
            }
            _startupPreference = desired;
            QueueAppearance();
        }
        catch (Exception error)
        {
            App.Log.Record(Operation.StartupRegistration, error);
            if (!_closing)
            {
                SyncStartupToggle(_startupPreference);
                _view.Message = T("Could not update Windows startup setting.", "تعذّر تحديث إعداد التشغيل التلقائي مع ويندوز.");
            }
        }
        finally
        {
            if (!_closing) StartupOn.IsEnabled = StartupOff.IsEnabled = true;
        }
    }

    private void ApplyAppearance(bool arabic, bool pinned, bool tray)
    {
        _trayPreference = tray;
        if (_view.Arabic != arabic)
        {
            _view.Arabic = arabic;
            InterfaceText.Apply(Application.Current.Resources, arabic);
            UpdateInterval();
            RenderCliStatus();
            if (_view.Ready) _view.Message = string.Empty;
            Tick();
        }
        Topmost = pinned;
        PinButton.Foreground = Topmost ? Brushes.Cyan : Brushes.White;
        PinButton.ToolTip = Label(Topmost ? "UnpinHint" : "PinHint");
        _syncingChoices = true;
        try
        {
            (Topmost ? PinOn : PinOff).IsChecked = true;
            (_trayPreference ? TrayOn : TrayOff).IsChecked = true;
        }
        finally { _syncingChoices = false; }
        UpdateCloseHint();
        var standard = (Style)FindResource(typeof(Button));
        var selected = (Style)FindResource("PrimaryButton");
        English.Style = _view.Arabic ? standard : selected;
        Arabic.Style = _view.Arabic ? selected : standard;
    }

    private void Choice_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingChoices || _closing) return;
        bool pin = sender == PinOn || sender == PinOff;
        if (pin) _pinTouched = true;
        else _trayTouched = true;
        ApplyAppearance(_view.Arabic, pin ? sender == PinOn : Topmost, pin ? _trayPreference : sender == TrayOn);
        QueueAppearance();
    }

    private void Language_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || sender is not Button { Tag: string language }) return;
        _languageTouched = true;
        ApplyAppearance(language == "ar", Topmost, _trayPreference);
        QueueAppearance();
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        _pinTouched = true;
        ApplyAppearance(_view.Arabic, !Topmost, _trayPreference);
        QueueAppearance();
    }

    private void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        var rows = App.Log.Snapshot().Reverse().Take(12)
            .Select(item => $"{item.Utc:HH:mm:ss} UTC  {item.Operation}  {item.Outcome} {item.Code:X8}");
        MessageBox.Show(this, string.Join(Environment.NewLine, rows.DefaultIfEmpty("—")), Label("Diagnostics"));
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        Dashboard.Visibility = sender == DashboardTab ? Visibility.Visible : Visibility.Collapsed;
        Accounts.Visibility = sender == AccountsTab ? Visibility.Visible : Visibility.Collapsed;
        Settings.Visibility = sender == SettingsTab ? Visibility.Visible : Visibility.Collapsed;
        About.Visibility = sender == AboutTab ? Visibility.Visible : Visibility.Collapsed;
        if (sender == AboutTab) BrandWordmark.Play();
        else BrandWordmark.Stop();
    }

    private void OpenPage(RadioButton tab)
    {
        RestoreWindow();
        DismissDetails();
        DismissCustomInterval();
        DismissCliSetup();
        SetMode(Mode.Dashboard);
        bool alreadyOnAbout = tab == AboutTab && tab.IsChecked == true;
        tab.IsChecked = true;
        if (alreadyOnAbout) BrandWordmark.Play();
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountView row } button) return;
        _detailsOpener = button;
        Overlay.DataContext = row;
        Overlay.Visibility = Visibility.Visible;
        Header.IsEnabled = Full.IsEnabled = false;
        Dismiss.Focus();
    }

    private void DismissDetails()
    {
        if (Overlay.Visibility != Visibility.Visible) return;
        Overlay.Visibility = Visibility.Collapsed;
        Overlay.DataContext = null;
        Header.IsEnabled = Full.IsEnabled = true;
        _detailsOpener?.Focus();
        _detailsOpener = null;
    }

    private void SetMode(Mode next)
    {
        if (next == _mode) return;
        if (_mode == Mode.Dashboard)
        {
            _wasMaximized = WindowState == WindowState.Maximized;
            _dashboardBounds = _wasMaximized ? RestoreBounds : new Rect(Left, Top, ActualWidth, ActualHeight);
            WindowState = WindowState.Normal;
        }
        _mode = next;
        Tag = next.ToString();
        bool full = next == Mode.Dashboard, mini = next == Mode.Mini;
        Full.Visibility = MinButton.Visibility = MaxButton.Visibility = Spacer.Visibility =
            full ? Visibility.Visible : Visibility.Collapsed;
        Compact.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        Header.Height = full ? 71 : mini ? 43 : 57;
        Logo.Height = full ? 51 : mini ? 23 : 33;
        Logo.Margin = full ? new Thickness(8,0,11,0) : new Thickness(0,0,5,0);
        Brand.FontSize = full ? 21 : mini ? 12 : 16;
        Brand.Text = Title;
        ResizeMode = full ? ResizeMode.CanResize : ResizeMode.NoResize;
        MinWidth = full ? 990 : 200;
        MinHeight = full ? 545 : 165;
        CompactLabels.Width = mini ? 148 : 168;
        Swap.Content = mini ? "\uE8A7" : "\uECA5";
        UpdateCloseHint();
        if (full)
        {
            Width = _dashboardBounds.Width;
            Height = _dashboardBounds.Height;
            Left = _dashboardBounds.Left;
            Top = _dashboardBounds.Top;
            if (_wasMaximized) WindowState = WindowState.Maximized;
        }
        else
        {
            Width = mini ? 290 : 388;
            Height = Math.Min(SystemParameters.WorkArea.Height - 20,
                (mini ? 128 : 146) + Math.Clamp(_view.Accounts.Count, 2, 8) * (mini ? 54 : 62));
            var screen = SystemParameters.WorkArea;
            if (Left >= screen.Left && Left < screen.Right) Left = Math.Min(Left, screen.Right - Width);
            if (Top >= screen.Top && Top < screen.Bottom) Top = Math.Min(Top, screen.Bottom - Height);
        }
    }

    private void Window_Key(object sender, KeyEventArgs e)
    {
        if (_closing) return;
        if (e.Key == Key.Q && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (e.Key != Key.Escape) return;
        if (CliSetupOverlay.Visibility == Visibility.Visible) DismissCliSetup();
        else if (CustomIntervalOverlay.Visibility == Visibility.Visible) DismissCustomInterval();
        else if (Overlay.Visibility == Visibility.Visible) DismissDetails();
        else if (_mode != Mode.Dashboard) OpenPage(DashboardTab);
    }
    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) Maximize_Click(sender, e);
        else if (e.LeftButton == MouseButtonState.Pressed && WindowState == WindowState.Normal) DragMove();
    }

    private static readonly int[] IntervalPresets = { 3, 5, 10, 15, 20 };

    private void IntervalMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || !_settingsLoaded) return;
        if (_intervalMenu is not null) _intervalMenu.IsOpen = false;

        var menu = new ContextMenu
        {
            Template = (ControlTemplate)FindResource("TraySurface"),
            PlacementTarget = IntervalButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            VerticalOffset = 6,
            Background = (Brush)FindResource("ShellFill"),
            BorderBrush = Brushes.SteelBlue,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            MinWidth = 176,
            HasDropShadow = true
        };
        TextOptions.SetTextFormattingMode(menu, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(menu, TextRenderingMode.Grayscale);
        _intervalMenu = menu;

        var current = _savedMinutes;
        var isCustom = current is int m && !IntervalPresets.Contains(m);

        void AddOption(string label, bool selected, Action onClick)
        {
            var panel = new DockPanel { MinWidth = 152 };
            var check = new TextBlock
            {
                Text = selected ? "\uE73E" : "",
                Width = 22,
                Foreground = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC)),
                Style = (Style)FindResource("Glyph"),
                FontSize = 13,
                Margin = new Thickness(4, 0, 8, 0)
            };
            DockPanel.SetDock(check, Dock.Left);
            panel.Children.Add(check);
            panel.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xD9, 0xE6, 0xFF)),
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            });
            var item = new MenuItem { Header = panel, Style = (Style)FindResource("TrayEntry") };
            System.Windows.Automation.AutomationProperties.SetName(item, label);
            item.Click += (_, _) => { menu.IsOpen = false; if (!_closing) onClick(); };
            menu.Items.Add(item);
        }

        foreach (var preset in IntervalPresets)
        {
            var minutes = preset;
            AddOption(FormatInterval(minutes), current == minutes, () => ApplyInterval(minutes));
        }

        var separatorTemplate = new ControlTemplate(typeof(Separator));
        var lineFactory = new FrameworkElementFactory(typeof(Border));
        lineFactory.SetValue(Border.HeightProperty, 1.0);
        lineFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x2A, 0x40, 0x67)));
        lineFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 4, 8, 4));
        separatorTemplate.VisualTree = lineFactory;
        menu.Items.Add(new Separator { Template = separatorTemplate });

        AddOption(Label("Custom"), isCustom, OpenCustomInterval);
        menu.IsOpen = true;
    }

    private void OpenCustomInterval()
    {
        if (_closing || !_settingsLoaded) return;
        CustomIntervalError.Visibility = Visibility.Collapsed;
        CustomIntervalInput.Text = _savedMinutes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "5";
        CustomIntervalOverlay.Visibility = Visibility.Visible;
        Header.IsEnabled = Full.IsEnabled = false;
        CustomIntervalInput.Focus();
        CustomIntervalInput.SelectAll();
    }

    private void DismissCustomInterval()
    {
        if (CustomIntervalOverlay.Visibility != Visibility.Visible) return;
        CustomIntervalOverlay.Visibility = Visibility.Collapsed;
        Header.IsEnabled = Full.IsEnabled = true;
        IntervalButton.Focus();
    }
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == Mode.Dashboard)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }
    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        CheckTray();
        if (_settingsLoaded && ActionFor(true) == CloseAction.Hide)
        {
            try
            {
                Hide();
                ShowInTaskbar = false;
                _trayCheck.Start();
                CheckTray();
                return;
            }
            catch (Exception error)
            {
                App.Log.Record(Operation.Tray, error);
                _trayInitialized = false;
                RestoreWindow();
                UpdateCloseHint();
            }
        }
        ShowInTaskbar = true;
        _view.Message = Label(TrayFallback);
        WindowState = WindowState.Minimized;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (_trayPreference) Hide_Click(sender, e);
        else Close();
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
    private void Floating_Click(object sender, RoutedEventArgs e) => SetMode(Mode.Floating);
    private void Mini_Click(object sender, RoutedEventArgs e) => SetMode(Mode.Mini);
    private void Back_Click(object sender, RoutedEventArgs e) => OpenPage(DashboardTab);
    private void SwitchCompact(object sender, RoutedEventArgs e) => SetMode(_mode == Mode.Mini ? Mode.Floating : Mode.Mini);
    private void Dismiss_Click(object sender, RoutedEventArgs e) => DismissDetails();
}
