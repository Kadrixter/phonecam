// Rejestracja serwera COM w HKLM\Software\Classes\CLSID (wymaga uprawnień administratora:
// Frame Server działa jako usługa i nie widzi rejestracji per-użytkownik z HKCU).
#pragma once

#include "Common.h"

namespace phonecam
{
    HRESULT RegisterComServer();
    HRESULT UnregisterComServer();

    // Czy CLSID źródła jest zarejestrowany w HKLM i wskazywany plik DLL istnieje.
    bool IsComServerRegistered();
}
