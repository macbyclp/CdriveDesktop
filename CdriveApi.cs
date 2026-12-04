using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace CdriveDesktop;

/// <summary>
/// Explorer'dan gelen dosyaları Cdrive'a yükler.
///
/// Oturum WebView2'nin içinde duruyor. Bildirimlerde sayfaya JS enjekte etmek
/// yeterliydi çünkü küçük JSON'du; DOSYA için aynı yol KÖTÜ olurdu — içeriği
/// base64'e çevirip postMessage ile taşımak dosyayı ~%33 şişirir ve 100 MB'lık
/// bir yükleme bellekte devasa bir dizeye dönüşür. Onun yerine WebView2'nin
/// çerez yöneticisinden oturum çerezini OKUYUP normal bir HttpClient ile akış
/// hâlinde yüklüyoruz.
/// </summary>
public sealed class CdriveApi
{
    private readonly CoreWebView2 _core;
    private readonly string _serverUrl;

    public CdriveApi(CoreWebView2 core, string serverUrl)
    {
        _core = core;
        _serverUrl = serverUrl.TrimEnd('/');
    }

    /// <summary>Kullanıcı giriş yapmış mı — oturum çerezi var mı?</summary>
    public async Task<bool> IsSignedInAsync()
    {
        var cookies = await GetSessionCookiesAsync();
        return cookies.Count > 0;
    }

