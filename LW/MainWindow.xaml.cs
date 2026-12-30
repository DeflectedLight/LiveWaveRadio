using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Vlc = LibVLCSharp.Shared;

namespace LiveWave;

public partial class MainWindow : Window
{
    static readonly string[] Audio = { ".mp3", ".aac", ".m4a", ".wma", ".wav", ".flac", ".ogg", ".opus", ".m3u8", ".pls", ".m3u" };
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    readonly Library lib = Library.Load();
    readonly Vlc.LibVLC vlc;
    readonly Vlc.MediaPlayer player;
    string lastError;
    Vlc.Media media;
    ImageBrush brush;
    readonly ObservableCollection<Station> stations, recents;
    Station current;
    bool playing;
    int request;   // ignores a slow playlist lookup after the user picks something else

    public MainWindow()
    {
        InitializeComponent();
        Vlc.Core.Initialize();
        vlc = new Vlc.LibVLC("--no-video", "--audio-resampler=soxr", "--aout=directsound", "--network-caching=3000");
        player = new Vlc.MediaPlayer(vlc);
        ApplyTheme();
        UserPreferenceChangedEventHandler themeChanged = (_, _) => Dispatcher.BeginInvoke(ApplyTheme);
        SystemEvents.UserPreferenceChanged += themeChanged;
        Closed += (_, _) => SystemEvents.UserPreferenceChanged -= themeChanged;

        // station blocks followed by the "+" block, in one wrapping layout
        stations = new(lib.Stations);
        StationList.ItemsSource = new System.Windows.Data.CompositeCollection
        {
            new System.Windows.Data.CollectionContainer { Collection = stations },
            FindResource("AddTile")
        };
        RecentList.ItemsSource = recents = new(lib.Recents);

        // hold the splash briefly once the window is drawn, then fade it out
        ContentRendered += async (_, _) =>
        {
            await Task.Delay(2000);
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(400));
            fade.Completed += (_, _) => Splash.Visibility = Visibility.Collapsed;
            Splash.BeginAnimation(OpacityProperty, fade);
        };

        Hub.ScrollChanged += (_, _) => Pan();
        Root.SizeChanged += (_, _) => Pan();
        KeyDown += (_, e) => { if (e.Key == Key.Escape && Settings.IsVisible) HideSettings(this, e); };

