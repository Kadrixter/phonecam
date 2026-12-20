#include "Registration.h"

namespace phonecam
{
    namespace
    {
        // RAII dla HKEY.
        class RegKey
        {
        public:
            RegKey() = default;
            ~RegKey()
            {
                if (m_key != nullptr)
                {
                    RegCloseKey(m_key);
                }
            }
            RegKey(const RegKey&) = delete;
            RegKey& operator=(const RegKey&) = delete;

            HKEY* Put() noexcept { return &m_key; }
            HKEY Get() const noexcept { return m_key; }

        private:
            HKEY m_key = nullptr;
        };

        std::wstring ClsidKeyPath()
        {
            return std::wstring(L"Software\\Classes\\CLSID\\") + CLSID_PhoneCamVCamSourceString;
        }

        HRESULT SetStringValue(HKEY key, const wchar_t* name, const std::wstring& value)
        {
            const DWORD bytes = static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t));
            const LSTATUS status = RegSetValueExW(key, name, 0, REG_SZ, reinterpret_cast<const BYTE*>(value.c_str()), bytes);
            return HRESULT_FROM_WIN32(status);
        }

        HRESULT GetModulePath(std::wstring& path)
        {
            // Ścieżka może przekraczać MAX_PATH – powiększamy bufor, dopóki się nie zmieści.
            std::vector<wchar_t> buffer(MAX_PATH);
            for (;;)
            {
                const DWORD length = GetModuleFileNameW(ModuleHandle(), buffer.data(), static_cast<DWORD>(buffer.size()));
                if (length == 0)
                {
                    return HRESULT_FROM_WIN32(GetLastError());
                }
                if (length < buffer.size())
                {
                    path.assign(buffer.data(), length);
                    return S_OK;
                }
                if (buffer.size() >= 32768)
                {
                    return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
                }
                buffer.resize(buffer.size() * 2);
            }
        }
    }

    HRESULT RegisterComServer()
    {
        try
        {
            std::wstring modulePath;
            PC_RETURN_IF_FAILED(GetModulePath(modulePath));

            RegKey clsidKey;
            LSTATUS status = RegCreateKeyExW(HKEY_LOCAL_MACHINE, ClsidKeyPath().c_str(), 0, nullptr, REG_OPTION_NON_VOLATILE,
                                             KEY_WRITE, nullptr, clsidKey.Put(), nullptr);
            PC_RETURN_IF_FAILED(HRESULT_FROM_WIN32(status));
            PC_RETURN_IF_FAILED(SetStringValue(clsidKey.Get(), nullptr, ComponentFriendlyName));

            RegKey serverKey;
            status = RegCreateKeyExW(clsidKey.Get(), L"InprocServer32", 0, nullptr, REG_OPTION_NON_VOLATILE, KEY_WRITE,
                                     nullptr, serverKey.Put(), nullptr);
            PC_RETURN_IF_FAILED(HRESULT_FROM_WIN32(status));
            PC_RETURN_IF_FAILED(SetStringValue(serverKey.Get(), nullptr, modulePath));
            PC_RETURN_IF_FAILED(SetStringValue(serverKey.Get(), L"ThreadingModel", L"Both"));
            return S_OK;
        }
        catch (const std::bad_alloc&)
        {
            return E_OUTOFMEMORY;
        }
    }

    HRESULT UnregisterComServer()
    {
        try
        {
            const LSTATUS status = RegDeleteTreeW(HKEY_LOCAL_MACHINE, ClsidKeyPath().c_str());
            if (status == ERROR_FILE_NOT_FOUND || status == ERROR_PATH_NOT_FOUND)
            {
                return S_OK; // już wyrejestrowany
            }
            return HRESULT_FROM_WIN32(status);
        }
        catch (const std::bad_alloc&)
        {
            return E_OUTOFMEMORY;
        }
    }

    bool IsComServerRegistered()
    {
        try
        {
            const std::wstring keyPath = ClsidKeyPath() + L"\\InprocServer32";
            DWORD bytes = 0;
            LSTATUS status = RegGetValueW(HKEY_LOCAL_MACHINE, keyPath.c_str(), nullptr, RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ,
                                          nullptr, nullptr, &bytes);
            if (status != ERROR_SUCCESS || bytes < sizeof(wchar_t))
            {
                return false;
            }
            std::vector<wchar_t> value(bytes / sizeof(wchar_t) + 1);
            bytes = static_cast<DWORD>(value.size() * sizeof(wchar_t));
            status = RegGetValueW(HKEY_LOCAL_MACHINE, keyPath.c_str(), nullptr, RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ,
                                  nullptr, value.data(), &bytes);
            if (status != ERROR_SUCCESS)
            {
                return false;
            }
            const DWORD attributes = GetFileAttributesW(value.data());
            return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
        }
        catch (const std::bad_alloc&)
        {
            return false;
        }
    }
}
