using System.Text;
using System.Text.Json;

namespace CdriveDesktop;

/// <summary>
/// `Cdrive.exe --selftest` ile çalışan, arayüz gerektirmeyen doğrulama turu.
///
/// Neden var: uygulamanın riskli mantığı (bildirim tekilleştirme, ilk turda susma,
/// enjekte edilen JS'in geçerliliği, ayar sağlamlaştırma) pencere açmadan sınanabilsin.
/// Bunlar elle test edilmesi zahmetli ve sessizce bozulabilecek şeyler.
/// </summary>
public static class SelfTest
{
    private static int _pass;
    private static int _fail;
    private static readonly StringBuilder Log = new();

    private static void Check(string name, bool ok, string extra = "")
    {
        if (ok) { _pass++; Log.AppendLine($"  OK   {name}"); }
        else { _fail++; Log.AppendLine($"  HATA {name} {extra}"); }
    }

    public static int Run()
    {
        Log.AppendLine("Cdrive masaüstü — kendi kendine test\n");

        TestPollerScript();
        TestNotificationDedup();
        TestSettingsHardening();
        TestBasePathParsing();
        TestNewWindowRouting();
        TestWindowTheme();
        TestCommandLineParsing();
        TestFileNameEncoding();
        TestApiErrorMessages();
        TestSyncLogic();
        TestSyncStore();

        Log.AppendLine($"\n=== {_pass} geçti, {_fail} başarısız ===");
        Console.Write(Log.ToString());
        return _fail > 0 ? 1 : 0;
    }

    private static void TestPollerScript()
    {
        Log.AppendLine("[enjekte edilen yoklayıcı]");
        var s = NotificationBridge.BuildPollerScript(60, "");
        Check("script üretiliyor", !string.IsNullOrWhiteSpace(s));
        Check("aralık milisaniyeye çevrildi (60s -> 60000)", s.Contains("60000"));
        Check("önceki zamanlayıcıyı temizliyor", s.Contains("clearInterval"));
        Check("credentials: include var (oturum çerezi gitsin)", s.Contains("credentials: 'include'"));
        Check("postMessage ile geri gönderiyor", s.Contains("postMessage"));

        // Süslü parantezler dengeliyse kaba bir sözdizimi güvencesi — raw string
        // içindeki {{ }} kaçışları yanlış yazılırsa bu yakalar.
        int depth = 0, min = 0;
        foreach (var c in s) { if (c == '{') depth++; else if (c == '}') { depth--; if (depth < min) min = depth; } }
        Check("süslü parantezler dengeli", depth == 0 && min == 0, $"(kalan={depth}, min={min})");
        Check("kaçış hatası yok ({{ veya }} sızmamış)", !s.Contains("{{") && !s.Contains("}}"));

        var alt = NotificationBridge.BuildPollerScript(60, "/cdrive");
        Check("alt-yol script'e gömülüyor", alt.Contains("\"/cdrive\""));

        var clamped = NotificationBridge.BuildPollerScript(5, "");
        Check("çok küçük aralık 15sn'ye çekiliyor", clamped.Contains("15000"));
    }

