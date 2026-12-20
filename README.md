# PhoneCam

Telefon z Androidem jako kamera dla Windows 11. Obraz idzie kablem USB albo przez sieć LAN, a PC steruje telefonem na żywo (kamera, rozdzielczość, FPS, ostrość, ekspozycja, zoom, latarka...) i udostępnia obraz dalej jako wirtualna kamera, NDI, RTSP i SRT.

| Katalog | Zawartość |
|---------|-----------|
| `android/` | Aplikacja na telefon: Kotlin, Jetpack Compose, Camera2, MediaCodec (H.264/H.265), serwer TCP/TLS, Foreground Service |
| `windows/` | Aplikacja na PC: C# .NET 8, WPF (WPF-UI), FFmpeg z D3D11VA, render D3D11, wirtualna kamera (natywna DLL C++), NDI/RTSP/SRT, instalator Inno Setup |
| `protocol/PROTOCOL.md` | Wspólna specyfikacja protokołu (wersja 1) |

## Pobieranie

- Telefon: `phonecam.apk` z zakładki Releases (albo przez Półkę).
- PC: zbuduj według instrukcji niżej (`windows/build-release.ps1`).

## Budowanie

### Android

Wymagania: JDK 17, Android SDK z platformą `android-37.2` (`sdkmanager "platforms/android-37.2"`).

```powershell
cd android
$env:JAVA_HOME = "C:\Program Files\Eclipse Adoptium\jdk-17.0.19.10-hotspot"
.\gradlew.bat testDebugUnitTest assembleDebug      # testy + APK debug
.\gradlew.bat assembleRelease                      # APK release
```

Wynik: `android/app/build/outputs/apk/{debug,release}/`. Release jest podpisany kluczem z `android/keystore.properties` (plik poza gitem, wzór niżej). Bez niego Gradle podpisuje release kluczem debug.

```properties
storeFile=keystore/phonecam.keystore
storePassword=...
keyAlias=phonecam
keyPassword=...
```

Klucz można też podać zmiennymi `PHONECAM_KEYSTORE`, `PHONECAM_STORE_PASS`, `PHONECAM_KEY_ALIAS`, `PHONECAM_KEY_PASS`.

### Windows

Wymagania: .NET SDK 8 albo nowszy (projekt celuje w net8.0), Visual Studio 2022/2026 albo Build Tools z workloadem C++ (toolset v145, Windows SDK 10.0.26100) dla DLL wirtualnej kamery. Do instalatora potrzebny jest Inno Setup 6 (`winget install JRSoftware.InnoSetup`).

```powershell
cd windows
powershell -ExecutionPolicy Bypass -File tools\fetch-deps.ps1   # raz: FFmpeg 8.1 (LGPL, shared) + adb
dotnet build PhoneCam.sln                                        # debug
dotnet test PhoneCam.sln                                         # wszystkie testy (~1,5 min)
powershell -ExecutionPolicy Bypass -File build-release.ps1      # wydanie
```

`build-release.ps1` robi kolejno:

1. buduje `PhoneCamVCam.dll` (Release x64);
2. publikuje aplikację jako jeden plik self-contained: `dist\app\PhoneCam.exe` z `PhoneCamVCam.dll` obok;
3. jeśli jest Inno Setup, kompiluje instalator `dist\installer\PhoneCam-Setup-1.0.0.exe`.

Przełącznik `-RequireInstaller` zamienia brak Inno Setup w błąd.

Wirtualna kamera wymaga rejestracji COM w HKLM, więc pełną funkcjonalność daje dopiero instalator. Samo `PhoneCam.exe` działa bez instalacji, z wyjątkiem wirtualnej kamery: w aplikacji jest wtedy przycisk „Zarejestruj komponent”, który prosi o uprawnienia administratora.

## Pierwsze uruchomienie

### Telefon

1. Zainstaluj `phonecam.apk` (zezwól na instalowanie z nieznanych źródeł albo użyj Półki).
2. Otwórz PhoneCam i daj dostęp do kamery, powiadomień i (opcjonalnie) mikrofonu. Na Androidzie 17 apka poprosi też o dostęp do sieci lokalnej.
3. Naciśnij **Start**. Usługa działa w tle z powiadomieniem, a na ekranie widać adres IP i PIN do parowania.

### Połączenie przez USB (najmniejsze opóźnienie)

1. Na telefonie włącz opcje programisty: *Ustawienia > Informacje o telefonie > Numer kompilacji*, stuknij 7 razy.
2. W *Opcjach programisty* włącz **Debugowanie USB**.
3. Podłącz telefon kablem i zatwierdź na telefonie okno „Zezwolić na debugowanie USB?” (najlepiej z „Zawsze zezwalaj z tego komputera”).
4. Na PC uruchom PhoneCam, wejdź w **Urządzenia**, wybierz telefon z listy USB i kliknij **Połącz**. PhoneCam sam robi `adb forward`, a `adb.exe` jest w aplikacji. Przez USB PIN nie jest potrzebny, bo autoryzacja debugowania już potwierdza, że to Twój komputer.

