using System.ComponentModel;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace LiveWave;

public class Station : INotifyPropertyChanged
{
    string image, name, description;
    public string Image { get => image; set { image = value; Changed(nameof(Image)); } }
    public string Name { get => name; set { name = value; Changed(nameof(Name)); } }
    public string Description { get => description; set { description = value; Changed(nameof(Description)); } }
    public string Source { get; set; }
    public event PropertyChangedEventHandler PropertyChanged;
    void Changed(string property) => PropertyChanged?.Invoke(this, new(property));

    [JsonIgnore] public string Detail
    {
        get
        {
            if (!Uri.TryCreate(Source, UriKind.Absolute, out var u)) return "";
            if (!u.IsFile) return u.Host;
            var ext = Path.GetExtension(Source).ToLower();
            if (IsPlaylist(Source) || ext == ".m3u8")
                try
                {
                    if (Uri.TryCreate(FirstEntry(File.ReadAllText(Source)), UriKind.Absolute, out var site) && !site.IsFile)
                        return site.Host;
                }
                catch (IOException) { }
            return "";
        }
    }

    public static bool IsPlaylist(string path) =>
        Path.GetExtension(path).ToLower() is ".pls" or ".m3u" or ".asx" or ".xspf";

    static string Tag(string text, string pattern) =>
        Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline) is { Success: true } m
            ? WebUtility.HtmlDecode(m.Groups[1].Value.Trim()) : null;

    public static string FirstEntry(string text) => !text.TrimStart().StartsWith('<') ? PlainEntry(text)
        : Tag(text, @"<ref\s[^>]*?href\s*=\s*[""']([^""']+)")          // asx
          ?? Tag(text, @"<track\b[^>]*>.*?<location>(.*?)</location>");  // xspf

    public static string PlaylistTitle(string text) => !text.TrimStart().StartsWith('<') ? PlainTitle(text)
        : Tag(text, @"<(?:entry|track)\b[^>]*>.*?<title>(.*?)</title>") ?? Tag(text, @"<title>(.*?)</title>");

    static string PlainTitle(string playlist) => playlist.Split('\n').Select(l => l.Trim())
        .Select(l => l.StartsWith("Title1=", StringComparison.OrdinalIgnoreCase) ? l[7..]
                   : l.StartsWith("#EXTINF:") && l.Contains(',') ? l[(l.IndexOf(',') + 1)..] : "")
        .FirstOrDefault(l => l.Length > 0);

    static string PlainEntry(string playlist) => playlist.Split('\n').Select(l => l.Trim())
        .Select(l => (l.StartsWith("File", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Ref", StringComparison.OrdinalIgnoreCase)) && l.Contains('=')
                     ? l[(l.IndexOf('=') + 1)..] : l)
        .FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith('[') &&
                             (l.Contains("://") || Path.HasExtension(l)));


    [JsonIgnore] public string Color
    {
        get
        {
            string[] c = { "#E8590C", "#2D9CDB", "#C2255C", "#2B8A3E", "#7048E8", "#B08900" };
            return c[Source.Sum(ch => ch) % c.Length];
        }
    }
}

public class Library
{
    public List<Station> Stations { get; set; } = new();
    public List<Station> Recents { get; set; } = new();
    public bool Transparency { get; set; } = true;
    public string Background { get; set; } = "";
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveWave");
    static readonly string FilePath = Path.Combine(Dir, "library.json");

    public static Library Load()
    {
        if (!File.Exists(FilePath)) return new();
        try { return System.Text.Json.JsonSerializer.Deserialize<Library>(File.ReadAllText(FilePath)) ?? new(); }
        catch { File.Copy(FilePath, FilePath + ".bak", true); return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(this));
    }
}
