// Interfejs C dla aplikacji PhoneCam (wołany z C# przez NativeLibrary + wskaźniki funkcji).
// Działa w procesie aplikacji: tworzy wirtualną kamerę przez MFCreateVirtualCamera
// (typ SoftwareCameraSource, czas życia Session, dostęp CurrentUser). Kamera istnieje,
// dopóki aplikacja jej nie usunie albo nie zakończy działania. Samo źródło mediów
// ładuje później Frame Server z zarejestrowanej (HKLM) kopii tej DLL.
#include "Common.h"
#include "Registration.h"
#include "SharedFrame.h"

#include <cwchar>

namespace
{
    using phonecam::ComPtr;

    using MFCreateVirtualCameraFn = HRESULT(STDAPICALLTYPE*)(MFVirtualCameraType, MFVirtualCameraLifetime, MFVirtualCameraAccess,
                                                             LPCWSTR, LPCWSTR, const GUID*, ULONG, IMFVirtualCamera**);
    using MFIsVirtualCameraTypeSupportedFn = HRESULT(STDAPICALLTYPE*)(MFVirtualCameraType, BOOL*);

    std::mutex g_apiLock;
    ComPtr<IMFVirtualCamera> g_camera;
    bool g_mfStarted = false;
    CO_MTA_USAGE_COOKIE g_mtaCookie = nullptr;
    HRESULT g_lastError = S_OK;
    std::wstring g_lastErrorText;

    void SetLastErrorInfo(HRESULT hr, const wchar_t* step) noexcept
    {
        g_lastError = hr;
        try
        {
            if (SUCCEEDED(hr))
            {
                g_lastErrorText.clear();
                return;
            }
            wchar_t code[16] = {};
            swprintf_s(code, L"0x%08X", static_cast<unsigned int>(hr));
            g_lastErrorText = std::wstring(step) + L": " + code;
        }
        catch (...)
        {
            g_lastErrorText.clear();
        }
    }

    // Funkcje wirtualnej kamery istnieją tylko w Windows 11 – ładujemy je dynamicznie,
    // żeby sama DLL dawała się załadować także na starszych systemach.
    HMODULE SensorGroupModule() noexcept
    {
        static HMODULE module = LoadLibraryExW(L"mfsensorgroup.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        return module;
    }

    MFCreateVirtualCameraFn CreateVirtualCameraFunction() noexcept
    {
        HMODULE module = SensorGroupModule();
        return module != nullptr
                   ? reinterpret_cast<MFCreateVirtualCameraFn>(GetProcAddress(module, "MFCreateVirtualCamera"))
                   : nullptr;
    }

    bool VirtualCameraSupported() noexcept
    {
        HMODULE module = SensorGroupModule();
        if (module == nullptr || CreateVirtualCameraFunction() == nullptr)
        {
            return false;
        }
        auto isSupported = reinterpret_cast<MFIsVirtualCameraTypeSupportedFn>(
            GetProcAddress(module, "MFIsVirtualCameraTypeSupported"));
        if (isSupported == nullptr)
        {
            return false;
        }
        BOOL supported = FALSE;
        return SUCCEEDED(isSupported(MFVirtualCameraType_SoftwareCameraSource, &supported)) && supported;
    }

    HRESULT EnsureRuntime() noexcept
    {
        // MTA musi żyć przez cały czas istnienia kamery, niezależnie od wątku wywołującego.
        if (g_mtaCookie == nullptr)
        {
            PC_RETURN_IF_FAILED(CoIncrementMTAUsage(&g_mtaCookie));
        }
        if (!g_mfStarted)
        {
            PC_RETURN_IF_FAILED(MFStartup(MF_VERSION, MFSTARTUP_LITE));
            g_mfStarted = true;
        }
        return S_OK;
    }

    void ReleaseCamera() noexcept
    {
        if (g_camera == nullptr)
        {
            return;
        }
        // Stop zatrzymuje kamerę, Remove usuwa ją z systemu, Shutdown zwalnia obiekt.
        g_camera->Stop();
        g_camera->Remove();
        g_camera->Shutdown();
        g_camera.Reset();
    }

    void ReleaseRuntime() noexcept
    {
        if (g_mfStarted)
        {
            MFShutdown();
            g_mfStarted = false;
        }
        if (g_mtaCookie != nullptr)
        {
            CoDecrementMTAUsage(g_mtaCookie);
            g_mtaCookie = nullptr;
        }
    }
}

extern "C"
{
    // Tworzy i uruchamia wirtualną kamerę o podanej nazwie. S_FALSE = już działała.
    HRESULT WINAPI PhoneCamVCam_Start(const wchar_t* friendlyName)
    {
        std::lock_guard lock(g_apiLock);
        if (g_camera != nullptr)
        {
            SetLastErrorInfo(S_OK, L"");
            return S_FALSE;
        }
        if (friendlyName == nullptr || *friendlyName == L'\0')
        {
            SetLastErrorInfo(E_INVALIDARG, L"Pusta nazwa kamery");
            return E_INVALIDARG;
        }

        MFCreateVirtualCameraFn create = CreateVirtualCameraFunction();
        if (create == nullptr || !VirtualCameraSupported())
        {
            const HRESULT hr = HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED);
            SetLastErrorInfo(hr, L"MFCreateVirtualCamera niedostępne (wymagany Windows 11)");
            return hr;
        }
        if (!phonecam::IsComServerRegistered())
        {
            SetLastErrorInfo(REGDB_E_CLASSNOTREG, L"Komponent źródła nie jest zarejestrowany w HKLM");
            return REGDB_E_CLASSNOTREG;
        }

        HRESULT hr = EnsureRuntime();
        if (FAILED(hr))
        {
            ReleaseRuntime();
            SetLastErrorInfo(hr, L"Inicjalizacja COM/Media Foundation");
            return hr;
        }

        ComPtr<IMFVirtualCamera> camera;
        hr = create(MFVirtualCameraType_SoftwareCameraSource, MFVirtualCameraLifetime_Session,
                    MFVirtualCameraAccess_CurrentUser, friendlyName, phonecam::CLSID_PhoneCamVCamSourceString, nullptr, 0,
                    &camera);
        if (FAILED(hr))
        {
            ReleaseRuntime();
            SetLastErrorInfo(hr, L"MFCreateVirtualCamera");
            return hr;
        }

        hr = camera->Start(nullptr);
        if (FAILED(hr))
        {
            camera->Shutdown();
            camera.Reset();
            ReleaseRuntime();
            SetLastErrorInfo(hr, L"IMFVirtualCamera::Start");
            return hr;
        }

        g_camera = camera;
        SetLastErrorInfo(S_OK, L"");
        return S_OK;
    }

