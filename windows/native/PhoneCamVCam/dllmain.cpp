// Punkty wejścia serwera COM: DllMain, DllGetClassObject, DllCanUnloadNow,
// DllRegisterServer, DllUnregisterServer.
#include "Activator.h"
#include "Registration.h"

namespace phonecam
{
    namespace
    {
        HMODULE g_module = nullptr;
        std::atomic<long> g_objectCount{ 0 };
        std::atomic<long> g_lockCount{ 0 };
    }

    std::atomic<long>& ModuleObjectCount() noexcept { return g_objectCount; }
    std::atomic<long>& ModuleLockCount() noexcept { return g_lockCount; }
    HMODULE ModuleHandle() noexcept { return g_module; }
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        phonecam::g_module = module;
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}

_Check_return_ STDAPI DllGetClassObject(_In_ REFCLSID clsid, _In_ REFIID riid, _Outptr_ LPVOID* object)
{
    if (object == nullptr)
    {
        return E_POINTER;
    }
    *object = nullptr;
    if (clsid != phonecam::CLSID_PhoneCamVCamSource)
    {
        return CLASS_E_CLASSNOTAVAILABLE;
    }

    auto factory = Microsoft::WRL::Make<phonecam::ClassFactory>();
    if (factory == nullptr)
    {
        return E_OUTOFMEMORY;
    }
    return factory.CopyTo(riid, object);
}

__control_entrypoint(DllExport) STDAPI DllCanUnloadNow()
{
    return (phonecam::ModuleObjectCount().load() == 0 && phonecam::ModuleLockCount().load() == 0) ? S_OK : S_FALSE;
}

STDAPI DllRegisterServer()
{
    return phonecam::RegisterComServer();
}

STDAPI DllUnregisterServer()
{
    return phonecam::UnregisterComServer();
}
