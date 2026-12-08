using Microsoft.Win32;
using PS5Studio;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PS5Studio;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<MediaFile> media = [];
    private readonly List<MediaFile> allMedia = [];
    private readonly HashSet<string> hiddenPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? operation;
    private string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PS5 Studio", "settings.ini");
    private string HiddenPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PS5 Studio", "hidden-media.txt");

    public MainWindow()
    {
        InitializeComponent();
        GalleryGrid.ItemsSource = media;
        LoadSettings();
        LoadHidden();
        Closing += (_, _) => { operation?.Cancel(); SaveSettings(); };
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void WindowContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var size = WindowContent.RenderSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        WindowContent.Clip = new RectangleGeometry(new Rect(size), 14, 14);
    }

    private FtpGallery Client()
    {
        var address = HostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(address)) throw new InvalidOperationException("Enter the PS5's local IP address first.");
        if (!int.TryParse(PortBox.Text, out var ftpPort) || ftpPort is < 1 or > 65535) throw new InvalidOperationException("FTP port must be between 1 and 65535.");
        return new FtpGallery(address, ftpPort);
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        try { var client = Client(); await RunAsync("Testing the FTP connection…", async ct => { await client.TestAsync(ct); return true; }); StatusText.Text = "FTP service answered."; }
        catch (Exception ex) { SetError(ex); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var client = Client(); media.Clear();
            var result = await RunAsync("Reading the PS5 photo and video folders…", ct => client.ListAsync(message => Dispatcher.BeginInvoke(() => StatusText.Text = message), ct));
            allMedia.Clear(); allMedia.AddRange(result);
            Render();
            StatusText.Text = result.Count == 0 ? "No media found. Confirm FTP exposes /user/av_contents/photo and /video." : $"Gallery refreshed: {result.Count} actual media file(s) found.";
        }
        catch (Exception ex) { SetError(ex); }
    }

    private async void DownloadSelected_Click(object sender, RoutedEventArgs e) => await DownloadAsync(false);
    private async void DownloadAll_Click(object sender, RoutedEventArgs e) => await DownloadAsync(true);
    private async void Gallery_DoubleClick(object sender, MouseButtonEventArgs e) { if (GalleryGrid.SelectedItems.Count > 0) await DownloadAsync(false); }

    private async Task DownloadAsync(bool all)
    {
        try
        {
            var client = Client();
            var chosen = all ? VisibleMedia() : GalleryGrid.SelectedItems.Cast<MediaFile>().ToList();
            if (chosen.Count == 0) throw new InvalidOperationException(all ? "Refresh the gallery first." : "Select one or more gallery files.");
            var folder = Environment.ExpandEnvironmentVariables(DestinationBox.Text.Trim());
            if (string.IsNullOrWhiteSpace(folder)) throw new InvalidOperationException("Choose a destination folder.");
            var total = chosen.Sum(x => x.Size ?? 0); long finished = 0;
            var saved = await RunAsync($"Downloading {chosen.Count} file(s)…", async ct =>
            {
                var completed = new List<string>();
                foreach (var item in chosen)
                {
                    ct.ThrowIfCancellationRequested(); StatusText.Text = $"Downloading {item.Name}";
                    var oneProgress = new Progress<long>(bytes =>
                    {
                        TransferProgress.Value = total > 0 ? Math.Min(100, (finished + bytes) * 100.0 / total) : 0;
                        StatusText.Text = $"{item.Name}: {FormatSize(bytes)} received";
                    });
                    try { await client.DownloadAsync(item, folder, oneProgress, ct); completed.Add(item.Name); finished += item.Size ?? 0; }
                    catch (WebException ex) when (ex.Status == WebExceptionStatus.ProtocolError) { StatusText.Text = $"Download failed: {item.Name}: {ex.Message}"; }
                }
                return completed;
            });
            StatusText.Text = $"Saved {saved.Count} file(s) to {folder}.";
        }
        catch (OperationCanceledException) { StatusText.Text = "Transfer cancelled. Incomplete file removed."; }
        catch (Exception ex) { SetError(ex); }
        finally { TransferProgress.Value = 0; }
    }

    private async Task<T> RunAsync<T>(string message, Func<CancellationToken, Task<T>> action)
    {
        operation?.Cancel(); operation?.Dispose(); operation = new CancellationTokenSource();
        StatusText.Text = message; TransferProgress.IsIndeterminate = true;
        try
        {
            var task = action(operation.Token);
            var timeout = Task.Delay(TimeSpan.FromSeconds(12), operation.Token);
            var completed = await Task.WhenAny(task, timeout);
            if (completed != task)
            {
                var wasCancelled = operation.IsCancellationRequested;
                operation.Cancel();
                if (wasCancelled) throw new OperationCanceledException(operation.Token);
                throw new TimeoutException("The PS5 did not respond within 12 seconds.");
            }
            return await task;
        }
        finally { TransferProgress.IsIndeterminate = false; }
    }

    private void SetError(Exception ex) => StatusText.Text = $"Couldn't connect or complete the operation: {ex.Message} Check the IP, port, same LAN, and that an FTP service is running on the PS5.";
    private void Cancel_Click(object sender, RoutedEventArgs e) => operation?.Cancel();

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Directory.Exists(DestinationBox.Text) ? DestinationBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Description = "Choose where PS5 media files are copied" };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) DestinationBox.Text = dialog.SelectedPath;
    }

    private List<MediaFile> VisibleMedia()
    {
        IEnumerable<MediaFile> filtered = FilterBox.SelectedIndex switch { 1 => allMedia.Where(x => x.IsVideo), 2 => allMedia.Where(x => !x.IsVideo), _ => allMedia };
        if (RecentCheck.IsChecked == true) { var cutoff = DateTime.Now.AddHours(-24); filtered = filtered.Where(x => x.Modified is DateTime date && date >= cutoff); }
        return (ShowHiddenCheck.IsChecked == true ? filtered.Where(x => hiddenPaths.Contains(x.RemotePath)) : filtered.Where(x => !hiddenPaths.Contains(x.RemotePath))).ToList();
    }

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        var selected = GalleryGrid.SelectedItems.Cast<MediaFile>().ToList();
        if (selected.Count == 0) { StatusText.Text = "Select old clips or screenshots to hide from this list."; return; }
        foreach (var file in selected) hiddenPaths.Add(file.RemotePath);
        SaveHidden(); ShowHiddenCheck.IsChecked = false; Render();
        StatusText.Text = $"Hidden {selected.Count} item(s) from PS5 Studio. Originals are still on the PS5. Use Show hidden to restore them.";
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        var selected = GalleryGrid.SelectedItems.Cast<MediaFile>().ToList();
        if (ShowHiddenCheck.IsChecked != true || selected.Count == 0) { StatusText.Text = "Turn on Show hidden, select hidden items, then choose Restore selected."; return; }
        foreach (var file in selected) hiddenPaths.Remove(file.RemotePath);
        SaveHidden(); Render(); StatusText.Text = $"Restored {selected.Count} item(s) to the gallery list.";
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => Render();
    private void Visibility_Changed(object sender, RoutedEventArgs e) { if (GalleryGrid is not null) Render(); }

    private void Render()
    {
        if (GalleryGrid is null) return;
        var visible = VisibleMedia(); media.Clear(); foreach (var file in visible) media.Add(file);
        CountText.Text = $"{visible.Count} items";
    }

    private void LoadHidden() { try { foreach (var path in File.ReadAllLines(HiddenPath)) if (!string.IsNullOrWhiteSpace(path)) hiddenPaths.Add(path); } catch { } }
    private void SaveHidden()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(HiddenPath)!); File.WriteAllLines(HiddenPath, hiddenPaths.Order(StringComparer.OrdinalIgnoreCase)); }
        catch (Exception ex) { StatusText.Text = $"Couldn't save hidden list: {ex.Message}"; }
    }

    private void LoadSettings()
    {
        try { var lines = File.ReadAllLines(SettingsPath); if (lines.Length > 0) HostBox.Text = lines[0]; if (lines.Length > 1) PortBox.Text = lines[1]; if (lines.Length > 2) DestinationBox.Text = lines[2]; } catch { }
        if (string.IsNullOrWhiteSpace(DestinationBox.Text)) DestinationBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "PS5 Studio");
    }
    private void SaveSettings()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!); File.WriteAllLines(SettingsPath, [HostBox.Text.Trim(), PortBox.Text.Trim(), DestinationBox.Text.Trim()]); } catch { }
    }

    private static string FormatSize(long size)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"]; double value = size; var unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        return unit == 0 ? $"{value:0} B" : $"{value:0.0} {units[unit]}";
    }
}

