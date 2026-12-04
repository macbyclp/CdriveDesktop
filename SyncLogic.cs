using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace CdriveDesktop;

/// <summary>Sunucunun eşitleme uçlarına verdiği yanıtın sınıfı.</summary>
public enum SyncOutcome
{
    Ok,
    /// <summary>409 — Cdrive'daki sürüm, bizim bildiğimizden farklı.</summary>
    Conflict,
    /// <summary>401 / çerez yok — giriş gerekli; giriş yapılınca devam edilir.</summary>
    Auth,
    /// <summary>Ağ hatası, 429, 5xx — geri çekilerek tekrar denenir.</summary>
    Transient,
    /// <summary>404 — dosya yok ya da erişim yok.</summary>
    NotFound,
    /// <summary>400/403/411/413… — aynı içerikle tekrar denemek işe yaramaz.</summary>
    Fatal,
}

/// <summary>Bir tur sonunda ne yapılacak.</summary>
public enum SyncAction
{
    /// <summary>İki taraf da bildiğimiz hâlde — yapacak iş yok.</summary>
    None,
    /// <summary>Yalnız yerel değişti — Cdrive'a yeni sürüm yükle.</summary>
    Upload,
    /// <summary>Yalnız Cdrive değişti — yerel dosyayı Cdrive'daki sürümle değiştir.</summary>
    Download,
    /// <summary>İkisi de değişti — Cdrive sürümünü yanına kopyala, sonra yereli yükle.</summary>
    Conflict,
}

/// <summary>
/// Klasör/dosya eşitlemesinin SAF mantığı — G/Ç ve arayüz yok, o yüzden
/// `--selftest` ile pencere açmadan sınanabiliyor.
/// </summary>
public static class SyncLogic
{
    public const string StatusOk = "ok";
    public const string StatusConflict = "conflict";
    public const string StatusError = "error";
    public const string StatusMissing = "missing";

    /// <summary>
    /// Office kilit/geçici dosyaları (~$rapor.xlsx, ~WRD0000.tmp, *.tmp) eşitlenmez:
    /// editörler kaydederken bunları yaratıp siler, gerçek belge değildirler.
    /// </summary>
    public static bool IsIgnoredFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        var name = Path.GetFileName(fileName);
        if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Windows yolları büyük/küçük harfe duyarsız — sözlük anahtarı olarak kullanılır.</summary>
    public static string PathKey(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch { full = path; }
        return full.ToLowerInvariant();
    }

    /// <summary>Çakışmada yerel sürümün kaydedileceği ad: "rapor (çakışma 2026-12-04 1530).xlsx".</summary>
    public static string ConflictName(string fileName, DateTime now)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var stamp = now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
        return $"{stem} (çakışma {stamp}){ext}";
    }

    /// <summary>
    /// Çift yönlü çakışmada Cdrive'daki sürümün YEREL klasöre kaydedileceği ad:
    /// "rapor (Cdrive sürümü 2026-12-04 1530).xlsx".
    /// </summary>
    public static string CloudCopyName(string fileName, DateTime now)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var stamp = now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
        return $"{stem} (Cdrive sürümü {stamp}){ext}";
    }

    /// <summary>`path` varsa "ad (2).uzantı", "ad (3).uzantı"… ile boş bir ad bulur.</summary>
    public static string UniquePath(string path, Func<string, bool> exists)
    {
        if (!exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    /// <summary>
    /// Çift yönlü karar. Yerel değişiklik = içerik özeti son eşitlenenden farklı;
    /// Cdrive değişikliği = güncel sürüm kimliği son bildiğimizden farklı. Bilinmeyen
    /// (null) uzak sürüm "değişmedi" sayılır — sunucuya ulaşamadıysak yerel dosyayı ezmeyiz.
    /// </summary>
    public static SyncAction Decide(string? lastHash, string localHash, string? lastVersionId, string? remoteVersionId)
    {
        var localChanged = !string.Equals(localHash, lastHash, StringComparison.Ordinal);
        var remoteChanged = !string.IsNullOrEmpty(remoteVersionId)
                            && !string.Equals(remoteVersionId, lastVersionId, StringComparison.Ordinal);
        return (localChanged, remoteChanged) switch
        {
            (false, false) => SyncAction.None,
            (true, false) => SyncAction.Upload,
            (false, true) => SyncAction.Download,
            _ => SyncAction.Conflict,
        };
    }

    /// <summary>
    /// Art arda `failures` hatadan sonra beklenecek saniye: 1, 2, 4, 8, 16, 32, 60, 60…
    /// </summary>
    public static int BackoffSeconds(int failures)
    {
        if (failures <= 1) return 1;
        var shift = Math.Min(failures - 1, 6);
        return Math.Min(60, 1 << shift);
    }

    /// <summary>HTTP durum kodunu eşitleme sonucuna çevirir.</summary>
    public static SyncOutcome Classify(int httpStatus)
    {
        if (httpStatus == 200 || httpStatus == 201) return SyncOutcome.Ok;
        if (httpStatus == 409) return SyncOutcome.Conflict;
        if (httpStatus == 401) return SyncOutcome.Auth;
        if (httpStatus == 404) return SyncOutcome.NotFound;
        if (httpStatus == 408 || httpStatus == 429 || httpStatus >= 500) return SyncOutcome.Transient;
        return SyncOutcome.Fatal;
    }

    public static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    public static string Sha256Hex(byte[] data) => ToHex(SHA256.HashData(data));

    /// <summary>Menüde dosya adının önüne gelen durum simgesi.</summary>
    public static string StatusGlyph(string? status) => status switch
    {
        StatusOk => "✓",
        StatusConflict => "⚠",
        StatusMissing => "?",
        StatusError => "✗",
        _ => "•",
    };

    public static string StatusSuffix(string? status) => status switch
    {
        StatusConflict => " (çakışma)",
        StatusMissing => " (dosya yok)",
        StatusError => " (hata)",
        _ => "",
    };

    /// <summary>"✓ rapor.xlsx" / "⚠ rapor.xlsx (çakışma)" biçimindeki menü metni.</summary>
    public static string MenuText(string localPath, string? status)
        => $"{StatusGlyph(status)} {Path.GetFileName(localPath)}{StatusSuffix(status)}";

    private static readonly HashSet<string> OfficeExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp",
    };

    /// <summary>Cdrive'ın /office/{id} düzenleyicisiyle açılabilen bir dosya mı?</summary>
    public static bool IsOfficeFile(string fileName) => OfficeExts.Contains(Path.GetExtension(fileName));
}