    private static void TestNotificationDedup()
    {
        Log.AppendLine("\n[bildirim tekilleştirme]");
        NotificationBridge.Reset();

        string Payload(params string[] ids) => JsonSerializer.Serialize(new
        {
            kind = "notifications",
            items = ids.Select(i => new { id = i, message = $"mesaj {i}", type = "APPROVAL_REQUESTED" }),
        });

        // İlk tur: sayaç dolsun ama balon ÇIKMASIN (uygulama açılışında eski
        // bildirimlerin hepsi balon olarak patlamasın diye).
        var (first, unread1) = NotificationBridge.Process(Payload("a", "b"));
        Check("ilk turda balon gösterilmiyor", first.Count == 0, $"({first.Count} çıktı)");
        Check("ilk turda okunmamış sayısı doğru", unread1 == 2, $"({unread1})");

        // İkinci tur, aynı bildirimler: yine balon yok.
        var (again, _) = NotificationBridge.Process(Payload("a", "b"));
        Check("aynı bildirim tekrar duyurulmuyor", again.Count == 0, $"({again.Count} çıktı)");

        // Yeni bir bildirim gelince SADECE o duyurulmalı.
        var (fresh, unread3) = NotificationBridge.Process(Payload("a", "b", "c"));
        Check("yalnız yeni bildirim duyuruluyor", fresh.Count == 1 && fresh[0].Id == "c",
            $"({fresh.Count} çıktı: {string.Join(",", fresh.Select(f => f.Id))})");
        Check("okunmamış sayısı güncelleniyor", unread3 == 3, $"({unread3})");
        Check("mesaj metni taşınıyor", fresh.Count == 1 && fresh[0].Message == "mesaj c");

        // Okunanlar listeden düşünce sayaç azalmalı, eski id tekrar duyurulmamalı.
        var (afterRead, unread4) = NotificationBridge.Process(Payload("c"));
        Check("okunanlar düşünce sayaç azalıyor", unread4 == 1, $"({unread4})");
        Check("düşen bildirim yeniden duyurulmuyor", afterRead.Count == 0, $"({afterRead.Count})");

        // Bozuk/alakasız mesajlar çökmemeli.
        Check("bozuk JSON çökmüyor", NotificationBridge.Process("{bozuk").New.Count == 0);
        Check("boş metin çökmüyor", NotificationBridge.Process("").New.Count == 0);
        Check("farklı kind yok sayılıyor",
            NotificationBridge.Process("{\"kind\":\"baska\",\"items\":[{\"id\":\"z\"}]}").New.Count == 0);
        Check("id'siz kayıt atlanıyor",
            NotificationBridge.Process("{\"kind\":\"notifications\",\"items\":[{\"message\":\"x\"}]}").UnreadCount == 0);

        // Reset gerçekten sıfırlamalı (çıkış yapıldığında/hesap değişince).
        NotificationBridge.Reset();
        var (afterReset, _) = NotificationBridge.Process(Payload("a"));
        Check("Reset sonrası yeniden ilk-tur davranışı", afterReset.Count == 0);
    }

    private static void TestSettingsHardening()
    {
        Log.AppendLine("\n[ayar sağlamlaştırma]");
        var s = new Settings();
        Check("varsayılan sunucu adresi dolu", !string.IsNullOrWhiteSpace(s.ServerUrl));
        Check("varsayılan olarak kapatınca tepsiye iniyor", s.CloseToTray);
        Check("varsayılan yoklama aralığı makul", s.PollSeconds is >= 15 and <= 900, $"({s.PollSeconds})");

        // Otomatik başlatma varsayılan olarak KAPALI olmalı — uygulama kendini
        // habersiz başlangıca eklememeli.
        Check("otomatik başlatma varsayılan kapalı (kullanıcı açmadıysa)",
            !Settings.IsAutoStartEnabled() || Environment.GetEnvironmentVariable("CDRIVE_AUTOSTART_BEKLENIYOR") == "1");
    }

    private static void TestCommandLineParsing()
    {
        Log.AppendLine("\n[komut satırı / Explorer entegrasyonu]");

        // Explorer "Birlikte aç"ta çıplak yol gönderir -> yükle ve AÇ.
        var open = Ipc.Parse(new[] { @"C:\a\Bütçe.xlsx" });
        Check("çıplak yol 'open' (birlikte aç)", open.Action == "open", $"({open.Action})");
        Check("yol korunuyor", open.Paths.Length == 1 && open.Paths[0] == @"C:\a\Bütçe.xlsx");

        // Sağ tık > Cdrive'a yükle -> sadece YÜKLE, açma.
        var up = Ipc.Parse(new[] { "--upload", @"C:\a\rapor.pdf" });
        Check("--upload 'upload'", up.Action == "upload", $"({up.Action})");
        Check("--upload yolu alıyor", up.Paths.Length == 1 && up.Paths[0] == @"C:\a\rapor.pdf");

        // Birden fazla dosya seçilebilir.
        var many = Ipc.Parse(new[] { "--upload", @"C:\a.txt", @"C:\b.txt" });
        Check("çoklu dosya", many.Paths.Length == 2);

        // Bayraklar yol sanılmamalı — yanlışlıkla "--tray" adlı bir dosya
        // yüklemeye çalışmak saçma olurdu.
        var tray = Ipc.Parse(new[] { "--tray" });
        Check("--tray yol üretmiyor", tray.Paths.Length == 0, $"({string.Join(",", tray.Paths)})");
        Check("--tray eylemi 'show'", tray.Action == "show", $"({tray.Action})");
        Check("argümansız 'show'", Ipc.Parse(Array.Empty<string>()).Action == "show");
        var mixed = Ipc.Parse(new[] { "--tray", "--upload", @"C:\x.docx" });
        Check("bayraklar karışıkken de yol doğru", mixed.Paths.Length == 1 && mixed.Paths[0] == @"C:\x.docx");
        Check("--upload bayrağı önceliyor", mixed.Action == "upload", $"({mixed.Action})");

        // Büyük/küçük harf duyarsız olmalı (Explorer kayıt defterinden ne gelirse).
        Check("--UPLOAD da tanınıyor", Ipc.Parse(new[] { "--UPLOAD", @"C:\y.txt" }).Action == "upload");

        // Boşluklu yollar tek argüman olarak gelir (Windows tırnakları çözer).
        var space = Ipc.Parse(new[] { @"C:\Belgelerim\Yeni Klasör\ay sonu.xlsx" });
        Check("boşluklu yol tek parça", space.Paths.Length == 1 && space.Paths[0].EndsWith("ay sonu.xlsx"));
    }

