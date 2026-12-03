using System.Drawing;
using System.Windows.Forms;
using Application = System.Windows.Application;

namespace CdriveDesktop;

/// <summary>
/// Sistem tepsisi ikonu, menüsü ve balon bildirimleri.
///
/// WinForms'un NotifyIcon'u kullanılıyor (bkz. csproj'daki UseWindowsForms gerekçesi):
/// WPF'in tepsi desteği yok, üçüncü parti paket eklemek yerine .NET'in kendi bileşeni.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Settings _settings;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _notificationsItem;
    private readonly ToolStripMenuItem _closeToTrayItem;
    private readonly ToolStripMenuItem _syncMenu;
    private SyncService? _sync;
    private MainWindow? _window;
    private bool _hiddenHintShown;
    private int _unread;

    public TrayIcon(Settings settings)
    {
        _settings = settings;

        _autoStartItem = new ToolStripMenuItem("Windows ile başlat")
        {
            CheckOnClick = true,
            Checked = Settings.IsAutoStartEnabled(),
        };
        _autoStartItem.CheckedChanged += (_, _) => Settings.SetAutoStart(_autoStartItem.Checked);

        _notificationsItem = new ToolStripMenuItem("Bildirimleri göster")
        {
            CheckOnClick = true,
            Checked = _settings.ShowNotifications,
        };
        _notificationsItem.CheckedChanged += (_, _) =>
        {
            _settings.ShowNotifications = _notificationsItem.Checked;
            _settings.Save();
        };

        _closeToTrayItem = new ToolStripMenuItem("Kapatınca tepsiye in")
        {
            CheckOnClick = true,
            Checked = _settings.CloseToTray,
        };
        _closeToTrayItem.CheckedChanged += (_, _) =>
        {
            _settings.CloseToTray = _closeToTrayItem.Checked;
            _settings.Save();
        };

        var menu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("Cdrive'ı aç", null, (_, _) => _window?.ShowAndActivate())
        {
            Font = new Font(SystemFonts.MenuFont!, FontStyle.Bold),
        };
        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        // Eşitleme alt menüsü: servis (WebView2 hazır olunca) bağlanana dek yer tutucu.
        _syncMenu = new ToolStripMenuItem("Eşitleme");
        _syncMenu.DropDownItems.Add(new ToolStripMenuItem("Başlatılıyor…") { Enabled = false });
        menu.Items.Add(_syncMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_notificationsItem);
        menu.Items.Add(_closeToTrayItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Sunucu adresi…", null, (_, _) => ChangeServerUrl()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Çıkış", null, (_, _) => Quit()));

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Cdrive",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => _window?.ShowAndActivate();
        _icon.BalloonTipClicked += (_, _) => _window?.ShowAndActivate();
    }

    private static Icon LoadIcon()
    {
        // Uygulamanın kendi exe'sine gömülü ikonu kullan — ayrı bir dosyaya bağımlı
        // olmayalım (tek dosya yayınlamada yanında .ico taşımak gerekmesin).
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted is not null) return extracted;
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    public void Attach(MainWindow window) => _window = window;

    // --- Eşitleme alt menüsü ---

    /// <summary>Eşitleme servisini bağlar; durum değiştikçe menü UI iş parçacığında yeniden kurulur.</summary>
    public void AttachSync(SyncService sync)
    {
        _sync = sync;
        sync.Changed += () =>
        {
            // Olay izleyici/zamanlayıcı iş parçacıklarından gelir; menü yalnız UI'dan değişir.
            var d = Application.Current?.Dispatcher;
            if (d is null) return;
            d.BeginInvoke(new Action(RebuildSyncMenu));
        };
        RebuildSyncMenu();
    }

    private static async void RunSafe(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { Log.Write($"eşitleme menüsü: {ex.Message}"); }
    }

    private void RebuildSyncMenu()
    {
        var sync = _sync;
        if (sync is null) return;
        try
        {
            _syncMenu.DropDownItems.Clear();

            _syncMenu.DropDownItems.Add(new ToolStripMenuItem("Dosya bağla…", null, (_, _) => PickAndLinkFiles()));
            _syncMenu.DropDownItems.Add(new ToolStripSeparator());

            var links = sync.Links;
            if (links.Count == 0)
            {
                _syncMenu.DropDownItems.Add(new ToolStripMenuItem("(bağlı dosya yok)") { Enabled = false });
            }
            foreach (var link in links)
            {
                var path = link.LocalPath;
                var fileId = link.FileId;
                var item = new ToolStripMenuItem(SyncLogic.MenuText(path, link.Status));
                if (!string.IsNullOrEmpty(link.LastError)) item.ToolTipText = link.LastError;

                item.DropDownItems.Add(new ToolStripMenuItem("Cdrive'da aç", null,
                    (_, _) => _window?.OpenFileInCdrive(fileId, path)));
                item.DropDownItems.Add(new ToolStripMenuItem("Klasörü göster", null,
                    (_, _) => ShowInExplorer(path)));
                item.DropDownItems.Add(new ToolStripMenuItem("Şimdi eşitle", null,
                    (_, _) => sync.SyncNow(path)) { Enabled = link.Status != SyncLogic.StatusConflict });
                if (link.Status == SyncLogic.StatusConflict)
                {
                    item.DropDownItems.Add(new ToolStripMenuItem("Çakışmayı çöz (yerel sürüm kazanır)", null,
                        (_, _) => RunSafe(() => sync.ResolveConflictAsync(path))));
                }
                item.DropDownItems.Add(new ToolStripSeparator());
                item.DropDownItems.Add(new ToolStripMenuItem("Bağlantıyı kaldır", null,
                    (_, _) => sync.Unlink(path)));
                _syncMenu.DropDownItems.Add(item);
            }

            _syncMenu.DropDownItems.Add(new ToolStripSeparator());
            var pause = new ToolStripMenuItem("Eşitlemeyi duraklat") { Checked = sync.Paused };
            pause.Click += (_, _) => sync.SetPaused(!sync.Paused);
            _syncMenu.DropDownItems.Add(pause);

            var conflicts = links.Count(l => l.Status == SyncLogic.StatusConflict);
            _syncMenu.Text = conflicts > 0 ? "Eşitleme ⚠" : "Eşitleme";
        }
        catch (Exception ex)
        {
            Log.Write($"eşitleme menüsü kurulamadı: {ex.Message}");
        }
    }

    private void PickAndLinkFiles()
    {
        var sync = _sync;
        if (sync is null) return;
        string[] files;
        using (var dlg = new OpenFileDialog
        {
            Title = "Cdrive ile eşitlenecek dosyaları seç",
            Multiselect = true,
            CheckFileExists = true,
        })
        {
            if (dlg.ShowDialog() != DialogResult.OK) return;
            files = dlg.FileNames;
        }
        RunSafe(() => sync.LinkFilesAsync(files));
    }

    private static void ShowInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { Log.Write($"explorer açılamadı: {ex.Message}"); }
    }

    /// <summary>Okunmamış bildirim sayısını tepsi ipucusuna yansıtır.</summary>
    public void UpdateUnread(int count)
    {
        _unread = count;
        // NotifyIcon.Text 63 karakterle sınırlı — uzun metin ArgumentException atar.
        _icon.Text = count > 0 ? $"Cdrive — {count} okunmamış bildirim" : "Cdrive";
    }

    public void ShowNotification(string title, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = message.Length > 220 ? message[..220] + "…" : message;
        _icon.BalloonTipIcon = ToolTipIcon.Info;
        _icon.ShowBalloonTip(5000);
    }

    /// <summary>
    /// Pencere ilk kez tepsiye indiğinde bir kez bilgilendir — kullanıcı uygulamayı
    /// kapattığını sanıp "neden hâlâ çalışıyor" diye şaşırmasın.
    /// </summary>
    public void NotifyHiddenToTrayOnce()
    {
        if (_hiddenHintShown) return;
        _hiddenHintShown = true;
        ShowNotification("Cdrive arka planda", "Uygulama tepsiye indi. Tamamen kapatmak için tepsi ikonuna sağ tıkla → Çıkış.");
    }

    private void ChangeServerUrl()
    {
        var current = _settings.ServerUrl;
        var input = Microsoft.VisualBasic.Interaction.InputBox(
            "Cdrive sunucu adresi:", "Cdrive", current);

        // İptal edilince boş string döner — mevcut ayarı bozmayalım.
        if (string.IsNullOrWhiteSpace(input) || input == current) return;

        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show("Geçerli bir adres girin (http:// veya https:// ile başlamalı).",
                "Cdrive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _settings.ServerUrl = uri.ToString().TrimEnd('/');
        _settings.Save();
        _window?.ReloadFromSettings();
        _window?.ShowAndActivate();
    }

    private void Quit()
    {
        _icon.Visible = false;
        if (_window is not null) _window.ForceClose();
        else Application.Current.Shutdown();
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
