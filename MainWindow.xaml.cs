using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace n1ssan_launcher
{
    public partial class MainWindow : Window
    {
        private readonly DispatcherTimer _statusTimer = new();
        private readonly BridgeProcessManager _bridgeManager = new();
        private readonly WebProcessManager _webManager = new();
        private readonly StartupStateMachine _startupStateMachine = new();
        private readonly SemaphoreSlim _destinationLaunchGate = new(1, 1);
        private readonly UpdateService _updateService = new();
        private readonly SemaphoreSlim _updateGate = new(1, 1);

        private enum ViewMode
        {
            Dashboard,
            Destination,
            Offsets
        }

        private enum StatusVisual
        {
            Idle,
            Ok,
            Error
        }

        private enum UpdateUiState
        {
            Idle,
            Downloading,
            Ready,
            Restarting
        }

        // Interop for the DWM glass backdrop.
        [StructLayout(LayoutKind.Sequential)]
        private struct DWM_BLURBEHIND
        {
            public uint dwFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fEnable;
            public IntPtr hRgnBlur;
            [MarshalAs(UnmanagedType.Bool)] public bool fTransitionOnMaximized;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref DWM_BLURBEHIND blurBehind);

        private const uint DWM_BB_ENABLE = 0x00000001;

        private static readonly SolidColorBrush InkMuteBrush = CreateBrush(0x8F, 0xC6, 0xDB, 0xF8);
        private static readonly SolidColorBrush InkFaintBrush = CreateBrush(0x5C, 0xC6, 0xDB, 0xF8);
        private static readonly SolidColorBrush OkBrush = CreateBrush(0xFF, 0xA4, 0xE7, 0xBA);
        private static readonly SolidColorBrush OkDotBrush = CreateBrush(0xFF, 0xB9, 0xF0, 0xC8);
        private static readonly SolidColorBrush ErrBrush = CreateBrush(0xFF, 0xFF, 0x9F, 0x96);
        private static readonly DropShadowEffect OkDotGlow = CreateGlow(Color.FromRgb(0x78, 0xDC, 0xA0), 0.6);
        private static readonly DropShadowEffect ErrDotGlow = CreateGlow(Color.FromRgb(0xFF, 0x78, 0x6C), 0.5);

        private ViewMode _view = ViewMode.Dashboard;
        private bool _startupInProgress;
        private bool _isClosing;
        private bool _cs2Ready;
        private bool _bridgeReady;
        private bool _dllReady;
        private int _cs2Pid;
        private int _injectedPid;
        private string _lastDllStatusMessage = string.Empty;

        private OffsetScanReport? _offsetsReport;
        private UpdateInfo? _updateInfo;
        private StagedUpdate? _stagedUpdate;
        private UpdateUiState _updateUiState = UpdateUiState.Idle;
        private bool _updateRequired;
        private bool _startupUpdateCheckDone;
        private DispatcherTimer? _toastTimer;

        private void Window_SourceInitialized(object? sender, EventArgs e)
        {
            IntPtr windowHandle = new WindowInteropHelper(this).Handle;

            DWM_BLURBEHIND blurBehind = new DWM_BLURBEHIND
            {
                dwFlags = DWM_BB_ENABLE,
                fEnable = true,
                hRgnBlur = IntPtr.Zero,
                fTransitionOnMaximized = false
            };

            DwmEnableBlurBehindWindow(windowHandle, ref blurBehind);
            WindowGlassEffects.Apply(this);
        }

        public MainWindow() : this(null)
        {
        }

        internal MainWindow(OffsetScanReport? offsetReport)
        {
            InitializeComponent();
            LoadBrandAssets();
            VersionChipText.Text = LauncherVersion.Display;
            UpdateRoundedClip();
            AnimateAurora();

            StartupDiagnostics.Write("========== n1ssan session started ==========");
            StartupDiagnostics.Write("[n1ssan] Version: " + LauncherVersion.Full);
            StartupDiagnostics.Write("[n1ssan] Log file: " + StartupDiagnostics.LogPath);
            StartupDiagnostics.Write("[n1ssan] Base directory: " + AppContext.BaseDirectory);

            _startupStateMachine.StateChanged += OnStartupStateChanged;

            Background = Brushes.Transparent;

            UpdateCS2Status();
            UpdateBridgeStatus(false, "Waiting");
            UpdateDllStatus(false, "Waiting");
            SetReadiness("Waiting for CS2", false);

            _statusTimer.Interval = TimeSpan.FromSeconds(2);

            _statusTimer.Tick += async (_, _) =>
            {
                UpdateCS2Status();
                await MonitorStartupAsync();
                UpdateDllStatusFromSnapshot();
                RefreshDominateButton();
            };

            _statusTimer.Start();

            if (offsetReport != null && offsetReport.NeedsUpdate)
                ShowOffsets(offsetReport);

            _ = CheckForUpdatesAtStartupAsync();
            _ = BeginStartupAfterWelcomeAsync();
        }

        private async Task BeginStartupAfterWelcomeAsync()
        {
            await Task.Delay(350);

            if (!_isClosing && _view != ViewMode.Offsets)
                await MonitorStartupAsync();
        }

        // ========================================================
        // GAME DETECTION
        // ========================================================

        private static Cs2Instance? FindCs2()
            => Cs2Process.SelectPreferred();

        private static bool IsCS2Running()
            => FindCs2() != null;

        private void UpdateCS2Status()
        {
            Cs2Instance? game = FindCs2();
            bool running = game != null;

            if (running)
            {
                if (game!.Pid != _cs2Pid)
                {
                    // A new game process invalidates the previous injection.
                    _cs2Pid = game.Pid;
                    _injectedPid = 0;
                }
            }
            else
            {
                _cs2Pid = 0;
            }

            _cs2Ready = running;

            UpdateCs2Status(running, running ? "Running" : "Waiting");
        }

        // ========================================================
        // AUTOMATIC STARTUP ORCHESTRATION
        // ========================================================

        private async Task MonitorStartupAsync()
        {
            if (_isClosing || _startupInProgress || _updateRequired || _offsetsReport != null)
                return;

            bool gameRunning = FindCs2() != null;

            if (!gameRunning)
            {
                if (_startupStateMachine.Current != StartupState.WaitingForGame)
                    _startupStateMachine.Reset();

                _cs2Pid = 0;
                _injectedPid = 0;
                _dllReady = false;

                return;
            }

            if (_startupStateMachine.Current != StartupState.WaitingForGame)
                return;

            await RunStartupPipelineAsync();
        }

        private async Task RunStartupPipelineAsync()
        {
            if (_startupInProgress || _isClosing)
                return;

            _startupInProgress = true;

            try
            {
                if (!IsCS2Running())
                    return;

                // STEP 1: Game detected.
                _startupStateMachine.TryTransition(StartupState.GameDetected);

                // Gate: n1ssan must be current before any injection starts.
                await EnsureUpdateCheckedAsync();
                if (_updateRequired)
                {
                    StartupDiagnostics.Write(
                        "[n1ssan] A newer build is available; startup paused until the update is applied.");
                    _startupStateMachine.Reset();
                    return;
                }

                // STEP 2: Initialize Bridge.
                _startupStateMachine.TryTransition(StartupState.BridgeStarting);

                await _bridgeManager.EnsureRunningAsync();

                // Do not advance if CS2 closed during initialization.
                if (!IsCS2Running())
                {
                    _startupStateMachine.Reset();
                    return;
                }

                _startupStateMachine.TryTransition(StartupState.BridgeReady);

                StartupDiagnostics.Write("[n1ssan] Bridge is healthy. Starting Obsidian Web.");

                // STEP 3: Start the Obsidian Vite development server.
                _startupStateMachine.TryTransition(StartupState.WebStarting);

                if (!_bridgeManager.IsPackagedRelease)
                    await _webManager.EnsureRunningAsync(_bridgeManager.ProjectRoot);

                if (!IsCS2Running())
                {
                    _startupStateMachine.Reset();
                    return;
                }

                _startupStateMachine.TryTransition(StartupState.WebReady);

                StartupDiagnostics.Write("[n1ssan] Bridge and Obsidian Web are ready.");

                // Inject in neutral mode. The DLL must reach READY before the
                // user opens the destination selector.
                Cs2Instance? game = FindCs2();
                if (game == null)
                {
                    StartupDiagnostics.Write("[n1ssan] CS2 closed before injection.");
                    _startupStateMachine.Reset();
                    return;
                }

                _cs2Pid = game.Pid;
                _startupStateMachine.TryTransition(StartupState.LoaderStarting);

                StartupDiagnostics.Write($"[n1ssan] Injecting neutral runtime into CS2 PID={game.Pid}.");
                InjectorResult injection = await InjectorRunner.RunAsync(game.Pid, CancellationToken.None);
                StartupDiagnostics.Write(
                    $"[n1ssan] Injector exit={injection.ExitCode}, timedOut={injection.TimedOut}, result={injection.ResultLine}");
                if (!string.IsNullOrWhiteSpace(injection.Output))
                    StartupDiagnostics.Write("[n1ssan] Injector stdout: " + Compact(injection.Output));
                if (!string.IsNullOrWhiteSpace(injection.Error))
                    StartupDiagnostics.Write("[n1ssan] Injector stderr: " + Compact(injection.Error));

                if (!injection.Ok)
                    throw new InvalidOperationException("Injector failed: " + InjectorRunner.Describe(injection));

                _injectedPid = game.Pid;
                _startupStateMachine.TryTransition(StartupState.DllInitializing);

                (bool dllReady, string dllMessage, DllStatusSnapshot? dllSnapshot) =
                    await WaitForDllReadyAsync(game.Pid, TimeSpan.FromSeconds(120));

                if (!dllReady)
                    throw new InvalidOperationException("The native runtime did not become ready: " + dllMessage);

                _dllReady = true;
                StartupDiagnostics.Write(
                    "[n1ssan] Neutral DLL is ready: " + dllMessage +
                    (dllSnapshot != null ? $" (build {dllSnapshot.BuildId})" : string.Empty));

                // Pre-flight gate: a schema sweep that lost an econ field means
                // the hardcoded offsets belong to another CS2 build.
                if (DllStatusMonitor.TryReadArmoryOffsets(game.Pid, out ArmoryOffsetsReport? offsets) &&
                    offsets != null)
                {
                    StartupDiagnostics.Write(
                        $"[n1ssan] Offsets: {offsets.Applied}/{offsets.Checked} found by name, " +
                        $"{offsets.Unresolved} unresolved, write gate " +
                        (offsets.CoreTrusted ? "open" : "CLOSED") + ".");

                    if (!offsets.CoreTrusted)
                    {
                        throw new InvalidOperationException(
                            "This CS2 build no longer matches the offset table: " +
                            $"{offsets.Unresolved} fields could not be found, so the native runtime " +
                            "disabled skin writes. Update the offsets and try again.");
                    }
                }
                _startupStateMachine.TryTransition(StartupState.Ready);
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("[n1ssan] Startup failed: " + ex);
                _startupStateMachine.TryTransition(StartupState.Failed);
            }
            finally
            {
                _startupInProgress = false;
            }
        }

        // ========================================================
        // UPDATE CHECK + INCREMENTAL UPDATE
        // ========================================================

        private async Task CheckForUpdatesAtStartupAsync()
        {
            await Task.Delay(350);
            if (!_isClosing)
                await EnsureUpdateCheckedAsync();
        }

        private async Task EnsureUpdateCheckedAsync()
        {
            if (_updateInfo != null || _startupUpdateCheckDone)
                return;

            await _updateGate.WaitAsync();

            try
            {
                if (_updateInfo != null || _startupUpdateCheckDone)
                    return;

                UpdateInfo? info = await _updateService.CheckAsync();
                _startupUpdateCheckDone = true;

                if (info == null)
                    return;

                _updateInfo = info;
                _updateRequired = true;

                StartupDiagnostics.Write(
                    $"[Update] {LauncherVersion.Display} -> {info.LatestTag} " +
                    $"({(info.UsesDelta ? "delta" : "full")} asset, {info.DownloadBytes} bytes); injection paused.");

                if (!Dispatcher.CheckAccess())
                    Dispatcher.Invoke(() => ShowUpdateAvailable(info));
                else
                    ShowUpdateAvailable(info);
            }
            finally
            {
                _updateGate.Release();
            }
        }

        private void ShowUpdateAvailable(UpdateInfo info)
        {
            if (_isClosing)
                return;

            _updateUiState = UpdateUiState.Idle;
            UpdateLabelText.Text = "UPDATE AVAILABLE";
            UpdateVersionText.Text = $"{LauncherVersion.Display} → {info.LatestTag}";
            UpdateDescText.Text = FormatMegabytes(info.DownloadBytes);
            UpdateBarFill.Width = 0;
            UpdateButton.Content = "UPDATE NOW";
            UpdateButton.IsEnabled = true;
            UpdateCard.BorderBrush = (Brush)FindResource("UpdateCardBorderBrush");
            UpdateCard.Visibility = Visibility.Visible;
            SystemReadinessText.Visibility = Visibility.Collapsed;

            RefreshDominateButton();
        }

        private async void Update_Click(object sender, RoutedEventArgs e)
        {
            if (_updateInfo == null)
                return;

            if (_updateUiState == UpdateUiState.Idle)
                await BeginUpdateAsync(_updateInfo);
            else if (_updateUiState == UpdateUiState.Ready)
                await ApplyUpdateAndRestartAsync();
        }

        private async Task BeginUpdateAsync(UpdateInfo info)
        {
            _updateUiState = UpdateUiState.Downloading;
            UpdateButton.IsEnabled = false;
            UpdateButton.Content = "DOWNLOADING 0%";
            UpdateLabelText.Text = "DOWNLOADING UPDATE";
            UpdateDescText.Text = $"0.0 / {FormatMegabytes(info.DownloadBytes)}";
            UpdateCard.BorderBrush = (Brush)FindResource("UpdateCardBorderBrush");

            var progress = new Progress<UpdateProgress>(ReportUpdateProgress);

            try
            {
                StagedUpdate staged = await _updateService.DownloadAndStageAsync(info, progress);
                _stagedUpdate = staged;
                _updateUiState = UpdateUiState.Ready;

                UpdateBarFill.Width = Math.Max(0, UpdateBarTrack.ActualWidth);
                UpdateLabelText.Text = "UPDATE READY";
                UpdateDescText.Text = info.LatestTag;
                UpdateCard.BorderBrush = (Brush)FindResource("UpdateCardReadyBorderBrush");
                UpdateButton.IsEnabled = true;
                UpdateButton.Content = "RESTART TO APPLY";

                StartupDiagnostics.Write(
                    $"[Update] Staged {info.LatestTag}: {staged.ChangedFiles.Count} changed file(s).");
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("[Update] Download failed: " + ex);
                _updateUiState = UpdateUiState.Idle;
                UpdateLabelText.Text = "UPDATE AVAILABLE";
                UpdateDescText.Text = "Download failed";
                UpdateBarFill.Width = 0;
                UpdateButton.IsEnabled = true;
                UpdateButton.Content = "TRY AGAIN";
            }
        }

        private void ReportUpdateProgress(UpdateProgress progress)
        {
            double fraction = progress.Fraction;
            int percent = (int)Math.Round(fraction * 100);

            UpdateBarFill.Width = Math.Max(0, UpdateBarTrack.ActualWidth) * fraction;
            UpdateDescText.Text = $"{FormatNumberMegabytes(progress.BytesReceived)} / {FormatMegabytes(progress.TotalBytes)}";
            UpdateButton.Content = $"DOWNLOADING {percent}%";
        }

        private async Task ApplyUpdateAndRestartAsync()
        {
            if (_stagedUpdate == null || _updateInfo == null)
                return;

            _updateUiState = UpdateUiState.Restarting;
            UpdateButton.IsEnabled = false;
            UpdateLabelText.Text = "RESTARTING";
            UpdateDescText.Text = _updateInfo.LatestTag;
            UpdateButton.Content = "RESTARTING…";
            ShowToast($"Restarting into {_updateInfo.LatestTag}…");

            await Task.Delay(1400);

            try
            {
                UpdateService.LaunchApplyScript(_stagedUpdate, Process.GetCurrentProcess().Id);
                _isClosing = true;
                _statusTimer.Stop();
                Close();
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("[Update] Could not start the apply script: " + ex);
                _updateUiState = UpdateUiState.Ready;
                UpdateLabelText.Text = "UPDATE READY";
                UpdateButton.IsEnabled = true;
                UpdateButton.Content = "RESTART TO APPLY";
                ShowToast("Restart failed");
            }
        }

        private static string FormatMegabytes(long bytes)
            => bytes > 0 ? $"{bytes / (1024.0 * 1024.0):0.0} MB" : "—";

        private static string FormatNumberMegabytes(long bytes)
            => (bytes / (1024.0 * 1024.0)).ToString("0.0");

        // ========================================================
        // OFFSETS SCREEN
        // ========================================================

        private void ShowOffsets(OffsetScanReport report)
        {
            _offsetsReport = report;
            List<OffsetEntryResult> changed = report.ChangedEntries.ToList();

            OffsetsEyebrowText.Text = $"CS2 OFFSETS · {changed.Count} MISSING";
            OffsetsList.ItemsSource = changed;
            OffsetsButton.Content = "UPDATE OFFSETS";
            OffsetsButton.IsEnabled = true;
            ShowView(ViewMode.Offsets);
        }

        private async void OffsetsUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_offsetsReport == null)
                return;

            OffsetsButton.IsEnabled = false;
            OffsetsButton.Content = "UPDATING…";

            try
            {
                OffsetScanReport report = _offsetsReport;
                OffsetApplyReport apply = await Task.Run(() => OffsetService.Apply(report));

                StartupDiagnostics.Write(
                    $"[Offsets] Applied {apply.Changed.Count} offset(s), {apply.Blocked.Count} blocked; " +
                    $"dataset {apply.DatasetVersion}.");

                OffsetsButton.Content = "UPDATED";
                ShowToast("Offsets updated");
                await Task.Delay(800);

                _offsetsReport = null;
                ShowView(ViewMode.Dashboard);
                SetReadiness("Starting n1ssan", false);
                await MonitorStartupAsync();
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("[Offsets] Update failed: " + ex);
                ShowToast("Offsets update failed");
                OffsetsButton.Content = "TRY AGAIN";
                OffsetsButton.IsEnabled = true;
            }
        }

        // ========================================================
        // READ-ONLY DLL STATUS MONITOR
        // ========================================================

        private async Task<(bool Ready, string Message, DllStatusSnapshot? Snapshot)>
            WaitForDllReadyAsync(int pid, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            string lastMessage = "No status record from the DLL yet.";

            while (DateTime.UtcNow < deadline)
            {
                if (_isClosing)
                    return (false, "Startup cancelled.", null);

                if (!Cs2Process.IsAlive(pid))
                    return (false, "CS2 closed while the DLL was initializing.", null);

                if (DllStatusMonitor.TryRead(
                        pid,
                        out DllStatusSnapshot? snapshot,
                        out string message,
                        out bool isReady,
                        out bool isFailure))
                {
                    lastMessage = message;

                    if (!string.Equals(
                            _lastDllStatusMessage,
                            message,
                            StringComparison.Ordinal))
                    {
                        _lastDllStatusMessage = message;
                        StartupDiagnostics.Write("[n1ssan] DLL status: " + message);
                    }

                    UpdateDllStatus(isReady, isReady ? "Attached" : "Connecting");

                    if (isFailure)
                    {
                        return (
                            false,
                            "DLL initialization failed: " +
                                FailureCatalog.Describe(
                                    snapshot?.Reason ?? "unknown error",
                                    snapshot?.Code),
                            snapshot);
                    }

                    if (isReady)
                        return (true, message, snapshot);
                }
                else
                {
                    lastMessage = message;
                    UpdateDllStatus(false, "Connecting");
                }

                await Task.Delay(1000);
            }

            return (
                false,
                $"No READY heartbeat within {timeout.TotalSeconds:0} seconds. " +
                    $"Last status: {lastMessage}",
                null);
        }

        private static string Compact(string value)
        {
            string single = value
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();

            return single.Length <= 600
                ? single
                : single.Substring(0, 600) + "…";
        }

        private void UpdateDllStatusFromSnapshot()
        {
            StartupState state = _startupStateMachine.Current;
            if (state != StartupState.DllInitializing &&
                state != StartupState.Ready)
            {
                return;
            }

            if (_cs2Pid <= 0)
                return;

            bool found = DllStatusMonitor.TryRead(
                _cs2Pid,
                out DllStatusSnapshot? snapshot,
                out string message,
                out bool isReady,
                out bool isFailure);

            _dllReady = found && isReady;

            if (isFailure)
            {
                UpdateDllError();
            }
            else
            {
                UpdateDllStatus(isReady, isReady ? "Attached" : "Connecting");
            }

            if (!string.Equals(
                    _lastDllStatusMessage,
                    message,
                    StringComparison.Ordinal))
            {
                _lastDllStatusMessage = message;
                StartupDiagnostics.Write("[n1ssan] DLL status: " + message);
            }

            if (isFailure)
            {
                StartupDiagnostics.Write(
                    "[n1ssan] DLL failure: " +
                    (snapshot?.Reason ?? "unknown error"));
                SetReadiness("DLL failed", true);
            }
            else if (state == StartupState.Ready)
            {
                SetReadiness(isReady ? "Ready" : "Waiting for runtime", !isReady);
            }
        }

        // ========================================================
        // STARTUP STATE -> UI
        // ========================================================

        private void OnStartupStateChanged(StartupState state)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => OnStartupStateChanged(state));
                return;
            }

            switch (state)
            {
                case StartupState.WaitingForGame:

                    _cs2Ready = false;
                    _bridgeReady = false;
                    _dllReady = false;
                    UpdateCS2Status();
                    UpdateBridgeStatus(false, "Waiting");
                    UpdateDllStatus(false, "Waiting");
                    SetReadiness("Waiting for CS2", false);

                    if (_view == ViewMode.Destination)
                        ShowView(ViewMode.Dashboard);

                    break;

                case StartupState.GameDetected:

                    UpdateCs2Status(true, "Running");
                    UpdateBridgeStatus(false, "Waiting");
                    UpdateDllStatus(false, "Waiting");
                    SetReadiness("Detected CS2", false);

                    break;

                case StartupState.BridgeStarting:

                    UpdateBridgeStatus(false, "Starting");
                    SetReadiness("Starting Bridge", false);

                    break;

                case StartupState.BridgeReady:

                    _bridgeReady = true;
                    UpdateBridgeStatus(true, "Connected");
                    SetReadiness("Preparing Web", false);

                    break;

                case StartupState.WebStarting:

                    SetReadiness("Starting Web", false);

                    break;

                case StartupState.WebReady:

                    _bridgeReady = true;
                    UpdateBridgeStatus(true, "Connected");
                    UpdateDllStatus(false, "Waiting");
                    SetReadiness("Preparing runtime", false);

                    break;

                case StartupState.LoaderStarting:

                    UpdateDllStatus(false, "Injecting");
                    SetReadiness("Injecting runtime", false);

                    break;

                case StartupState.DllInitializing:

                    UpdateDllStatus(false, "Connecting");
                    SetReadiness("Waiting for runtime", false);

                    break;

                case StartupState.Ready:

                    UpdateCs2Status(true, "Running");
                    UpdateBridgeStatus(true, "Connected");
                    UpdateDllStatus(true, "Attached");
                    SetReadiness("Ready", false);

                    break;

                case StartupState.Failed:

                    UpdateDllError();
                    SetReadiness("DLL failed", true);

                    break;
            }

            RefreshDominateButton();
        }

        // ========================================================
        // STATUS UI HELPERS
        // ========================================================

        private void LoadBrandAssets()
        {
            SetImage(N1ssanLogo, "n1ssan-icon-white.png");
            SetImage(Cs2Icon, "cs2-white.png");
            SetImage(BridgeIcon, "connection-white.png");
            SetImage(DllIcon, "dll-white.png");
        }

        private static void SetImage(Image image, string fileName)
        {
            string baseDirectory = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDirectory, "assets", "icons", fileName),
                Path.Combine(baseDirectory, "launcher", "assets", "icons", fileName)
            };

            string? path = Array.Find(candidates, File.Exists);
            if (path != null)
                image.Source = new BitmapImage(new Uri(path, UriKind.Absolute));
            else
                StartupDiagnostics.Write("[UI] Missing icon asset. Checked: " + string.Join("; ", candidates));
        }

        private void AnimateAurora()
        {
            if (AuroraGlow.RenderTransform is not TranslateTransform transform)
                return;

            transform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-24, 35, TimeSpan.FromSeconds(8))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            transform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-10, 28, TimeSpan.FromSeconds(10))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        }

        private void GlassContent_SizeChanged(object sender, SizeChangedEventArgs e)
            => UpdateRoundedClip();

        private void UpdateRoundedClip()
        {
            if (GlassContent == null || GlassContent.ActualWidth <= 0 || GlassContent.ActualHeight <= 0)
                return;

            GlassContent.Clip = new RectangleGeometry(
                new Rect(0, 0, GlassContent.ActualWidth, GlassContent.ActualHeight),
                30,
                30);
        }

        private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ChangedButton == System.Windows.Input.MouseButton.Left &&
                e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
            {
                DragMove();
                e.Handled = true;
            }
        }

        private void UpdateCs2Status(bool isReady, string message)
            => SetStatus(Cs2Icon, Cs2StatusDot, Cs2StatusText, isReady ? StatusVisual.Ok : StatusVisual.Idle, message);

        private void UpdateBridgeStatus(bool isReady, string message)
            => SetStatus(BridgeIcon, BridgeStatusDot, BridgeStatusText, isReady ? StatusVisual.Ok : StatusVisual.Idle, message);

        private void UpdateDllStatus(bool isReady, string message)
            => SetStatus(DllIcon, DllStatusDot, DllStatusText, isReady ? StatusVisual.Ok : StatusVisual.Idle, message);

        private void UpdateDllError()
            => SetStatus(DllIcon, DllStatusDot, DllStatusText, StatusVisual.Error, "Failed");

        private void SetStatus(Image icon, System.Windows.Shapes.Ellipse dot, TextBlock label, StatusVisual visual, string message)
        {
            bool ok = visual == StatusVisual.Ok;
            bool error = visual == StatusVisual.Error;

            dot.Fill = ok ? OkDotBrush : Brushes.Transparent;
            dot.Stroke = ok ? OkDotBrush : error ? ErrBrush : InkFaintBrush;
            dot.Effect = ok ? OkDotGlow : error ? ErrDotGlow : null;

            label.Text = message;
            label.Foreground = ok ? OkBrush : error ? ErrBrush : InkMuteBrush;
            icon.Opacity = visual == StatusVisual.Idle ? 0.78 : 1.0;
        }

        private void RefreshDominateButton()
        {
            DominateButton.IsEnabled =
                !_updateRequired &&
                _startupStateMachine.Current == StartupState.Ready &&
                _cs2Ready && _bridgeReady && _dllReady;
        }

        private void SetReadiness(string message, bool isError)
        {
            if (_updateRequired)
                return;

            SystemReadinessText.Visibility = Visibility.Visible;
            SystemReadinessText.Text = message;
            SystemReadinessText.Foreground = isError ? ErrBrush : InkMuteBrush;
        }

        private void ShowView(ViewMode view)
        {
            _view = view;
            DashboardView.Visibility = view == ViewMode.Dashboard ? Visibility.Visible : Visibility.Collapsed;
            DestinationView.Visibility = view == ViewMode.Destination ? Visibility.Visible : Visibility.Collapsed;
            OffsetsView.Visibility = view == ViewMode.Offsets ? Visibility.Visible : Visibility.Collapsed;
            DominateButton.Visibility = view == ViewMode.Dashboard ? Visibility.Visible : Visibility.Collapsed;
            OffsetsButton.Visibility = view == ViewMode.Offsets ? Visibility.Visible : Visibility.Collapsed;
            FooterArea.Visibility = view == ViewMode.Destination ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowToast(string text)
        {
            ToastText.Text = text;
            ToastPill.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));

            _toastTimer?.Stop();
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer?.Stop();
                ToastPill.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)));
            };
            _toastTimer.Start();
        }

        private static SolidColorBrush CreateBrush(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        private static DropShadowEffect CreateGlow(Color color, double opacity)
        {
            var glow = new DropShadowEffect
            {
                Color = color,
                BlurRadius = 10,
                ShadowDepth = 0,
                Opacity = opacity
            };
            glow.Freeze();
            return glow;
        }

        // ========================================================
        // DOMINATE
        // ========================================================

        private async void Dominate_Click(object sender, RoutedEventArgs e)
        {
            if (_updateRequired)
                return;

            UpdateCS2Status();
            _bridgeReady = await _bridgeManager.IsHealthyAsync();
            UpdateBridgeStatus(_bridgeReady, _bridgeReady ? "Connected" : "Waiting");

            if (_startupStateMachine.Current != StartupState.Ready ||
                !_cs2Ready || !_bridgeReady || !_dllReady)
            {
                string missing = !_cs2Ready ? "CS2" :
                    !_bridgeReady ? "Bridge" :
                    "runtime";
                SetReadiness("Waiting for " + missing, true);
                StartupDiagnostics.Write("[n1ssan] Workspace selector blocked; prerequisite missing: " + missing);
                return;
            }

            ShowView(ViewMode.Destination);
            StartupDiagnostics.Write("[n1ssan] Workspace selector opened; mode will be selected in the running DLL.");
        }

        private async void Armory_Click(object sender, RoutedEventArgs e)
        {
            await OpenWorkspaceAsync("Armory", _bridgeManager.ArmoryUrl);
        }

        private async void Loadout_Click(object sender, RoutedEventArgs e)
        {
            await OpenWorkspaceAsync("Loadout", _bridgeManager.LoadoutUrl);
        }

        private async Task OpenWorkspaceAsync(string workspaceName, string url)
        {
            if (_isClosing)
                return;

            await _destinationLaunchGate.WaitAsync();

            try
            {
                while (_startupInProgress && !_isClosing)
                    await Task.Delay(100);

                if (_isClosing)
                    return;

                _startupInProgress = true;

                try
                {
                    ShowToast($"Opening {workspaceName}…");

                    await _bridgeManager.EnsureRunningAsync(resetRuntimeMode: false);
                    if (!_bridgeManager.IsPackagedRelease)
                        await _webManager.EnsureRunningAsync(_bridgeManager.ProjectRoot);

                    Cs2Instance? game = FindCs2();
                    if (game == null)
                        throw new InvalidOperationException("CS2 is no longer running.");

                    if (!_dllReady || _injectedPid != game.Pid)
                        throw new InvalidOperationException(
                            "The neutral DLL is not ready for the current CS2 process. Restart n1ssan.");

                    string runtimeMode = workspaceName == "Armory" ? "armory" : "loadout";
                    StartupDiagnostics.Write($"[n1ssan] Sending runtime mode '{runtimeMode}' to the already-injected DLL.");
                    await _bridgeManager.SelectRuntimeModeAsync(runtimeMode);

                    Process? browser = Process.Start(new ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });

                    if (browser == null)
                        throw new InvalidOperationException("The default browser could not be started.");
                    browser.Dispose();

                    StartupDiagnostics.Write($"[n1ssan] {workspaceName} opened: {url}");
                    StartupDiagnostics.Write("[n1ssan] Closing launcher; browser session now owns Bridge/Web lifetime.");
                    _isClosing = true;
                    _statusTimer.Stop();
                    Close();
                }
                catch (Exception ex)
                {
                    StartupDiagnostics.Write($"[n1ssan] Could not open {workspaceName}: {ex}");
                    ShowView(ViewMode.Dashboard);
                    SetReadiness($"Could not open {workspaceName}", true);
                }
                finally
                {
                    _startupInProgress = false;
                }
            }
            finally
            {
                _destinationLaunchGate.Release();
            }
        }

        // ========================================================
        // WINDOW CONTROLS
        // ========================================================

        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosing = true;
            _statusTimer.Stop();
            _toastTimer?.Stop();

            base.OnClosed(e);
        }
    }
}
