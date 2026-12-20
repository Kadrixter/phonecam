# PhoneCam – protokół (wersja 1)

Wspólna specyfikacja dla aplikacji Android (serwer, "telefon") i Windows (klient, "PC").
Wszystkie liczby wielobajtowe są **big-endian**. Tekst to UTF-8. Czas w mikrosekundach (µs).

Wersja protokołu: **1**. Każda wiadomość JSON ma pole `"v": 1`.

---

## 1. Porty i transport

| Port | Protokół | Nasłuch na telefonie | Szyfrowanie | Do czego |
|------|----------|---------------------|-------------|----------|
| 47100 | TCP | wszystkie interfejsy | TLS 1.3 (min. 1.2 na Androidzie 8-9) | kanał kontrolny (LAN) |
| 47101 | TCP | wszystkie interfejsy | TLS 1.3 | kanał wideo (LAN) |
| 47110 | TCP | tylko `127.0.0.1` | brak | kanał kontrolny przez USB (`adb forward`) |
| 47111 | TCP | tylko `127.0.0.1` | brak | kanał wideo przez USB (`adb forward`) |
| 47102 | UDP | wszystkie interfejsy | brak (tylko discovery, bez danych wrażliwych) | wykrywanie w LAN |

USB: PC wybiera dwa wolne porty lokalne `L1`, `L2` i robi
`adb -s <serial> forward tcp:L1 tcp:47110` oraz `adb -s <serial> forward tcp:L2 tcp:47111`.
Opcja "szyfruj też przez USB" przekierowuje zamiast tego na 47100/47101 i wtedy obowiązuje
pełne TLS + parowanie jak w LAN.

Porty plain są związane z `127.0.0.1`, więc z sieci są nieosiągalne. Dostęp do nich ma tylko
ktoś, kto ma autoryzowane debugowanie USB (albo inna apka na tym samym telefonie).

Telefon obsługuje **jedną sesję naraz**. Nowy klient z tym samym odciskiem certyfikatu
(albo nowy klient USB, gdy aktywna jest sesja USB) przejmuje sesję, stara jest zamykana z
`bye {reason:"replaced"}`. Każdy inny dostaje błąd `busy`.

---

## 2. Kanał kontrolny

### 2.1 Ramka

```
+----------------+----------------------+
| length: u32 BE | JSON (UTF-8), length |
+----------------+----------------------+
```

* `length` = liczba bajtów JSON, `1 .. 1 048 576`. Większa albo 0 → błąd protokołu, zerwanie połączenia.
* JSON to zawsze obiekt z polami:
  * `v` (int) – wersja protokołu (1),
  * `type` (string) – rodzaj wiadomości,
  * `id` (int, opcjonalnie) – numer żądania nadany przez nadawcę (rosnący, > 0),
  * `re` (int, opcjonalnie) – w odpowiedzi: `id` żądania, na które odpowiada.
* Nieznane pola się ignoruje. Nieznany `type` z `id` → odpowiedź `error` z `code:"unknown_type"`.
  Nieznany `type` bez `id` → ignorować.

### 2.2 Błąd

```json
{"v":1,"type":"error","re":7,"code":"unsupported_param","message":"Ta kamera nie obsługuje 120 FPS","param":"fps"}
```

Kody: `bad_request`, `unknown_type`, `version_unsupported`, `pairing_required`, `pin_invalid`,
`pin_locked`, `not_authenticated`, `busy`, `unsupported_param`, `camera_in_use`, `camera_disabled`,
`camera_error`, `encoder_error`, `internal`.

### 2.3 Przebieg sesji

```
PC                                   Telefon
 | -- TCP (+TLS) -------------------> |
 | -- hello ------------------------> |
 | <------------------------ hello_ok |   (zaufany / USB)
 |        albo                        |
 | <---------------- pairing_required |   (nieznany PC w LAN, telefon pokazuje PIN)
 | -- pair (proof z PIN-u) ---------> |
 | <------------------------ hello_ok |
 | -- [kanał wideo: "PCV1"+token] --> |
 | -- get_capabilities -------------> |
 | <-------------------- capabilities |
 | -- set_params -------------------> |   (opcjonalnie, inaczej ostatnie zapisane na telefonie)
 | <---------------------- params_ok  |
 | <== VIDEO_CONFIG, klatki ========= |
 | -- ping (co 1 s) ----------------> |
 | <-------------------------- pong   |
```