        // internet radio sends the current song inside the stream; check for it once a second
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (!playing || media == null) return;
            // old Shoutcast servers only reveal their station name to the player
            var name = media.Meta(Vlc.MetadataType.Title);
            if (Uri.TryCreate(current.Source, UriKind.Absolute, out var u) && !u.IsFile && current.Name == u.Host
                && !string.IsNullOrWhiteSpace(name) && !name.Contains("://")
                && name != Path.GetFileName(new Uri(media.Mrl).AbsolutePath))
            {
                current.Name = name;
                Save();
            }
            var track = media.Meta(Vlc.MetadataType.NowPlaying);
            var artist = media.Meta(Vlc.MetadataType.Artist);
            if (string.IsNullOrWhiteSpace(track) && !string.IsNullOrWhiteSpace(artist))
                track = $"{artist} - {media.Meta(Vlc.MetadataType.Title)}";
            NowName.Text = string.IsNullOrWhiteSpace(track) ? current.Name : track;
        };
        timer.Start();

        foreach (var station in stations)
        {
            // move pictures picked with earlier versions into the app's folder
            if (File.Exists(station.Image) && Path.GetDirectoryName(station.Image) != Library.Dir)
                station.Image = Store(station.Image, "station") ?? station.Image;
            Describe(station);
        }

        vlc.Log += (_, e) => { if (e.Level == Vlc.LogLevel.Error) lastError = e.Message; };
        player.Playing += (_, _) => Ui(() => { Status.Text = "Playing"; });
        player.Buffering += (_, e) => Ui(() => Status.Text = e.Cache < 100 ? "Buffering…" : "Playing");
        player.EndReached += (_, _) => Ui(() => Stop("Finished"));
        player.EncounteredError += (_, _) => Ui(() => Stop("Can't play this source. " + lastError));

        StateChanged += (_, _) => Root.Margin = new Thickness(WindowState == WindowState.Maximized ? 7 : 0);
        Closing += (_, _) => Save();
        Closed += (_, _) => { player.Stop(); player.Dispose(); vlc.Dispose(); };
    }

    void Save()
    {
        lib.Stations = stations.ToList();
        lib.Recents = recents.ToList();
        lib.Save();
    }

    // VLC raises events on its own threads; drop those from a station we already left
    void Ui(Action action)
    {
        int id = request;
        Dispatcher.BeginInvoke(new Action(() => { if (id == request) action(); }));
    }

    static Color Contrast(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 150 ? Colors.Black : Colors.White;

    void ApplyTheme()
    {
        const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\";
        var light = Registry.GetValue(key + @"CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is not 0;
        // Windows accent color is stored as ABGR; falls back to the default blue
        var abgr = Registry.GetValue(key + "DWM", "AccentColor", null) is int v ? v : unchecked((int)0xFFD77800);
        var accent = Color.FromRgb((byte)abgr, (byte)(abgr >> 8), (byte)(abgr >> 16));
        var picture = LoadImage(lib.Background);
        var bg = light && picture == null ? Colors.White : Colors.Black;
        var fg = Contrast(bg);
        // a dimmed picture over black keeps the white text readable
        brush = picture == null ? null
            : new ImageBrush(picture) { ViewportUnits = BrushMappingMode.Absolute, Opacity = 0.65 };
        Root.Background = brush;
        Pan();
        TransparencyButton.Content = "Transparency: " + (lib.Transparency ? "on" : "off");
        ResetButton.Visibility = picture == null ? Visibility.Collapsed : Visibility.Visible;
        byte Mix(byte a, byte b) => (byte)(a + (b - a) * 0.12);

        void Set(string name, Color color) =>
            System.Windows.Application.Current.Resources[name] = new SolidColorBrush(color);
        Set("Bg", bg);
        Set("Fg", fg);
        var clear = lib.Transparency && picture != null;
        var panel = Color.FromRgb(Mix(bg.R, fg.R), Mix(bg.G, fg.G), Mix(bg.B, fg.B));
        var glass = Color.FromArgb(0xB3, 0, 0, 0);
        Set("Block", clear ? glass : picture != null ? Colors.Black : panel);
        Set("Bar", clear ? glass : panel);
        Set("Accent", accent);
        Set("OnAccent", Contrast(accent));
    }

    static BitmapImage LoadImage(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;   // don't keep the file locked
            bitmap.UriSource = new Uri(Path.GetFullPath(path));
            bitmap.EndInit();
            return bitmap;
        }
        catch { return null; }
    }

    string PickImage()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.gif" };
        if (dlg.ShowDialog(this) != true) return null;
        if (LoadImage(dlg.FileName) != null) return dlg.FileName;
        Status.Text = "That image couldn't be opened.";
        return null;
    }

    void AddImage(object s, RoutedEventArgs e)
    {
        var station = Of(s);
        var path = PickImage();
        if (path == null || Store(path, "station") is not { } copy) return;
        var old = station.Image;
        station.Image = copy;
        Save();
        Discard(old);
    }

    void ChooseBackground(object s, RoutedEventArgs e)
    {
        var path = PickImage();
        if (path != null && Store(path, "background") is { } copy) SetBackground(copy);
    }
    void ResetBackground(object s, RoutedEventArgs e) => SetBackground("");
    void SetBackground(string path)
    {
        var old = lib.Background;
        lib.Background = path;
        ApplyTheme();
        Save();
        Discard(old);
    }

    // the app keeps its own untouched copy of every picture, at the original resolution
    string Store(string path, string prefix)
    {
        try
        {
            Directory.CreateDirectory(Library.Dir);
            var copy = Path.Combine(Library.Dir, $"{prefix}-{Guid.NewGuid():N}{Path.GetExtension(path)}");
            File.Copy(path, copy);
            return copy;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            Status.Text = "Couldn't save that image.";
            return null;
        }
    }
    static void Discard(string path)
    {
        if (Path.GetDirectoryName(path) != Library.Dir) return;   // never delete the user's originals
        try { File.Delete(path); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }
    void ToggleTransparency(object s, RoutedEventArgs e)
    {
        lib.Transparency = !lib.Transparency;
        ApplyTheme();
        Save();
    }
    void RemoveImage(object s, RoutedEventArgs e)
    {
        var station = Of(s);
        var old = station.Image;
        station.Image = null;
        Save();
        Discard(old);
    }

    // panorama: the picture covers the window, and its spare width follows the scroll position
    void Pan()
    {
        if (brush == null || Root.ActualWidth == 0) return;
        var image = brush.ImageSource;
        double w = Root.ActualWidth, h = Root.ActualHeight;
        var scale = Math.Max(w / image.Width, h / image.Height);
        double bw = image.Width * scale, bh = image.Height * scale;
        var t = Hub.ScrollableWidth > 0 ? Hub.HorizontalOffset / Hub.ScrollableWidth : 0;
        brush.Viewport = new Rect(-(bw - w) * t, -(bh - h) / 2, bw, bh);
    }

    // Windows 8 style entrance: fast start, long soft landing
    void Slide(double from, double to, Action done = null)
    {
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(400))
        {
            EasingFunction = new ExponentialEase { Exponent = 6, EasingMode = EasingMode.EaseOut }
        };
        if (done != null) anim.Completed += (_, _) => done();
        Shift.BeginAnimation(TranslateTransform.XProperty, anim);
    }
    void OpenLink(object s, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        // opens the address in the default browser
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
    void ShowAbout(object s, RoutedEventArgs e)
    {
        MenuPage.Visibility = Visibility.Collapsed;
        AboutPage.Visibility = Visibility.Visible;
    }
    void ShowMenu(object s, RoutedEventArgs e)
    {
        AboutPage.Visibility = Visibility.Collapsed;
        MenuPage.Visibility = Visibility.Visible;
    }
    void ShowSettings(object s, RoutedEventArgs e)
    {
        ShowMenu(s, e);
        Settings.Visibility = Visibility.Visible;
        Slide(Flyout.Width, 0);
    }
    void HideSettings(object s, RoutedEventArgs e) =>
        Slide(0, Flyout.Width, () => Settings.Visibility = Visibility.Collapsed);

    async Task Play(Station s)
    {
        int mine = ++request;
        player.Stop();
        media?.Dispose();
        media = null;
        current = s;
        NowName.Text = s.Name;
        Status.Text = "Connecting…";
        SetPlaying(true);

        var old = recents.FirstOrDefault(r => r.Source == s.Source);
        if (old != null) recents.Remove(old);
        recents.Insert(0, s);
        while (recents.Count > 16) recents.RemoveAt(recents.Count - 1);
        Save();

        try
        {
            var uri = await Resolve(s.Source);
            if (mine != request) return;
            lastError = null;
            media = new Vlc.Media(vlc, uri);
            player.Play(media);
        }
        catch
        {
            if (mine == request) Stop("Couldn't open this source. Check the address or file.");
        }
    }

    // .pls and .m3u are text files that point at the real stream
    static async Task<Uri> Resolve(string source)
    {
        var uri = new Uri(source);
        var ext = Path.GetExtension(uri.AbsolutePath).ToLower();
        if (ext != ".pls" && ext != ".m3u") return uri;

        var text = uri.IsFile ? await File.ReadAllTextAsync(uri.LocalPath) : await Http.GetStringAsync(uri);
        var entry = Station.FirstEntry(text) ?? throw new InvalidDataException();
        return Uri.TryCreate(entry, UriKind.Absolute, out var full) ? full : new Uri(uri, entry);
    }

    void Stop(string status)
    {
        request++;
        player.Stop();
        Status.Text = status;
        NowName.Text = "Nothing playing";
        SetPlaying(false);
    }

    void SetPlaying(bool on)
    {
        playing = on;
        Icon.Data = Geometry.Parse(on ? "M0,0 H16 V16 H0 Z" : "M0,0 L16,9 L0,18 Z");
    }

    void AddStation(string source, string name, string description = "")
    {
        if (stations.Any(s => s.Source == source)) return;
        var station = new Station { Source = source, Name = name, Description = description };
        stations.Add(station);
        Save();
        Describe(station);
    }

    // internet radios describe themselves in their response headers
    // titles come from the stream or the file; descriptions are only ever typed by the user
    async void Describe(Station s)
    {
        try
        {
            var source = new Uri(s.Source);
            var placeholder = s.Name == source.Host ||
                (source.IsFile && s.Name == Path.GetFileNameWithoutExtension(source.LocalPath));
            string title = null, text = "";
            var ext = Path.GetExtension(source.AbsolutePath).ToLower();
            if (ext is ".pls" or ".m3u")
                title = Station.PlaylistTitle(source.IsFile
                    ? await File.ReadAllTextAsync(source.LocalPath) : await Http.GetStringAsync(source));

            var target = await Resolve(s.Source);
            if (target.IsFile)
            {
                using var file = new Vlc.Media(vlc, target);
                await file.Parse(Vlc.MediaParseOptions.ParseLocal);
                var tag = file.Meta(Vlc.MetadataType.Title);
                if (tag != Path.GetFileName(target.LocalPath)) title ??= tag;
                text = string.Join(" - ", new[] { file.Meta(Vlc.MetadataType.Artist), file.Meta(Vlc.MetadataType.Album) }
                    .Where(v => !string.IsNullOrWhiteSpace(v)));
            }
            else
            {
                using var reply = await Http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead);
                string Header(string n) => reply.Headers.TryGetValues(n, out var v) &&
                    !v.First().StartsWith("Unspecified") ? v.First().Trim() : "";
                title ??= Header("icy-name");
                text = Header("icy-description");
                // drop genre tags that an earlier version filled in as the description
                if (Header("icy-genre") is { Length: > 0 } genre && s.Description == genre) s.Description = "";
            }
            if (placeholder && !string.IsNullOrWhiteSpace(title)) s.Name = title;
            // clear descriptions that earlier versions copied from the source
            if (s.Description == text) s.Description = "";
            Save();
        }
        catch { /* offline, missing file or old server: keep what we have */ }
    }

    Station editing;
    void EditStation(object s, RoutedEventArgs e)
    {
        var station = Of(s);
        ShowAdd(s, e);
        editing = station;
        AddTitle.Text = "edit station";
        SaveButton.Content = "Save";
        FilesButton.Visibility = Visibility.Collapsed;
        NameBox.Text = station.Name;
        UrlBox.Text = station.Source;
        UrlBox.IsReadOnly = true;
        DescBox.Text = station.Description;
    }


    void AddPaths(IEnumerable<string> paths)
    {
        foreach (var p in paths.Where(p => Audio.Contains(Path.GetExtension(p).ToLower())))
            AddStation(p, Path.GetFileNameWithoutExtension(p));
    }

    static Station Of(object sender) => (Station)((FrameworkElement)sender).DataContext;
    async void PlayTile(object s, RoutedEventArgs e) => await Play(Of(s));
    async void Toggle(object s, RoutedEventArgs e)
    {
        if (playing) Stop("Stopped");
        else if (current != null) await Play(current);
    }
    void RemoveStation(object s, RoutedEventArgs e) { var station = Of(s); stations.Remove(station); Save(); Discard(station.Image); }
    void RemoveRecent(object s, RoutedEventArgs e) { recents.Remove(Of(s)); Save(); }

    void ShowAdd(object s, RoutedEventArgs e)
    {
        NameBox.Text = UrlBox.Text = DescBox.Text = AddError.Text = "";
        editing = null;
        AddTitle.Text = "add station";
        SaveButton.Content = "Add URL";
        FilesButton.Visibility = Visibility.Visible;
        UrlBox.IsReadOnly = false;
        Overlay.Visibility = Visibility.Visible;
        UrlBox.Focus();
    }
    void HideAdd(object s, RoutedEventArgs e) => Overlay.Visibility = Visibility.Collapsed;

    void AddUrl(object s, RoutedEventArgs e)
    {
        if (editing != null)
        {
            if (NameBox.Text.Trim().Length > 0) editing.Name = NameBox.Text.Trim();
            editing.Description = DescBox.Text.Trim();
            Save();
            HideAdd(s, e);
            return;
        }
        if (!Uri.TryCreate(UrlBox.Text.Trim(), UriKind.Absolute, out var u) ||
            (u.Scheme != "http" && u.Scheme != "https"))
        {
            AddError.Text = "Enter a full address starting with http:// or https://";
            return;
        }
        var name = NameBox.Text.Trim();
        AddStation(u.AbsoluteUri, name.Length > 0 ? name : u.Host, DescBox.Text.Trim());
        HideAdd(s, e);
    }

    void AddFiles(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Filter = "Audio and playlists|" + string.Join(";", Audio.Select(x => "*" + x))
        };
        if (dlg.ShowDialog(this) != true) return;
        AddPaths(dlg.FileNames);
        HideAdd(s, e);
    }

    void OnDrop(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) AddPaths(files);
    }

    void OnWheel(object s, MouseWheelEventArgs e)
    {
        Hub.ScrollToHorizontalOffset(Hub.HorizontalOffset - e.Delta);
        e.Handled = true;
    }
    void Minimize(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Maximize(object s, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void CloseApp(object s, RoutedEventArgs e) => Close();
}