    // Zatrzymuje i usuwa kamerę. S_FALSE = nie była uruchomiona.
    HRESULT WINAPI PhoneCamVCam_Stop()
    {
        std::lock_guard lock(g_apiLock);
        if (g_camera == nullptr)
        {
            return S_FALSE;
        }
        ReleaseCamera();
        ReleaseRuntime();
        SetLastErrorInfo(S_OK, L"");
        return S_OK;
    }

    BOOL WINAPI PhoneCamVCam_IsStarted()
    {
        std::lock_guard lock(g_apiLock);
        return g_camera != nullptr ? TRUE : FALSE;
    }

    BOOL WINAPI PhoneCamVCam_IsRegistered()
    {
        return phonecam::IsComServerRegistered() ? TRUE : FALSE;
    }

    BOOL WINAPI PhoneCamVCam_IsSupported()
    {
        return VirtualCameraSupported() ? TRUE : FALSE;
    }

    HRESULT WINAPI PhoneCamVCam_LastError()
    {
        std::lock_guard lock(g_apiLock);
        return g_lastError;
    }

    // Kopiuje opis ostatniego błędu do bufora. Zwraca długość tekstu (bez zera końcowego);
    // gdy bufor jest za mały lub nullptr – tylko wymaganą długość.
    UINT32 WINAPI PhoneCamVCam_GetLastErrorText(wchar_t* buffer, UINT32 capacity)
    {
        std::lock_guard lock(g_apiLock);
        const UINT32 length = static_cast<UINT32>(g_lastErrorText.size());
        if (buffer != nullptr && capacity > length)
        {
            wmemcpy(buffer, g_lastErrorText.c_str(), length);
            buffer[length] = L'\0';
        }
        return length;
    }

    // Zmienia prefiks nazw obiektów pamięci współdzielonej w TYM procesie (domyślnie "Global\").
    // Używane przez testy, które nie mają uprawnienia SeCreateGlobalPrivilege.
    void WINAPI PhoneCamVCam_SetSharedNamespace(const wchar_t* prefix)
    {
        phonecam::SetSharedNamespace(prefix);
    }
}