### Połączenie przez Wi-Fi / LAN

1. Telefon i PC muszą być w tej samej sieci. Najlepiej Wi-Fi 5 GHz; sieć bez izolacji klientów (sieci „gościnne” często ją mają).
2. W **Urządzenia** telefon pojawi się na liście znalezionych w sieci. Jeśli go tam nie ma, wpisz ręcznie IP widoczne na telefonie.
3. Przy pierwszym połączeniu wpisz **PIN** z ekranu telefonu. Telefon i PC wymieniają wtedy certyfikaty i zapamiętują się nawzajem: kolejne połączenia idą bez PIN-u, a podmiana certyfikatu zostanie wykryta.
4. Przy pierwszym połączeniu Windows może zapytać o dostęp do sieci dla PhoneCam: zezwól dla sieci prywatnych.

### Wirtualna kamera

W PhoneCam wejdź w **Wyjścia** i włącz **Wirtualną kamerę**. W Zoomie, Teams, Discordzie, OBS (Urządzenie przechwytywania wideo) albo w aplikacji Aparat wybierz kamerę **PhoneCam**. Kamera istnieje, dopóki działa aplikacja. Bez sygnału pokazuje planszę „BRAK SYGNAŁU”.

## Funkcje

- **Kamery:** wszystkie kamery telefonu, w tym fizyczne obiektywy z multi-kamer (ultrawide, tele), z listą obsługiwanych rozdzielczości i FPS.
- **Kodowanie:** sprzętowe H.264 (domyślnie) i H.265, niskie opóźnienie, keyframe na żądanie, bitrate zmieniany na żywo. Opcjonalnie mikrofon (AAC).
- **Sterowanie z PC na żywo:** kamera, rozdzielczość, FPS, bitrate, kodek, ostrość (auto/ciągła/ręczna + kliknięcie w podgląd), EV, ISO i czas naświetlania, balans bieli, zoom, latarka, stabilizacja (wł./wył.), poziomowanie horyzontu (obracasz telefon, a obraz zostaje prosto), obrót i lustro, mikrofon. Zmiany rozdzielczości, kamery czy kodeka nie zrywają połączenia.
- **HDR (HLG10, HEVC Main10)** i **tryb nocny** (Camera2 Extensions albo scena nocna) – opcje widoczne tylko wtedy, gdy telefon je obsługuje. Na PC wirtualna kamera i NDI dostają obraz po tone mappingu do SDR.
- **Wyjścia z PC:** wirtualna kamera Windows 11, NDI (wymaga NDI Runtime), RTSP (`rtsp://<ip>:8554/phonecam`, opcjonalne logowanie), SRT (caller/listener, latency, passphrase). Mogą działać wszystkie naraz. RTSP i SRT przepakowują strumień z telefonu bez ponownej kompresji.
- **Wygoda:**
  - presety („Spotkanie 720p30”, „Stream 1080p60”, „Słabe Wi-Fi”) i własne;
  - adaptacyjny bitrate;
  - globalne skróty klawiszowe (domyślnie Ctrl+Alt+C kamera, Ctrl+Alt+Plus/Minus zoom, Ctrl+Alt+L latarka, Ctrl+Alt+M mikrofon, Ctrl+Alt+S połącz/rozłącz);
  - ikona w zasobniku;
  - autostart z Windowsem (domyślnie wyłączony);
  - auto-reconnect.
- **Telefon w tle:**
  - stream działa przy wygaszonym ekranie;
  - 5 s po połączeniu ekran gaśnie (czas do ustawienia, też z PC; funkcję można wyłączyć), dotknięcie wybudza go na 5 s;
  - pilnowanie temperatury: przy przegrzaniu telefon sam obniża parametry, a PC pokazuje ostrzeżenie;
  - tryb oszczędzania baterii.
- **Bezpieczeństwo:** TLS 1.3 w LAN, parowanie PIN-em, przypinanie certyfikatów po obu stronach, lista zaufanych urządzeń (zmiana nazwy, usuwanie) na telefonie i na PC.

## Przełączniki wiersza poleceń (PC)

| Przełącznik | Działanie |
|-------------|-----------|
| `--minimized` | start w zasobniku (używane przez autostart) |
| `--connect HOST[:PORT]` | połącz przez LAN |
| `--usb SERIAL` | połącz przez USB |
| `--pin 123456` | PIN do parowania (razem z `--connect`) |
| `--page podglad\|urzadzenia\|wyjscia\|ustawienia\|oprogramie` | otwórz stronę |
| `--profile KATALOG` | osobne ustawienia, tożsamość i zaufane urządzenia (testy) |

Te przełączniki (oprócz `--minimized` i `--profile`) działają też wtedy, gdy PhoneCam już działa: druga instancja przekazuje je pierwszej.

