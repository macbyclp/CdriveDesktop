using System.IO;
using System.Security.Cryptography;
using Microsoft.Web.WebView2.Core;

namespace CdriveDesktop;

/// <summary>
/// Çift yönlü dosya eşitleme. Bağlanan her yerel dosya, Cdrive'daki bir dosyaya karşılık
/// gelir; yerelde her kayıt Cdrive'da AYNI dosyanın yeni bir SÜRÜMÜ olur, Cdrive'da (web'den
/// ya da başka biri tarafından) yeni sürüm oluşunca da yerel dosya onunla değiştirilir.
///
/// Neden böyle:
///  - FileSystemWatcher tek başına güvenilmez (arabellek taşması, ağ sürücüleri), o yüzden
///    60 sn'de bir tam tarama yedeği var. Tarama ucuz: boyut+değişiklik zamanı değişmediyse
///    dosya yeniden okunmaz.
///  - Excel/Word kaydederken geçici dosya yazıp yeniden adlandırır ve dosyayı kilitli
///    tutabilir: Renamed olayını da dinliyoruz, 2 sn bekliyoruz (debounce), dosya
///    boyutu/zamanı kararlı olana ve FileShare.ReadWrite ile açılabilene dek tekrar deniyoruz.
///  - Yükleme, dosyanın GEÇİCİ BİR KOPYASINDAN yapılır: hash ile gönderilen bayt'lar
///    aynı olsun, yükleme sırasında dosya değişirse Content-Length bozulmasın.
///  - Cdrive → PC: her taramada (30 sn) güncel sürüm kimliği sorulur. Yerel dosya son
///    eşitlemeden beri DEĞİŞMEDİYSE indirilip yerinde değiştirilir. Dosya açık/kilitliyse
///    (Excel) yazılamaz; kullanıcıya bir kez söylenir, kapatılınca güncellenir.
///  - Çakışma (iki taraf da değişti): hiçbir şey kaybolmaz. Cdrive'daki sürüm yerel
///    dosyanın yanına "ad (Cdrive sürümü …)" olarak indirilir, sonra yerel içerik Cdrive'a
///    yeni sürüm olarak yüklenir (eski Cdrive sürümü sürüm geçmişinde de durur).
///
/// CoreWebView2 yalnız UI iş parçacığından kullanılabilir; CdriveApi çerez okumayı
/// kendisi UI'a taşıyor, bu sınıf arka plan iş parçacıklarında rahatça çalışır.
/// </summary>
public sealed class SyncService : IDisposable
{
    private const int DebounceMs = 2000;
    private const int RescanMs = 30_000;

    private readonly Settings _settings;
    private readonly CoreWebView2 _core;
    private readonly Action<string, string> _notify;
    private readonly SyncStore _store = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private readonly Dictionary<string, FileSystemWatcher> _watchers = new();   // anahtar: küçük harfli klasör yolu
    private readonly Dictionary<string, System.Threading.Timer> _timers = new(); // anahtar: PathKey
    private readonly HashSet<string> _running = new();
    private readonly HashSet<string> _rerun = new();
    private readonly Dictionary<string, int> _failures = new();
    private readonly Dictionary<string, (long Len, long Ticks)> _handledSig = new();
    private readonly Dictionary<string, string> _lastErrorShown = new();
    private System.Threading.Timer? _rescanTimer;
    private bool _authBalloonShown;
    private bool _disposed;
    private bool _started;

    /// <summary>Herhangi bir bağlantının durumu/listesi değişince (HERHANGİ bir iş parçacığında) tetiklenir.</summary>
    public event Action? Changed;

    public SyncService(Settings settings, CoreWebView2 core, Action<string, string> notify)
    {
        _settings = settings;
        _core = core;
        _notify = notify;
    }

    public bool Paused => _settings.SyncPaused;

    public List<SyncLink> Links => _store.Snapshot();

    private CdriveApi NewApi() => new(_core, _settings.ServerUrl);

