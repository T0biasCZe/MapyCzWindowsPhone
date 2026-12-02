#include "pch.h"
#include "MapSurfaceHost.h"
#include <wrl/module.h>
#include <Windows.Phone.Graphics.Interop.h>
#include <DrawingSurfaceNative.h>
#include <d3d11_1.h>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")

using namespace Microsoft::WRL;

namespace MapRender { namespace Native
{
    class SurfaceProvider : public RuntimeClass<
        RuntimeClassFlags<WinRtClassicComMix>,
        ABI::Windows::Phone::Graphics::Interop::IDrawingSurfaceContentProvider,
        IDrawingSurfaceContentProviderNative>
    {
    public:
        void Configure(MapSurfaceHost^ owner)
        {
            m_owner = owner;
        }

        HRESULT STDMETHODCALLTYPE Connect(_In_ IDrawingSurfaceRuntimeHostNative* host)
        {
            m_host = host;
            m_connects++;
            D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_9_3, D3D_FEATURE_LEVEL_9_1 };
            D3D_FEATURE_LEVEL got;
            m_connectHr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                levels, 2, D3D11_SDK_VERSION, &m_device, &got, &m_context);
            return m_connectHr;
        }

        void STDMETHODCALLTYPE Disconnect()
        {
            m_disconnects++;
            MapSurfaceHost^ owner = m_owner;
            if (owner != nullptr && owner->DeviceLost != nullptr)
            {
                try { owner->DeviceLost(); } catch (Platform::Exception^) { }
            }
            m_sync = nullptr;
            m_rtv = nullptr;
            m_texture = nullptr;
            m_context = nullptr;
            m_device = nullptr;
            m_host = nullptr;
            m_width = 0;
            m_height = 0;
        }

