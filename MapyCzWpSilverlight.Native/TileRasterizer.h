#pragma once

#include "pch.h"

namespace MapRender { namespace Native
{
    /// <summary>
    /// GPU map-tile rasteriser for the Silverlight build: the native counterpart of the WinRT app's D2DDeviceHost + D2DTileSink (SharpDX 2.6.3 has no Direct2D).
    /// It owns its OWN D3D11 device (never the surface's - tiles are drawn on worker threads), one offscreen render target + staging texture sized for the biggest
    /// tile, and a Direct2D 1.1 device context on them. Managed code (the Silverlight D2DTileSink) passes flat arrays of points; the caller serialises access
    /// (one tile at a time - a single-threaded D2D factory), exactly like the WinRT version's Gate.
    /// </summary>
    public ref class TileRasterizer sealed
    {
    public:
        /// <summary>Creates the device and target for tiles of up to bufSize x bufSize pixels. Throws when D3D11/D2D are not available (the caller then falls back to the CPU rasteriser).</summary>
        TileRasterizer(int bufSize);
        virtual ~TileRasterizer();

        property Platform::String^ FeatureLevel { Platform::String^ get(); }
        property int BufSize { int get() { return m_bufSize; } }

        /// <summary>Starts a drawing session (D2D BeginDraw). Fill/Stroke need one open.</summary>
        void BeginDraw();
        /// <summary>Ends it (EndDraw); the pixels are then readable.</summary>
        void EndDraw();

        /// <summary>Replaces the whole target with premultiplied B8G8R8A8 pixels (width x height ints) - the CPU buffer being handed back to the GPU. Opens and closes its own session.</summary>
        void Upload(const Platform::Array<int>^ pixels, int width, int height);

        /// <summary>Fills closed contours. points = x,y pairs of all contours one after the other, counts = the number of points of each contour.</summary>
        void FillContours(const Platform::Array<float>^ points, const Platform::Array<int>^ counts, bool evenOdd, uint32 colorArgb, float opacity);

        /// <summary>Strokes open polylines (one figure each, own caps/joins/dash phase) with one DrawGeometry. dash = on/off lengths in pixels, or null for solid.</summary>
        void StrokeLines(const Platform::Array<float>^ points, const Platform::Array<int>^ counts, float width, bool roundCap, bool roundJoin,
            uint32 colorArgb, float opacity, const Platform::Array<float>^ dash);

        /// <summary>Copies a w x h rectangle of the target (top-left x, y) out as premultiplied ARGB ints. Call after EndDraw.</summary>
        Platform::Array<int>^ Readback(int x, int y, int w, int h);

    private:
        struct Impl;
        Impl* m_impl;
        int m_bufSize;
    };
} }
