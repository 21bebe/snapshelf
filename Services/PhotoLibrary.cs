using System.Text.Json;

namespace Snapshelf.Services;

public sealed class PhotoItem
{
    public required string Path { get; init; }
    public required DateTime Date { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long Size { get; init; }
    public int Index { get; set; }
    public double Aspect => Height > 0 ? (double)Width / Height : 1.5;
    public string Name => System.IO.Path.GetFileName(Path);
}

public sealed class AppSettings
{
    public List<string> Folders { get; set; } = new();
    public int ThumbSize { get; set; } = 1;

    /// <summary>0 = Windows に合わせる, 1 = ライト, 2 = ダーク</summary>
    public int Theme { get; set; } = 2;

    /// <summary>0/1 = 日付ごと(新しい順/古い順), 2/3 = まとめない(新しい順/古い順), 4 = 名前順</summary>
    public int Sort { get; set; } = 0;

    /// <summary>今表示しているフォルダー。空なら全部。</summary>
    public string SelectedFolder { get; set; } = "";

    /// <summary>左のフォルダー一覧を開いているか</summary>
    public bool PaneOpen { get; set; }

    /// <summary>ごみ箱に移動する前に確認するか</summary>
    public bool ConfirmDelete { get; set; } = true;

    /// <summary>前回閉じたときのウィンドウ位置（画面のピクセル座標）。null なら未保存。</summary>
    public WindowPlacement? Window { get; set; }

    public sealed class WindowPlacement
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Maximized { get; set; }
    }

    public static string DataDir { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Snapshelf");

    private static string FilePath => System.IO.Path.Combine(DataDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                if (s != null)
                {
                    s.ThumbSize = Math.Clamp(s.ThumbSize, 0, 2);
                    s.Theme = Math.Clamp(s.Theme, 0, 2);
                    s.Sort = Math.Clamp(s.Sort, 0, 4);
                    return s;
                }
            }
        }
        catch
        {
        }
        // First run: show the Pictures folder.
        return new AppSettings { Folders = { Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) } };
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }
}

public static class PhotoLibrary
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jfif", ".gif", ".webp", ".bmp", ".heic", ".heif",
    };

    public static Task<List<PhotoItem>> ScanAsync(IReadOnlyList<string> folders) => Task.Run(() => Scan(folders));

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string a, string b);

    /// <summary>Puts the photos in the chosen order (same rules as Explorer for names: 2 before 10).</summary>
    public static List<PhotoItem> Order(List<PhotoItem> items, int sort)
    {
        var list = new List<PhotoItem>(items);
        switch (sort)
        {
            case 1:
            case 3:
                list.Sort((a, b) => a.Date.CompareTo(b.Date));
                break;
            case 4:
                list.Sort((a, b) => StrCmpLogicalW(a.Name, b.Name));
                break;
            default:
                list.Sort((a, b) => b.Date.CompareTo(a.Date));
                break;
        }
        for (int i = 0; i < list.Count; i++) list[i].Index = i;
        return list;
    }

    private static List<PhotoItem> Scan(IReadOnlyList<string> folders)
    {
        var cache = SizeCache.Load();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<PhotoItem>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };

        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            IEnumerable<FileInfo> files;
            try { files = new DirectoryInfo(folder).EnumerateFiles("*", options); }
            catch { continue; }

            foreach (var fi in files)
            {
                if (!Extensions.Contains(fi.Extension)) continue;
                if (!seen.Add(fi.FullName)) continue; // same file reached from two folders

                long size = fi.Length;
                long ticks = fi.LastWriteTimeUtc.Ticks;
                if (!cache.TryGet(fi.FullName, size, ticks, out int w, out int h))
                {
                    if (!ImageHeader.TryRead(fi.FullName, out w, out h)) { w = 4; h = 3; }
                    cache.Set(fi.FullName, size, ticks, w, h);
                }
                list.Add(new PhotoItem { Path = fi.FullName, Date = fi.LastWriteTime, Width = w, Height = h, Size = size });
            }
        }

        cache.Save(seen);
        list.Sort((a, b) => b.Date.CompareTo(a.Date));
        for (int i = 0; i < list.Count; i++) list[i].Index = i;
        return list;
    }

    /// <summary>Remembers image sizes so the next start does not reopen every file.</summary>
    private sealed class SizeCache
    {
        public sealed record Entry(long S, long T, int W, int H);

        private readonly Dictionary<string, Entry> _map;
        private bool _dirty;

        private SizeCache(Dictionary<string, Entry> map) => _map = map;

        private static string FilePath => System.IO.Path.Combine(AppSettings.DataDir, "sizes.json");

        public static SizeCache Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var m = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath));
                    if (m != null) return new SizeCache(new Dictionary<string, Entry>(m, StringComparer.OrdinalIgnoreCase));
                }
            }
            catch
            {
            }
            return new SizeCache(new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase));
        }

        public bool TryGet(string path, long size, long ticks, out int w, out int h)
        {
            if (_map.TryGetValue(path, out var e) && e.S == size && e.T == ticks)
            {
                w = e.W; h = e.H;
                return true;
            }
            w = h = 0;
            return false;
        }

        public void Set(string path, long size, long ticks, int w, int h)
        {
            _map[path] = new Entry(size, ticks, w, h);
            _dirty = true;
        }

        public void Save(HashSet<string> seen)
        {
            foreach (var key in _map.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                _map.Remove(key);
                _dirty = true;
            }
            if (!_dirty) return;
            try
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(_map));
            }
            catch
            {
            }
        }
    }
}
