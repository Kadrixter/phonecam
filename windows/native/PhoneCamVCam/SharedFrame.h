// Kanał klatek między aplikacją PhoneCam (producent, zwykły użytkownik, medium IL)
// a źródłem mediów w Frame Serverze (konsument, LOCAL SERVICE / LOCAL SYSTEM).
//
// Obiekty (domyślnie w przestrzeni Global\):
//   <prefix>PhoneCamVCam_Frame_v1  – sekcja pamięci: nagłówek 4096 B + 2 bufory NV12
//   <prefix>PhoneCamVCam_Mutex_v1  – muteks chroniący przełączanie bufora i kopiowanie
//
// Protokół (podwójny bufor):
//   * Producent zapisuje klatkę do bufora "tylnego" (1 - LatestIndex) bez muteksu,
//     potem pod muteksem ustawia BufferWidth/Height, LatestIndex, FrameNumber
//     i FrameTimestampMs. Tylko producent zmienia LatestIndex.
//   * Konsument pod muteksem kopiuje bufor LatestIndex do własnej pamięci, więc producent
//     nigdy nie pisze do bufora, który jest w tej chwili kopiowany.
//   * Konsument wpisuje RequestedWidth/Height (rozmiar wybrany przez aplikację, która
//     czyta kamerę), ConsumerState i ConsumerHeartbeatMs. Producent skaluje do tego rozmiaru.
//   * Czas: GetTickCount64() (ten sam zegar dla wszystkich procesów w systemie).
//
// Układ musi być identyczny z SharedFrameLayout w C# (PhoneCam.Outputs/VirtualCamera).
#pragma once

#include "Common.h"

namespace phonecam
{
    inline constexpr UINT32 SharedMagic = 0x43564350; // 'PCVC'
    inline constexpr UINT32 SharedVersion = 1;
    inline constexpr UINT32 SharedHeaderSize = 4096;
    inline constexpr UINT32 SharedMaxWidth = 1920;
    inline constexpr UINT32 SharedMaxHeight = 1080;
    inline constexpr UINT32 SharedBufferCapacity = SharedMaxWidth * SharedMaxHeight * 3 / 2;
    inline constexpr SIZE_T SharedTotalSize = SIZE_T{ SharedHeaderSize } + 2 * SIZE_T{ SharedBufferCapacity };

    // Po tylu milisekundach bez nowej klatki konsument pokazuje ekran "brak sygnału".
    inline constexpr ULONGLONG StaleFrameTimeoutMs = 500;

    inline constexpr wchar_t SharedMappingBaseName[] = L"PhoneCamVCam_Frame_v1";
    inline constexpr wchar_t SharedMutexBaseName[] = L"PhoneCamVCam_Mutex_v1";
    inline constexpr wchar_t DefaultSharedNamespace[] = L"Global\\";

    // DACL: SYSTEM, LOCAL SERVICE, Administratorzy, użytkownicy interaktywni – pełny dostęp.
    // SACL: etykieta integralności Low + No-Write-Up, żeby proces o poziomie medium
    // (zwykła aplikacja) mógł pisać do obiektu utworzonego przez usługę (poziom System).
    inline constexpr wchar_t SharedObjectSddl[] =
        L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GA;;;IU)S:(ML;;NW;;;LW)";

    enum class ConsumerState : UINT32
    {
        Idle = 0,
        Streaming = 1,
    };