    /// <summary>
    /// CoreWebView2 yalnız UI iş parçacığından kullanılabilir; eşitleme servisi ise
    /// arka plandan çağırıyor. Başka iş parçacığındaysak çerez okumayı UI'a taşıyoruz.
    /// </summary>
    private Task<CookieContainer> GetSessionCookiesAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) return ReadSessionCookiesAsync();
        return Task.Run(async () =>
        {
            var op = dispatcher.InvokeAsync<Task<CookieContainer>>(() => ReadSessionCookiesAsync());
            var inner = await op.Task;
            return await inner;
        });
    }

    private async Task<CookieContainer> ReadSessionCookiesAsync()
    {
        var container = new CookieContainer();
        var uri = new Uri(_serverUrl);
        var list = await _core.CookieManager.GetCookiesAsync(_serverUrl);
        foreach (var c in list)
        {
            // Sadece oturumla ilgili çerezler taşınıyor; gerisi gereksiz.
            if (!c.Name.StartsWith("cdrive_", StringComparison.OrdinalIgnoreCase)) continue;
            try { container.Add(new Cookie(c.Name, c.Value, "/", uri.Host)); }
            catch { /* geçersiz çerez — atla */ }
        }
        return container;
    }

    public sealed record UploadResult(bool Ok, string? FileId, string? FileName, string? Error, string? VersionId = null);

    /// <summary>
    /// Tek bir dosyayı sürücünün köküne yükler. Aynı isimde dosya varsa sunucu
    /// tarafı bunu YENİ VERSİYON olarak kaydeder (bkz. POST /api/files) — burada
    /// ayrıca bir şey yapmaya gerek yok.
    /// </summary>
    /// <param name="displayName">Sürücüde görünecek ad; verilmezse yerel dosya adı. Eşitleme,
    /// geçici bir kopyayı asıl adıyla (veya çakışma adıyla) yüklemek için kullanır.</param>
    public async Task<UploadResult> UploadAsync(string path, CancellationToken token = default, string? displayName = null)
    {
        try
        {
            if (!File.Exists(path))
                return new UploadResult(false, null, Path.GetFileName(path), "Dosya bulunamadı");

            var cookies = await GetSessionCookiesAsync();
            if (cookies.Count == 0)
                return new UploadResult(false, null, Path.GetFileName(path), "Önce Cdrive'a giriş yapmalısın");

            using var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };

            var fileName = displayName ?? Path.GetFileName(path);
            using var content = BuildMultipart(path, fileName, null);

            var res = await http.PostAsync($"{_serverUrl}/api/files", content, token);
            var body = await res.Content.ReadAsStringAsync(token);

            if (!res.IsSuccessStatusCode)
            {
                return new UploadResult(false, null, fileName, ErrorMessageOf(body, res.StatusCode));
            }

            string? id = null;
            string? versionId = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("id", out var idEl)) id = idEl.GetString();
                versionId = ExtractVersionId(doc.RootElement);
            }
            catch { /* gövde beklenmedik — yükleme yine de başarılı sayılır */ }

            return new UploadResult(true, id, fileName, null, versionId);
        }
        catch (Exception ex)
        {
            return new UploadResult(false, null, displayName ?? Path.GetFileName(path), ex.Message);
        }
    }

    /// <summary>
    /// multipart gövdesini kurar. Bu kurallar DENENMİŞTİR, değiştirme:
    /// sınır tırnaksız, dosya adı HeaderSafeFileName'den geçmiş, dosya akış olarak.
    /// </summary>
    private static MultipartFormDataContent BuildMultipart(string path, string fileName, string? expectedVersionId)
    {
        // SINIR (boundary) TIRNAKSIZ OLMALI.
        // .NET varsayılan olarak `boundary="..."` diye tırnak içinde yazıyor;
        // Next.js'in gövde ayrıştırıcısı (undici) bunu kabul etmiyor ve istek
        // "Failed to parse body as FormData" ile 400 dönüyor. Gerçekten yaşandı.
        var boundary = "CdriveBoundary" + Guid.NewGuid().ToString("N");
        var content = new MultipartFormDataContent(boundary);
        content.Headers.ContentType!.Parameters.Clear();
        content.Headers.ContentType.Parameters.Add(
            new NameValueHeaderValue("boundary", boundary));

        if (!string.IsNullOrEmpty(expectedVersionId))
        {
            // Düz metin alanı; Content-Type eklenmesin (dosya parçası sanılmasın).
            var field = new StringContent(expectedVersionId);
            field.Headers.ContentType = null;
            field.Headers.TryAddWithoutValidation("Content-Disposition", "form-data; name=\"expectedVersionId\"");
            content.Add(field);
        }

        // Dosya akış olarak veriliyor — belleğe tamamen okunmuyor. Akış aranabilir
        // (FileStream) olduğundan HttpClient Content-Length'i kendisi hesaplar; parçalı
        // (chunked) gönderim OLMAZ — eşitleme ucu Content-Length istiyor (411).
        var stream = File.OpenRead(path);
        var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        fileContent.Headers.TryAddWithoutValidation(
            "Content-Disposition",
            $"form-data; name=\"file\"; filename=\"{HeaderSafeFileName(fileName)}\"");
        content.Add(fileContent);
        return content;
    }

    private static string? ExtractVersionId(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in new[] { "versionId", "currentVersionId" })
        {
            if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
        }
        if (root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Object &&
            v.TryGetProperty("id", out var vid) && vid.ValueKind == JsonValueKind.String)
            return vid.GetString();
        return null;
    }

    private static string? StringProp(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var el) &&
           el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    public sealed record SyncInfoResult(SyncOutcome Outcome, string? CurrentVersionId, string? Error);
    public sealed record SyncUploadResult(SyncOutcome Outcome, string? VersionId, string? CurrentVersionId, string? Error);

    /// <summary>GET /api/files/{id}/sync — dosyanın güncel sürüm kimliğini döner.</summary>
    public async Task<SyncInfoResult> GetSyncInfoAsync(string fileId, CancellationToken token = default)
    {
        try
        {
            var cookies = await GetSessionCookiesAsync();
            if (cookies.Count == 0)
                return new SyncInfoResult(SyncOutcome.Auth, null, "Önce Cdrive'a giriş yapmalısın");

            using var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            var res = await http.GetAsync($"{_serverUrl}/api/files/{Uri.EscapeDataString(fileId)}/sync", token);
            var body = await res.Content.ReadAsStringAsync(token);

            var outcome = SyncLogic.Classify((int)res.StatusCode);
            if (outcome != SyncOutcome.Ok)
                return new SyncInfoResult(outcome, null, ErrorMessageOf(body, res.StatusCode));

            string? version = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                version = StringProp(doc.RootElement, "currentVersionId");
            }
            catch { }
            return new SyncInfoResult(SyncOutcome.Ok, version, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new SyncInfoResult(SyncOutcome.Transient, null, ex.Message);
        }
    }

    public sealed record DownloadResult(SyncOutcome Outcome, string? VersionId, string? Hash, long Length, string? Error);

    /// <summary>
    /// GET /api/files/{id} — Cdrive'daki güncel içeriği `destPath`'e akış hâlinde indirir ve
    /// SHA-256'sını hesaplar. Sürüm kimliği X-Cdrive-Version-Id başlığından gelir (eski
    /// sunucuda yoksa null); böylece indirilen baytlar ile kaydedilen kimlik hep eşleşir.
    /// </summary>
    public async Task<DownloadResult> DownloadAsync(string fileId, string destPath, CancellationToken token = default)
    {
        try
        {
            var cookies = await GetSessionCookiesAsync();
            if (cookies.Count == 0)
                return new DownloadResult(SyncOutcome.Auth, null, null, 0, "Önce Cdrive'a giriş yapmalısın");

            using var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
            using var res = await http.GetAsync(
                $"{_serverUrl}/api/files/{Uri.EscapeDataString(fileId)}", HttpCompletionOption.ResponseHeadersRead, token);

            var outcome = SyncLogic.Classify((int)res.StatusCode);
            if (outcome != SyncOutcome.Ok)
            {
                var body = await res.Content.ReadAsStringAsync(token);
                return new DownloadResult(outcome, null, null, 0, ErrorMessageOf(body, res.StatusCode));
            }

            string? versionId = res.Headers.TryGetValues("X-Cdrive-Version-Id", out var vals) ? vals.FirstOrDefault() : null;
            var expected = res.Content.Headers.ContentLength;

            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256);
            long total = 0;
            await using (var input = await res.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await input.ReadAsync(buf.AsMemory(0, buf.Length), token)) > 0)
                {
                    sha.AppendData(buf, 0, n);
                    await output.WriteAsync(buf.AsMemory(0, n), token);
                    total += n;
                }
            }
            if (expected.HasValue && expected.Value != total)
                return new DownloadResult(SyncOutcome.Transient, null, null, total, "İndirme yarıda kesildi");

            return new DownloadResult(SyncOutcome.Ok, versionId, SyncLogic.ToHex(sha.GetHashAndReset()), total, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new DownloadResult(SyncOutcome.Transient, null, null, 0, ex.Message);
        }
    }

    /// <summary>
    /// POST /api/files/{id}/sync — yerel içeriği, var olan Cdrive dosyasının YENİ SÜRÜMÜ
    /// olarak gönderir. `expectedVersionId` verilirse sunucu, Cdrive'daki sürüm farklıysa
    /// 409 döner (yazmaz). `path` kararlı bir kopya olmalı (eşitleme geçici kopya verir).
    /// </summary>
    public async Task<SyncUploadResult> SyncUploadAsync(
        string fileId, string path, string fileName, string? expectedVersionId, CancellationToken token = default)
    {
        try
        {
            var cookies = await GetSessionCookiesAsync();
            if (cookies.Count == 0)
                return new SyncUploadResult(SyncOutcome.Auth, null, null, "Önce Cdrive'a giriş yapmalısın");

            using var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
            using var content = BuildMultipart(path, fileName, expectedVersionId);

            var res = await http.PostAsync($"{_serverUrl}/api/files/{Uri.EscapeDataString(fileId)}/sync", content, token);
            var body = await res.Content.ReadAsStringAsync(token);

            var outcome = SyncLogic.Classify((int)res.StatusCode);
            string? versionId = null, currentVersionId = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                versionId = StringProp(doc.RootElement, "versionId");
                currentVersionId = StringProp(doc.RootElement, "currentVersionId");
            }
            catch { }

            if (outcome == SyncOutcome.Ok)
                return new SyncUploadResult(SyncOutcome.Ok, versionId, null, null);
            return new SyncUploadResult(outcome, null, currentVersionId, ErrorMessageOf(body, res.StatusCode));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new SyncUploadResult(SyncOutcome.Transient, null, null, ex.Message);
        }
    }

    /// <summary>
    /// Dosya adını, HTTP başlığında TARAYICIYLA AYNI baytlara dönüşecek şekilde hazırlar.
    ///
    /// Sorun: .NET, HTTP başlık değerlerini Latin-1 (ISO-8859-1) olarak yazıyor. Adı
    /// olduğu gibi verirsek "Bütçe" içindeki ü/ç Latin-1'e sığmadığı için kayboluyor ve
    /// sunucuya bozuk bayt gidiyor — veritabanına "B?t?e" (UTF-8 değiştirme karakteri
    /// EFBFBD) olarak düşüyordu. GERÇEKTEN YAŞANDI.
    ///
    /// Çözüm: adı önce UTF-8 baytlarına çevirip, o baytları Latin-1 karakterleri gibi
    /// yorumluyoruz. .NET bunları Latin-1 yazınca tel üzerinde TAM OLARAK orijinal
    /// UTF-8 baytları oluşuyor — tarayıcıların gönderdiğinin aynısı.
    /// </summary>
    internal static string HeaderSafeFileName(string fileName)
    {
        // Tırnak ve satır sonu başlığı bozar/enjeksiyona açar — temizle.
        var cleaned = fileName.Replace("\"", "'").Replace("\r", " ").Replace("\n", " ");
        return Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(cleaned));
    }

    /// <summary>
    /// Sunucunun döndürdüğü hata gövdesinden okunabilir bir mesaj çıkarır — API
    /// hataları {"error":"..."} biçiminde geliyor; ham JSON'u kullanıcıya
    /// göstermek anlamsız olurdu.
    /// </summary>
    internal static string ErrorMessageOf(string body, HttpStatusCode status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                var msg = e.GetString();
                if (!string.IsNullOrWhiteSpace(msg)) return msg!;
            }
        }
        catch { }
        return status switch
        {
            HttpStatusCode.Unauthorized => "Oturum geçersiz — tekrar giriş yap",
            HttpStatusCode.Forbidden => "Bu işlem için yetkin yok",
            HttpStatusCode.RequestEntityTooLarge => "Dosya boyutu sınırı aşıldı",
            _ => $"Yükleme başarısız (HTTP {(int)status})",
        };
    }
}
