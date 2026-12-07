using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Vpn5gWpf;

/// <summary>
/// Interstitial ad dialog. The countdown is driven by a DispatcherTimer
/// (never the wall clock); when it reaches zero the window closes and
/// raises <see cref="Completed"/> so the caller can mark the ad viewed
/// and retry the pending connect. Closing the window early cancels the
/// connect (the user chose not to watch the ad).
/// </summary>
public partial class AdWindow : Window
{
    private readonly ApiClient _api;
    private readonly AdDto _ad;
    private readonly DispatcherTimer _timer;
    private readonly DateTime _startedAt;
    private readonly int _totalSeconds;
    private bool _completed;

    public event EventHandler? Completed;
    public event EventHandler? Cancelled;

    public AdWindow(ApiClient api, AdDto ad, int durationSeconds)
    {
        InitializeComponent();
        _api = api;
        _ad = ad;
        _totalSeconds = Math.Clamp(durationSeconds <= 0 ? 10 : durationSeconds, 1, 20);
        _startedAt = DateTime.UtcNow;

        AdText.Text = string.IsNullOrWhiteSpace(ad.Text) ? "تبلیغ" : ad.Text;
        if (!string.IsNullOrWhiteSpace(ad.LinkUrl))
            AdOpenButton.Visibility = Visibility.Visible;
        AdCount.Text = _totalSeconds.ToString();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += OnTick;
        _timer.Start();

        Loaded += async (_, _) => await LoadImageAsync();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (!_completed) Cancelled?.Invoke(this, EventArgs.Empty);
        };
    }

    private async Task LoadImageAsync()
    {
        if (string.IsNullOrWhiteSpace(_ad.ImageUrl)) return;
        var bytes = await _api.DownloadImageAsync(_ad.ImageUrl).ConfigureAwait(true);
        if (bytes is null || bytes.Length == 0) return; // text-only ad: never block on a broken image
        try
        {
            var bitmap = new BitmapImage();
            using var stream = new MemoryStream(bytes);
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            AdImage.Source = bitmap;
            AdImage.Visibility = Visibility.Visible;
        }
        catch
        {
            // Broken image data: keep the text-only ad.
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var elapsed = (DateTime.UtcNow - _startedAt).TotalSeconds;
        var left = Math.Max(0, (int)Math.Ceiling(_totalSeconds - elapsed));
        AdCount.Text = left.ToString();
        if (elapsed < _totalSeconds) return;
        _timer.Stop();
        _completed = true;
        Completed?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private async void AdOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_ad.LinkUrl)) return;
        // A tap never ends the countdown; it only records the click.
        _ = _api.AdsClickAsync(_ad.Id);
        OpenUrl(_ad.LinkUrl);
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No browser / bad URL: ignore, the ad still counts down.
        }
    }
}
