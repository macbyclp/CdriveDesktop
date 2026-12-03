using System.IO;
using System.Text.Json;

namespace CdriveDesktop;

/// <summary>Bağlanmış tek bir yerel dosya ile Cdrive'daki karşılığı.</summary>
public sealed class SyncLink
{
    public string LocalPath { get; set; } = "";
    public string FileId { get; set; } = "";
    /// <summary>En son başarıyla gönderilen içeriğin SHA-256'sı (küçük harf hex).</summary>
    public string? LastHash { get; set; }
    /// <summary>Cdrive'da bildiğimiz son sürüm kimliği — çakışma tespiti için expectedVersionId.</summary>
    public string? LastVersionId { get; set; }
    public DateTime? LastSyncedAt { get; set; }
    /// <summary>"ok" | "conflict" | "error" | "missing" (bkz. SyncLogic.Status*).</summary>
    public string Status { get; set; } = SyncLogic.StatusOk;
    public string? LastError { get; set; }

    public SyncLink Clone() => (SyncLink)MemberwiseClone();
}

/// <summary>
/// Bağlantı listesinin kalıcı hâli — %APPDATA%\Cdrive\sync-links.json.
/// Yazma ATOMİK: önce .tmp'ye yazılır, sonra üzerine taşınır; yazma yarıda kesilse
/// bile eski dosya bozulmaz. Tüm erişim kilit altında (hem izleyici iş parçacıkları
/// hem arayüz kullanıyor); dışarı hep KOPYA verilir.
/// </summary>
public sealed class SyncStore
{
    private readonly object _gate = new();
    private readonly string _filePath;
    private List<SyncLink> _links = new();

    public SyncStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cdrive", "sync-links.json");
    }

    public void Load()
    {
        lock (_gate)
        {
            _links = new List<SyncLink>();
            try
            {
                if (!File.Exists(_filePath)) return;
                var loaded = JsonSerializer.Deserialize<List<SyncLink>>(File.ReadAllText(_filePath));
                if (loaded is null) return;
                foreach (var l in loaded)
                {
                    if (string.IsNullOrWhiteSpace(l.LocalPath) || string.IsNullOrWhiteSpace(l.FileId)) continue;
                    _links.Add(l);
                }
            }
            catch (Exception ex)
            {
                Log.Write($"eşitleme: bağlantı listesi okunamadı: {ex.Message}");
                // Bozuk dosyayı yedekle ki bir sonraki Save onu ezmesin.
                try { File.Copy(_filePath, _filePath + ".bad", overwrite: true); } catch { }
            }
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_links, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Write($"eşitleme: bağlantı listesi yazılamadı: {ex.Message}");
        }
    }

    public List<SyncLink> Snapshot()
    {
        lock (_gate) return _links.Select(l => l.Clone()).ToList();
    }

    public SyncLink? Find(string path)
    {
        var key = SyncLogic.PathKey(path);
        lock (_gate)
        {
            var l = _links.FirstOrDefault(x => SyncLogic.PathKey(x.LocalPath) == key);
            return l?.Clone();
        }
    }

    public void Add(SyncLink link)
    {
        lock (_gate)
        {
            var key = SyncLogic.PathKey(link.LocalPath);
            _links.RemoveAll(x => SyncLogic.PathKey(x.LocalPath) == key);
            _links.Add(link);
            SaveLocked();
        }
    }

    /// <summary>Bağlantıyı kilit altında günceller ve kaydeder; bağlantı yoksa false.</summary>
    public bool Update(string path, Action<SyncLink> change)
    {
        var key = SyncLogic.PathKey(path);
        lock (_gate)
        {
            var l = _links.FirstOrDefault(x => SyncLogic.PathKey(x.LocalPath) == key);
            if (l is null) return false;
            change(l);
            SaveLocked();
            return true;
        }
    }

    public bool Remove(string path)
    {
        var key = SyncLogic.PathKey(path);
        lock (_gate)
        {
            var n = _links.RemoveAll(x => SyncLogic.PathKey(x.LocalPath) == key);
            if (n > 0) SaveLocked();
            return n > 0;
        }
    }
}
