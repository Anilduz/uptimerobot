# Ayakta

Sitelerini, API'lerini ve zamanlanmış işlerini gece gündüz yoklayan, biri yanıt vermediğinde haber veren
izleme servisi. Müşterilerine gösterebileceğin bir durum sayfası da yayınlar.

*Self-hosted uptime monitoring with alerts and public status pages. Interface in English, Turkish, German and Spanish.*

![Panel](docs/panel.png)

| Monitör ayrıntısı | Durum sayfası |
|---|---|
| ![Monitör ayrıntısı](docs/monitor.png) | ![Durum sayfası](docs/durum-sayfasi.png) |

Görseller uydurma örnek verilerle alındı.

## Özellikler

- **Kontroller:** web sitesi, anahtar kelime, ping, port ve zamanlanmış iş (heartbeat)
- **Bitiş uyarıları:** SSL sertifikası ve alan adı için 30, 14, 7, 3 ve 1 gün kala
- **Bildirimler:** e-posta, Telegram, Slack, Discord ve webhook
- **Durum sayfası:** 90 günlük geçmiş ve son kesintiler
- **Bakım pencereleri:** tek seferlik, günlük ya da haftalık
- **Yanıt süresi grafiği:** 24 saat, 7, 30 ve 90 gün
- **Canlı panel:** durum değişince sayfa kendiliğinden güncellenir
- **Çok kullanıcılı:** her hesap yalnızca kendi verisini görür, hesap başına monitör sınırı vardır
- **JSON API**, dört dil, açık ve koyu tema

Ücretli hiçbir servis gerekmez.

## Hemen dene

