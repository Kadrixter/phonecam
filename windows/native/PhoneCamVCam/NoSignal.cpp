#include "NoSignal.h"

#include <algorithm>

namespace phonecam
{
    namespace
    {
        // Czcionka bitmapowa 5x7 tylko z literami potrzebnymi w komunikacie.
        // Każdy wiersz to 5 bitów (najstarszy bit = lewa kolumna).
        struct Glyph
        {
            wchar_t Character;
            BYTE Rows[7];
        };

        constexpr Glyph Font[] = {
            { L'A', { 0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001 } },
            { L'B', { 0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110 } },
            { L'C', { 0b01110, 0b10001, 0b10000, 0b10000, 0b10000, 0b10001, 0b01110 } },
            { L'E', { 0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111 } },
            { L'G', { 0b01110, 0b10001, 0b10000, 0b10111, 0b10001, 0b10001, 0b01111 } },
            { L'H', { 0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001 } },
            { L'K', { 0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001 } },
            { L'\x0141', { 0b01000, 0b01000, 0b01010, 0b01100, 0b11000, 0b01000, 0b01111 } }, // Ł
            { L'M', { 0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001 } },
            { L'N', { 0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001, 0b10001 } },
            { L'O', { 0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110 } },
            { L'P', { 0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000 } },
            { L'R', { 0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001 } },
            { L'S', { 0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110 } },
            { L'U', { 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110 } },
            { L'Y', { 0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100, 0b00100 } },
            { L'-', { 0b00000, 0b00000, 0b00000, 0b11111, 0b00000, 0b00000, 0b00000 } },
        };

        constexpr UINT32 GlyphWidth = 5;
        constexpr UINT32 GlyphHeight = 7;
        constexpr UINT32 GlyphAdvance = GlyphWidth + 1;

        const Glyph* FindGlyph(wchar_t character) noexcept
        {
            for (const Glyph& glyph : Font)
            {
                if (glyph.Character == character)
                {
                    return &glyph;
                }
            }
            return nullptr; // spacja i znaki spoza zestawu – puste pole
        }

        UINT32 TextWidth(const wchar_t* text, UINT32 scale) noexcept
        {
            const UINT32 length = static_cast<UINT32>(wcslen(text));
            return length == 0 ? 0 : (length * GlyphAdvance - 1) * scale;
        }

        void FillRect(BYTE* luma, UINT32 width, UINT32 height, UINT32 x, UINT32 y, UINT32 w, UINT32 h, BYTE value) noexcept
        {
            const UINT32 x1 = std::min(width, x + w);
            const UINT32 y1 = std::min(height, y + h);
            for (UINT32 row = y; row < y1; ++row)
            {
                if (x < x1)
                {
                    memset(luma + SIZE_T{ row } * width + x, value, x1 - x);
                }
            }
        }

        // Rysuje tekst wyśrodkowany w poziomie, z górną krawędzią w wierszu top.
        void DrawText(BYTE* luma, UINT32 width, UINT32 height, const wchar_t* text, UINT32 top, UINT32 scale, BYTE value) noexcept
        {
            const UINT32 textWidth = TextWidth(text, scale);
            UINT32 x = textWidth < width ? (width - textWidth) / 2 : 0;
            for (const wchar_t* p = text; *p != L'\0'; ++p, x += GlyphAdvance * scale)
            {
                const Glyph* glyph = FindGlyph(*p);
                if (glyph == nullptr)
                {
                    continue;
                }
                for (UINT32 row = 0; row < GlyphHeight; ++row)
                {
                    for (UINT32 column = 0; column < GlyphWidth; ++column)
                    {
                        if ((glyph->Rows[row] >> (GlyphWidth - 1 - column)) & 1u)
                        {
                            FillRect(luma, width, height, x + column * scale, top + row * scale, scale, scale, value);
                        }
                    }
                }
            }
        }
    }

    void RenderNoSignalFrame(UINT32 width, UINT32 height, std::vector<BYTE>& destination)
    {
        const SIZE_T lumaBytes = SIZE_T{ width } * height;
        destination.resize(lumaBytes + lumaBytes / 2);
        BYTE* luma = destination.data();
        BYTE* chroma = luma + lumaBytes;

        memset(luma, NoSignalBackgroundLuma, lumaBytes);
        memset(chroma, 128, lumaBytes / 2);

        const wchar_t* title = L"PHONECAM";
        const wchar_t* subtitle = L"BRAK SYGNA\x0141U";

        const UINT32 titleScale = std::max<UINT32>(2, height / 90);
        const UINT32 subtitleScale = std::max<UINT32>(1, height / 200);
        const UINT32 titleHeight = GlyphHeight * titleScale;
        const UINT32 subtitleHeight = GlyphHeight * subtitleScale;
        const UINT32 gap = titleScale * 3;
        const UINT32 accentHeight = std::max<UINT32>(2, height / 270) & ~1u;
        const UINT32 blockHeight = titleHeight + gap + accentHeight + gap + subtitleHeight;
        const UINT32 top = height > blockHeight ? (height - blockHeight) / 2 : 0;

        DrawText(luma, width, height, title, top, titleScale, 200);

        // Turkusowa linia akcentu pod nazwą (BT.709 limited: Y=124, U=144, V=58).
        const UINT32 accentWidth = (TextWidth(title, titleScale) & ~1u);
        const UINT32 accentX = (accentWidth < width ? (width - accentWidth) / 2 : 0) & ~1u;
        const UINT32 accentY = (top + titleHeight + gap) & ~1u;
        FillRect(luma, width, height, accentX, accentY, accentWidth, accentHeight, 124);
        for (UINT32 row = accentY / 2; row < std::min(height / 2, (accentY + accentHeight) / 2); ++row)
        {
            BYTE* uv = chroma + SIZE_T{ row } * width + accentX;
            for (UINT32 column = 0; column + 1 < accentWidth && accentX + column + 1 < width; column += 2)
            {
                uv[column] = 144;
                uv[column + 1] = 58;
            }
        }

        DrawText(luma, width, height, subtitle, accentY + accentHeight + gap, subtitleScale, 150);
    }
}
