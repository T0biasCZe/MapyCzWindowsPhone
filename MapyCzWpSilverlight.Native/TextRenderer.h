#pragma once

#include "pch.h"

namespace MapRender { namespace Native
{
    /// <summary>One rasterised glyph: 8-bit coverage (ClearType 3x1 averaged to grayscale), bearings in pen-origin space (BearingY positive = up) and the advance.</summary>
    public ref class GlyphResult sealed
    {
    public:
        property int Width;
        property int Height;
        property float BearingX;
        property float BearingY;
        property float Advance;
        property Platform::Array<uint8>^ Coverage;
    };

    /// <summary>A rendered text label: premultiplied B8G8R8A8 pixels as ints (0xAARRGGBB), Width x Height.</summary>
    public ref class TextBitmap sealed
    {
    public:
        property int Width;
        property int Height;
        property Platform::Array<int>^ Pixels;
    };

    /// <summary>
    /// DirectWrite / Direct2D text for the Silverlight build (SharpDX 2.6.3 has neither): per-glyph coverage masks for the curved street/place labels
    /// (DirectWriteGlyphRasterizer on the WinRT side) and ready-made label bitmaps with a white halo (LabelTextureFactory). Thread-safe: glyph calls use the shared
    /// DirectWrite factory, label drawing is serialised internally on one offscreen Direct2D target.
    /// </summary>
    public ref class TextRenderer sealed
    {
    public:
        TextRenderer();
        virtual ~TextRenderer();

        /// <summary>Registers a font under a name from a .ttf file (package path). Returns false when the file cannot be opened; the name then falls back to the
        /// system "Segoe WP" (bold / italic taken from the name).</summary>
        bool LoadFace(Platform::String^ name, Platform::String^ path);

        /// <summary>Coverage mask of one character, or null when the font has no glyph / the glyph is blank.</summary>
        GlyphResult^ Rasterize(Platform::String^ faceName, float size, int codepoint);

        /// <summary>Advance width of a character in pixels at the size (0 when the font has no glyph).</summary>
        float MeasureAdvance(Platform::String^ faceName, float size, int codepoint);

        /// <summary>A peak label: the title (may be empty) over the altitude, system "Segoe WP", white halo, transparent strip at the bottom. Premultiplied pixels.</summary>
        TextBitmap^ RenderLabel(Platform::String^ title, Platform::String^ altitude, float titleSizePx, float altitudeSizePx);

        /// <summary>One line of text with a white halo (map place names). Premultiplied pixels.</summary>
        TextBitmap^ RenderSingleLine(Platform::String^ text, float sizePx);

    private:
        struct Impl;
        Impl* m_impl;
    };
} }
