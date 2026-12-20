#include "SharedFrame.h"

namespace phonecam
{
    namespace
    {
        std::mutex g_namespaceLock;
        std::wstring g_namespace = DefaultSharedNamespace;

        // Czas oczekiwania na muteks w ścieżce RequestSample – nie wolno blokować pipeline'u.
        constexpr DWORD MutexWaitMs = 5;
        constexpr ULONGLONG ReconnectIntervalMs = 1000;

        // RAII dla deskryptora bezpieczeństwa z SDDL.
        class SecurityDescriptor
        {
        public:
            SecurityDescriptor() noexcept
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                        SharedObjectSddl, SDDL_REVISION_1, &m_descriptor, nullptr))
                {
                    m_descriptor = nullptr;
                }
                m_attributes.nLength = sizeof(m_attributes);
                m_attributes.lpSecurityDescriptor = m_descriptor;
                m_attributes.bInheritHandle = FALSE;
            }
            ~SecurityDescriptor()
            {
                if (m_descriptor != nullptr)
                {
                    LocalFree(m_descriptor);
                }
            }
            SecurityDescriptor(const SecurityDescriptor&) = delete;
            SecurityDescriptor& operator=(const SecurityDescriptor&) = delete;

            SECURITY_ATTRIBUTES* Attributes() noexcept { return m_descriptor != nullptr ? &m_attributes : nullptr; }

        private:
            PSECURITY_DESCRIPTOR m_descriptor = nullptr;
            SECURITY_ATTRIBUTES m_attributes{};
        };

        // Blokada muteksu z limitem czasu. WAIT_ABANDONED też oznacza posiadanie muteksu
        // (producent mógł paść w trakcie) – dane i tak są tylko obrazem, więc kontynuujemy.
        class MutexLock
        {
        public:
            MutexLock(HANDLE mutex, DWORD timeoutMs) noexcept : m_mutex(mutex)
            {
                const DWORD result = WaitForSingleObject(mutex, timeoutMs);
                m_owned = (result == WAIT_OBJECT_0 || result == WAIT_ABANDONED);
            }
            ~MutexLock()
            {
                if (m_owned)
                {
                    ReleaseMutex(m_mutex);
                }
            }
            MutexLock(const MutexLock&) = delete;
            MutexLock& operator=(const MutexLock&) = delete;

            bool Owned() const noexcept { return m_owned; }

        private:
            HANDLE m_mutex;
            bool m_owned = false;
        };

        void InitializeHeader(SharedFrameHeader* header) noexcept
        {
            ZeroMemory(header, sizeof(SharedFrameHeader));
            header->Magic = SharedMagic;
            header->Version = SharedVersion;
            header->HeaderSize = SharedHeaderSize;
            header->BufferCapacity = SharedBufferCapacity;
            header->MaxWidth = SharedMaxWidth;
            header->MaxHeight = SharedMaxHeight;
        }

        bool HeaderIsCompatible(const SharedFrameHeader* header) noexcept
        {
            return header->Magic == SharedMagic && header->Version == SharedVersion &&
                   header->HeaderSize == SharedHeaderSize && header->BufferCapacity == SharedBufferCapacity;
        }

        // Różnica czasu odporna na odczyt "z przyszłości" (zapis producenta po naszym odczycie zegara).
        bool IsFresh(ULONGLONG nowMs, ULONGLONG frameMs) noexcept
        {
            const long long age = static_cast<long long>(nowMs) - static_cast<long long>(frameMs);
            return age <= static_cast<long long>(StaleFrameTimeoutMs);
        }
    }

    void SetSharedNamespace(const wchar_t* prefix)
    {
        std::lock_guard lock(g_namespaceLock);
        g_namespace = (prefix != nullptr) ? prefix : DefaultSharedNamespace;
    }

    std::wstring GetSharedNamespace()
    {
        std::lock_guard lock(g_namespaceLock);
        return g_namespace;
    }

    SharedFrameConsumer::~SharedFrameConsumer()
    {
        EndStreaming();
        Disconnect();
    }

    void SharedFrameConsumer::Disconnect() noexcept
    {
        if (m_view != nullptr)
        {
            UnmapViewOfFile(m_view);
            m_view = nullptr;
            m_header = nullptr;
        }
        if (m_mapping != nullptr)
        {
            CloseHandle(m_mapping);
            m_mapping = nullptr;
        }
        if (m_mutex != nullptr)
        {
            CloseHandle(m_mutex);
            m_mutex = nullptr;
        }
    }

    bool SharedFrameConsumer::EnsureConnected() noexcept
    {
        if (m_header != nullptr)
        {
            return true;
        }

        const ULONGLONG now = GetTickCount64();
        if (m_lastConnectAttemptMs != 0 && now - m_lastConnectAttemptMs < ReconnectIntervalMs)
        {
            return false;
        }
        m_lastConnectAttemptMs = now;

        try
        {
            const std::wstring prefix = GetSharedNamespace();
            const std::wstring mutexName = prefix + SharedMutexBaseName;
            const std::wstring mappingName = prefix + SharedMappingBaseName;
            SecurityDescriptor security;

            // Kto pierwszy, ten tworzy: CreateMutexW otwiera istniejący muteks albo tworzy nowy.
            HANDLE mutex = CreateMutexW(security.Attributes(), FALSE, mutexName.c_str());
            if (mutex == nullptr)
            {
                mutex = OpenMutexW(SYNCHRONIZE | MUTEX_MODIFY_STATE, FALSE, mutexName.c_str());
            }
            if (mutex == nullptr)
            {
                return false;
            }
            m_mutex = mutex;

            bool connected = false;
            {
                MutexLock lock(m_mutex, MutexWaitMs);
                if (lock.Owned())
                {
                    connected = OpenMappingLocked(mappingName, security.Attributes());
                }
            }
            // Uchwyty zamykamy dopiero po zwolnieniu muteksu (własność muteksu jest per wątek).
            if (!connected)
            {
                Disconnect();
            }
            return connected;
        }
        catch (...)
        {
            // std::wstring może rzucić bad_alloc – kanał po prostu nie jest dostępny.
            Disconnect();
            return false;
        }
    }

    bool SharedFrameConsumer::OpenMappingLocked(const std::wstring& mappingName, SECURITY_ATTRIBUTES* attributes) noexcept
    {
        bool created = false;
        HANDLE mapping = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, mappingName.c_str());
        if (mapping == nullptr)
        {
            mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, attributes, PAGE_READWRITE,
                                         static_cast<DWORD>(static_cast<ULONGLONG>(SharedTotalSize) >> 32),
                                         static_cast<DWORD>(SharedTotalSize & 0xFFFFFFFFu), mappingName.c_str());
            created = (mapping != nullptr && GetLastError() != ERROR_ALREADY_EXISTS);
        }
        if (mapping == nullptr)
        {
            return false;
        }
        m_mapping = mapping;

        m_view = static_cast<BYTE*>(MapViewOfFile(m_mapping, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, SharedTotalSize));
        if (m_view == nullptr)
        {
            return false;
        }
        m_header = reinterpret_cast<SharedFrameHeader*>(m_view);

        if (created || m_header->Magic == 0)
        {
            InitializeHeader(m_header);
        }
        else if (!HeaderIsCompatible(m_header))
        {
            // Inna (niezgodna) wersja kanału – nie dotykamy jej danych.
            return false;
        }

        if (m_streaming)
        {
            m_header->RequestedWidth = m_requestedWidth;
            m_header->RequestedHeight = m_requestedHeight;
            m_header->ConsumerPid = GetCurrentProcessId();
            m_header->ConsumerHeartbeatMs = GetTickCount64();
            m_header->ConsumerState = static_cast<UINT32>(ConsumerState::Streaming);
        }
        return true;
    }

    void SharedFrameConsumer::BeginStreaming(UINT32 width, UINT32 height) noexcept
    {
        m_streaming = true;
        m_requestedWidth = width;
        m_requestedHeight = height;
        m_lastFrameNumber = 0;
        m_lastWidth = 0;
        m_lastHeight = 0;

        m_lastConnectAttemptMs = 0; // przy starcie próbujemy od razu
        if (!EnsureConnected())
        {
            return;
        }

        MutexLock lock(m_mutex, MutexWaitMs);
        m_header->RequestedWidth = width;
        m_header->RequestedHeight = height;
        m_header->ConsumerPid = GetCurrentProcessId();
        m_header->ConsumerHeartbeatMs = GetTickCount64();
        m_header->ConsumerState = static_cast<UINT32>(ConsumerState::Streaming);
    }

    void SharedFrameConsumer::EndStreaming() noexcept
    {
        if (!m_streaming)
        {
            return;
        }
        m_streaming = false;
        if (m_header != nullptr)
        {
            MutexLock lock(m_mutex, MutexWaitMs);
            m_header->ConsumerState = static_cast<UINT32>(ConsumerState::Idle);
            m_header->ConsumerHeartbeatMs = GetTickCount64();
        }
    }

    bool SharedFrameConsumer::AcquireLatestFrame(UINT32 width, UINT32 height, std::vector<BYTE>& destination) noexcept
    {
        const SIZE_T frameBytes = SIZE_T{ width } * height * 3 / 2;
        if (frameBytes == 0 || frameBytes > SharedBufferCapacity)
        {
            return false;
        }

        if (EnsureConnected())
        {
            // Heartbeat: 64-bitowy, wyrównany zapis jest atomowy na x64.
            m_header->ConsumerHeartbeatMs = GetTickCount64();
            if (m_header->ConsumerState != static_cast<UINT32>(ConsumerState::Streaming) && m_streaming)
            {
                m_header->ConsumerState = static_cast<UINT32>(ConsumerState::Streaming);
            }

            MutexLock lock(m_mutex, MutexWaitMs);
            if (lock.Owned())
            {
                if (m_streaming &&
                    (m_header->RequestedWidth != m_requestedWidth || m_header->RequestedHeight != m_requestedHeight))
                {
                    m_header->RequestedWidth = m_requestedWidth;
                    m_header->RequestedHeight = m_requestedHeight;
                }

                const ULONGLONG now = GetTickCount64();
                const UINT64 frameNumber = m_header->FrameNumber;
                const UINT64 frameTimestamp = m_header->FrameTimestampMs;
                const UINT32 index = m_header->LatestIndex & 1u;
                if (frameNumber != 0 && frameNumber != m_lastFrameNumber &&
                    m_header->BufferWidth[index] == width && m_header->BufferHeight[index] == height &&
                    IsFresh(now, frameTimestamp))
                {
                    try
                    {
                        destination.resize(frameBytes);
                    }
                    catch (...)
                    {
                        return false;
                    }
                    const BYTE* source = m_view + SharedHeaderSize + SIZE_T{ index } * SharedBufferCapacity;
                    memcpy(destination.data(), source, frameBytes);
                    m_lastFrameNumber = frameNumber;
                    m_lastFrameTimestampMs = frameTimestamp;
                    m_lastWidth = width;
                    m_lastHeight = height;
                }
            }
        }

        return m_lastFrameNumber != 0 && m_lastWidth == width && m_lastHeight == height &&
               destination.size() == frameBytes && IsFresh(GetTickCount64(), m_lastFrameTimestampMs);
    }
}