Przed `hello_ok` telefon przyjmuje tylko `hello`, `pair`, `ping`, `bye`. Inne → `error not_authenticated`.

### 2.4 `hello` (PC → telefon)

```json
{"v":1,"type":"hello","id":1,"min_v":1,"max_v":1,
 "client":{"name":"Mój PC","app_version":"1.0.0","platform":"windows","id":"<uuid instalacji>"}}
```

Odcisk certyfikatu PC telefon bierze z sesji TLS (certyfikat klienta), nie z JSON-a.
Jeśli `max_v < 1` albo `min_v > 1` → `error version_unsupported`.

### 2.5 `hello_ok` (telefon → PC)

```json
{"v":1,"type":"hello_ok","re":1,
 "server":{"name":"Pixel 8","model":"Pixel 8","manufacturer":"Google","android":"15","sdk":35,
           "app_version":"1.0.0","id":"<uuid instalacji telefonu>"},
 "auth":"trusted",
 "session_token":"<base64, 16 bajtów>",
 "params":{ ...aktualne StreamParams, patrz 2.9... }}
```

`auth`: `trusted` (PC był sparowany), `paired` (właśnie sparowano PIN-em), `local` (USB plain).

### 2.6 Parowanie PIN-em (tylko połączenia TLS)

Telefon trzyma 6-cyfrowy PIN (pokazany w UI, losowany przy starcie usługi i po 5 błędach).
Gdy klient TLS nie jest na liście zaufanych, telefon odpowiada na `hello`:

```json
{"v":1,"type":"pairing_required","re":1,"nonce":"<base64, 32 bajty>","server":{ ...jak w hello_ok... }}
```

PC pyta użytkownika o PIN i wysyła:

```json
{"v":1,"type":"pair","id":2,"proof":"<base64 HMAC>"}
```

```
fp_phone = SHA-256(DER certyfikatu telefonu)    // 32 bajty, z sesji TLS
fp_pc    = SHA-256(DER certyfikatu PC)          // 32 bajty, z sesji TLS
proof        = HMAC-SHA256(key = UTF8(PIN), msg = "PHONECAM-PAIR-v1-CLIENT" || nonce || fp_phone || fp_pc)
server_proof = HMAC-SHA256(key = UTF8(PIN), msg = "PHONECAM-PAIR-v1-SERVER" || nonce || fp_phone || fp_pc)
```

(`||` – sklejenie bajtów; etykiety jako ASCII bez zera na końcu.)

* Poprawny `proof` → telefon zapisuje PC jako zaufany (`fp_pc`, `client.name`, `client.id`, data) i
  odsyła `hello_ok` z `auth:"paired"` oraz dodatkowym polem `"server_proof":"<base64>"`.
  PC sprawdza `server_proof`; zgodny → zapisuje telefon jako zaufany (`fp_phone`, nazwa, id).
  Niezgodny → PC zrywa połączenie i pokazuje ostrzeżenie (możliwy atak MITM).
* Zły `proof` → `error pin_invalid` (połączenie zostaje, można spróbować znowu).
* 5 złych prób → nowy PIN, blokada 30 s, `error pin_locked`, telefon zrywa połączenie.

Ponowne połączenie zaufanego PC: telefon rozpoznaje `fp_pc` z TLS → `hello_ok auth:"trusted"`.
PC przy każdym połączeniu TLS z zaufanym telefonem porównuje `fp_phone` z zapisanym (pinning);
różny odcisk → zerwanie i komunikat (telefon przeinstalowany albo podszywanie). Użytkownik może
usunąć telefon z zaufanych i sparować od nowa.