## Pliki i logi

| Co | Gdzie |
|----|-------|
| Ustawienia PC | `%APPDATA%\PhoneCam\settings.json` |
| Certyfikat PC | `%APPDATA%\PhoneCam\identity.pfx` (hasło chronione DPAPI) |
| Zaufane telefony | `%APPDATA%\PhoneCam\trusted.json` |
| Logi PC | `%LOCALAPPDATA%\PhoneCam\logs\phonecam-RRRRMMDD.log` (7 dni; w aplikacji: Ustawienia > Otwórz folder logów) |
| Logi telefonu | w aplikacji: *Udostępnij log* (pliki w katalogu aplikacji, 7 dni) |

## Rozwiązywanie problemów

| Problem | Co zrobić |
|---------|-----------|
| Telefon nie pojawia się na liście USB | Sprawdź kabel (musi przesyłać dane, nie tylko ładować), włącz Debugowanie USB, zatwierdź okno autoryzacji na telefonie. Status „unauthorized” = okno nie zostało zatwierdzone. Status „offline” = odłącz i podłącz kabel. |
| „Odmowa połączenia” | Na telefonie apka nie działa albo usługa jest zatrzymana – naciśnij Start. |
| Telefonu nie widać w sieci | Ta sama sieć? Sieć gościnna / izolacja klientów blokuje broadcast – wpisz IP ręcznie. Sprawdź zaporę Windows (UDP 47102, TCP 47100-47101). |
| „Certyfikat telefonu się zmienił” | Apka na telefonie była przeinstalowana albo ktoś się podszywa. Jeśli to Twój telefon: Urządzenia > Zaufane > usuń i sparuj od nowa. |
| Zły PIN / blokada | Po 5 błędach telefon losuje nowy PIN i blokuje parowanie na 30 s. |
| Kamera zajęta | Inna aplikacja używa kamery – zamknij ją. PhoneCam ponawia co 3 s bez zrywania połączenia. |
| Nie można ustawić parametru | Telefon go nie obsługuje – PC pokazuje komunikat, a stan zostaje bez zmian. |
| Wirtualnej kamery nie ma w Zoomie/Teams | Zainstaluj przez instalator (rejestracja COM) albo kliknij „Zarejestruj komponent” w Wyjściach. Wymaga Windows 11. Po aktualizacji DLL może być potrzebny restart. |
| NDI niedostępne | Zainstaluj NDI Tools / Runtime z https://ndi.video/tools/ i uruchom PhoneCam ponownie. |
| Duże opóźnienie przez Wi-Fi | Użyj 5 GHz, niższego bitrate albo presetu „Słabe Wi-Fi”, włącz adaptacyjny bitrate; najlepiej USB. |
| Ekran telefonu nie gaśnie | Wygaszanie działa, gdy apka jest na pierwszym planie (czarna nakładka). „Prawdziwe” wyłączenie ekranu wymaga włączenia opcji administratora urządzenia w ustawieniach apki. |

## Cele i ograniczenia

- Cel opóźnienia przy 1080p30: poniżej 150 ms przez USB i poniżej 250 ms przez Wi-Fi 5 GHz. PC mierzy opóźnienie od naświetlenia klatki do wyświetlenia (synchronizacja zegarów ping/pong) i pokazuje je w statystykach.
- Podgląd HDR na PC traktuje HLG jak SDR (zgodność wsteczna HLG, obraz minimalnie ciemniejszy). Pełny tone mapping dostają wirtualna kamera i NDI.
- RTSP: jeśli mikrofon zostanie włączony po połączeniu odbiorcy, odbiorca dostanie dźwięk dopiero po ponownym połączeniu. Zmiana H.264/H.265 rozłącza klientów RTSP – muszą połączyć się ponownie.
- Parowanie PIN-em (HMAC, bez PAKE): aktywny atakujący obecny w sieci dokładnie podczas pierwszego parowania mógłby próbować zgadnąć 6-cyfrowy PIN offline. Po sparowaniu chroni przypinanie certyfikatów. Pierwsze parowanie najlepiej robić w zaufanej sieci (albo przez USB).
- Porty USB plain (47110/47111) nasłuchują tylko na `127.0.0.1` telefonu – z sieci są niedostępne, ale inna aplikacja na tym samym telefonie mogłaby się do nich podłączyć.

## Licencje zewnętrzne

Szczegóły: `windows/installer/THIRD-PARTY-NOTICES.txt`. PhoneCam korzysta z:

- FFmpeg 8.1 (LGPL-3.0, build BtbN/FFmpeg-Builds, biblioteki dynamiczne);
- Android platform-tools / adb (Apache 2.0);
- FFmpeg.AutoGen, NAudio, Vortice, WPF-UI, H.NotifyIcon.

NDI® is a registered trademark of Vizrt NDI AB. PhoneCam nie dołącza runtime'u NDI.
