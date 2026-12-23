using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace n1ssan_launcher
{
    public partial class WelcomeWindow : Window
    {
        private bool _starting;

        public WelcomeWindow()
        {
            InitializeComponent();
            LoadLogo();
        }

        private void LoadLogo()
        {
            string baseDirectory = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDirectory, "assets", "icons", "n1ssan-icon-white.png"),
                Path.Combine(baseDirectory, "launcher", "assets", "icons", "n1ssan-icon-white.png")
            };

            string? path = Array.Find(candidates, File.Exists);
            if (path != null)
                WelcomeLogo.Source = new BitmapImage(new Uri(path, UriKind.Absolute));
            else
                StartupDiagnostics.Write("[UI] Missing welcome logo asset: " + string.Join("; ", candidates));
        }

        private void Window_SourceInitialized(object? sender, EventArgs e)
            => WindowGlassEffects.Apply(this);

        private void GlassContent_SizeChanged(object sender, SizeChangedEventArgs e)
            => UpdateRoundedClip();

        private void UpdateRoundedClip()
        {
            if (GlassContent == null || GlassContent.ActualWidth <= 0 || GlassContent.ActualHeight <= 0)
                return;

            // Match the inner corner of RootBorder (30px radius minus its 1px
            // border) so the content never paints over the rounded border.
            double radius = Math.Max(0, RootBorder.CornerRadius.TopLeft - RootBorder.BorderThickness.Top);
            GlassContent.Clip = new RectangleGeometry(
                new Rect(0, 0, GlassContent.ActualWidth, GlassContent.ActualHeight),
                radius,
                radius);
        }

        private void Window_Drag_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ChangedButton == System.Windows.Input.MouseButton.Left &&
                e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
            {
                DragMove();
                e.Handled = true;
            }
        }

        private async void WelcomeWindow_Loaded(object sender, RoutedEventArgs e)
        {
            if (_starting)
                return;

            _starting = true;

            StartProgressSweep();

            if (AuroraGlow.RenderTransform is TranslateTransform transform)
            {
                transform.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(-24, 30, TimeSpan.FromSeconds(8))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
                transform.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(-12, 24, TimeSpan.FromSeconds(10))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            }

            var stopwatch = Stopwatch.StartNew();
            OffsetScanReport? offsetReport = null;

            try
            {
                offsetReport = await Task.Run(() => OffsetService.TryScanLive());
                if (offsetReport != null)
                {
                    StartupDiagnostics.Write(
                        $"[Offsets] Check on welcome: {offsetReport.Total} entries, " +
                        $"{offsetReport.Moved} moved, {offsetReport.Missing} missing, " +
                        $"{offsetReport.NewCount} new (dataset {offsetReport.DatasetVersion}).");
                }
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("[Offsets] Welcome check failed: " + ex.Message);
            }

            TimeSpan minimum = TimeSpan.FromMilliseconds(1200);
            if (stopwatch.Elapsed < minimum)
                await Task.Delay(minimum - stopwatch.Elapsed);

            if (!IsVisible)
                return;

            MainWindow dashboard = offsetReport != null && offsetReport.NeedsUpdate
                ? new MainWindow(offsetReport)
                : new MainWindow();
            dashboard.Show();
            Close();
        }

        private void StartProgressSweep()
        {
            if (ProgressSweep == null)
                return;

            ProgressSweep.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(-18, 46, TimeSpan.FromSeconds(1.6))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                });
        }
    }
}
