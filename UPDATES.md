# SoundOS güncelleme kılavuzu

## Kullanıcı deneyimi

Ayarlar → Güncellemeler bölümündeki **Şimdi kontrol et** kararlı sürümleri sorgular. Beta seçeneği preview, beta ve rc etiketlerini de kapsar. Seçenekler ilk açılışta kapalıdır. Günlük kontrol açıksa son denemeden 24 saat sonra, uygulama açıkken en geç bir sonraki 15 dakikalık taramada sorgu yapılır. Ağ yoksa uygulama çalışmaya devam eder. Kullanıcı elle yeniden deneyebilir.

Yeni sürümde Ayarlar simgesinin yanında mavi nokta görünür. Kartta imzalı sürüm notları ve dosya boyutu gösterilir. **Daha sonra** bildirimi gizler. **İndir** dosyayı hazırlar. İsteğe bağlı otomatik indirme de aynı doğrulamayı kullanır. **Kur ve yeniden başlat** tek kurulum onayıdır. Yönlendirme, mikrofon, Auto-Sync, DeviceConnect veya devam eden ses işlemi varsa kurulum ertelenir. Ses işlemi durduktan sonra tekrar basılır. Uygulama diğer uygulamaların sesini izleyerek karar vermez.

## Dağıtım biçimi

Windows x64 tek dosyalı SoundOS.exe, kullanıcı tarafından yazılabilir yerel bir klasörde çalışmalıdır. ZIP kullanıcıları önce tüm arşivi çıkarmalı. Program Files gibi korumalı dizinlerde yükseltilmiş yetki talep edilmez. Geliştirme derlemesinde kontrol yapılabilir, dosya değiştirme kapalıdır. İlk geçiş için güncelleme desteğini içeren sürüm elle kurulmalıdır.

Kaynak kodda sürüm MultiAudioRouter.csproj içindeki Version alanından alınır. Desteklenen örnekler 1.3.0, 1.4.0-preview.1, 1.4.0-beta.2 ve 1.4.0-rc.1. Etiketler küçük v ile başlar. Aynı sürüm yeniden kurulmaz. Eski sürüme otomatik geçilmez. Son 100 herkese açık GitHub sürümü kontrol edilir. Taslaklar atlanır. Beta kapatılırsa yüklü betadan daha yeni bir kararlı sürüm beklenir.

## Anahtarın korunması

İmzalama anahtarı Windows kullanıcı hesabında SoundOS.Update.P256.v1 adıyla tutulur. Services/UpdateKey.cs yalnızca açık anahtar içerir. İmzalama bilgisayarına erişimi sınırlayın. Anahtarı, yedek dosyasını ve parolayı kaynak denetimine veya GitHub Releases'e eklemeyin. Kendi güncelleme imzamız Windows Authenticode yayıncı sertifikası sağlamaz.

**İlk dağıtımdan önce**, PowerShell 7.2 veya üstü ile proje klasöründe şifreli bir yedek oluşturun. Örnek sürücü yolunu çevrimdışı saklama konumunuza uyarlayın. Parolayı ayrı bir yerde saklayın. Anahtar veya yedek kaybedilirse kurulu uygulamalar başka anahtarla imzalanan yeni sürümlere güvenmez.

```powershell
./Sign-Update.ps1 -Backup 'E:\Offline\SoundOS-signing.pem'
```

Mevcut açık anahtar dururken -Initialize eksik anahtarın yerine başka bir anahtar oluşturmaz. Farklı bilgisayarda imzalamak için aşağıdaki imzalama komutuna -EncryptedKey 'E:\Offline\SoundOS-signing.pem' eklenebilir. Parola etkileşimli sorulur.

## Yerel paket hazırlama

Aşağıdaki komutlar yalnızca yerel dosyalar üretir. Sürüm numarasını güncelleyin ve UTF-8 düz metin sürüm notlarını en fazla 8.000 karakter olacak şekilde hazırlayın. Çıktı olarak yeni bir boş klasör kullanın.

```powershell
dotnet publish MultiAudioRouter.csproj -c Release -r win-x64 -o .\publish\app
./Sign-Update.ps1 -Exe .\publish\app\SoundOS.exe -Notes .\notes.txt -OutDir .\publish\signed
```

Gelecekte yayın onayı verildiğinde aynı etikete SoundOS.exe, SoundOS.update.json ve SoundOS.update.sig dosyalarının üçü birlikte eklenir. Kararlı olmayan etiketler GitHub'da ön sürüm olarak işaretlenir. Gerekirse ilk kurulum için lisans ve gizlilik belgeli bir ZIP ayrıca verilebilir. Otomatik sistem yalnızca EXE dosyasını değiştirir. Yeni yan dosya gerektiren güncellemeler ayrıca planlanmalıdır.

## Doğrulama ve kurtarma

GitHub bağlantıları yalnızca sabit Emrerkul/SoundOS deposunu kullanır. Sürüm, boyut, SHA-256 ve düz metin sürüm notları birlikte ECDSA P-256 ile imzalanır. 512 MiB üzerindeki paketler reddedilir. Değişiklikten önce yardımcı süreç imzayı ve dosyayı tekrar doğrular. Uygulama kapanınca settings.json.before-update ve SoundOS.exe.previous yedekleriyle değiştirme yapılır. Yedek ve geçici kopyalar için yeterli disk alanı gerekir.

Yeni uygulama, ses cihazı açmadan bellekte bir stereo deneme sinyalini ses tamponu, ekolayzır, gecikme ve ses düzeyi aşamalarından geçirir. Kanal sırası ve çıkış düzeyi doğruysa arayüz iş parçacığı açılıştan en erken dört saniye sonra hazır sinyali gönderir. Test başarısızsa uygulama hazır sinyali vermeden kapanır. Bu kontrol fiziksel cihazdan ses geldiğini doğrulamaz. Yeni işlem erken kapanır veya yaklaşık 60 saniyede sinyal veremezse yardımcı işlem önceki EXE ve ayarları geri yüklemeyi dener. Bu mekanizma sonraki çökmeleri veya elektrik kesintisini kapsamaz. Kurtarma engellenirse uygulamayı kapatıp önceki EXE ve %AppData%\SoundOS içindeki ayar yedeğini koruyun.

Ücretli sertifika, API hesabı, GitHub Actions, özel sunucu veya ödeme yöntemi gerekmez. GitHub erişilemezse uygulama ücretli bir sağlayıcıya geçmez.
