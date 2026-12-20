// Ekran "PhoneCam – brak sygnału" rysowany bezpośrednio w NV12 (bez GDI/D2D),
// bo źródło działa w usłudze bez pulpitu i nie może zależeć od niczego ciężkiego.
#pragma once

#include "Common.h"

namespace phonecam
{
    // Jasność tła ekranu "brak sygnału" (Y, zakres limited 16..235).
    inline constexpr BYTE NoSignalBackgroundLuma = 20;

    // Wypełnia destination ciasnym obrazem NV12 width x height (width i height parzyste).
    void RenderNoSignalFrame(UINT32 width, UINT32 height, std::vector<BYTE>& destination);
}