Certyfikaty: telefon – para kluczy EC P-256 w Android Keystore z samopodpisanym certyfikatem
(CN=PhoneCam <id>), PC – EC P-256 samopodpisany, zapisany w `%APPDATA%\PhoneCam\identity.pfx`
(hasło chronione DPAPI). Obie strony akceptują dowolny certyfikat na poziomie TLS, a weryfikują
go same (pinning + PIN) jak wyżej.

### 2.7 Kanał wideo – otwarcie

Po `hello_ok` PC łączy się z portem wideo (TLS na LAN, plain przez USB) i wysyła 20 bajtów:

```
"PCV1" (4 bajty ASCII) + session_token (16 bajtów)
```

Zły token albo brak w ciągu 5 s → telefon zamyka gniazdo. W TLS telefon dodatkowo sprawdza,
że odcisk certyfikatu klienta jest ten sam co w sesji kontrolnej. Od tej chwili telefon
wysyła ramki z sekcji 3. PC nic więcej na tym kanale nie wysyła.

### 2.8 Pozostałe wiadomości PC → telefon

| type | pola | odpowiedź |
|------|------|-----------|
| `get_capabilities` | – | `capabilities` |
| `set_params` | `params` (częściowe StreamParams), `source` (`"user"`, `"abr"`, `"preset"`) | `params_ok` / `error` |
| `request_keyframe` | – | `ok` |
| `tap_focus` | `x`, `y` (0..1, współrzędne w obrazie wysyłanym, po obrocie i poziomowaniu) | `ok` / `error` |
| `ping` | `t_pc` (µs, zegar PC) | `pong` |
| `unpair` | – | `ok`, telefon usuwa PC z zaufanych i kończy sesję |
| `bye` | `reason` | brak, zamknięcie |

Odpowiedź ogólna: `{"v":1,"type":"ok","re":<id>}`.

`pong`: `{"v":1,"type":"pong","re":5,"t_pc":123,"t_phone":456}` – `t_phone` w tym samym zegarze
co timestampy klatek (patrz 3.3). PC liczy przesunięcie zegarów jak NTP:
`offset = t_phone - (t_pc_send + t_pc_recv)/2`, bierze medianę z ostatnich 8 próbek o najmniejszym RTT.

### 2.9 StreamParams

Pełny obiekt (w `hello_ok.params`, `params_ok.applied`, `event params_changed`). W `set_params`
podaje się tylko pola do zmiany.

| pole | typ | znaczenie |
|------|-----|-----------|
| `camera_id` | string | id z `capabilities.cameras[].id` |
| `width`, `height` | int | rozdzielczość wyjściowa (orientacja sensora, przed obrotem) |
| `fps` | int | 15/24/30/60/120 |
| `codec` | string | `h264` / `h265` |
| `bitrate` | int | bit/s |
| `keyframe_interval` | float | s (domyślnie 1.0) |
| `af_mode` | string | `auto`, `continuous`, `manual` |
| `focus_distance` | float | dioptrie, przy `manual` (0 = nieskończoność) |
| `ev` | float | kompensacja ekspozycji w EV (zaokrąglana do kroku kamery) |
| `manual_exposure` | bool | true = ręczne ISO + czas |
| `iso` | int | przy `manual_exposure` |
| `exposure_ns` | long | przy `manual_exposure` |
| `awb` | string | `auto`, `incandescent`, `fluorescent`, `warm_fluorescent`, `daylight`, `cloudy`, `twilight`, `shade` |
| `zoom` | float | 1.0 = bez zoomu |
| `torch` | bool | latarka |
| `stabilization` | bool | OIS + EIS (co jest dostępne) |
| `horizon_lock` | bool | poziomowanie horyzontu: telefon czyta czujnik grawitacji i obraca obraz (w GL, przed enkoderem) tak, żeby horyzont zawsze był poziomo; kadr jest dynamicznie przycinany, żeby nie było pustych rogów; parzystość `rotation` dalej decyduje, czy kadr jest poziomy czy pionowy; tylko SDR (w HDR ignorowane z ostrzeżeniem); wymaga `features.horizon_lock` |
| `rotation` | int | 0/90/180/270, obrót obrazu w prawo |
| `mirror` | bool | odbicie w poziomie |
| `audio` | bool | mikrofon |
| `hdr` | bool | HLG10 + HEVC Main10 |
| `night` | bool | tryb nocny |
| `battery_saver` | bool | oszczędzanie baterii |
| `screen_off_s` | int | wygaszanie ekranu telefonu po N s od połączenia, 0 = wyłączone |
| `preview` | bool | podgląd na ekranie telefonu |