#pragma pack(push, 4)
    struct SharedFrameHeader
    {
        UINT32 Magic;               // 0
        UINT32 Version;             // 4
        UINT32 HeaderSize;          // 8
        UINT32 BufferCapacity;      // 12
        UINT32 MaxWidth;            // 16
        UINT32 MaxHeight;           // 20
        UINT32 RequestedWidth;      // 24  (konsument)
        UINT32 RequestedHeight;     // 28  (konsument)
        UINT32 ConsumerState;       // 32  (konsument)
        UINT32 ConsumerPid;         // 36  (konsument)
        UINT64 ConsumerHeartbeatMs; // 40  (konsument)
        UINT32 LatestIndex;         // 48  (producent)
        UINT32 ProducerPid;         // 52  (producent)
        UINT64 FrameNumber;         // 56  (producent, 0 = jeszcze nie było klatki)
        UINT64 FrameTimestampMs;    // 64  (producent)
        UINT64 ProducerHeartbeatMs; // 72  (producent)
        UINT32 BufferWidth[2];      // 80  (producent)
        UINT32 BufferHeight[2];     // 88  (producent)
        UINT64 SourceTimestampUs;   // 96  (producent, informacyjnie: zegar telefonu)
    };
#pragma pack(pop)

    static_assert(offsetof(SharedFrameHeader, ConsumerHeartbeatMs) == 40, "układ nagłówka");
    static_assert(offsetof(SharedFrameHeader, LatestIndex) == 48, "układ nagłówka");
    static_assert(offsetof(SharedFrameHeader, FrameNumber) == 56, "układ nagłówka");
    static_assert(offsetof(SharedFrameHeader, BufferWidth) == 80, "układ nagłówka");
    static_assert(offsetof(SharedFrameHeader, SourceTimestampUs) == 96, "układ nagłówka");
    static_assert(sizeof(SharedFrameHeader) <= SharedHeaderSize, "nagłówek za duży");

    // Prefiks przestrzeni nazw (domyślnie "Global\"). Zmieniany tylko przez testy
    // (PhoneCamVCam_SetSharedNamespace) – w procesie Frame Servera zawsze domyślny.
    void SetSharedNamespace(const wchar_t* prefix);
    std::wstring GetSharedNamespace();

    // Strona konsumenta (źródło mediów). Nigdy nie blokuje na dłużej niż kilka ms;
    // gdy kanału nie da się otworzyć, ponawia próbę co sekundę.
    class SharedFrameConsumer
    {
    public:
        SharedFrameConsumer() = default;
        ~SharedFrameConsumer();
        SharedFrameConsumer(const SharedFrameConsumer&) = delete;
        SharedFrameConsumer& operator=(const SharedFrameConsumer&) = delete;

        // Ustawia rozmiar wybrany przez konsumenta i stan "streaming".
        void BeginStreaming(UINT32 width, UINT32 height) noexcept;
        // Zeruje stan "streaming" (Stop/Shutdown).
        void EndStreaming() noexcept;

        // Kopiuje najświeższą klatkę o rozmiarze width x height (ciasne NV12) do destination.
        // Zwraca false, gdy nie ma świeżej klatki (> StaleFrameTimeoutMs) w tym rozmiarze –
        // wtedy wywołujący pokazuje ekran "brak sygnału". Aktualizuje heartbeat konsumenta.
        bool AcquireLatestFrame(UINT32 width, UINT32 height, std::vector<BYTE>& destination) noexcept;

        bool IsConnected() const noexcept { return m_header != nullptr; }

    private:
        bool EnsureConnected() noexcept;
        bool OpenMappingLocked(const std::wstring& mappingName, SECURITY_ATTRIBUTES* attributes) noexcept;
        void Disconnect() noexcept;

        HANDLE m_mapping = nullptr;
        HANDLE m_mutex = nullptr;
        SharedFrameHeader* m_header = nullptr;
        BYTE* m_view = nullptr;
        ULONGLONG m_lastConnectAttemptMs = 0;
        bool m_streaming = false;
        UINT32 m_requestedWidth = 0;
        UINT32 m_requestedHeight = 0;

        // Ostatnia skopiowana klatka (żeby nie kopiować tej samej dwa razy).
        UINT64 m_lastFrameNumber = 0;
        ULONGLONG m_lastFrameTimestampMs = 0;
        UINT32 m_lastWidth = 0;
        UINT32 m_lastHeight = 0;
    };
}