    private static void TestFileNameEncoding()
    {
        Log.AppendLine("\n[dosya adı başlık kodlaması]");
        // .NET başlıkları Latin-1 yazıyor; adı UTF-8 baytlarına çevirip Latin-1
        // karakteri gibi vermezsek Türkçe harfler yolda kayboluyor ve sunucuya
        // EFBFBD (değiştirme karakteri) düşüyor. Gerçekten yaşandı.
        static string Wire(string s) =>
            BitConverter.ToString(System.Text.Encoding.Latin1.GetBytes(CdriveApi.HeaderSafeFileName(s))).Replace("-", "");

        Check("ASCII ad değişmiyor", CdriveApi.HeaderSafeFileName("rapor.txt") == "rapor.txt");
        // "ü" = U+00FC -> UTF-8: C3 BC
        Check("ü doğru UTF-8 baytına çevriliyor (C3BC)", Wire("ü").Contains("C3BC"), $"({Wire("ü")})");
        // "ç" = U+00E7 -> UTF-8: C3 A7 ; "Ö" = U+00D6 -> C3 96
        Check("Bütçe doğru kodlanıyor", Wire("Bütçe") == "42C3BC74C3A765", $"({Wire("Bütçe")})");
        Check("Ö doğru kodlanıyor (C396)", Wire("Ö").Contains("C396"), $"({Wire("Ö")})");
        Check("ğışİ hepsi iki bayta çıkıyor",
            System.Text.Encoding.Latin1.GetBytes(CdriveApi.HeaderSafeFileName("ğışİ")).Length == 8,
            $"({System.Text.Encoding.Latin1.GetBytes(CdriveApi.HeaderSafeFileName("ğışİ")).Length} bayt)");

        // Başlık enjeksiyonu / bozulma koruması
        Check("tırnak temizleniyor", !CdriveApi.HeaderSafeFileName("a\"b.txt").Contains('"'));
        Check("satır sonu temizleniyor",
            !CdriveApi.HeaderSafeFileName("a\r\nX-Kotu: 1.txt").Contains('\n'));
    }

    private static void TestApiErrorMessages()
    {
        Log.AppendLine("\n[yükleme hata mesajları]");
        Check("sunucunun kendi mesajı öncelikli",
            CdriveApi.ErrorMessageOf("{\"error\":\"Depolama kotası aşıldı\"}", System.Net.HttpStatusCode.RequestEntityTooLarge)
                == "Depolama kotası aşıldı");
        Check("401 -> anlaşılır mesaj",
            CdriveApi.ErrorMessageOf("", System.Net.HttpStatusCode.Unauthorized).Contains("giriş"));
        Check("403 -> anlaşılır mesaj",
            CdriveApi.ErrorMessageOf("", System.Net.HttpStatusCode.Forbidden).Contains("yetki"));
        Check("bilinmeyen hata ham JSON göstermiyor",
            !CdriveApi.ErrorMessageOf("<html>500</html>", System.Net.HttpStatusCode.InternalServerError).Contains("<html>"));
        Check("boş error alanı varsayılana düşüyor",
            CdriveApi.ErrorMessageOf("{\"error\":\"\"}", System.Net.HttpStatusCode.BadGateway).Contains("502"));
    }