    // --- yaşam döngüsü ---

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
        }
        _store.Load();
        Log.Write($"eşitleme: başladı, {_store.Snapshot().Count} bağlantı, duraklatıldı={Paused}");
        RefreshWatchers();
        _rescanTimer = new System.Threading.Timer(_ => ScheduleAll(0), null, 5000, RescanMs);
        RaiseChanged();
    }

    public void Dispose()
    {
        List<FileSystemWatcher> watchers;
        List<System.Threading.Timer> timers;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            watchers = _watchers.Values.ToList();
            _watchers.Clear();
            timers = _timers.Values.ToList();
            _timers.Clear();
        }
        try { _cts.Cancel(); } catch { }
        _rescanTimer?.Dispose();
        foreach (var t in timers) { try { t.Dispose(); } catch { } }
        foreach (var w in watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
        }
        Log.Write("eşitleme: durduruldu");
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch (Exception ex) { Log.Write($"eşitleme: Changed işleyicisi hata verdi: {ex.Message}"); }
    }

    private void Notify(string title, string message)
    {
        try { _notify(title, message); } catch { }
    }

    /// <summary>Aynı hata metnini art arda göstermemek için: yalnız metin değiştiyse balon.</summary>
    private void NotifyOnce(string key, string title, string message)
    {
        lock (_gate)
        {
            if (_lastErrorShown.TryGetValue(key, out var prev) && prev == message) return;
            _lastErrorShown[key] = message;
        }
        Notify(title, message);
    }

    private void ClearShown(string key)
    {
        lock (_gate) _lastErrorShown.Remove(key);
    }

    // --- izleyiciler ---

    /// <summary>Bağlantılı dosyaların klasörlerine göre izleyicileri kurar/kaldırır.</summary>
    private void RefreshWatchers()
    {
        var wanted = _store.Snapshot()
            .Select(l => Path.GetDirectoryName(l.LocalPath))
            .Where(d => !string.IsNullOrEmpty(d))
            .Select(d => d!)
            .GroupBy(d => d.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First());

        lock (_gate)
        {
            if (_disposed) return;

            foreach (var key in _watchers.Keys.ToList())
            {
                if (wanted.ContainsKey(key)) continue;
                try { _watchers[key].EnableRaisingEvents = false; _watchers[key].Dispose(); } catch { }
                _watchers.Remove(key);
            }

            foreach (var (key, dir) in wanted)
            {
                if (_watchers.ContainsKey(key)) continue;
                try
                {
                    var w = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
                                       | NotifyFilters.Size | NotifyFilters.CreationTime,
                        InternalBufferSize = 64 * 1024,
                    };
                    w.Changed += OnFsEvent;
                    w.Created += OnFsEvent;
                    w.Renamed += OnFsRenamed;
                    w.Error += (_, e) =>
                    {
                        // Arabellek taştı: olay kaçırmış olabiliriz — tam taramaya düş.
                        Log.Write($"eşitleme: izleyici hatası ({dir}): {e.GetException().Message}");
                        ScheduleAll(DebounceMs);
                    };
                    w.EnableRaisingEvents = true;
                    _watchers[key] = w;
                }
                catch (Exception ex)
                {
                    // Klasör yok/erişilemiyor: izleyici olmadan da 60 sn'lik tarama bakar.
                    Log.Write($"eşitleme: izleyici kurulamadı ({dir}): {ex.Message}");
                }
            }
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => OnPathTouched(e.FullPath);

    private void OnFsRenamed(object sender, RenamedEventArgs e)
    {
        // Excel/Word: temp -> asıl ad. Yeni ad bağlantılı dosyaysa tetiklenir.
        OnPathTouched(e.FullPath);
        // Asıl dosya yedek adına çekilip yerine temp konduysa eski ad da "değişmiş" sayılır.
        OnPathTouched(e.OldFullPath);
    }

    private void OnPathTouched(string fullPath)
    {
        try
        {
            if (_disposed || Paused) return;
            if (SyncLogic.IsIgnoredFileName(fullPath)) return;
            var key = SyncLogic.PathKey(fullPath);
            if (_store.Find(fullPath) is null) return;
            Schedule(key, DebounceMs);
        }
        catch (Exception ex)
        {
            Log.Write($"eşitleme: olay işlenemedi: {ex.Message}");
        }
    }

    // --- zamanlama ---

    private void Schedule(string key, int delayMs)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_timers.TryGetValue(key, out var old)) { try { old.Dispose(); } catch { } }
            _timers[key] = new System.Threading.Timer(_ => OnTimer(key), null, Math.Max(0, delayMs), Timeout.Infinite);
        }
    }

    private void ScheduleAll(int delayMs)
    {
        if (_disposed || Paused) return;
        foreach (var l in _store.Snapshot())
        {
            if (l.Status == SyncLogic.StatusConflict) continue;
            Schedule(SyncLogic.PathKey(l.LocalPath), delayMs);
        }
    }

    /// <summary>Giriş yapıldı / duraklatma kalktı gibi durumlarda hemen bir tarama iste.</summary>
    public void Kick()
    {
        ScheduleAll(500);
    }

    private void OnTimer(string key)
    {
        lock (_gate)
        {
            if (_timers.Remove(key, out var t)) { try { t.Dispose(); } catch { } }
        }
        Run(key, force: false, ignoreHash: false, manual: false);
    }

    private void Run(string key, bool force, bool ignoreHash, bool manual)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_running.Contains(key)) { _rerun.Add(key); return; }
            _running.Add(key);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SyncOneAsync(key, force, ignoreHash, manual);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Write($"eşitleme: beklenmeyen hata ({key}): {ex}");
            }
            finally
            {
                bool again;
                lock (_gate)
                {
                    _running.Remove(key);
                    again = _rerun.Remove(key);
                }
                if (again) Schedule(key, DebounceMs);
            }
        });
    }

    // --- tek dosyanın eşitlenmesi ---

    private static (long Len, long Ticks)? Stat(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return (fi.Length, fi.LastWriteTimeUtc.Ticks);
        }
        catch { return null; }
    }

    /// <summary>İki örnek arası 1 sn: boyut/zaman değişmiyorsa yazan süreç bitirmiştir.</summary>
    private static async Task<bool> WaitStableAsync(string path, CancellationToken ct)
    {
        for (var i = 0; i < 5; i++)
        {
            var a = Stat(path);
            if (a is null) return false;
            await Task.Delay(1000, ct);
            var b = Stat(path);
            if (b is null) return false;
            if (a.Value == b.Value) return true;
        }
        return false;
    }

    /// <summary>
    /// Dosyayı (kilitliyse bile okuma/silme paylaşımıyla) geçici bir kopyaya alır ve
    /// kopyalanan baytların SHA-256'sını hesaplar. Kopya yoksa IOException/Unauthorized fırlar.
    /// </summary>
    private static async Task<(string TempPath, string Hash, long Length)> SnapshotAsync(string src, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cdrive-sync-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true))
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 81920, useAsync: true))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await input.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
                {
                    sha.AppendData(buf, 0, n);
                    await output.WriteAsync(buf.AsMemory(0, n), ct);
                    total += n;
                }
            }
            if (total == 0) throw new IOException("Dosya şu an boş (kayıt sürüyor olabilir)");
            return (tmp, SyncLogic.ToHex(sha.GetHashAndReset()), total);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    private int NextFailure(string key)
    {
        lock (_gate)
        {
            _failures.TryGetValue(key, out var n);
            n++;
            _failures[key] = n;
            return n;
        }
    }

    private void ResetFailures(string key)
    {
        lock (_gate) _failures.Remove(key);
    }

    private void RememberHandled(string key, (long Len, long Ticks) sig)
    {
        lock (_gate) _handledSig[key] = sig;
    }

    private async Task SyncOneAsync(string key, bool force, bool ignoreHash, bool manual)
    {
        var ct = _cts.Token;
        var link = _store.Find(key);
        if (link is null) return;
        if (Paused && !manual) return;
        if (link.Status == SyncLogic.StatusConflict) return;

        var path = link.LocalPath;
        var name = Path.GetFileName(path);

        // 1) Dosya var mı? Kaydetme anında (rename ortası) kısa süre yok görünebilir — bir kez daha bak.
        var sig = Stat(path);
        if (sig is null)
        {
            await Task.Delay(1500, ct);
            sig = Stat(path);
        }
        if (sig is null)
        {
            if (link.Status != SyncLogic.StatusMissing)
            {
                _store.Update(path, l => { l.Status = SyncLogic.StatusMissing; l.LastError = "Yerel dosya bulunamadı"; });
                NotifyOnce(key, "Cdrive eşitleme", $"{name} yerelde bulunamadı. Bağlantı duruyor; dosya geri gelince devam eder.");
                RaiseChanged();
            }
            return;
        }

        // 2) Son işlenen imzayla aynıysa (ve zorlama yoksa) hiç okuma.
        if (!force)
        {
            bool same;
            lock (_gate) same = _handledSig.TryGetValue(key, out var k) && k == sig.Value;
            if (same)
            {
                if (link.Status == SyncLogic.StatusMissing)
                {
                    _store.Update(path, l => { l.Status = SyncLogic.StatusOk; l.LastError = null; });
                    ClearShown(key);
                    RaiseChanged();
                }
                // Yerel değişmedi: Cdrive'da yeni sürüm var mı?
                var pullApi = NewApi();
                if (await pullApi.IsSignedInAsync())
                    await PullIfRemoteChangedAsync(pullApi, key, link, manual, ct);
                return;
            }
        }

        // 3) Oturum.
        var api = NewApi();
        if (!await api.IsSignedInAsync())
        {
            bool first;
            lock (_gate) { first = !_authBalloonShown; _authBalloonShown = true; }
            if (first) Notify("Cdrive eşitleme", "Eşitleme duraklatıldı: önce Cdrive'a giriş yap. Giriş yapınca otomatik devam eder.");
            return;
        }
        lock (_gate) _authBalloonShown = false;   // giriş var; bir dahaki kopuşta yine bir balon göster
        ClearShown("auth");

        // 4) Yazan süreç bitirsin.
        if (!await WaitStableAsync(path, ct))
        {
            Schedule(key, 3000);   // hâlâ değişiyor ya da kayboldu — kısa süre sonra yeniden bak
            return;
        }
        sig = Stat(path) ?? sig;

        // 5) Kopya + hash.
        string tmp, hash;
        try
        {
            (tmp, hash, _) = await SnapshotAsync(path, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            // Excel gibi bir uygulama dosyayı özel olarak kilitlemiş olabilir — geri çekilerek tekrar dene.
            var n = NextFailure(key);
            var wait = SyncLogic.BackoffSeconds(n);
            Log.Write($"eşitleme: {name} okunamadı ({ex.Message}); {wait} sn sonra tekrar");
            Schedule(key, wait * 1000);
            return;
        }

        try
        {
            if (!ignoreHash && string.Equals(hash, link.LastHash, StringComparison.Ordinal))
            {
                // İçerik değişmemiş (yalnız zaman damgası oynamış).
                RememberHandled(key, sig.Value);
                if (link.Status != SyncLogic.StatusOk)
                {
                    _store.Update(path, l => { l.Status = SyncLogic.StatusOk; l.LastError = null; });
                    RaiseChanged();
                }
                ResetFailures(key);
                ClearShown(key);
                // Yerel değişmedi: Cdrive'da yeni sürüm var mı?
                var pulled = await PullIfRemoteChangedAsync(api, key, link, manual, ct);
                if (manual && !pulled) Notify("Cdrive eşitleme", $"{name} zaten güncel.");
                return;
            }

            // 6) Yükle.
            var res = await api.SyncUploadAsync(link.FileId, tmp, name, link.LastVersionId, ct);
            switch (res.Outcome)
            {
                case SyncOutcome.Ok:
                    _store.Update(path, l =>
                    {
                        l.LastHash = hash;
                        l.LastVersionId = res.VersionId ?? l.LastVersionId;
                        l.LastSyncedAt = DateTime.Now;
                        l.Status = SyncLogic.StatusOk;
                        l.LastError = null;
                    });
                    RememberHandled(key, sig.Value);
                    ResetFailures(key);
                    ClearShown(key);
                    Log.Write($"eşitleme: {name} -> yeni sürüm {res.VersionId}");
                    if (manual) Notify("Cdrive eşitleme", $"{name} Cdrive'a eşitlendi.");
                    RaiseChanged();
                    break;

                case SyncOutcome.Conflict:
                    await HandleConflictAsync(api, key, link, tmp, hash, sig.Value, res.CurrentVersionId, ct);
                    break;

                case SyncOutcome.Auth:
                    lock (_gate) _authBalloonShown = true;
                    NotifyOnce("auth", "Cdrive eşitleme", "Oturum geçersiz: Cdrive'a yeniden giriş yap. Eşitleme sonra devam eder.");
                    break;

                case SyncOutcome.Transient:
                {
                    var n = NextFailure(key);
                    var wait = SyncLogic.BackoffSeconds(n);
                    Log.Write($"eşitleme: {name} geçici hata ({res.Error}); {wait} sn sonra tekrar (deneme {n})");
                    if (n >= 3 && link.Status != SyncLogic.StatusError)
                    {
                        _store.Update(path, l => { l.Status = SyncLogic.StatusError; l.LastError = res.Error; });
                        RaiseChanged();
                    }
                    Schedule(key, wait * 1000);
                    break;
                }

                default: // NotFound / Fatal — aynı içerikle tekrar denemek işe yaramaz
                {
                    var msg = res.Outcome == SyncOutcome.NotFound
                        ? "Cdrive'da dosya bulunamadı ya da erişimin kalmadı"
                        : (res.Error ?? "Bilinmeyen hata");
                    _store.Update(path, l => { l.Status = SyncLogic.StatusError; l.LastError = msg; });
                    // Dosya değişene (ya da kullanıcı "Şimdi eşitle" diyene) dek yeniden deneme.
                    RememberHandled(key, sig.Value);
                    Log.Write($"eşitleme: {name} hata: {msg}");
                    NotifyOnce(key, "Cdrive eşitleme — hata", $"{name}: {msg}");
                    RaiseChanged();
                    break;
                }
            }
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    /// <summary>
    /// Yerel dosya son eşitlemeden beri değişmediyse ve Cdrive'da yeni sürüm varsa onu indirip
    /// yerel dosyanın yerine koyar. true: yerel dosya güncellendi (ya da güncellemesi denendi).
    /// </summary>
    private async Task<bool> PullIfRemoteChangedAsync(CdriveApi api, string key, SyncLink link, bool manual, CancellationToken ct)
    {
        var path = link.LocalPath;
        var name = Path.GetFileName(path);

        var info = await api.GetSyncInfoAsync(link.FileId, ct);
        switch (info.Outcome)
        {
            case SyncOutcome.Ok:
                break;
            case SyncOutcome.Auth:
            case SyncOutcome.Transient:
                // Sessizce bir sonraki taramaya bırak (yerel değişiklik yok, kaybedilecek bir şey yok).
                Log.Write($"eşitleme: {name} uzak sürüm sorulamadı ({info.Error})");
                return false;
            default:
            {
                var msg = info.Outcome == SyncOutcome.NotFound
                    ? "Cdrive'da dosya bulunamadı ya da erişimin kalmadı"
                    : (info.Error ?? "Bilinmeyen hata");
                if (link.Status != SyncLogic.StatusError || link.LastError != msg)
                {
                    _store.Update(path, l => { l.Status = SyncLogic.StatusError; l.LastError = msg; });
                    RaiseChanged();
                }
                NotifyOnce(key, "Cdrive eşitleme — hata", $"{name}: {msg}");
                return false;
            }
        }

        var action = SyncLogic.Decide(link.LastHash, link.LastHash ?? "", link.LastVersionId, info.CurrentVersionId);
        if (action != SyncAction.Download)
        {
            if (link.Status == SyncLogic.StatusError)
            {
                _store.Update(path, l => { l.Status = SyncLogic.StatusOk; l.LastError = null; });
                ClearShown(key);
                RaiseChanged();
            }
            return false;
        }

        var dir = Path.GetDirectoryName(path) ?? "";
        var dlTmp = Path.Combine(Path.GetTempPath(), "cdrive-pull-" + Guid.NewGuid().ToString("N") + ".tmp");
        // Aynı klasörde, eşitlemenin yok saydığı (.tmp) bir ara dosya: taşıma aynı birimde atomik olsun.
        var staging = Path.Combine(dir, "." + Guid.NewGuid().ToString("N") + ".cdrive.tmp");
        try
        {
            var dl = await api.DownloadAsync(link.FileId, dlTmp, ct);
            if (dl.Outcome != SyncOutcome.Ok || dl.Hash is null)
            {
                var n = NextFailure(key);
                var wait = SyncLogic.BackoffSeconds(n);
                Log.Write($"eşitleme: {name} indirilemedi ({dl.Error}); {wait} sn sonra tekrar");
                if (dl.Outcome == SyncOutcome.Transient) Schedule(key, wait * 1000);
                return true;
            }

            // Yazmadan hemen önce: yerel dosya bu arada değişti mi? Değiştiyse ezme —
            // bir sonraki tur yükleme yolundan geçer, sunucu 409 verir, çakışma işlenir.
            try
            {
                var (checkTmp, nowHash, _) = await SnapshotAsync(path, ct);
                try { File.Delete(checkTmp); } catch { }
                if (!string.Equals(nowHash, link.LastHash, StringComparison.Ordinal))
                {
                    Schedule(key, DebounceMs);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { /* aşağıda taşıma da başarısız olur */ }

            try
            {
                File.Copy(dlTmp, staging, overwrite: true);
                File.Move(staging, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                try { File.Delete(staging); } catch { }
                var n = NextFailure(key);
                var wait = SyncLogic.BackoffSeconds(n);
                Log.Write($"eşitleme: {name} yerele yazılamadı ({ex.Message}); {wait} sn sonra tekrar");
                NotifyOnce(key, "Cdrive eşitleme",
                    $"{name} Cdrive'da güncellendi ama dosya açık olduğu için bilgisayarına yazılamadı. Dosyayı kapatınca güncellenecek.");
                Schedule(key, wait * 1000);
                return true;
            }

            var versionId = dl.VersionId ?? info.CurrentVersionId;
            _store.Update(path, l =>
            {
                l.LastHash = dl.Hash;
                l.LastVersionId = versionId;
                l.LastSyncedAt = DateTime.Now;
                l.Status = SyncLogic.StatusOk;
                l.LastError = null;
            });
            var newSig = Stat(path);
            if (newSig is not null) RememberHandled(key, newSig.Value);
            ResetFailures(key);
            ClearShown(key);
            Log.Write($"eşitleme: {name} <- Cdrive sürümü {versionId}");
            Notify("Cdrive eşitleme", $"{name} Cdrive'daki yeni sürümle güncellendi.");
            RaiseChanged();
            return true;
        }
        finally
        {
            try { File.Delete(dlTmp); } catch { }
            try { if (File.Exists(staging)) File.Delete(staging); } catch { }
        }
    }

    /// <summary>
    /// 409: iki taraf da değişti. Hiçbir şey kaybolmasın diye önce Cdrive'daki sürümü yerel
    /// dosyanın YANINA "ad (Cdrive sürümü …)" olarak indir, sonra yerel içeriği o sürümün
    /// üstüne yeni sürüm olarak yükle (Cdrive sürüm geçmişinde eskisi de durur).
    /// </summary>
    private async Task HandleConflictAsync(
        CdriveApi api, string key, SyncLink link, string tmp, string hash, (long Len, long Ticks) sig,
        string? currentVersionId, CancellationToken ct)
    {
        var path = link.LocalPath;
        var name = Path.GetFileName(path);
        var dir = Path.GetDirectoryName(path) ?? "";

        var dlTmp = Path.Combine(Path.GetTempPath(), "cdrive-pull-" + Guid.NewGuid().ToString("N") + ".tmp");
        string copyPath;
        string? cloudVersion;
        try
        {
            var dl = await api.DownloadAsync(link.FileId, dlTmp, ct);
            if (dl.Outcome != SyncOutcome.Ok)
            {
                var n = NextFailure(key);
                var wait = SyncLogic.BackoffSeconds(n);
                Log.Write($"eşitleme: {name} çakışmada Cdrive sürümü indirilemedi ({dl.Error}); {wait} sn sonra tekrar");
                Schedule(key, wait * 1000);
                return;
            }
            cloudVersion = dl.VersionId ?? currentVersionId;
            copyPath = SyncLogic.UniquePath(
                Path.Combine(dir, SyncLogic.CloudCopyName(name, DateTime.Now)), File.Exists);
            File.Copy(dlTmp, copyPath, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            var n = NextFailure(key);
            var wait = SyncLogic.BackoffSeconds(n);
            Log.Write($"eşitleme: {name} çakışma kopyası yazılamadı ({ex.Message}); {wait} sn sonra tekrar");
            Schedule(key, wait * 1000);
            return;
        }
        finally
        {
            try { File.Delete(dlTmp); } catch { }
        }

        // Cdrive sürümü artık yerelde güvende: onu "bilinen" sürüm say. Yükleme aşağıda başarısız
        // olsa bile sonraki deneme bu kimlikle gider ve ikinci bir kopya üretmez.
        _store.Update(path, l => l.LastVersionId = cloudVersion);
        Log.Write($"eşitleme: {name} çakışma -> Cdrive sürümü {Path.GetFileName(copyPath)} olarak kaydedildi");

        var res = await api.SyncUploadAsync(link.FileId, tmp, name, cloudVersion, ct);
        if (res.Outcome == SyncOutcome.Ok)
        {
            _store.Update(path, l =>
            {
                l.LastHash = hash;
                l.LastVersionId = res.VersionId ?? l.LastVersionId;
                l.LastSyncedAt = DateTime.Now;
                l.Status = SyncLogic.StatusOk;
                l.LastError = null;
            });
            RememberHandled(key, sig);
            ResetFailures(key);
            ClearShown(key);
            Notify("Cdrive eşitleme — çakışma",
                $"{name} hem burada hem Cdrive'da değişmişti. Senin sürümün Cdrive'a yüklendi; Cdrive'daki sürüm yanına \"{Path.GetFileName(copyPath)}\" olarak kaydedildi.");
            RaiseChanged();
            return;
        }

        var n2 = NextFailure(key);
        var wait2 = SyncLogic.BackoffSeconds(n2);
        Log.Write($"eşitleme: {name} çakışma sonrası yükleme başarısız ({res.Outcome}: {res.Error}); {wait2} sn sonra tekrar");
        Schedule(key, res.Outcome == SyncOutcome.Conflict ? DebounceMs : wait2 * 1000);
    }

    // --- kullanıcı eylemleri (tepsi menüsü) ---

    public void SetPaused(bool paused)
    {
        _settings.SyncPaused = paused;
        _settings.Save();
        Log.Write($"eşitleme: duraklatıldı={paused}");
        if (!paused) Kick();
        RaiseChanged();
    }

    /// <summary>"Şimdi eşitle": imza önbelleğini yok sayıp dosyayı hemen işler.</summary>
    public void SyncNow(string path)
    {
        Run(SyncLogic.PathKey(path), force: true, ignoreHash: false, manual: true);
    }

    /// <summary>
    /// "Çakışmayı çöz (yerel sürüm kazanır)": Cdrive'daki güncel sürüm kimliğini al,
    /// sonra yerel içeriği onunla yükle (içerik LastHash ile aynı olsa bile).
    /// </summary>
    public async Task ResolveConflictAsync(string path)
    {
        var link = _store.Find(path);
        if (link is null) return;
        var name = Path.GetFileName(link.LocalPath);

        var info = await NewApi().GetSyncInfoAsync(link.FileId);
        if (info.Outcome != SyncOutcome.Ok || string.IsNullOrEmpty(info.CurrentVersionId))
        {
            var msg = info.Outcome == SyncOutcome.Ok ? "Güncel sürüm bilgisi alınamadı" : info.Error ?? "Bilinmeyen hata";
            Notify("Cdrive eşitleme — çakışma çözülemedi", $"{name}: {msg}");
            return;
        }

        _store.Update(link.LocalPath, l =>
        {
            l.LastVersionId = info.CurrentVersionId;
            l.Status = SyncLogic.StatusOk;
            l.LastError = null;
        });
        ClearShown(SyncLogic.PathKey(path));
        ResetFailures(SyncLogic.PathKey(path));
        RaiseChanged();
        Run(SyncLogic.PathKey(path), force: true, ignoreHash: true, manual: true);
    }

    public void Unlink(string path)
    {
        var key = SyncLogic.PathKey(path);
        if (!_store.Remove(path)) return;
        lock (_gate)
        {
            if (_timers.Remove(key, out var t)) { try { t.Dispose(); } catch { } }
            _handledSig.Remove(key);
            _failures.Remove(key);
            _lastErrorShown.Remove(key);
        }
        RefreshWatchers();
        RaiseChanged();
    }

    /// <summary>
    /// "Dosya bağla": her dosyayı mevcut yükleme yoluyla (POST /api/files, sürücü kökü)
    /// yükleyip bağlantıyı kaydeder. Aynı adlı dosya sürücü kökünde varsa sunucu onu
    /// yeni sürüm olarak günceller (mevcut davranış).
    /// </summary>
    public async Task LinkFilesAsync(IEnumerable<string> paths)
    {
        var api = NewApi();
        if (!await api.IsSignedInAsync())
        {
            Notify("Cdrive eşitleme", "Dosya bağlamak için önce Cdrive'a giriş yap.");
            return;
        }

        foreach (var raw in paths)
        {
            string path;
            try { path = Path.GetFullPath(raw); }
            catch { continue; }
            var name = Path.GetFileName(path);

            try
            {
                if (SyncLogic.IsIgnoredFileName(path))
                {
                    Notify("Cdrive eşitleme", $"{name} geçici/kilit dosyası; bağlanamaz.");
                    continue;
                }
                if (_store.Find(path) is not null)
                {
                    Notify("Cdrive eşitleme", $"{name} zaten bağlı.");
                    continue;
                }

                var sig = Stat(path);
                var (tmp, hash, _) = await SnapshotAsync(path, _cts.Token);
                try
                {
                    var up = await api.UploadAsync(tmp, _cts.Token, name);
                    if (!up.Ok || string.IsNullOrEmpty(up.FileId))
                    {
                        Notify("Cdrive eşitleme — bağlanamadı", $"{name}: {up.Error ?? "Sunucu dosya kimliği döndürmedi"}");
                        continue;
                    }

                    var versionId = up.VersionId;
                    if (string.IsNullOrEmpty(versionId))
                    {
                        // Yükleme yanıtı sürüm kimliği vermediyse /sync ucundan al.
                        var info = await api.GetSyncInfoAsync(up.FileId, _cts.Token);
                        if (info.Outcome == SyncOutcome.Ok) versionId = info.CurrentVersionId;
                        else Log.Write($"eşitleme: {name} sürüm kimliği alınamadı: {info.Error}");
                    }

                    _store.Add(new SyncLink
                    {
                        LocalPath = path,
                        FileId = up.FileId!,
                        LastHash = hash,
                        LastVersionId = versionId,
                        LastSyncedAt = DateTime.Now,
                        Status = SyncLogic.StatusOk,
                    });
                    if (sig is not null) RememberHandled(SyncLogic.PathKey(path), sig.Value);
                    RefreshWatchers();
                    Log.Write($"eşitleme: bağlandı {path} -> {up.FileId} sürüm={versionId}");
                    Notify("Cdrive eşitleme", $"{name} bağlandı. Burada kaydettikçe Cdrive'da yeni sürüm olur; Cdrive'da değişince de buradaki dosya güncellenir.");
                    RaiseChanged();
                }
                finally
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Log.Write($"eşitleme: bağlama hatası ({path}): {ex.Message}");
                Notify("Cdrive eşitleme — bağlanamadı", $"{name}: {ex.Message}");
            }
        }
    }
}