`params_ok`:

```json
{"v":1,"type":"params_ok","re":9,"applied":{...pełne StreamParams...},"reconfigured":true,
 "warnings":["Tryb nocny: rozszerzenie niedostępne, używam CONTROL_SCENE_MODE_NIGHT i 15 FPS"]}
```

Zmiana `camera_id`, `width`, `height`, `fps`, `codec`, `hdr`, `night` → rekonfiguracja kamery i
enkodera **bez zrywania połączenia**: telefon wysyła nowy `VIDEO_CONFIG` i zaczyna od klatki kluczowej.
`bitrate` → zmiana na żywo (`MediaCodec.setParameters`). Reszta → nowy `CaptureRequest`.
Wartość nieobsługiwana → `error unsupported_param` z polem `param`, nic nie jest zmieniane
(set_params jest atomowe).

### 2.10 `capabilities`

```json
{"v":1,"type":"capabilities","re":3,
 "cameras":[{
    "id":"0", "logical_id":"0", "physical_id":null,
    "facing":"back", "lens":"wide", "label":"Tył – szeroki",
    "focal_length_mm":6.9, "sensor_orientation":90,
    "sizes":[{"w":1920,"h":1080,"fps":[15,24,30,60]},{"w":1280,"h":720,"fps":[15,24,30,60]}],
    "fps_ranges":[[15,30],[30,30],[60,60]],
    "zoom":{"min":1.0,"max":10.0},
    "af_modes":["auto","continuous","manual"], "min_focus_distance":10.0,
    "manual_sensor":true, "iso_range":[50,3200], "exposure_ns_range":[10000,500000000],
    "ev_range":[-2.0,2.0], "ev_step":0.1667,
    "awb_modes":["auto","daylight","cloudy","incandescent","fluorescent","shade"],
    "ois":true, "eis":true, "flash":true,
    "hdr":true, "night_extension":false, "night_scene":true
 }],
 "codecs":[{"name":"h264","max_w":3840,"max_h":2160,"hw":true},{"name":"h265","max_w":3840,"max_h":2160,"hw":true,"main10":true}],
 "audio":{"available":true,"codecs":["aac"]},
 "features":{"screen_off":true,"thermal":true,"battery_saver":true,"tap_focus":true,"horizon_lock":true}}
```

* Kamery fizyczne z logicznych multi-kamer mają `id` = `"<logical>:<physical>"`, np. `"0:2"`,
  `physical_id:"2"`. Etykiety po polsku: `Tył – szeroki`, `Tył – ultrawide`, `Tył – tele`,
  `Przód`, `Przód – szeroki`, `Zewnętrzna`.
* `sizes[].fps` zawiera tylko wartości z {15,24,30,60,120}, które da się uzyskać dla danego
  rozmiaru (min. czas klatki) i które mieszczą się w jakimś zakresie `fps_ranges`.
* `hdr` = kamera zgłasza HLG10 (Android 13+) i jest enkoder HEVC Main10.
* `night_extension` = `CameraExtensionCharacteristics` ma `EXTENSION_NIGHT` (Android 12+);
  `night_scene` = `CONTROL_SCENE_MODE_NIGHT` dostępny.

### 2.11 Zdarzenia (telefon → PC, bez `re`)

```json
{"v":1,"type":"event","event":"<nazwa>", ...}
```

