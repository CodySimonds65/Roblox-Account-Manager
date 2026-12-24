using System.Collections.ObjectModel;
using System.Diagnostics;
using RobloxAccountManager.Platform.Windows;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using RobloxAccountManager.Core.Launch;
using RobloxAltClient.Models;
using RobloxAltClient.Plugins;
using RobloxAltClient.Services;

namespace RobloxAltClient;

public partial class MainWindow : Window
{
    private readonly AccountStore _accountStore = new();
    private readonly GamePresetStore _gamePresetStore = new();
    private readonly SingletonService _singletonService = new();
    private readonly UpdateService _updateService = new();
    private readonly CompatibilityService _compatibilityService = new();
    private readonly SettingsStore _settingsStore = new();
    private readonly RobloxLauncherService _robloxLauncherService = new();
    private readonly RobloxClientSettingsService _robloxClientSettingsService = new();
    private readonly RobloxMenuSettingsService _robloxMenuSettingsService = new();
    private SingletonUnlockSession? _singletonUnlockSession;
    private readonly ObservableCollection<AccountProfile> _accounts = [];
    private readonly ObservableCollection<LaunchQueueItem> _launchQueue = [];
    private readonly ObservableCollection<GamePreset> _games =
    [
        new("Dungeon Quest Reborn", "https://www.roblox.com/games/77649408247578/Dungeon-Quest-Reborn", true),
        new("Custom URL", "", true)
    ];

    private CoreWebView2Environment? _webEnvironment;
    private WebView2? _browser;
    private AccountProfile? _activeAccount;
    private TaskCompletionSource<RobloxProcessSnapshot?>? _externalLaunchRequest;
    private CancellationToken _externalLaunchCancellationToken;
    private Func<string, Task>? _externalLaunchPreparation;
    private CancellationTokenSource? _launchCancellation;
    private string? _lastLaunchUrl;
    private bool _isLaunching;
    private bool _singletonSettleRequired;
    private LauncherSettings _settings = new();
    private Point _accountDragStart;
    private bool _startupComplete;
    private bool _isClampingActivityLayout;
    private readonly object _pluginDiagnosticQueueGate = new();
    private readonly Queue<string> _pendingPluginDiagnostics = new();
    private int _pluginDiagnosticDispatchPending;