    private static void TestWindowTheme()
    {
        Log.AppendLine("\n[başlık çubuğu rengi]");
        // COLORREF 0x00BBGGRR — HTML #RRGGBB'nin TERSİ. Bayt sırası ters yazılırsa
        // renk sessizce yanlış çıkar (kırmızıyla mavi yer değiştirir), o yüzden
        // asimetrik bir renkle sınanıyor.
        Check("kırmızı doğru çevriliyor (#ff0000 -> 0x0000FF)",
            WindowTheme.ToColorRef("#ff0000") == 0x0000FF, $"({WindowTheme.ToColorRef("#ff0000"):X6})");
        Check("mavi doğru çevriliyor (#0000ff -> 0xFF0000)",
            WindowTheme.ToColorRef("#0000ff") == 0xFF0000, $"({WindowTheme.ToColorRef("#0000ff"):X6})");
        Check("asimetrik renk doğru (#112233 -> 0x332211)",
            WindowTheme.ToColorRef("#112233") == 0x332211, $"({WindowTheme.ToColorRef("#112233"):X6})");
        Check("uygulama zemini (#0b0b0f -> 0x0F0B0B)",
            WindowTheme.ToColorRef("#0b0b0f") == 0x0F0B0B, $"({WindowTheme.ToColorRef("#0b0b0f"):X6})");
        Check("diyez olmadan da çalışıyor",
            WindowTheme.ToColorRef("0b0b0f") == WindowTheme.ToColorRef("#0b0b0f"));
        Check("siyah 0", WindowTheme.ToColorRef("#000000") == 0);
        Check("beyaz 0xFFFFFF", WindowTheme.ToColorRef("#ffffff") == 0xFFFFFF);
    }

    private static void TestNewWindowRouting()
    {
        Log.AppendLine("\n[yeni pencere yönlendirme]");
        NewWindowRouter.ServerUrl = "https://cdrive.calapverdi.tr";

        // Cdrive'ın window.open ile açtığı GERÇEK adresler — hepsi uygulamada kalmalı.
        // Bunlar tarayıcıya giderse kullanıcı uygulamadan atılır ve tarayıcıda
        // oturumu yoksa giriş ekranına düşer.
        Check("Office editörü uygulamada kalıyor",
            NewWindowRouter.IsSameOrigin("https://cdrive.calapverdi.tr/office/abc123"));
        Check("dosya indirme uygulamada kalıyor",
            NewWindowRouter.IsSameOrigin("https://cdrive.calapverdi.tr/api/files/abc123"));
        Check("klasör zip indirme uygulamada kalıyor",
            NewWindowRouter.IsSameOrigin("https://cdrive.calapverdi.tr/api/folders/x/download"));
        Check("fatura PDF'i uygulamada kalıyor",
            NewWindowRouter.IsSameOrigin("https://cdrive.calapverdi.tr/api/orders/1/invoice"));
        Check("sorgu dizesi origin kararını bozmuyor",
            NewWindowRouter.IsSameOrigin("https://cdrive.calapverdi.tr/api/files/x?inline=1"));

        // Dışarısı tarayıcıya gitmeli.
        Check("farklı alan adı tarayıcıya gidiyor",
            !NewWindowRouter.IsSameOrigin("https://google.com"));
        Check("alt alan adı FARKLI origin sayılıyor",
            !NewWindowRouter.IsSameOrigin("https://office.calapverdi.tr/x"));
        Check("http/https karışımı farklı origin",
            !NewWindowRouter.IsSameOrigin("http://cdrive.calapverdi.tr/x"));
        Check("bozuk adres tarayıcıya gidiyor (uygulamada açılmıyor)",
            !NewWindowRouter.IsSameOrigin("bu adres degil"));
        Check("boş adres uygulamada açılmıyor", !NewWindowRouter.IsSameOrigin(""));

        // Port ayrımı — yerel geliştirmede önemli.
        NewWindowRouter.ServerUrl = "http://localhost:3000/cdrive";
        Check("aynı port uygulamada kalıyor",
            NewWindowRouter.IsSameOrigin("http://localhost:3000/cdrive/office/x"));
        Check("farklı port farklı origin",
            !NewWindowRouter.IsSameOrigin("http://localhost:3001/cdrive/office/x"));
        Check("alt-yol dışına çıkan aynı origin yine uygulamada (yol origin'e dahil değil)",
            NewWindowRouter.IsSameOrigin("http://localhost:3000/baska"));
    }

    private static void TestBasePathParsing()
    {
        Log.AppendLine("\n[sunucu adresi alt-yol ayrıştırma]");
        // Üretimde kök, yerelde /cdrive — API çağrıları doğru yerden gitmeli.
        Check("kök adres -> boş alt-yol", MainWindow.BasePathOfPublic("https://cdrive.calapverdi.tr") == "");
        Check("sondaki eğik çizgi -> boş alt-yol", MainWindow.BasePathOfPublic("https://cdrive.calapverdi.tr/") == "");
        Check("alt-yol korunuyor", MainWindow.BasePathOfPublic("http://localhost:3000/cdrive") == "/cdrive");
        Check("sondaki eğik çizgili alt-yol", MainWindow.BasePathOfPublic("http://localhost:3000/cdrive/") == "/cdrive");
        Check("bozuk adres çökmüyor", MainWindow.BasePathOfPublic("bu bir adres degil") == "");
    }

    private static void TestSyncLogic()
    {
        Log.AppendLine("\n[dosya eşitleme mantığı]");
        Check("~$ kilit dosyası yok sayılıyor", SyncLogic.IsIgnoredFileName(@"C:\x\~$rapor.xlsx"));
        Check(".tmp yok sayılıyor", SyncLogic.IsIgnoredFileName("~WRD0000.tmp") && SyncLogic.IsIgnoredFileName("a.TMP"));
        Check("normal dosya yok sayılmıyor", !SyncLogic.IsIgnoredFileName(@"C:\x\rapor.xlsx"));
        Check("boş ad yok sayılıyor", SyncLogic.IsIgnoredFileName(""));

        var stamp = new DateTime(2026, 12, 4, 15, 30, 0);
        Check("çakışma adı biçimi",
            SyncLogic.ConflictName("rapor.xlsx", stamp) == "rapor (çakışma 2026-12-04 1530).xlsx",
            SyncLogic.ConflictName("rapor.xlsx", stamp));
        Check("uzantısız çakışma adı",
            SyncLogic.ConflictName("notlar", stamp) == "notlar (çakışma 2026-12-04 1530)");

        var seq = string.Join(",", Enumerable.Range(1, 9).Select(SyncLogic.BackoffSeconds));
        Check("geri çekilme 1,2,4,…,60", seq == "1,2,4,8,16,32,60,60,60", seq);
        Check("geri çekilme 0 -> 1", SyncLogic.BackoffSeconds(0) == 1);

        Check("201 ok", SyncLogic.Classify(201) == SyncOutcome.Ok);
        Check("409 çakışma", SyncLogic.Classify(409) == SyncOutcome.Conflict);
        Check("401 oturum", SyncLogic.Classify(401) == SyncOutcome.Auth);
        Check("404 yok", SyncLogic.Classify(404) == SyncOutcome.NotFound);
        Check("429 ve 503 geçici", SyncLogic.Classify(429) == SyncOutcome.Transient && SyncLogic.Classify(503) == SyncOutcome.Transient);
        Check("413/403/400/411 kalıcı",
            new[] { 413, 403, 400, 411 }.All(c => SyncLogic.Classify(c) == SyncOutcome.Fatal));

        Check("SHA-256 bilinen değer (abc)",
            SyncLogic.Sha256Hex(Encoding.UTF8.GetBytes("abc")) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        Check("menü metni: ok", SyncLogic.MenuText(@"C:\x\rapor.xlsx", "ok") == "✓ rapor.xlsx");
        Check("menü metni: çakışma", SyncLogic.MenuText(@"C:\x\rapor.xlsx", "conflict") == "⚠ rapor.xlsx (çakışma)");
        Check("yol anahtarı büyük/küçük harfe duyarsız",
            SyncLogic.PathKey(@"C:\Users\A\Rapor.XLSX") == SyncLogic.PathKey(@"c:\users\a\rapor.xlsx"));
        Check("xlsx Office dosyası, pdf değil", SyncLogic.IsOfficeFile("a.XLSX") && !SyncLogic.IsOfficeFile("a.pdf"));

        Log.AppendLine("\n[çift yönlü eşitleme kararı]");
        Check("hiçbiri değişmedi -> None", SyncLogic.Decide("h1", "h1", "v1", "v1") == SyncAction.None);
        Check("yalnız yerel -> Upload", SyncLogic.Decide("h1", "h2", "v1", "v1") == SyncAction.Upload);
        Check("yalnız Cdrive -> Download", SyncLogic.Decide("h1", "h1", "v1", "v2") == SyncAction.Download);
        Check("ikisi de -> Conflict", SyncLogic.Decide("h1", "h2", "v1", "v2") == SyncAction.Conflict);
        Check("uzak sürüm bilinmiyorsa yerel ezilmez",
            SyncLogic.Decide("h1", "h1", "v1", null) == SyncAction.None && SyncLogic.Decide("h1", "h1", "v1", "") == SyncAction.None);
        Check("uzak bilinmiyor + yerel değişti -> Upload", SyncLogic.Decide("h1", "h2", "v1", null) == SyncAction.Upload);
        Check("ilk sürüm kimliği yoksa (null) yeni kimlik Download",
            SyncLogic.Decide("h1", "h1", null, "v2") == SyncAction.Download);
        Check("Cdrive kopya adı biçimi",
            SyncLogic.CloudCopyName("rapor.xlsx", stamp) == "rapor (Cdrive sürümü 2026-12-04 1530).xlsx",
            SyncLogic.CloudCopyName("rapor.xlsx", stamp));
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\x\a (Cdrive sürümü 2026-12-04 1530).xlsx",
            @"C:\x\a (Cdrive sürümü 2026-12-04 1530) (2).xlsx",
        };
        Check("boş ad olduğu gibi", SyncLogic.UniquePath(@"C:\x\b.xlsx", taken.Contains) == @"C:\x\b.xlsx");
        var uniq = SyncLogic.UniquePath(@"C:\x\a (Cdrive sürümü 2026-12-04 1530).xlsx", taken.Contains);
        Check("dolu ad (3) ile ayrılıyor", uniq == @"C:\x\a (Cdrive sürümü 2026-12-04 1530) (3).xlsx", uniq);
        Check("Cdrive kopyası eşitlemede yok sayılmıyor (kullanıcı görsün)",
            !SyncLogic.IsIgnoredFileName(SyncLogic.CloudCopyName("rapor.xlsx", stamp)));
        Check("yerele yazma ara dosyası (.cdrive.tmp) yok sayılıyor",
            SyncLogic.IsIgnoredFileName(@"C:\x\.0123abcd.cdrive.tmp"));
    }

    private static void TestSyncStore()
    {
        Log.AppendLine("\n[eşitleme bağlantı deposu]");
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cdrive-selftest-" + Guid.NewGuid().ToString("N"));
        var file = System.IO.Path.Combine(dir, "sync-links.json");
        try
        {
            var a = new SyncStore(file);
            a.Load();
            a.Add(new SyncLink { LocalPath = @"C:\x\rapor.xlsx", FileId = "f1", LastHash = "abc", LastVersionId = "v1" });
            a.Update(@"c:\X\RAPOR.xlsx", l => { l.Status = SyncLogic.StatusConflict; l.LastError = "e"; });

            var b = new SyncStore(file);
            b.Load();
            var l1 = b.Find(@"C:\x\rapor.xlsx");
            Check("kaydedilip okundu", l1 is not null && l1.FileId == "f1" && l1.LastVersionId == "v1");
            Check("büyük/küçük harf farkıyla güncelleme tuttu", l1 is not null && l1.Status == SyncLogic.StatusConflict);
            Check(".tmp kalıntısı yok (atomik taşıma)", !System.IO.File.Exists(file + ".tmp"));
            Check("kaldırma çalışıyor", b.Remove(@"C:\x\rapor.xlsx") && b.Snapshot().Count == 0);

            System.IO.File.WriteAllText(file, "{bozuk json");
            var c = new SyncStore(file);
            c.Load();
            Check("bozuk dosya çökertmiyor, boş liste", c.Snapshot().Count == 0);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