[.NET 10 SDK](https://dotnet.microsoft.com/download) yeterli, veritabanı kurman gerekmez (SQLite kullanılır).

```bash
cd src/Ayakta.Web
dotnet run -- --demo      # http://localhost:5080, demo@example.com / demo-password
```

`--demo` yalnızca boş veritabanında ve geliştirme ortamında çalışır. Örnek veri istemiyorsan `dotnet run` yaz ve ilk
hesabı kendin oluştur.

## Sunucuya kurulum

```bash
docker compose up -d --build      # http://127.0.0.1:8080
```

1. **Siteyi açar açmaz ilk hesabı oluştur.** İlk hesap yönetici olur, ardından kayıt kendiliğinden kapanır.
2. *Hesap > Sunucu ayarları* sayfasında e-posta (SMTP) bilgilerini ve varsa Telegram bot anahtarını gir.
3. Başkaları da kullanacaksa aynı sayfada veri sorumlusu bilgilerini doldur, sonra kaydı aç. Aydınlatma metni bu
   bilgilerle tamamlanır. Metin bir taslaktır, yayına almadan önce bir hukukçuya göster.

Tüm ayarlar veritabanında durur. Dosyada yalnızca veritabanı bağlantısı vardır:

| Ayar | Ortam değişkeni | Varsayılan |
|---|---|---|
| Veritabanı türü | `Database__Provider` | `Sqlite` (diğeri `SqlServer`) |
| Bağlantı | `ConnectionStrings__Default` | `Data Source=ayakta.db` |
| Ters vekil sunucu arkasında mı | `ReverseProxy__Enabled` | `false` |
| HTTP'yi HTTPS'e yönlendir | `HttpsRedirect` | `false` |

SQL Server için `.env.example` dosyasına bak. Tablolar uygulama açılırken oluşur ve güncellenir.

**IIS kullanıyorsan** uygulama havuzunda *Start Mode: AlwaysRunning* ve *Idle Time-out: 0* ayarla. Yoksa IIS, siteyi
ziyaret eden olmayınca uygulamayı uyutur ve kontroller durur. Bu ayara izin vermeyen paylaşımlı hosting uygun değildir.

**İzleyen, izlenenle aynı sunucuda olmamalı.** Sunucu çökerse ikisi birden susar.

## Nasıl çalışır

```
MonitorScheduler ──▶ MonitorChecker ──▶ CheckRecorder ──▶ Outbox ──▶ OutboxSender ──▶ e-posta, Telegram...
 zamanı geleni        tek kontrolü       sonucu yazar,     tablo       gönderir,
 bulur, sahiplenir    yapar              olayı açar                    olmazsa yeniden dener
```

Kodu öğrenmek için okuyacaksan bu sırayla git:

| Sorun | Çözüm | Dosya |
|---|---|---|
| Aynı kontrol iki kez çalışmasın | Koşullu tek `UPDATE` ile sahiplenme. Kaç kopya çalışırsa çalışsın veritabanı yalnızca birine izin verir. Çöken kopyanın hakkı iki dakikada düşer. | `Monitoring/MonitorScheduler.cs` |
| Yeniden başlatınca kaldığı yerden devam | Plan bellekte değil, `NextCheckAtUtc` sütununda durur. | `Monitoring/MonitorState.cs` |
| Yanlış alarm | Tek hata yalnızca şüphedir, 30 saniye sonra yeniden bakılır. Kendi internetimiz kesikse sonuç hiç sayılmaz. | `Monitoring/MonitorState.cs` |
| Uyarı kaybolmasın | Olay ve uyarı aynı işlemde (transaction) yazılır, ayrı bir servis gönderir (outbox deseni). | `Notifications/OutboxSender.cs` |
| Milyonlarca ölçüm | Ham sonuç 7 gün durur. Saatlik ve günlük özetler her kontrolde güncellenir. | `Monitoring/CheckRecorder.cs` |
| Doğru çalışma yüzdesi | Kontrol sayısından değil, kesinti süresinden hesaplanır. | `Monitoring/UptimeCalculator.cs` |
| Kullanıcı, sunucunun iç ağını yoklamasın (SSRF) | Ad bir kez çözülür, özel ağ adresleri reddedilir, tam o adrese bağlanılır. | `Monitoring/NetworkGuard.cs` |
| Canlı ekran | Server-Sent Events yalnızca "değişti" der, sayfa kendini yeniden çeker. | `Monitoring/LiveUpdates.cs` |

Birden çok kopya çalıştırırsan kontroller ve uyarılar yine bir kez işlenir, ama canlı güncelleme yalnızca kontrolü
yapan kopyaya bağlı tarayıcılara ulaşır.

## API

Anahtarı *Hesap ayarları* sayfasından al.

```bash
curl -H "Authorization: Bearer ay_..." https://ornek.com/api/v1/monitors
curl -H "Authorization: Bearer ay_..." -H "Content-Type: application/json" \
     -d '{"type":"http","target":"https://example.com","intervalSeconds":300}' https://ornek.com/api/v1/monitors
```

| Metot | Yol |
|---|---|
| GET, POST | `/api/v1/monitors` |
| GET, DELETE | `/api/v1/monitors/{id}` |
| POST | `/api/v1/monitors/{id}/pause`, `/api/v1/monitors/{id}/resume` |

Zamanlanmış bir işi izlemek için işin sonuna `curl -fsS https://ornek.com/hb/{anahtar}` ekle.

## Geliştirme

```bash
dotnet test                                                    # SQLite ile
AYAKTA_TEST_SQLSERVER="Server=...;User Id=...;Password=..." dotnet test   # aynı testler SQL Server ile
```

Her push'ta testler iki veritabanında da çalışır.

**Yeni dil:** `Localization/en.json` dosyasını kopyala, çevir, kodu `Localization/Translator.cs` içindeki listeye ekle.
Eksik anahtar ya da yer tutucu kalırsa test söyler.

**Tablo değişikliği:** her veritabanının kendi migration'ı vardır, ikisini de ekle.

```bash
dotnet tool restore && cd src/Ayakta.Web
dotnet ef migrations add Ad --context SqliteDbContext    --output-dir Data/Migrations/Sqlite
dotnet ef migrations add Ad --context SqlServerDbContext --output-dir Data/Migrations/SqlServer
```

Yazı tipi: [Schibsted Grotesk](https://github.com/schibsted/schibsted-grotesk), SIL Open Font License 1.1.
