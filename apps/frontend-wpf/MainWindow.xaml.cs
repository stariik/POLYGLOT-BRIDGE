using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Frontend;

public partial class MainWindow : Window
{
    private readonly MeshClient _mesh = new();
    private readonly List<ImageItem> _items = new();
    private bool _processing;

    public MainWindow()
    {
        InitializeComponent();
        // 10 Hz topology poll — rides the same TCP connection as job.submit;
        // correlation ids keep the fast polls and the slow job untangled
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += async (_, _) =>
        {
            var topo = await _mesh.PollTopologyAsync();
            if (topo != null)
            {
                Topology.Update(topo);
                if (!_processing)
                {
                    int workers = topo.Nodes.Count(n => n.Kind == Bridge.Wire.KindWorker);
                    StatusText.Text = $"mesh: {topo.Nodes.Count} nodes, {workers} worker(s)";
                }
                else if (topo.TilesTotal > 0)
                {
                    JobProgress.Value = 100.0 * topo.TilesDone / topo.TilesTotal;
                }
            }
            else if (!_processing)
            {
                StatusText.Text = "searching for the mesh (is the scheduler running?)";
            }
        };
        timer.Start();
    }

    private sealed class ImageItem : INotifyPropertyChanged
    {
        public required string Path { get; init; }
        public required string Name { get; init; }
        public required BitmapImage Thumb { get; init; }
        public string? ResultPath;

        private string _status = "";
        public string Status
        {
            get => _status;
            set { _status = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Pick a folder of images" };
        if (dlg.ShowDialog() != true) return;
        _items.Clear();
        string[] exts = { ".jpg", ".jpeg", ".png", ".bmp" };
        foreach (var path in Directory.EnumerateFiles(dlg.FolderName)
                     .Where(p => exts.Contains(System.IO.Path.GetExtension(p).ToLowerInvariant()))
                     .OrderBy(p => p))
        {
            try
            {
                var thumb = new BitmapImage();
                thumb.BeginInit();
                thumb.UriSource = new Uri(path);
                thumb.DecodePixelWidth = 88;
                thumb.CacheOption = BitmapCacheOption.OnLoad;
                thumb.EndInit();
                thumb.Freeze();
                _items.Add(new ImageItem { Path = path, Name = System.IO.Path.GetFileName(path), Thumb = thumb });
            }
            catch
            {
                // unreadable file — skip it, the folder may hold non-images
            }
        }
        ImageList.ItemsSource = null;
        ImageList.ItemsSource = _items;
        ProcessBtn.IsEnabled = _items.Count > 0;
        StatusText.Text = $"{_items.Count} image(s) ready";
    }

    private async void Process_Click(object sender, RoutedEventArgs e)
    {
        if (_processing || _items.Count == 0) return;
        _processing = true;
        ProcessBtn.IsEnabled = false;
        byte effect = (byte)(EffectBox.SelectedIndex + 1);
        string outDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_items[0].Path)!, "bridge-out");
        Directory.CreateDirectory(outDir);

        int ok = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var item in _items)
        {
            item.Status = "processing…";
            StatusText.Text = $"processing {item.Name}";
            try
            {
                var (w, h, rgba) = LoadRgba(item.Path);
                byte[] result = await _mesh.SubmitJobAsync(effect, w, h, rgba);
                string dest = System.IO.Path.Combine(outDir,
                    $"{System.IO.Path.GetFileNameWithoutExtension(item.Path)}_{EffectName(effect)}.png");
                SavePng(dest, w, h, result);
                item.ResultPath = dest;
                item.Status = "done";
                ok++;
                if (ImageList.SelectedItem == item || ImageList.SelectedItem == null)
                    ShowPreview(item);
            }
            catch (Exception ex)
            {
                item.Status = "failed: " + ex.Message;
            }
        }
        StatusText.Text = $"finished: {ok}/{_items.Count} images in {sw.Elapsed.TotalSeconds:0.0}s → {outDir}";
        JobProgress.Value = 0;
        _processing = false;
        ProcessBtn.IsEnabled = true;
    }

    private void ImageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ImageList.SelectedItem is ImageItem item) ShowPreview(item);
    }

    private void ShowPreview(ImageItem item)
    {
        string path = item.ResultPath ?? item.Path;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.UriSource = new Uri(path);
            img.CacheOption = BitmapCacheOption.OnLoad; // don't lock the file
            img.CreateOptions = BitmapCreateOptions.IgnoreImageCache; // result files get rewritten
            img.EndInit();
            img.Freeze();
            Preview.Source = img;
            PreviewHint.Visibility = Visibility.Collapsed;
            PreviewCaption.Text = (item.ResultPath != null ? "processed · " : "original · ") + path;
        }
        catch
        {
            Preview.Source = null;
            PreviewHint.Visibility = Visibility.Visible;
        }
    }

    private static string EffectName(byte e) => e switch
    {
        1 => "blur", 2 => "edge", 3 => "pixelsort", 4 => "halftone", _ => "fx",
    };

    /// <summary>Decode capped at 2048 px wide — keeps the biggest job frame
    /// (§7.2) far under the 64 MiB payload ceiling and the demo snappy.</summary>
    private static (int w, int h, byte[] rgba) LoadRgba(string path)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.UriSource = new Uri(path);
        img.DecodePixelWidth = 2048;
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.EndInit();
        var bgra = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        byte[] px = new byte[w * h * 4];
        bgra.CopyPixels(px, w * 4, 0);
        for (int i = 0; i < px.Length; i += 4) // BGRA (WPF) → RGBA (wire)
            (px[i], px[i + 2]) = (px[i + 2], px[i]);
        return (w, h, px);
    }

    private static void SavePng(string path, int w, int h, byte[] rgba)
    {
        byte[] bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            bgra[i] = rgba[i + 2];
            bgra[i + 1] = rgba[i + 1];
            bgra[i + 2] = rgba[i];
            bgra[i + 3] = rgba[i + 3];
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
