// PhoneCamVCam – wspólne nagłówki i definicje.
//
// Ta biblioteka ma dwie role:
//  1. Serwer COM ze źródłem mediów (IMFMediaSourceEx) dla wirtualnej kamery Windows 11.
//     Ładuje ją usługa Frame Server (svchost, konto LOCAL SERVICE) oraz
//     Frame Server Monitor (LOCAL SYSTEM), a nie aplikacja PhoneCam.
//  2. Prosty interfejs C dla aplikacji (PhoneCamVCam_Start/Stop/...), który tworzy
//     i usuwa kamerę przez MFCreateVirtualCamera w procesie aplikacji.
#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <unknwn.h>
#include <sddl.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mfobjects.h>
#include <mfvirtualcamera.h>
#include <ks.h>
#include <ksmedia.h>
#include <ksproxy.h> // IKsControl (w trybie użytkownika deklarowany tutaj, nie w ks.h)
#include <wrl/client.h>
#include <wrl/implements.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

namespace phonecam
{
    using Microsoft::WRL::ComPtr;

    // CLSID źródła mediów. Musi być zgodny z VirtualCameraNative.Clsid po stronie C#
    // i z rejestracją wykonywaną przez DllRegisterServer.
    // {1D68BF58-6291-48BC-8743-D19E24B54C60}
    inline constexpr GUID CLSID_PhoneCamVCamSource =
    { 0x1d68bf58, 0x6291, 0x48bc, { 0x87, 0x43, 0xd1, 0x9e, 0x24, 0xb5, 0x4c, 0x60 } };

    inline constexpr wchar_t CLSID_PhoneCamVCamSourceString[] = L"{1D68BF58-6291-48BC-8743-D19E24B54C60}";
    inline constexpr wchar_t ComponentFriendlyName[] = L"PhoneCam Virtual Camera Source";

    // Parametry jedynego strumienia wideo.
    inline constexpr UINT32 FrameRateNumerator = 30;
    inline constexpr UINT32 FrameRateDenominator = 1;
    inline constexpr LONGLONG FrameDurationHns = 10'000'000LL * FrameRateDenominator / FrameRateNumerator;

    // Liczba żywych obiektów COM i blokad serwera – dla DllCanUnloadNow.
    std::atomic<long>& ModuleObjectCount() noexcept;
    std::atomic<long>& ModuleLockCount() noexcept;

    // Uchwyt tej DLL (ustawiany w DllMain).
    HMODULE ModuleHandle() noexcept;

    // Każda klasa COM z tej biblioteki dziedziczy po ModuleObject, żeby DllCanUnloadNow
    // wiedziało, czy DLL można bezpiecznie wyładować.
    class ModuleObject
    {
    public:
        ModuleObject() noexcept { ModuleObjectCount().fetch_add(1); }
        ~ModuleObject() { ModuleObjectCount().fetch_sub(1); }
        ModuleObject(const ModuleObject&) = delete;
        ModuleObject& operator=(const ModuleObject&) = delete;
    };

    // Wynik IKsControl dla nieobsługiwanego zestawu właściwości/metod/zdarzeń.
    inline constexpr HRESULT KsSetNotFound = HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

// Krótkie makro: przerwij funkcję przy błędzie HRESULT.
#define PC_RETURN_IF_FAILED(expr)            \
    do                                       \
    {                                        \
        const HRESULT hr_ = (expr);          \
        if (FAILED(hr_))                     \
        {                                    \
            return hr_;                      \
        }                                    \
    } while (false)
