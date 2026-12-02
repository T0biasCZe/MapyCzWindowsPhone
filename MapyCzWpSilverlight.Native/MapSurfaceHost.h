#pragma once

#include "pch.h"

namespace MapRender { namespace Native
{
    /// <summary>Called on the DrawingSurface render thread once per frame, between BeginDraw and EndDraw of the surface texture. The three pointers are
    /// ID3D11Device / ID3D11DeviceContext / ID3D11RenderTargetView, each with one reference added for the callee (wrap them in SharpDX objects and dispose them).</summary>
    public delegate void FrameCallback(int64 device, int64 context, int64 renderTargetView, int width, int height);

    /// <summary>Called on the render thread when the surface lets go of its device (Disconnect): managed code must drop every GPU object it created on it.</summary>
    public delegate void SurfaceEvent();

    class SurfaceProvider;

    /// <summary>
    /// Native DrawingSurface content provider for the embeddable map control: owns the D3D11 device and the shared surface texture and calls managed code once per
    /// frame (recipe measured in SILVERLIGHT-DIRECTX.md: the texture must be created SHARED_KEYEDMUTEX | SHARED_NTHANDLE, the size comes from GetTexture).
    /// Silverlight call order per surface: Connect -> PrepareResources / GetTexture per frame -> Disconnect.
    /// </summary>
    public ref class MapSurfaceHost sealed
    {
    public:
        MapSurfaceHost();

        /// <summary>Per-frame drawing callback (render thread).</summary>
        property FrameCallback^ Frame;
        /// <summary>The device is going away (render thread).</summary>
        property SurfaceEvent^ DeviceLost;

        /// <summary>Pass the result to DrawingSurface.SetContentProvider.</summary>
        Windows::Phone::Graphics::Interop::IDrawingSurfaceContentProvider^ CreateContentProvider();

        /// <summary>Asks for another frame after the current one (continuous rendering). Default true; set false for an on-demand map.</summary>
        property bool Continuous;

        /// <summary>Idle throttle: the surface waits this long (ms) after the previous frame before it draws the next one. 0 = as fast as the compositor asks.
        /// Changing it back to 0 wakes a waiting frame within ~10 ms.</summary>
        property int FrameIntervalMs;

        /// <summary>Counters from the render thread, for a status line.</summary>
        Platform::String^ Diagnostics();

    private:
        Microsoft::WRL::ComPtr<SurfaceProvider> m_provider;
    };
} }