        HRESULT STDMETHODCALLTYPE PrepareResources(_In_ const LARGE_INTEGER*, _Out_ BOOL* contentDirty)
        {
            m_prepares++;
            *contentDirty = TRUE;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetTexture(_In_ const DrawingSurfaceSizeF* size, _Out_ IDrawingSurfaceSynchronizedTextureNative** synchronizedTexture,
            _Out_ DrawingSurfaceRectF* textureSubRectangle)
        {
            m_getTextures++;
            WaitForFrameInterval();
            m_surfaceWidth = size->width;
            m_surfaceHeight = size->height;
            m_lastHr = GetTextureCore(size, synchronizedTexture, textureSubRectangle);
            return m_lastHr;
        }

        Platform::String^ Diagnostics()
        {
            wchar_t line[400];
            swprintf_s(line, L"native: connect %d (hr 0x%08X), prepare %d, getTexture %d (last hr 0x%08X), texture %dx%d (surface %.0fx%.0f), callback %d/%d, disconnect %d",
                m_connects, (unsigned)m_connectHr, m_prepares, m_getTextures, (unsigned)m_lastHr, m_width, m_height, m_surfaceWidth, m_surfaceHeight,
                m_callbacksEntered, m_callbacksReturned, m_disconnects);
            return ref new Platform::String(line);
        }

    private:
        // Idle throttle: waits (in short slices, so activity wakes it) until FrameIntervalMs have passed since the last frame ended.
        void WaitForFrameInterval()
        {
            MapSurfaceHost^ owner = m_owner;
            if (owner == nullptr) return;
            for (;;)
            {
                int interval = owner->FrameIntervalMs;
                if (interval <= 0 || m_lastFrameTick == 0) break;
                ULONGLONG elapsed = GetTickCount64() - m_lastFrameTick;
                if (elapsed >= static_cast<ULONGLONG>(interval)) break;
                Sleep(10);
            }
        }

        HRESULT GetTextureCore(const DrawingSurfaceSizeF* size, IDrawingSurfaceSynchronizedTextureNative** synchronizedTexture, DrawingSurfaceRectF* textureSubRectangle)
        {
            if (!m_device || !m_host) return E_FAIL;

            int wanted = static_cast<int>(size->width);
            int wantedH = static_cast<int>(size->height);
            if (m_sync && wanted > 0 && wantedH > 0 && (wanted != m_width || wantedH != m_height))
            {
                // The surface was resized: the texture is rebuilt at the new size.
                m_sync = nullptr;
                m_rtv = nullptr;
                m_texture = nullptr;
            }

            if (!m_sync)
            {
                // The page may have asked before layout (0 x 0): then wait for a real size.
                if (wanted <= 0 || wantedH <= 0) return E_FAIL;
                m_width = wanted;
                m_height = wantedH;

                D3D11_TEXTURE2D_DESC desc = {};
                desc.Width = m_width;
                desc.Height = m_height;
                desc.MipLevels = 1;
                desc.ArraySize = 1;
                desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                desc.SampleDesc.Count = 1;
                desc.Usage = D3D11_USAGE_DEFAULT;
                desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
                // The compositor opens the texture from its own device: CreateSynchronizedTexture rejects it (E_INVALIDARG) unless shared.
                desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX | D3D11_RESOURCE_MISC_SHARED_NTHANDLE;
                HRESULT hr = m_device->CreateTexture2D(&desc, nullptr, &m_texture);
                if (SUCCEEDED(hr)) hr = m_device->CreateRenderTargetView(m_texture.Get(), nullptr, &m_rtv);
                if (SUCCEEDED(hr)) hr = m_host->CreateSynchronizedTexture(m_texture.Get(), &m_sync);
                if (FAILED(hr)) return hr;
            }

            textureSubRectangle->left = 0.0f;
            textureSubRectangle->top = 0.0f;
            textureSubRectangle->right = static_cast<FLOAT>(m_width);
            textureSubRectangle->bottom = static_cast<FLOAT>(m_height);
            *synchronizedTexture = nullptr;
            HRESULT hr = m_sync.CopyTo(synchronizedTexture);
            if (SUCCEEDED(hr))
            {
                hr = m_sync->BeginDraw();
                if (SUCCEEDED(hr))
                {
                    MapSurfaceHost^ owner = m_owner;
                    FrameCallback^ callback = owner != nullptr ? owner->Frame : nullptr;
                    if (callback != nullptr)
                    {
                        // The managed side owns these references and disposes them.
                        m_device.Get()->AddRef();
                        m_context.Get()->AddRef();
                        m_rtv.Get()->AddRef();
                        m_callbacksEntered++;
                        try
                        {
                            callback(reinterpret_cast<int64>(m_device.Get()), reinterpret_cast<int64>(m_context.Get()), reinterpret_cast<int64>(m_rtv.Get()), m_width, m_height);
                        }
                        catch (Platform::Exception^) { }
                        m_callbacksReturned++;
                    }

                    if (owner == nullptr || owner->Continuous) m_host->RequestAdditionalFrame();
                    m_sync->EndDraw();
                    m_lastFrameTick = GetTickCount64();
                }
            }
            return hr;
        }

        MapSurfaceHost^ m_owner;
        ULONGLONG m_lastFrameTick = 0;
        int m_width = 0;
        int m_height = 0;
        volatile int m_connects = 0;
        volatile int m_disconnects = 0;
        volatile int m_prepares = 0;
        volatile int m_getTextures = 0;
        volatile int m_callbacksEntered = 0;
        volatile int m_callbacksReturned = 0;
        volatile HRESULT m_connectHr = S_OK;
        volatile HRESULT m_lastHr = S_OK;
        float m_surfaceWidth = 0;
        float m_surfaceHeight = 0;
        ComPtr<IDrawingSurfaceRuntimeHostNative> m_host;
        ComPtr<IDrawingSurfaceSynchronizedTextureNative> m_sync;
        ComPtr<ID3D11Device> m_device;
        ComPtr<ID3D11DeviceContext> m_context;
        ComPtr<ID3D11Texture2D> m_texture;
        ComPtr<ID3D11RenderTargetView> m_rtv;
    };

    MapSurfaceHost::MapSurfaceHost()
    {
        Continuous = true;
    }

    Windows::Phone::Graphics::Interop::IDrawingSurfaceContentProvider^ MapSurfaceHost::CreateContentProvider()
    {
        if (m_provider == nullptr) m_provider = Make<SurfaceProvider>();
        m_provider->Configure(this);
        return reinterpret_cast<Windows::Phone::Graphics::Interop::IDrawingSurfaceContentProvider^>(m_provider.Get());
    }

    Platform::String^ MapSurfaceHost::Diagnostics()
    {
        return m_provider == nullptr ? L"native: no content provider yet" : m_provider->Diagnostics();
    }
} }
