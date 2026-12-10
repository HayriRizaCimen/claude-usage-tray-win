# Claude Usage Monitor

Windows sistem tepsisinde Claude kullanımını tek bir ikonda gösteren ultra hafif araç: üstte **5 saatlik oturum**, altta **haftalık** kullanım yüzdesi.

![Önizleme](preview.png)

- ~180 KB tek `.exe`, ~10–15 MB RAM.
- Veri: `~/.claude/.credentials.json` içindeki Claude Code OAuth token'ı (yalnızca okunur) ile `api.anthropic.com` kullanım uç noktası, 5 dakikada bir. Hiçbir veri üçüncü taraf sunuculara gönderilmez.
- Renk (her satır ayrı): %0–60 sarı, %60–85 turuncu, %85+ kırmızı.
- Yenilerken ikonda spinner döner. Hata olursa 1 dk, 429 (rate limit) olursa 5 dk sonra tekrar dener.

## Kullanım

- **Fareyle üzerine gelince:**
  ```
  5 hour: 17% ~ (1h 8m)
  weekly: 31% ~ (5d 1h)
  update: 11:52
  ```
- **Sol tık:** hemen yenile (en az 10 sn arayla).
- **Sağ tık:** plan ve e-posta, Şimdi Yenile, Windows Başlangıcında Çalıştır, Çıkış.

İkonun görev çubuğunda sürekli görünmesi için: Ayarlar → Kişiselleştirme → Görev çubuğu → Diğer sistem tepsisi simgeleri → ClaudeUsageMonitor'ü aç.

### Önizleme modları (ağ isteği atmaz)

```powershell
# İkon örneklerini PNG'ye çizer (isteğe bağlı yazı tipi listesiyle)
ClaudeUsageMonitor.exe --preview preview.png "Segoe UI Semibold" "Consolas"

# Tepside sahte değerlerle çalışır; asıl uygulamayla aynı anda açılabilir
ClaudeUsageMonitor.exe --demo 92 40 --font "Consolas"
```

## Derleme

Gereksinim: .NET 8 SDK (veya üstü).

Küçük exe (~180 KB, .NET 8 Desktop Runtime gerekir):

```powershell
dotnet publish -c Release -o publish
```

Runtime gerektirmeyen bağımsız exe (~70 MB):

```powershell
dotnet publish -c Release -o publish-standalone -p:SelfContained=true
```

## Notlar

- Önce Claude Code ile giriş yapmış olmanız gerekir (`claude login`).
- Access token süresi dolarsa ikon `!` gösterir; Claude Code'u bir kez açmak token'ı yeniler. Uygulama token'ı kendisi yenilemez (Claude Code'un kimlik dosyasını bozmamak için).
- Kullanılan uç nokta (`/api/oauth/usage`) Anthropic'in belgelenmemiş, dahili bir uç noktasıdır; habersiz değişebilir.
- Bu proje resmi bir Anthropic ürünü değildir ve Anthropic ile bağlantılı değildir.