| event | pola |
|-------|------|
| `thermal` | `status` (`none`,`light`,`moderate`,`severe`,`critical`,`emergency`,`shutdown`), `battery_temp_c`, `action` (`none`,`reduced`,`restored`), `message` |
| `params_changed` | `params` (pełne), `reason` (`thermal`, `battery_saver`, `camera_fallback`, `user_phone`) |
| `camera_error` | `code` (`camera_in_use`, `camera_disabled`, `camera_error`, `encoder_error`), `message`, `recoverable` (bool) |
| `stream_state` | `state` (`starting`, `streaming`, `paused`, `stopped`) |
| `battery` | `level` (0-100), `charging` (bool), `temp_c` (co 30 s) |
| `screen` | `state` (`on`, `off`, `blackout`) |
| `pairing_pin_changed` | – (informacyjnie) |

`bye` (telefon → PC): `{"v":1,"type":"bye","reason":"user_stop"|"replaced"|"shutdown"|"unpaired"}`.

### 2.12 Utrzymanie połączenia

PC wysyła `ping` co 1 s. Telefon zamyka sesję po 10 s bez żadnej wiadomości kontrolnej.
PC uznaje połączenie za zerwane po 5 s bez danych na którymkolwiek kanale (kanał wideo ma
`HEARTBEAT` co 1 s, gdy nie ma klatek) i zaczyna auto-reconnect (1 s, 2 s, 4 s, ... max 10 s).

---

## 3. Kanał wideo

### 3.1 Ramka

```
+----------+---------------------+----------------+-------------------+
| type: u8 | timestamp: i64 BE   | size: u32 BE   | payload: size B   |
+----------+---------------------+----------------+-------------------+
   1 B          8 B (µs)             4 B             0 .. 16 MiB
```

Nagłówek ma 13 bajtów. `size` > 16 MiB → błąd protokołu.

| type | nazwa | payload |
|------|-------|---------|
| `0x01` | `VIDEO_CONFIG` | `[json_len: u16][JSON][CSD w Annex-B]` |
| `0x02` | `VIDEO_KEY` | access unit Annex-B (start codes `00 00 00 01`), klatka kluczowa |
| `0x03` | `VIDEO_FRAME` | access unit Annex-B |
| `0x10` | `AUDIO_CONFIG` | `[json_len: u16][JSON][AudioSpecificConfig]` |
| `0x11` | `AUDIO_FRAME` | surowa ramka AAC (bez ADTS) |
| `0x20` | `HEARTBEAT` | pusty, timestamp = teraz |
| `0x7F` | `END_OF_STREAM` | pusty |

Nieznany `type` → pominąć `size` bajtów.

### 3.2 VIDEO_CONFIG

JSON:

```json
{"config_id":3,"codec":"h264","width":1920,"height":1080,"fps":30,"bitrate":8000000,
 "hdr":false,"transfer":"sdr","primaries":"bt709","range":"limited",
 "rotation":0,"mirror":false}
```

* `transfer`: `sdr` albo `hlg`; `primaries`: `bt709` albo `bt2020`.
* `width`/`height` – wymiary zakodowanego obrazu (już po obrocie, jeśli obrót robi telefon).
* `rotation`/`mirror` – transformacja, którą **PC ma jeszcze zastosować** przy wyświetlaniu.
  W SDR telefon obraca i odbija obraz sam (potok GL), więc wysyła `0`/`false`. W HDR obraz idzie
  z kamery prosto do enkodera i transformację robi PC.
* CSD: H.264 – SPS + PPS; H.265 – VPS + SPS + PPS; wszystko w Annex-B.

Telefon wysyła `VIDEO_CONFIG` przy starcie strumienia i po każdej rekonfiguracji, zawsze
przed pierwszym `VIDEO_KEY` nowej konfiguracji. PC po `VIDEO_CONFIG` resetuje dekoder.

### 3.3 Timestampy

Timestamp klatki = moment naświetlenia (timestamp kamery) w µs. Zegar: jeśli kamera zgłasza
`SENSOR_INFO_TIMESTAMP_SOURCE_REALTIME` – `SystemClock.elapsedRealtimeNanos()/1000`, w przeciwnym
razie `System.nanoTime()/1000`. `pong.t_phone` i `HEARTBEAT` używają tego samego zegara, więc PC
może policzyć pełne opóźnienie: `latency = now_pc - (ts_frame - offset)`.