    public MainWindow()
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(LauncherBuildInfo.DiagnosticLabel))
            Title += $" — {LauncherBuildInfo.DiagnosticLabel}";
        WindowAppearance.ApplyModernChrome(this);
        ((App)Application.Current).PluginRuntime.Diagnostic += PluginRuntime_Diagnostic;
        ((App)Application.Current).PluginRuntime.Accounts.AccountExited += Accounts_AccountExited;
        ((App)Application.Current).PluginRuntime.ClientEmbeddings.EmbedFilter =
            accountId => _accounts.FirstOrDefault(profile => profile.Id == accountId)?.EmbedInClients ?? false;
        AccountsList.ItemsSource = _accounts;
        LaunchQueueList.ItemsSource = _launchQueue;
        GamePicker.ItemsSource = _games;
        GamePicker.SelectedIndex = 0;
        Loaded += MainWindow_Loaded;
        SourceInitialized += (_, _) =>
        {
            ClientsPanel.AttachToWindow(this);
            ClientsPanel.AccountEmbedded += () => Dispatcher.BeginInvoke(new Action(ShowClientsView));
        };
    }

    private void BrowseView_Click(object sender, RoutedEventArgs e) => ShowBrowseView();

    private void ClientsView_Click(object sender, RoutedEventArgs e) => ShowClientsView();

    private void ArrangeWindows_Click(object sender, RoutedEventArgs e)
    {
        var runtime = ((App)Application.Current).PluginRuntime;
        var action = (sender as FrameworkElement)?.Tag as string ?? "reset";
        var running = runtime.Accounts.Snapshot().Where(account => account.IsRunning).ToArray();
        var docked = running.Count(account => runtime.ClientEmbeddings.IsEmbedded(account.AccountId));
        // Docked clients are positioned by the Clients view, so Grid tiles them
        // inside it and Stack or Reset return it to one client at a time.
        // Undocked windows are arranged on the desktop.
        var clients = running.Where(account => !runtime.ClientEmbeddings.IsEmbedded(account.AccountId)).ToArray();
        if (docked > 0)
        {
            runtime.ClientEmbeddings.Tiled = action == "grid";
            if (action == "grid" || ClientsPanel.Visibility == Visibility.Visible) ShowClientsView();
            Log(action == "grid"
                ? $"Tiled {docked} docked client(s) in the Clients view."
                : $"Showing one docked client at a time ({docked} docked).");
        }
        if (clients.Length == 0)
        {
            if (docked == 0) Log("No running Roblox clients to arrange.");
            return;
        }
        var errors = action switch
        {
            "stack" => runtime.WindowArrangement.Stack(clients),
            "grid" => runtime.WindowArrangement.Grid(clients),
            _ => runtime.WindowArrangement.Reset(clients)
        };
        var verb = action switch { "stack" => "Stacked", "grid" => "Tiled", _ => "Reset" };
        Log(errors.Count == 0
            ? $"{verb} {clients.Length} undocked Roblox window(s)."
            : $"{verb} with {errors.Count} problem(s): {string.Join("; ", errors)}");
    }

    private void ShowClientsView()
    {
        BrowseViewButton.IsEnabled = true;
        ClientsViewButton.IsEnabled = false;
        BrowserHost.Visibility = Visibility.Collapsed;
        ClientsPanel.Visibility = Visibility.Visible;
        ClientsPanel.SetViewVisible(true);
    }

    private void ShowBrowseView()
    {
        BrowseViewButton.IsEnabled = false;
        ClientsViewButton.IsEnabled = true;
        ClientsPanel.SetViewVisible(false);
        ClientsPanel.Visibility = Visibility.Collapsed;
        BrowserHost.Visibility = Visibility.Visible;
    }

    private void WorkspaceGrid_LayoutUpdated(object? sender, EventArgs e)
    {
        if (_isClampingActivityLayout || WorkspaceGrid.ActualHeight <= 0)
        {
            return;
        }

        // GridSplitter resizes only the pixel-sized activity row, so it ignores
        // BrowserRow.MinHeight and lets the rows overflow the workspace. An
        // overflowing Grid squeezes the arranged activity row below its measured
        // height and the log stops rendering. Cap the row itself so both the
        // splitter and window resizes stop where the browser keeps its minimum.
        // Use desired sizes: an overflowing Grid also squeezes the Auto rows.
        var fixedHeight = WorkspaceHeader.DesiredSize.Height + PresetPanel.DesiredSize.Height
            + WorkspaceGrid.RowDefinitions[3].ActualHeight;
        var maxActivityHeight = Math.Max(ActivityRow.MinHeight,
            Math.Floor(WorkspaceGrid.ActualHeight - fixedHeight - BrowserRow.MinHeight));
        if (Math.Abs(ActivityRow.MaxHeight - maxActivityHeight) < 0.5)
        {
            return;
        }

        _isClampingActivityLayout = true;
        try
        {
            ActivityRow.MaxHeight = maxActivityHeight;
            if (ActivityRow.Height.IsAbsolute && ActivityRow.Height.Value > maxActivityHeight)
            {
                ActivityRow.Height = new GridLength(maxActivityHeight);
            }
        }
        finally
        {
            _isClampingActivityLayout = false;
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateService.ConfirmUpdatedLaunch(Environment.GetCommandLineArgs().Skip(1).ToArray());

        try
        {
            Log(LauncherBuildInfo.ActivityHeader);
            _settings = await _settingsStore.LoadAsync();
            // Older settings files do not contain game settings, and a hand-edited
            // file may contain explicit nulls. Keep those files usable with the
            // new optional fields and use a case-insensitive URL map.
            _settings.GameSettings ??= new GameSettings();
            var menuRecoveryCompleted = await _robloxMenuSettingsService.RecoverPendingAsync(Log);
            await _robloxClientSettingsService.RecoverPendingAsync(Log);
            if (menuRecoveryCompleted && !_settings.MasterVolumeMigrationCompleted)
            {
                if (!_settings.GameSettings.MasterVolumeLevel.HasValue &&
                    _robloxMenuSettingsService.TryReadMasterVolumeLevel(out var masterVolumeLevel))
                {
                    _settings.GameSettings.MasterVolumeLevel = masterVolumeLevel;
                    Log($"Imported Roblox's current master volume as the global {masterVolumeLevel * 10}% default.");
                }

                _settings.MasterVolumeMigrationCompleted = true;
                await _settingsStore.SaveAsync(_settings);
            }
            var normalizedOverrides = new Dictionary<string, GameSettings>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in _settings.GameOverrides ?? [])
            {
                if (pair.Value is not null && GamePreset.TryNormalizeRobloxGameUrl(pair.Key, out var normalizedKey))
                {
                    // Assignment deliberately makes duplicate legacy keys deterministic
                    // instead of crashing when only URL casing differs.
                    normalizedOverrides[normalizedKey] = pair.Value;
                }
            }

            _settings.GameOverrides = normalizedOverrides;
            await ApplyPendingDataCleanupAsync();
            ApplySettingsToControls();
            if (_settings.UpdateChecksEnabled && string.IsNullOrWhiteSpace(LauncherBuildInfo.DiagnosticLabel))
            {
                _ = CheckForUpdatesAsync();
            }
            else if (!string.IsNullOrWhiteSpace(LauncherBuildInfo.DiagnosticLabel))
                Log("Test build active. Launcher release updates are paused for this run; Roblox's own updater remains enabled.");
            else
            {
                Log("Automatic update checks are disabled in Settings.");
            }

            var loadedAccounts = await _accountStore.LoadAsync();
            for (var index = 0; index < loadedAccounts.Count; index++)
            {
                var account = loadedAccounts[index];
                account.SortOrder = index;
                _accounts.Add(account);
            }

            foreach (var preset in await _gamePresetStore.LoadAsync())
            {
                if (!string.IsNullOrWhiteSpace(preset.Name) &&
                    GamePreset.TryNormalizeRobloxGameUrl(preset.Url, out var normalizedUrl) &&
                    !_games.Any(game => string.Equals(game.Name, preset.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    var loadedPreset = new GamePreset(preset.Name, normalizedUrl)
                    {
                        Settings = preset.Settings?.Clone()
                    };
                    _games.Insert(_games.Count - 1, loadedPreset);
                    if (loadedPreset.Settings is not null &&
                        !_settings.GameOverrides.ContainsKey(normalizedUrl))
                    {
                        _settings.GameOverrides[normalizedUrl] = loadedPreset.Settings.Clone();
                    }
                }
            }

            ApplyRecentGameOrder();

            _webEnvironment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _accountStore.WebViewDataDirectory);

            Log("Ready. Add an account profile or select an existing one.");
            if (_accounts.Count > 0)
            {
                RestoreRememberedSelections();
            }

            RestoreRememberedGame();
            _startupComplete = true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Log("Microsoft WebView2 Runtime is not installed.");
            var answer = MessageBox.Show(
                this,
                "Microsoft WebView2 Runtime is required and was not found. Open Microsoft's official download page?",
                "WebView2 Runtime required",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://developer.microsoft.com/microsoft-edge/webview2/consumer/",
                    UseShellExecute = true
                });
            }
        }
        catch (Exception exception)
        {
            Log($"Startup error: {exception.Message}");
            MessageBox.Show(this, exception.Message, "Roblox Account Manager startup error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            Log($"Checking for updates (current version {_updateService.CurrentVersion.ToString(3)})...");
            var package = await _updateService.CheckAndDownloadAsync();
            if (package is null)
            {
                Log("Roblox Account Manager is up to date.");
                return;
            }

            Log($"Update {package.Tag} downloaded and verified.");
            var answer = MessageBox.Show(
                this,
                $"Roblox Account Manager {package.Tag} is ready. Restart now to install it?",
                "Update ready",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes)
            {
                Log("Update postponed until the next launch.");
                return;
            }

            UpdateService.StartInstaller(package);
            Application.Current.Shutdown();
        }
        catch (Exception exception)
        {
            Log($"Update check skipped: {exception.Message}");
        }
    }

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new InputDialog(embedInClients: false) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var account = new AccountProfile
        {
            Label = dialog.AccountLabel,
            Group = dialog.AccountGroup,
            EmbedInClients = dialog.EmbedInClients,
            SortOrder = _accounts.Count
        };
        _accounts.Add(account);
        await _accountStore.SaveAsync(_accounts);
        AccountsList.SelectedItem = account;
        Log($"Created isolated browser profile for {account.Label}. Sign in directly on Roblox's page.");
    }

    private async void EditAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not AccountProfile account)
        {
            MessageBox.Show(this, "Select one account profile to edit.", "No profile selected");
            return;
        }

        var dialog = new InputDialog(account.Label, account.Group, account.EmbedInClients) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        account.Label = dialog.AccountLabel;
        account.Group = dialog.AccountGroup;
        account.EmbedInClients = dialog.EmbedInClients;
        await _accountStore.SaveAsync(_accounts);
        ((App)Application.Current).PluginRuntime.ClientEmbeddings.NotifyFilterChanged();
        AccountsList.Items.Refresh();
        if (_activeAccount?.Id == account.Id)
        {
            ActiveProfileText.Text = account.Label;
        }

        Log($"Updated account profile: {account.Label}.");
    }

    private void SelectAllAccounts_Click(object sender, RoutedEventArgs e) => AccountsList.SelectAll();

    private void SelectNoAccounts_Click(object sender, RoutedEventArgs e) => AccountsList.UnselectAll();

    private async void ToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountProfile account })
        {
            return;
        }

        e.Handled = true;
        account.IsFavorite = !account.IsFavorite;
        ReorderAccountsForDisplay();
        await SaveAccountOrderAsync();
        AccountsList.Items.Refresh();
        AccountsList.ScrollIntoView(account);
        Log($"{(account.IsFavorite ? "Favorited" : "Unfavorited")} profile: {account.Label}.");
    }

    private void ReorderAccountsForDisplay()
    {
        var orderedAccounts = AccountStore.OrderForDisplay(_accounts);
        for (var targetIndex = 0; targetIndex < orderedAccounts.Count; targetIndex++)
        {
            var currentIndex = _accounts.IndexOf(orderedAccounts[targetIndex]);
            if (currentIndex != targetIndex)
            {
                _accounts.Move(currentIndex, targetIndex);
            }
        }
    }

    private async void MoveAccountUp_Click(object sender, RoutedEventArgs e) => await MoveSelectedAccountAsync(-1);

    private async void MoveAccountDown_Click(object sender, RoutedEventArgs e) => await MoveSelectedAccountAsync(1);

    private async Task MoveSelectedAccountAsync(int offset)
    {
        if (AccountsList.SelectedItem is not AccountProfile account)
        {
            return;
        }

        var oldIndex = _accounts.IndexOf(account);
        var newIndex = Math.Clamp(oldIndex + offset, 0, _accounts.Count - 1);
        if (newIndex == oldIndex)
        {
            return;
        }

        if (_accounts[newIndex].IsFavorite != account.IsFavorite)
        {
            return;
        }

        _accounts.Move(oldIndex, newIndex);
        AccountsList.SelectedItem = account;
        await SaveAccountOrderAsync();
    }

    private void AccountsList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _accountDragStart = e.GetPosition(AccountsList);

    private void AccountsList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed ||
            Math.Abs(e.GetPosition(AccountsList).Y - _accountDragStart.Y) < SystemParameters.MinimumVerticalDragDistance ||
            AccountsList.SelectedItem is not AccountProfile account)
        {
            return;
        }

        DragDrop.DoDragDrop(AccountsList, account, DragDropEffects.Move);
    }

    private async void AccountsList_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(AccountProfile)) || e.Data.GetData(typeof(AccountProfile)) is not AccountProfile source)
        {
            return;
        }

        var target = FindAncestor<ListBoxItem>((DependencyObject)e.OriginalSource)?.DataContext as AccountProfile;
        if (target is null || ReferenceEquals(source, target))
        {
            return;
        }

        if (source.IsFavorite != target.IsFavorite)
        {
            return;
        }

        var oldIndex = _accounts.IndexOf(source);
        var newIndex = _accounts.IndexOf(target);
        _accounts.Move(oldIndex, newIndex);
        AccountsList.SelectedItem = source;
        await SaveAccountOrderAsync();
        Log($"Moved {source.Label} in the profile list.");
    }

    private async Task SaveAccountOrderAsync()
    {
        for (var index = 0; index < _accounts.Count; index++)
        {
            _accounts[index].SortOrder = index;
        }

        await _accountStore.SaveAsync(_accounts);
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private async void RemoveAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not AccountProfile account)
        {
            return;
        }

        var answer = MessageBox.Show(
            this,
            $"Remove '{account.Label}' and clear its saved Roblox browser session?",
            "Remove account profile",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        if (_activeAccount?.Id == account.Id && _browser?.CoreWebView2 is not null)
        {
            await _browser.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile);
            DisposeBrowser();
        }

        _accounts.Remove(account);
        await SaveAccountOrderAsync();
        _activeAccount = null;
        ActiveProfileText.Text = "No profile selected";
        BrowserPlaceholder.Visibility = Visibility.Visible;
        Log($"Removed {account.Label} and cleared its active browser session.");
    }

    private async void AccountsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AccountsList.SelectedItem is AccountProfile account)
        {
            await OpenAccountAsync(account);
        }

        if (_startupComplete)
        {
            await SaveRememberedStateAsync();
        }
    }

    private async Task OpenAccountAsync(AccountProfile account)
    {
        if (_webEnvironment is null || _activeAccount?.Id == account.Id)
        {
            return;
        }

        try
        {
            DisposeBrowser();
            _activeAccount = account;
            ActiveProfileText.Text = account.Label;
            BrowserPlaceholder.Visibility = Visibility.Collapsed;

            var options = _webEnvironment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = account.Id;
            options.IsInPrivateModeEnabled = false;
            _browser = new WebView2();
            BrowserHost.Children.Add(_browser);
            await _browser.EnsureCoreWebView2Async(_webEnvironment, options);
            _browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _browser.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            _browser.CoreWebView2.LaunchingExternalUriScheme += Browser_LaunchingExternalUriScheme;
            _browser.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                _browser.CoreWebView2.Navigate(args.Uri);
            };
            _browser.CoreWebView2.Navigate("https://www.roblox.com/home");
            Log($"Opened Roblox session for {account.Label}.");
        }
        catch (Exception exception)
        {
            Log($"Could not open {account.Label}: {exception.Message}");
            ActiveProfileText.Text = "Profile unavailable";
            BrowserPlaceholder.Visibility = Visibility.Visible;
        }
    }

    private void OpenLogin_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureBrowserSelected())
        {
            return;
        }

        _browser!.CoreWebView2.Navigate("https://www.roblox.com/login");
        Log($"Opened Roblox login for {_activeAccount!.Label}. Credentials stay inside this isolated browser profile.");
    }

    private async void PrepareLaunch_Click(object sender, RoutedEventArgs e)
    {
        var selectedAccounts = AccountsList.SelectedItems.Cast<AccountProfile>().ToArray();
        if (selectedAccounts.Length == 0)
        {
            MessageBox.Show(this, "Select one or more account profiles first.", "No accounts selected");
            return;
        }

        var gameUrl = GetSelectedGameUrl();
        if (!GamePreset.TryNormalizeRobloxGameUrl(gameUrl, out gameUrl))
        {
            MessageBox.Show(this, "Enter a valid Roblox game-page URL.", "Invalid game URL");
            return;
        }

        _launchQueue.Clear();
        foreach (var account in selectedAccounts)
        {
            _launchQueue.Add(new LaunchQueueItem(account));
        }

        _lastLaunchUrl = gameUrl;
        await RunLaunchQueueAsync(_launchQueue.ToArray(), gameUrl);
        if (_launchQueue.Any(item => item.State == LaunchQueueState.Running))
        {
            await RecordRecentGameAsync();
        }
    }

    private async void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Log("Running privacy-safe compatibility diagnostics...");
            var checks = await _compatibilityService.RunAsync();
            new CompatibilityDialog(checks) { Owner = this }.ShowDialog();
            Log("Compatibility diagnostics completed.");
        }
        catch (Exception exception)
        {
            Log($"Compatibility diagnostics failed: {exception.Message}");
            MessageBox.Show(this, exception.Message, "Diagnostics failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsDialog(_settings, _games, _accounts) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _settings = dialog.Settings;
        foreach (var stagedProfile in dialog.Profiles)
        {
            var account = _accounts.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, stagedProfile.Id, StringComparison.Ordinal));
            if (account is not null)
            {
                account.GameSettings = stagedProfile.GameSettings?.Clone();
            }
        }

        if (dialog.ClearToolsRequested)
        {
            var toolsDirectory = Path.Combine(_accountStore.AppDataDirectory, "Tools");
            if (Directory.Exists(toolsDirectory))
            {
                Directory.Delete(toolsDirectory, recursive: true);
                Log("Cleared the downloaded Sysinternals tool cache.");
            }
        }

        if (dialog.ClearSessionsRequested)
        {
            _settings.ClearBrowserDataOnNextStart = true;
            Log("All browser sessions will be cleared on the next restart.");
        }

        ApplySettingsToControls();
        await _accountStore.SaveAsync(_accounts);
        await SaveCustomGamePresetsAsync();
        await SaveRememberedStateAsync();
        await _robloxMenuSettingsService.ApplyAsync(
            _settings.GameSettings,
            message => Log($"Game settings: {message}"));
        Log("Launcher settings saved.");
    }

    private void Plugins_Click(object sender, RoutedEventArgs e)
    {
        var window = new PluginsWindow { Owner = this };
        window.ShowDialog();
    }

    private async Task ApplyPendingDataCleanupAsync()
    {
        if (!_settings.ClearBrowserDataOnNextStart)
        {
            return;
        }

        if (Directory.Exists(_accountStore.WebViewDataDirectory))
        {
            Directory.Delete(_accountStore.WebViewDataDirectory, recursive: true);
        }

        _settings.ClearBrowserDataOnNextStart = false;
        await _settingsStore.SaveAsync(_settings);
        Log("Cleared all saved Roblox browser sessions.");
    }

    private void ApplySettingsToControls()
    {
        ContinueOnFailureCheckBox.IsChecked = _settings.ContinueOnFailure;
        LaunchTimeoutPicker.SelectedItem = LaunchTimeoutPicker.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), _settings.LaunchTimeoutSeconds.ToString(), StringComparison.Ordinal))
            ?? LaunchTimeoutPicker.Items[1];
    }

    private void RestoreRememberedSelections()
    {
        if (!_settings.RememberSelections || _settings.LastSelectedProfileIds.Count == 0)
        {
            AccountsList.SelectedIndex = 0;
            return;
        }

        foreach (var account in _accounts.Where(account => _settings.LastSelectedProfileIds.Contains(account.Id, StringComparer.Ordinal)))
        {
            AccountsList.SelectedItems.Add(account);
        }

        if (AccountsList.SelectedItems.Count == 0)
        {
            AccountsList.SelectedIndex = 0;
        }
    }

    private void RestoreRememberedGame()
    {
        if (!_settings.RememberSelections || string.IsNullOrWhiteSpace(_settings.LastGameName))
        {
            return;
        }

        var rememberedGame = _games.FirstOrDefault(game => string.Equals(game.Name, _settings.LastGameName, StringComparison.Ordinal));
        if (rememberedGame is not null)
        {
            GamePicker.SelectedItem = rememberedGame;
        }
    }

    private async Task SaveRememberedStateAsync()
    {
        if (_settings.RememberSelections)
        {
            _settings.LastSelectedProfileIds = AccountsList.SelectedItems.Cast<AccountProfile>().Select(account => account.Id).ToList();
            _settings.LastGameName = (GamePicker.SelectedItem as GamePreset)?.Name ?? string.Empty;
        }
        else
        {
            _settings.LastSelectedProfileIds.Clear();
            _settings.LastGameName = string.Empty;
        }

        await _settingsStore.SaveAsync(_settings);
    }

    private void CancelLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (_isLaunching)
        {
            Log("Cancel requested. The current Windows operation will finish before the queue stops.");
            _launchCancellation?.Cancel();
        }
    }

    private async void RetryFailed_Click(object sender, RoutedEventArgs e)
    {
        if (_isLaunching || string.IsNullOrWhiteSpace(_lastLaunchUrl))
        {
            return;
        }

        var failedItems = _launchQueue.Where(item => item.State == LaunchQueueState.Failed).ToArray();
        if (failedItems.Length == 0)
        {
            return;
        }

        foreach (var item in failedItems)
        {
            item.State = LaunchQueueState.Waiting;
            item.Detail = "Queued again";
        }

        await RunLaunchQueueAsync(failedItems, _lastLaunchUrl);
    }

    private async Task RunLaunchQueueAsync(IReadOnlyCollection<LaunchQueueItem> items, string gameUrl)
    {
        _launchCancellation?.Dispose();
        _launchCancellation = new CancellationTokenSource();
        var cancellationToken = _launchCancellation.Token;
        var timeout = GetLaunchTimeout();
        var continueOnFailure = ContinueOnFailureCheckBox.IsChecked == true;
        _settings.LaunchTimeoutSeconds = (int)timeout.TotalSeconds;
        _settings.ContinueOnFailure = continueOnFailure;
        await _settingsStore.SaveAsync(_settings);

        _isLaunching = true;
        PrepareLaunch_ClickButtonState(false);
        CancelLaunchButton.IsEnabled = true;
        RetryFailedButton.IsEnabled = false;

        try
        {
            Log($"Starting launch queue for {items.Count} account(s); timeout {timeout.TotalSeconds:0} seconds.");
            Log(LauncherBuildInfo.ActivityHeader);
            var firstItem = true;
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!firstItem && _settings.LaunchDelaySeconds > 0)
                {
                    Log($"Waiting {_settings.LaunchDelaySeconds} seconds before the next account...");
                    await Task.Delay(TimeSpan.FromSeconds(_settings.LaunchDelaySeconds), cancellationToken);
                }

                firstItem = false;
                var settleSingletonAfterStart = items.Any(candidate =>
                    !ReferenceEquals(candidate, item) && candidate.State == LaunchQueueState.Waiting);
                var (success, detail) = await LaunchAccountAsync(
                    item,
                    gameUrl,
                    timeout,
                    settleSingletonAfterStart,
                    cancellationToken);
                item.Detail = detail;

                if (success)
                {
                    item.State = LaunchQueueState.Running;
                    var waitingItems = items.Where(remaining => remaining.State == LaunchQueueState.Waiting).ToArray();
                    if (_singletonSettleRequired && waitingItems.Length > 0)
                    {
                        foreach (var blockedItem in waitingItems)
                        {
                            blockedItem.State = LaunchQueueState.Canceled;
                            blockedItem.Detail = "Blocked until singleton handles settle";
                        }

                        Log("Launch queue stopped: singleton handles did not remain clear through the required startup settling window.");
                        break;
                    }
                }
                else
                {
                    item.State = LaunchQueueState.Failed;
                    if (!continueOnFailure)
                    {
                        foreach (var remainingItem in items.Where(remaining => remaining.State == LaunchQueueState.Waiting))
                        {
                            remainingItem.State = LaunchQueueState.Canceled;
                            remainingItem.Detail = "Stopped after failure";
                        }

                        Log("Launch queue stopped after a failure.");
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var waitingItem in items.Where(item => item.State is LaunchQueueState.Waiting or LaunchQueueState.Preparing or LaunchQueueState.Launching))
            {
                waitingItem.State = LaunchQueueState.Canceled;
                waitingItem.Detail = "Canceled";
            }

            Log("Launch queue canceled.");
        }
        finally
        {
            if (_singletonUnlockSession is not null)
            {
                await _singletonUnlockSession.DisposeAsync();
                _singletonUnlockSession = null;
                Log("Closed the queue's native singleton session.");
            }

            var running = _launchQueue.Count(item => item.State == LaunchQueueState.Running);
            var failed = _launchQueue.Count(item => item.State == LaunchQueueState.Failed);
            Log($"Launch queue finished: {running} running, {failed} failed.");
            _isLaunching = false;
            PrepareLaunch_ClickButtonState(true);
            CancelLaunchButton.IsEnabled = false;
            RetryFailedButton.IsEnabled = failed > 0;
        }
    }

    private async Task<(bool Success, string Detail)> LaunchAccountAsync(
        LaunchQueueItem item,
        string gameUrl,
        TimeSpan processTimeout,
        bool settleSingletonAfterStart,
        CancellationToken cancellationToken)
    {
        item.State = LaunchQueueState.Preparing;
        item.Detail = "Opening session";
        if (!LaunchSettingsResolver.TryResolve(
                _settings,
                GamePicker.SelectedItem as GamePreset,
                gameUrl,
                item.Account,
                out var resolvedSettings,
                out var settingsError))
        {
            Log($"Could not prepare {item.Label}: {settingsError}");
            return (false, "Invalid settings");
        }

        await OpenAccountAsync(item.Account);
        cancellationToken.ThrowIfCancellationRequested();

        if (_browser?.CoreWebView2 is null || _activeAccount?.Id != item.Account.Id)
        {
            Log($"Skipped {item.Label}: its browser profile could not be opened.");
            return (false, "Session unavailable");
        }

        var previousProcesses = GetRobloxProcessSnapshot();
        if (previousProcesses.ProcessIds.Count > 0)
        {
            if (previousProcesses.Identities.Count < previousProcesses.ProcessIds.Count)
            {
                Log("One or more existing Roblox processes could not be fully identified. RAM will skip them until Windows confirms their identity.");
            }
            item.Detail = "Releasing singleton";
            var result = await ReleaseSingletonAsync(
                item.Label,
                cancellationToken,
                settleWindow: _singletonSettleRequired ? TimeSpan.FromSeconds(8) : null);
            foreach (var message in result.Messages)
            {
                Log(message);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!result.Success)
            {
                Log($"Could not prepare {item.Label}: singleton release failed.");
                return (false, "Singleton release failed");
            }

            _singletonSettleRequired = false;
        }
        else
        {
            Log($"Launching {item.Label} as the first Roblox client.");
        }

        item.State = LaunchQueueState.Launching;
        item.Detail = "Requesting Roblox";
        await using var menuSettingsTransaction = await _robloxMenuSettingsService.ApplyForLaunchAsync(
            resolvedSettings,
            message => Log($"Game settings: {message}"));
        var engineSettingsStartedUtc = DateTime.UtcNow;
        await using var engineSettingsTransaction = await _robloxClientSettingsService.ApplyAsync(
            resolvedSettings,
            _settings.PreferredLauncher,
            message => Log($"Engine settings: {message}"));
        if (RobloxLauncherService.UsesBloxstrap(_settings.PreferredLauncher))
        {
            Log("Bloxstrap may apply its own allowlist or overrides; engine settings are best effort.");
        }

        var launchBaseline = await NavigateAndAutoLaunchAsync(gameUrl, cancellationToken,
            engineSettingsTransaction.EnsureMatchesPlayerAsync);
        if (launchBaseline is null)
        {
            Log($"{item.Label} did not produce a Roblox launch request.");
            return (false, "No launch request");
        }

        // Cancellation, timeout or the final client can leave a player starting
        // up. Only a completed sweep clears the next launch's quiet period.
        _singletonSettleRequired = true;
        item.Detail = "Finding player";
        await using var sweep = settleSingletonAfterStart
            ? new RobloxStartupSweep<ObservedRobloxProcess>(
                token => ReleaseSingletonAsync($"{item.Label} startup", token, TimeSpan.FromSeconds(8)),
                cancellationToken)
            : null;
        using var newRobloxProcess = await WaitForLaunchedRobloxProcessAsync(
            launchBaseline, processTimeout, cancellationToken, sweep,
            detail => item.Detail = detail, Log,
            startupUnavailable: identity =>
            {
                Log($"Startup candidate for {item.Label} (PID {identity.Pid}) became unavailable; collecting Roblox's exit diagnostics.");
                var snapshot = new ManagedAccountSnapshot(
                    item.Account.Id, item.Label, identity.Pid, identity.StartTimeUtcTicks,
                    nint.Zero, 0, 0, 0, 0, 96, false, DateTime.UtcNow, false);
                _ = LogRobloxAutopsyAsync(snapshot);
            });
        if (newRobloxProcess is null)
        {
            if (launchBaseline.Tray is not null)
            {
                Log($"Could not verify a new player or a tray handoff for {item.Label}. Check for an open game before retrying. If Roblox is idle in the system tray, exit it from the tray and try again.");
                return (false, "Check tray player");
            }
            Log($"No new Roblox client stayed available through startup for {item.Label} within {processTimeout.TotalSeconds:0} seconds. Check for an open game or a pending update before retrying.");
            return (false, "Startup timed out (Roblox may be updating)");
        }
        if (!TryObserveRobloxProcess(newRobloxProcess, out var launchedIdentity))
        {
            Log($"The new Roblox process for {item.Label} could not be identified safely.");
            return (false, "Process identity unavailable");
        }

        if (engineSettingsTransaction.IsActive)
        {
            item.Detail = "Engine settings";
            await _robloxClientSettingsService.WaitForClientSettingsLoadAsync(
                engineSettingsStartedUtc,
                TimeSpan.FromSeconds(6),
                cancellationToken,
                message => Log($"Engine settings: {message}"));
        }
        else if (menuSettingsTransaction.IsActive)
        {
            item.Detail = "Game settings";
            // The process can exist before it has consumed UserGameSettings.
            // Wait for its window/readiness signal, with a bounded warm-up
            // fallback for clients that do not expose a window immediately.
            if (!await WaitForRobloxStartupReadyAsync(newRobloxProcess, cancellationToken))
            {
                Log($"The Roblox process for {item.Label} exited before it became ready.");
                return (false, "Process exited early");
            }
        }

        if (!TryObserveRobloxProcess(newRobloxProcess, out var finalIdentity) || finalIdentity != launchedIdentity)
        {
            Log($"The Roblox process identity for {item.Label} changed before registration.");
            return (false, "Process identity changed");
        }

        // Persist the PID and process start time before the local process wrapper is
        // disposed. The registry reattaches safely after restart and rejects PID reuse.
        try
        {
            ((App)Application.Current).PluginRuntime.Accounts.Register(item.Account, newRobloxProcess);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log($"Could not register the new Roblox process for {item.Label}: {error.Message}");
            return (false, "Registration failed");
        }

        // A player can recreate its singleton during startup. Require the full
        // quiet interval and revalidate the registered client before advancing.
        if (sweep is not null)
        {
            item.Detail = "Preparing next";
            var release = await sweep.FinishAsync();
            foreach (var message in release.Messages)
            {
                Log(message);
            }

            if (!release.Success)
            {
                Log($"A singleton handle could not be cleared after {item.Label} started; the remaining queue is blocked until a clean settling window is observed.");
            }
            _singletonSettleRequired = !release.Success;
        }

        if (!TryObserveRobloxProcess(newRobloxProcess, out var settledIdentity) || settledIdentity != launchedIdentity)
        {
            Log($"The Roblox client for {item.Label} exited or changed identity during startup settling.");
            return (false, "Client exited during startup settling");
        }

        Log($"{item.Label} is running.");
        return (true, "Roblox started");
    }

    private async Task<UnlockResult> ReleaseSingletonAsync(
        string accountLabel,
        CancellationToken cancellationToken,
        TimeSpan? settleWindow = null)
    {
        if (_singletonUnlockSession is null)
        {
            Log($"Preparing {accountLabel}: using the client's existing elevation for this launch queue...");
            var sessionResult = await _singletonService.StartSessionAsync(cancellationToken);
            foreach (var message in sessionResult.Messages)
            {
                Log(message);
            }

            if (!sessionResult.Success || sessionResult.Session is null)
            {
                return new UnlockResult(false, 0, []);
            }

            _singletonUnlockSession = sessionResult.Session;
        }

        // Destroy the singleton objects in EVERY running Roblox client before
        // the next launch. If a running instance still owns the mutex/event,
        // the new instance's startup signals the event and the old instance's
        // reload watchdog shuts the game down. Closing the handles makes the
        // new instance create fresh objects that nobody else holds, so no
        // takeover signal is ever delivered. (Roblox clients tolerate the
        // externally closed handles; RAM's multi-instance unlock relies on it.)
        return await _singletonUnlockSession.ReleaseAsync(cancellationToken, settleWindow);
    }

    private TimeSpan GetLaunchTimeout()
    {
        if (LaunchTimeoutPicker.SelectedItem is ComboBoxItem item &&
            int.TryParse(item.Tag?.ToString(), out var seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return TimeSpan.FromSeconds(45);
    }

    private async void GamePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var isCustom = GamePicker.SelectedItem is GamePreset game && string.IsNullOrEmpty(game.Url);
        CustomUrlBox.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        PresetHint.Visibility = isCustom ? Visibility.Collapsed : Visibility.Visible;
        RemoveGamePresetButton.IsEnabled = GamePicker.SelectedItem is GamePreset { IsBuiltIn: false };
        EditGamePresetButton.IsEnabled = GamePicker.SelectedItem is GamePreset { IsBuiltIn: false };
        DuplicateGamePresetButton.IsEnabled = GamePicker.SelectedItem is GamePreset { Url.Length: > 0 };
        if (!isCustom && GamePicker.SelectedItem is GamePreset selectedGame)
        {
            PresetHintText.Text = $"Ready to launch {selectedGame.Name}";
        }

        if (_startupComplete)
        {
            await SaveRememberedStateAsync();
        }
    }

    private async void AddGamePreset_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GamePresetDialog { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (_games.Any(game => string.Equals(game.Name, dialog.GameName, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "A preset with that game name already exists.", "Duplicate preset");
            return;
        }

        if (_games.Any(game => !string.IsNullOrEmpty(game.Url) &&
                               string.Equals(game.Url, dialog.GameUrl, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "That Roblox game URL is already saved as a preset.", "Duplicate preset");
            return;
        }

        var preset = new GamePreset(dialog.GameName, dialog.GameUrl);
        _games.Insert(_games.Count - 1, preset);
        await SaveCustomGamePresetsAsync();
        GamePicker.SelectedItem = preset;
        Log($"Added game preset: {preset.Name}.");
    }

    private async void EditGamePreset_Click(object sender, RoutedEventArgs e)
    {
        if (GamePicker.SelectedItem is not GamePreset { IsBuiltIn: false } preset)
        {
            return;
        }

        var dialog = new GamePresetDialog(preset) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (_games.Any(game => !ReferenceEquals(game, preset) &&
                               (string.Equals(game.Name, dialog.GameName, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(game.Url, dialog.GameUrl, StringComparison.OrdinalIgnoreCase))))
        {
            MessageBox.Show(this, "Another preset already uses that name or URL.", "Duplicate preset");
            return;
        }

        var index = _games.IndexOf(preset);
        var oldOverrideKey = NormalizeGameUrl(preset.Url);
        _settings.GameOverrides.TryGetValue(oldOverrideKey, out var oldOverride);
        var updated = new GamePreset(dialog.GameName, dialog.GameUrl);
        _games[index] = updated;
        var newOverrideKey = NormalizeGameUrl(updated.Url);
        if (!string.Equals(oldOverrideKey, newOverrideKey, StringComparison.OrdinalIgnoreCase))
        {
            if (oldOverride is not null)
            {
                _settings.GameOverrides[newOverrideKey] = oldOverride.Clone();
            }

            if (!IsGameOverrideKeyInUse(oldOverrideKey))
            {
                _settings.GameOverrides.Remove(oldOverrideKey);
            }
        }
        var recentIndex = _settings.RecentGameNames.FindIndex(name => string.Equals(name, preset.Name, StringComparison.Ordinal));
        if (recentIndex >= 0)
        {
            _settings.RecentGameNames[recentIndex] = updated.Name;
        }

        await SaveCustomGamePresetsAsync();
        await _settingsStore.SaveAsync(_settings);
        GamePicker.SelectedItem = updated;
        Log($"Updated game preset: {updated.Name}.");
    }

    private async void DuplicateGamePreset_Click(object sender, RoutedEventArgs e)
    {
        if (GamePicker.SelectedItem is not GamePreset { Url.Length: > 0 } preset)
        {
            return;
        }

        var baseName = $"{preset.Name} copy";
        var name = baseName;
        for (var suffix = 2; _games.Any(game => string.Equals(game.Name, name, StringComparison.OrdinalIgnoreCase)); suffix++)
        {
            name = $"{baseName} {suffix}";
        }

        var duplicate = new GamePreset(name, preset.Url);
        if (_settings.GameOverrides.TryGetValue(NormalizeGameUrl(preset.Url), out var duplicateSettings))
        {
            duplicate.Settings = duplicateSettings.Clone();
            _settings.GameOverrides[NormalizeGameUrl(duplicate.Url)] = duplicateSettings.Clone();
        }
        _games.Insert(_games.Count - 1, duplicate);
        await SaveCustomGamePresetsAsync();
        await _settingsStore.SaveAsync(_settings);
        GamePicker.SelectedItem = duplicate;
        Log($"Duplicated game preset: {duplicate.Name}.");
    }

    private async void ImportGamePresets_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import Roblox game presets",
            Filter = "Roblox Account Manager presets (*.json)|*.json|JSON files (*.json)|*.json"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var imported = await PresetTransferService.ImportAsync(dialog.FileName);
            var added = 0;
            foreach (var preset in imported)
            {
                if (_games.Any(existing =>
                        string.Equals(existing.Name, preset.Name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(existing.Url, preset.Url, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                _games.Insert(_games.Count - 1, preset);
                if (preset.Settings is not null)
                {
                    _settings.GameOverrides[NormalizeGameUrl(preset.Url)] = preset.Settings.Clone();
                }
                added++;
            }

            await SaveCustomGamePresetsAsync();
            await _settingsStore.SaveAsync(_settings);
            Log($"Imported {added} game preset(s). Existing names and URLs were skipped.");
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Preset import failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExportGamePresets_Click(object sender, RoutedEventArgs e)
    {
        await SaveCustomGamePresetsAsync();
        var customPresets = _games.Where(game => !game.IsBuiltIn).ToArray();
        if (customPresets.Length == 0)
        {
            MessageBox.Show(this, "There are no custom presets to export.", "No presets");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export Roblox game presets",
            Filter = "Roblox Account Manager presets (*.json)|*.json",
            FileName = "roblox-game-presets.json",
            AddExtension = true,
            DefaultExt = ".json"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await PresetTransferService.ExportAsync(dialog.FileName, customPresets);
        Log($"Exported {customPresets.Length} custom game preset(s). No account or session data was included.");
    }

    private void PresetSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = PresetSearchBox.Text.Trim();
        var view = CollectionViewSource.GetDefaultView(_games);
        view.Filter = item => item is GamePreset preset &&
                              (query.Length == 0 || preset.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        view.Refresh();
    }

    private void ApplyRecentGameOrder()
    {
        foreach (var name in _settings.RecentGameNames.AsEnumerable().Reverse())
        {
            var game = _games.FirstOrDefault(candidate =>
                !string.IsNullOrEmpty(candidate.Url) &&
                string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (game is null)
            {
                continue;
            }

            _games.Move(_games.IndexOf(game), 0);
        }
    }

    private async Task RecordRecentGameAsync()
    {
        if (GamePicker.SelectedItem is not GamePreset { Url.Length: > 0 } game)
        {
            return;
        }

        _settings.RecentGameNames.RemoveAll(name => string.Equals(name, game.Name, StringComparison.Ordinal));
        _settings.RecentGameNames.Insert(0, game.Name);
        if (_settings.RecentGameNames.Count > 5)
        {
            _settings.RecentGameNames.RemoveRange(5, _settings.RecentGameNames.Count - 5);
        }

        await _settingsStore.SaveAsync(_settings);
        ApplyRecentGameOrder();
        GamePicker.SelectedItem = game;
    }

    private async void RemoveGamePreset_Click(object sender, RoutedEventArgs e)
    {
        if (GamePicker.SelectedItem is not GamePreset { IsBuiltIn: false } preset)
        {
            return;
        }

        var answer = MessageBox.Show(
            this,
            $"Remove the '{preset.Name}' game preset?",
            "Remove game preset",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _games.Remove(preset);
        _settings.RecentGameNames.RemoveAll(name => string.Equals(name, preset.Name, StringComparison.Ordinal));
        var overrideKey = NormalizeGameUrl(preset.Url);
        if (!IsGameOverrideKeyInUse(overrideKey))
        {
            _settings.GameOverrides.Remove(overrideKey);
        }
        await SaveCustomGamePresetsAsync();
        await _settingsStore.SaveAsync(_settings);
        GamePicker.SelectedIndex = 0;
        Log($"Removed game preset: {preset.Name}.");
    }

    private Task SaveCustomGamePresetsAsync()
    {
        foreach (var preset in _games.Where(game => game.Url.Length > 0))
        {
            preset.Settings = _settings.GameOverrides.TryGetValue(NormalizeGameUrl(preset.Url), out var settings)
                ? settings.Clone()
                : null;
        }

        return _gamePresetStore.SaveAsync(_games.Where(game => !game.IsBuiltIn));
    }

    private static string NormalizeGameUrl(string url) =>
        GamePreset.TryNormalizeRobloxGameUrl(url, out var normalized) ? normalized : url.Trim();

    private bool IsGameOverrideKeyInUse(string key) =>
        _games.Any(game => game.Url.Length > 0 &&
                           string.Equals(NormalizeGameUrl(game.Url), key, StringComparison.OrdinalIgnoreCase));

    private GameSettings? GetGameOverride(string gameUrl) =>
        _settings.GameOverrides.TryGetValue(NormalizeGameUrl(gameUrl), out var settings) ? settings : null;

    private string GetSelectedGameUrl() => GamePicker.SelectedItem is GamePreset game && !string.IsNullOrEmpty(game.Url)
        ? game.Url
        : CustomUrlBox.Text.Trim();

    private async Task<RobloxProcessSnapshot?> NavigateAndAutoLaunchAsync(string gameUrl, CancellationToken cancellationToken,
        Func<string, Task>? prepareNativeClient = null)
    {
        var browser = _browser!;
        var navigationFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (browser.Source?.Scheme == Uri.UriSchemeHttps)
            {
                navigationFinished.TrySetResult(args.IsSuccess);
            }
        }

        browser.CoreWebView2.NavigationCompleted += NavigationCompleted;
        try
        {
            browser.CoreWebView2.Navigate(gameUrl);
            var completed = await Task.WhenAny(navigationFinished.Task, Task.Delay(TimeSpan.FromSeconds(20), cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (completed != navigationFinished.Task || !await navigationFinished.Task)
            {
                Log("The Roblox game page did not finish loading. You can still use its Play button manually.");
                return null;
            }
        }
        finally
        {
            browser.CoreWebView2.NavigationCompleted -= NavigationCompleted;
        }

        var pendingLaunch = new TaskCompletionSource<RobloxProcessSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _externalLaunchCancellationToken = requestCancellation.Token;
        _externalLaunchPreparation = prepareNativeClient;
        _externalLaunchRequest = pendingLaunch;
        try
        {
            var clicked = false;
            for (var attempt = 0; attempt < 30 && ReferenceEquals(browser, _browser); attempt++)
            {
                var result = await browser.CoreWebView2.ExecuteScriptAsync("""
                    (() => {
                        const button = document.querySelector('button[data-testid="play-button"]');
                        if (!button || button.disabled || button.getAttribute('aria-disabled') === 'true') {
                            return false;
                        }
                        button.click();
                        return true;
                    })();
                    """);

                if (string.Equals(result, "true", StringComparison.OrdinalIgnoreCase))
                {
                    clicked = true;
                    Log($"Activated Roblox's Play button for {_activeAccount!.Label}.");
                    break;
                }

                await Task.Delay(500, cancellationToken);
            }

            if (!clicked)
            {
                Log("Roblox's Play button was not available. Confirm this account is signed in, then try again.");
                return null;
            }

            var launchResult = await Task.WhenAny(pendingLaunch.Task, Task.Delay(TimeSpan.FromSeconds(12), cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (launchResult == pendingLaunch.Task && await pendingLaunch.Task is { } baseline)
            {
                Log($"Launch request sent for {_activeAccount!.Label}.");
                return baseline;
            }
            if (browser.Source?.AbsolutePath.Contains("login", StringComparison.OrdinalIgnoreCase) == true)
            {
                Log($"{_activeAccount!.Label} is not signed in. Complete Roblox login and try again.");
                return null;
            }

            Log("Roblox did not produce a player launch request. Use the visible Play button as a fallback.");
            return null;
        }
        finally
        {
            requestCancellation.Cancel();
            _externalLaunchPreparation = null;
            Interlocked.CompareExchange(ref _externalLaunchRequest, null, pendingLaunch);
        }
    }

    private static async Task<Process?> WaitForLaunchedRobloxProcessAsync(
        RobloxProcessSnapshot previousProcesses,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        RobloxStartupSweep<ObservedRobloxProcess>? sweep,
        Action<string> reportStatus,
        Action<string>? diagnostic = null,
        Action<ObservedRobloxProcess>? startupUnavailable = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var startup = new RobloxStartupTracker<ObservedRobloxProcess>();
        ObservedRobloxProcess? previousCandidate = null;
        var diagnosed = new HashSet<ObservedRobloxProcess>();
        var unidentified = new HashSet<int>();
        while (stopwatch.Elapsed < timeout)
        {
            await Task.Delay(300, cancellationToken);
            if (stopwatch.Elapsed >= timeout) break;
            var processes = Process.GetProcessesByName("RobloxPlayerBeta");
            var candidates = new List<(Process Process, ObservedRobloxProcess Identity)>();
            foreach (var process in processes)
            {
                var verified = TryObserveRobloxProcess(process, out var identity);
                if (!verified && !previousProcesses.ProcessIds.Contains(process.Id) && unidentified.Add(process.Id))
                    diagnostic?.Invoke($"Found Roblox PID {process.Id}, but Windows has not confirmed its identity. Retrying.");
                if (verified && previousProcesses.IsLaunchCandidate(identity,
                        previousProcesses.Tray?.Player == identity ? GetStartupWindow(process) : 0))
                {
                    candidates.Add((process, identity));
                }
                else
                {
                    process.Dispose();
                }
            }

            if (previousCandidate is { } missing &&
                !candidates.Any(candidate => candidate.Identity == missing) && diagnosed.Add(missing))
                startupUnavailable?.Invoke(missing);

            if (candidates.Count == 1)
            {
                var candidate = candidates[0];
                if (previousCandidate is not null && candidate.Identity != previousCandidate)
                    diagnostic?.Invoke("Roblox's startup process changed; waiting for the replacement client to finish startup.");
                if (candidate.Identity != previousCandidate)
                    diagnostic?.Invoke(previousProcesses.Tray?.Player == candidate.Identity
                        ? $"Roblox reopened tray PID {candidate.Identity.Pid}. Checking startup stability."
                        : $"Found Roblox PID {candidate.Identity.Pid}. Checking startup stability.");
                previousCandidate = candidate.Identity;
                reportStatus("Checking player");
                // Keep the original launch deadline and baseline across an
                // updater handoff. Never reuse the consumed launch ticket or
                // count a short-lived updating player as a running account.
                if (startup.Observe(candidate.Identity, stopwatch.Elapsed))
                    return candidate.Process;
                using (candidate.Process)
                {
                    if (sweep is not null)
                        await sweep.ObserveAsync(candidate.Identity, GetStartupWindow(candidate.Process), stopwatch.Elapsed);
                }
            }
            else
            {
                if (previousCandidate is not null && candidates.Count == 0)
                    diagnostic?.Invoke("Roblox's startup process exited; waiting for a replacement within the launch timeout (an update can restart the client).");
                previousCandidate = null;
                startup.Observe(null, stopwatch.Elapsed);
                foreach (var candidate in candidates) candidate.Process.Dispose();
                reportStatus(candidates.Count > 1 ? "Multiple players" : "Finding player");
                if (sweep is not null) await sweep.ObserveAsync(null, 0, stopwatch.Elapsed);
            }
        }

        return null;
    }

    private static nint GetStartupWindow(Process process)
    {
        try { return process.MainWindowHandle; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }

    private static RobloxProcessSnapshot GetRobloxProcessSnapshot(RunningAccountRegistry? accounts = null)
    {
        var capturedAtUtc = DateTime.UtcNow;
        var windowless = new List<ObservedRobloxProcess>();
        using var launcher = Process.GetCurrentProcess();
        var identities = new HashSet<ObservedRobloxProcess>();
        var processIds = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName("RobloxPlayerBeta"))
        {
            try
            {
                // TryObserve handles a process exiting or losing access during enumeration.
                processIds.Add(process.Id);
                if (!TryObserveRobloxProcess(process, out var identity)) continue;
                identities.Add(identity);
                if (accounts is not null && !accounts.IsProcessRegistered(identity.Pid))
                {
                    try
                    {
                        if (process.SessionId == launcher.SessionId &&
                            process.MainWindowHandle == 0)
                            windowless.Add(identity);
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        // A window query failure cannot establish that the player was idle.
                    }
                }
            }
            finally
            {
                process.Dispose();
            }
        }

        var tray = accounts is null || identities.Count != processIds.Count ? null :
            RobloxTrayHandoff.Capture(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Roblox", "logs"), capturedAtUtc, windowless);
        return new RobloxProcessSnapshot(capturedAtUtc, identities, processIds, tray);
    }

    private static bool TryObserveRobloxProcess(Process process, out ObservedRobloxProcess identity)
    {
        try
        {
            process.Refresh();
            if (process.HasExited)
            {
                identity = default;
                return false;
            }
            var executablePath = WindowsProcessImage.GetPath(process);
            if (string.IsNullOrWhiteSpace(executablePath) ||
                !string.Equals(Path.GetFileName(executablePath), "RobloxPlayerBeta.exe", StringComparison.OrdinalIgnoreCase))
            {
                identity = default;
                return false;
            }

            identity = new ObservedRobloxProcess(
                process.Id,
                process.StartTime.ToUniversalTime().Ticks,
                Path.GetFullPath(executablePath).ToUpperInvariant());
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            identity = default;
            return false;
        }
    }

    internal sealed record RobloxProcessSnapshot(
        DateTime CapturedAtUtc,
        HashSet<ObservedRobloxProcess> Identities,
        HashSet<int> ProcessIds,
        RobloxTrayHandoff? Tray)
    {
        internal bool IsLaunchCandidate(ObservedRobloxProcess current, nint window) =>
            Identities.Contains(current)
                ? Tray?.Matches(current, window) == true
                : current.StartTimeUtcTicks >= CapturedAtUtc.Ticks;
    }

    private static async Task<bool> WaitForRobloxStartupReadyAsync(Process process, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                process.Refresh();
                if (process.HasExited)
                {
                    return false;
                }

                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    await Task.Delay(750, cancellationToken);
                    process.Refresh();
                    return !process.HasExited;
                }
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            await Task.Delay(250, cancellationToken);
        }

        await Task.Delay(1500, cancellationToken);
        try
        {
            process.Refresh();
            return !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private async void Browser_LaunchingExternalUriScheme(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs args)
    {
        args.Cancel = true;
        var pendingLaunch = _externalLaunchRequest;
        if (pendingLaunch is null ||
            !Uri.TryCreate(args.Uri, UriKind.Absolute, out var launchUri) ||
            !IsRobloxPlayerScheme(launchUri.Scheme) ||
            !IsTrustedRobloxOrigin(args.InitiatingOrigin) ||
            !IsTrustedRobloxPage(_browser?.Source))
        {
            Log("Blocked an untrusted external protocol request from the embedded browser.");
            return;
        }

        if (!ReferenceEquals(Interlocked.CompareExchange(ref _externalLaunchRequest, null, pendingLaunch), pendingLaunch))
        {
            Log("Blocked a duplicate external protocol request from the embedded browser.");
            return;
        }

        try
        {
            var launchRequestUri = args.Uri;
            // Snapshot immediately before dispatch, after navigation and build selection.
            // A tray player can reopen before Process.Start returns.
            RobloxProcessSnapshot? baseline = null;
            await _robloxLauncherService.StartAsync(launchRequestUri, _settings.PreferredLauncher, Log,
                _externalLaunchCancellationToken, _externalLaunchPreparation,
                beforeStart: () => baseline = GetRobloxProcessSnapshot(((App)Application.Current).PluginRuntime.Accounts));
            pendingLaunch.TrySetResult(baseline);
        }
        catch (OperationCanceledException)
        {
            pendingLaunch.TrySetResult(null);
        }
        catch (Exception exception)
        {
            Log($"Windows could not start Roblox: {exception.Message}");
            pendingLaunch.TrySetResult(null);
        }
    }

    private static bool IsRobloxPlayerScheme(string scheme) =>
        string.Equals(scheme, "roblox-player", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(scheme, "roblox", StringComparison.OrdinalIgnoreCase);

    private static bool IsTrustedRobloxOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        return string.Equals(uri.Host, "roblox.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTrustedRobloxPage(Uri? uri) =>
        uri is not null && uri.Scheme == Uri.UriSchemeHttps &&
        (string.Equals(uri.Host, "roblox.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase));

    private bool EnsureBrowserSelected()
    {
        if (_browser?.CoreWebView2 is not null && _activeAccount is not null)
        {
            return true;
        }

        MessageBox.Show(this, "Add or select an account profile first.", "No account selected");
        return false;
    }

    private void PrepareLaunch_ClickButtonState(bool enabled)
    {
        AutoLaunchButton.IsEnabled = enabled;
        AccountsList.IsEnabled = enabled;
        GamePicker.IsEnabled = enabled;
        CustomUrlBox.IsEnabled = enabled;
        AddGamePresetButton.IsEnabled = enabled;
        RemoveGamePresetButton.IsEnabled = enabled && GamePicker.SelectedItem is GamePreset { IsBuiltIn: false };
        EditGamePresetButton.IsEnabled = enabled && GamePicker.SelectedItem is GamePreset { IsBuiltIn: false };
        DuplicateGamePresetButton.IsEnabled = enabled && GamePicker.SelectedItem is GamePreset { Url.Length: > 0 };
        PresetSearchBox.IsEnabled = enabled;
        AddAccountButton.IsEnabled = enabled;
        RemoveAccountButton.IsEnabled = enabled;
        OpenLoginButton.IsEnabled = enabled;
        LaunchProgress.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        LaunchTimeoutPicker.IsEnabled = enabled;
        ContinueOnFailureCheckBox.IsEnabled = enabled;
    }

    private void DisposeBrowser()
    {
        if (_browser is null)
        {
            return;
        }

        BrowserHost.Children.Remove(_browser);
        _browser.Dispose();
        _browser = null;
    }

    private void Log(string message)
    {
        ActivityLog.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        const int maxActivityLogCharacters = 64_000;
        if (ActivityLog.Text.Length > maxActivityLogCharacters)
            ActivityLog.Text = ActivityLog.Text[^maxActivityLogCharacters..];
        ActivityLog.ScrollToEnd();
    }

    private void PluginRuntime_Diagnostic(object? sender, PluginRuntime.PluginDiagnostic diagnostic)
    {
        lock (_pluginDiagnosticQueueGate)
        {
            if (_pendingPluginDiagnostics.Count >= 200) _pendingPluginDiagnostics.Dequeue();
            _pendingPluginDiagnostics.Enqueue($"Plugin {diagnostic.PluginId} [{diagnostic.Level}]: {diagnostic.Message}");
        }
        if (Interlocked.Exchange(ref _pluginDiagnosticDispatchPending, 1) != 0) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainPluginDiagnostics));
        }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            Interlocked.Exchange(ref _pluginDiagnosticDispatchPending, 0);
        }
    }

    private void DrainPluginDiagnostics()
    {
        string[] entries;
        lock (_pluginDiagnosticQueueGate)
        {
            entries = _pendingPluginDiagnostics.ToArray();
            _pendingPluginDiagnostics.Clear();
        }
        foreach (var entry in entries) Log(entry);
        Interlocked.Exchange(ref _pluginDiagnosticDispatchPending, 0);
        lock (_pluginDiagnosticQueueGate)
        {
            if (_pendingPluginDiagnostics.Count == 0 || Interlocked.Exchange(ref _pluginDiagnosticDispatchPending, 1) != 0) return;
        }
        try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainPluginDiagnostics)); }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        { Interlocked.Exchange(ref _pluginDiagnosticDispatchPending, 0); }
    }

    private void Accounts_AccountExited(object? sender, ManagedAccountSnapshot snapshot)
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                var codeText = snapshot.ExitCode is int code ? $", exit code 0x{unchecked((uint)code):X8}" : string.Empty;
                Log($"{snapshot.Label} exited (PID {snapshot.ProcessId}{codeText}).");
                foreach (var item in _launchQueue)
                {
                    if (item.Account.Id == snapshot.AccountId && item.State == LaunchQueueState.Running)
                    {
                        item.State = LaunchQueueState.Exited;
                        item.Detail = snapshot.ExitCode is int exitedCode ? $"Exited (0x{unchecked((uint)exitedCode):X8})" : "Exited";
                    }
                }

                _ = LogRobloxAutopsyAsync(snapshot);
            }));
        }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
        }
    }

    private async Task LogRobloxAutopsyAsync(ManagedAccountSnapshot snapshot)
    {
        try
        {
            var lines = await Task.Run(() => RobloxLogAutopsy.Autopsy(snapshot));
            if (lines.Count == 0)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                foreach (var line in lines) Log($"{snapshot.Label}: {line}");
            }
            else
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    foreach (var line in lines) Log($"{snapshot.Label}: {line}");
                });
            }
        }
        catch
        {
            // Best-effort diagnostics; never disturb the UI.
        }
    }

    private void CopyActivity_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(ActivityLog.Text))
        {
            Clipboard.SetText(LauncherBuildInfo.ActivityHeader + Environment.NewLine + ActivityLog.Text);
            Log("Activity log copied to the clipboard.");
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        var runtime = ((App)Application.Current).PluginRuntime;
        runtime.Diagnostic -= PluginRuntime_Diagnostic;
        runtime.Accounts.AccountExited -= Accounts_AccountExited;
        runtime.ClientEmbeddings.UnembedAll();
        ClientsPanel.Detach();
        try
        {
            // Close every Roblox process owned by this RAM session before the
            // window disappears.  Registry validation protects against PID
            // reuse and leaves unrelated Roblox clients alone.
            runtime.Accounts.TerminateAllManagedAccountsAsync().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Managed Roblox shutdown failed: {exception}");
        }
        lock (_pluginDiagnosticQueueGate) _pendingPluginDiagnostics.Clear();
        _launchCancellation?.Cancel();
        _launchCancellation?.Dispose();
        DisposeBrowser();
        base.OnClosed(e);
    }
}