Audio: timestamp = czas pobrania próbek w tym samym zegarze.

### 3.4 AUDIO_CONFIG

```json
{"codec":"aac","sample_rate":48000,"channels":1,"bitrate":128000}
```

CSD = AudioSpecificConfig (2 bajty dla AAC-LC).

---

## 4. Wykrywanie w LAN (UDP 47102)

PC wysyła broadcast (na `255.255.255.255` i na adres broadcast każdej aktywnej karty sieciowej):

```json
{"v":1,"type":"discover","client":"PhoneCam-PC"}
```

Telefon odpowiada unicastem na adres i port nadawcy:

```json
{"v":1,"type":"announce","name":"Pixel 8","model":"Pixel 8","id":"<uuid>",
 "control_port":47100,"video_port":47101,"tls":true,"fingerprint":"<sha256 hex certyfikatu>",
 "app_version":"1.0.0","busy":false}
```

Dodatkowo telefon rejestruje usługę NSD `_phonecam._tcp` (port 47100, TXT: `id`, `v`, `fp`).
`fingerprint` w ogłoszeniu służy tylko do pokazania, czy telefon jest już zaufany – prawdziwa
weryfikacja zawsze idzie przez TLS i pinning (2.6).

---

## 5. Limity i zachowanie przy błędach

* Telefon: kamera zajęta przez inną apkę → `event camera_error {code:"camera_in_use", recoverable:true}`,
  telefon co 3 s próbuje otworzyć ją znowu, połączenie zostaje.
* Zmiana sieci na telefonie → gniazda TLS się zrywają, PC robi auto-reconnect (po IP albo
  ponownym discovery po `id` telefonu).
* Odłączenie kabla → `adb forward` znika, PC wykrywa zerwanie, czeka aż urządzenie wróci w
  `adb devices`, ponawia forward i łączy się znowu.
* Nieobsługiwany parametr → `error unsupported_param`, PC pokazuje komunikat, stan się nie zmienia.
* Termika: przy `moderate` telefon obniża bitrate o 30% i FPS do max 30; przy `severe` i wyżej –
  max 1280x720 @ 24 FPS i bitrate max 3 Mb/s. Wysyła `event thermal` i `event params_changed`.
  Po powrocie do `none`/`light` na 60 s przywraca parametry użytkownika (`action:"restored"`).
* Tryb oszczędzania baterii: FPS max 24 (15, gdy bateria < 20%), podgląd na telefonie wyłączony,
  wygaszanie ekranu po 5 s.

---

## 6. Wersjonowanie

* Pole `v` w każdej wiadomości JSON, `min_v`/`max_v` w `hello`.
* Dodawanie pól i typów wiadomości nie zmienia wersji (nieznane pola/typy się ignoruje).
* Zmiana znaczenia pola, formatu ramek albo kryptografii parowania → nowa wersja; telefon
  odpowiada `version_unsupported`, gdy nie ma wspólnej wersji.

---

## 7. Wektory testowe (testy jednostkowe po obu stronach)

Parowanie (2.6):

```
PIN       = "123456"
nonce     = 00 01 02 ... 1f                (32 bajty)
fp_phone  = a0 a1 a2 ... bf                (32 bajty)
fp_pc     = 40 41 42 ... 5f                (32 bajty)
proof        (base64) = G+EoWGK+tJX6Eooemlpjg4Aon9PmOFPOZQx1DhdzXZ4=
server_proof (base64) = KSrUeW2U04YT6vil2vM65vl9iHqfIqfIyl8nRzNcFsI=
```

Ramka kontrolna dla `{"v":1,"type":"ping","id":5,"t_pc":1000}` (bez spacji, 40 bajtów):

```
00000028 7b2276223a312c2274797065223a2270696e67222c226964223a352c22745f7063223a313030307d
```

Ramka wideo: `VIDEO_FRAME`, timestamp 1234567890123 µs, payload `00 00 00 01`:

```
03 0000011f71fb04cb 00000004 00000001
```
