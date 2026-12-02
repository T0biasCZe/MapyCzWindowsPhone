#include "pch.h"
#include "TileRasterizer.h"
#include <d3d11_1.h>
#include <d2d1_1.h>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "d2d1.lib")
#pragma comment(lib, "dxgi.lib")

using namespace Microsoft::WRL;

namespace MapRender { namespace Native
{
    static void Check(HRESULT hr)
    {
        if (FAILED(hr)) throw ref new Platform::COMException(hr);
    }

    struct TileRasterizer::Impl
    {
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        ComPtr<ID3D11Texture2D> target;
        ComPtr<ID3D11Texture2D> staging;
        ComPtr<ID2D1Factory1> factory;
        ComPtr<ID2D1Device> d2dDevice;
        ComPtr<ID2D1DeviceContext> dc;
        ComPtr<ID2D1Bitmap1> targetBitmap;
        ComPtr<ID2D1SolidColorBrush> brush;
        std::map<std::string, ComPtr<ID2D1StrokeStyle>> strokeStyles;
        D3D_FEATURE_LEVEL level;
        bool drawing;
    };

    TileRasterizer::TileRasterizer(int bufSize) : m_bufSize(bufSize)
    {
        m_impl = new Impl();
        m_impl->drawing = false;
        try
        {
            D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_9_3, D3D_FEATURE_LEVEL_9_1 };
            Check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 2, D3D11_SDK_VERSION,
                &m_impl->device, &m_impl->level, &m_impl->context));

            D3D11_TEXTURE2D_DESC desc = {};
            desc.Width = bufSize;
            desc.Height = bufSize;
            desc.MipLevels = 1;
            desc.ArraySize = 1;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.SampleDesc.Count = 1;
            desc.Usage = D3D11_USAGE_DEFAULT;
            desc.BindFlags = D3D11_BIND_RENDER_TARGET;
            Check(m_impl->device->CreateTexture2D(&desc, nullptr, &m_impl->target));
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            Check(m_impl->device->CreateTexture2D(&desc, nullptr, &m_impl->staging));

            D2D1_FACTORY_OPTIONS options = {};
            Check(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, __uuidof(ID2D1Factory1), &options, reinterpret_cast<void**>(m_impl->factory.GetAddressOf())));
            ComPtr<IDXGIDevice> dxgiDevice;
            Check(m_impl->device.As(&dxgiDevice));
            Check(m_impl->factory->CreateDevice(dxgiDevice.Get(), &m_impl->d2dDevice));
            Check(m_impl->d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &m_impl->dc));

            ComPtr<IDXGISurface> surface;
            Check(m_impl->target.As(&surface));
            D2D1_BITMAP_PROPERTIES1 bp = D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96.0f, 96.0f);
            Check(m_impl->dc->CreateBitmapFromDxgiSurface(surface.Get(), &bp, &m_impl->targetBitmap));
            m_impl->dc->SetTarget(m_impl->targetBitmap.Get());
            Check(m_impl->dc->CreateSolidColorBrush(D2D1::ColorF(0, 0, 0, 1), &m_impl->brush));
        }
        catch (...)
        {
            delete m_impl;
            m_impl = nullptr;
            throw;
        }
    }

    TileRasterizer::~TileRasterizer()
    {
        if (m_impl != nullptr)
        {
            if (m_impl->drawing && m_impl->dc) m_impl->dc->EndDraw();
            if (m_impl->dc) m_impl->dc->SetTarget(nullptr);
            delete m_impl;
            m_impl = nullptr;
        }
    }

    Platform::String^ TileRasterizer::FeatureLevel::get()
    {
        switch (m_impl->level)
        {
        case D3D_FEATURE_LEVEL_9_1: return L"Level_9_1";
        case D3D_FEATURE_LEVEL_9_2: return L"Level_9_2";
        case D3D_FEATURE_LEVEL_9_3: return L"Level_9_3";
        default: return L"Level_other";
        }
    }

    void TileRasterizer::BeginDraw()
    {
        if (m_impl->drawing) return;
        m_impl->dc->BeginDraw();
        m_impl->drawing = true;
    }

    void TileRasterizer::EndDraw()
    {
        if (!m_impl->drawing) return;
        m_impl->drawing = false;
        Check(m_impl->dc->EndDraw());
    }

    void TileRasterizer::Upload(const Platform::Array<int>^ pixels, int width, int height)
    {
        ComPtr<ID2D1Bitmap1> bitmap;
        D2D1_BITMAP_PROPERTIES1 bp = D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE, D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96.0f, 96.0f);
        Check(m_impl->dc->CreateBitmap(D2D1::SizeU(width, height), pixels->Data, width * 4, &bp, &bitmap));
        bool wasDrawing = m_impl->drawing;
        if (!wasDrawing) BeginDraw();
        m_impl->dc->DrawBitmap(bitmap.Get(), D2D1::RectF(0, 0, static_cast<float>(width), static_cast<float>(height)), 1.0f, D2D1_INTERPOLATION_MODE_NEAREST_NEIGHBOR);
        if (!wasDrawing) EndDraw();
    }

    static void SetBrush(ID2D1SolidColorBrush* brush, uint32 argb, float opacity)
    {
        float a = ((argb >> 24) & 255) / 255.0f * opacity;
        float r = ((argb >> 16) & 255) / 255.0f;
        float g = ((argb >> 8) & 255) / 255.0f;
        float b = (argb & 255) / 255.0f;
        brush->SetColor(D2D1::ColorF(r, g, b, a));
    }

    void TileRasterizer::FillContours(const Platform::Array<float>^ points, const Platform::Array<int>^ counts, bool evenOdd, uint32 colorArgb, float opacity)
    {
        ComPtr<ID2D1PathGeometry> geometry;
        Check(m_impl->factory->CreatePathGeometry(&geometry));
        ComPtr<ID2D1GeometrySink> sink;
        Check(geometry->Open(&sink));
        sink->SetFillMode(evenOdd ? D2D1_FILL_MODE_ALTERNATE : D2D1_FILL_MODE_WINDING);
        const float* p = points->Data;
        const int* cnt = counts->Data;
        unsigned nc = counts->Length;
        for (unsigned c = 0; c < nc; c++)
        {
            int n = cnt[c];
            if (n >= 3)
            {
                sink->BeginFigure(D2D1::Point2F(p[0], p[1]), D2D1_FIGURE_BEGIN_FILLED);
                sink->AddLines(reinterpret_cast<const D2D1_POINT_2F*>(p + 2), static_cast<UINT32>(n - 1));
                sink->EndFigure(D2D1_FIGURE_END_CLOSED);
            }
            p += 2 * n;
        }
        Check(sink->Close());
        SetBrush(m_impl->brush.Get(), colorArgb, opacity);
        m_impl->dc->FillGeometry(geometry.Get(), m_impl->brush.Get());
    }

    void TileRasterizer::StrokeLines(const Platform::Array<float>^ points, const Platform::Array<int>^ counts, float width, bool roundCap, bool roundJoin,
        uint32 colorArgb, float opacity, const Platform::Array<float>^ dash)
    {
        if (width <= 0.0f) return;

        // Stroke styles carry their dash array (in multiples of the stroke width), so one is cached per cap/join/width/dash combination.
        char key[256];
        int len = _snprintf_s(key, sizeof(key), _TRUNCATE, "%d%d|%.3f|", roundCap ? 1 : 0, roundJoin ? 1 : 0, width);
        const float* dd = dash != nullptr ? dash->Data : nullptr;
        unsigned dn = dash != nullptr ? dash->Length : 0;
        bool dashed = dn > 0;
        for (unsigned i = 0; i < dn && len > 0 && len < 230; i++)
        {
            double v = dd[i];
            len += _snprintf_s(key + len, sizeof(key) - len, _TRUNCATE, "%.3f,", v);
        }
        std::string k(key);
        ComPtr<ID2D1StrokeStyle> style;
        auto it = m_impl->strokeStyles.find(k);
        if (it != m_impl->strokeStyles.end()) style = it->second;
        else
        {
            D2D1_CAP_STYLE cap = roundCap ? D2D1_CAP_STYLE_ROUND : D2D1_CAP_STYLE_FLAT;
            D2D1_STROKE_STYLE_PROPERTIES props = D2D1::StrokeStyleProperties(cap, cap, cap, roundJoin ? D2D1_LINE_JOIN_ROUND : D2D1_LINE_JOIN_MITER, 10.0f,
                dashed ? D2D1_DASH_STYLE_CUSTOM : D2D1_DASH_STYLE_SOLID, 0.0f);
            if (dashed)
            {
                std::vector<float> d(dn);
                for (unsigned i = 0; i < dn; i++) d[i] = dd[i] / width;
                Check(m_impl->factory->CreateStrokeStyle(props, d.data(), static_cast<UINT32>(d.size()), &style));
            }
            else Check(m_impl->factory->CreateStrokeStyle(props, nullptr, 0, &style));
            m_impl->strokeStyles[k] = style;
        }

        ComPtr<ID2D1PathGeometry> geometry;
        Check(m_impl->factory->CreatePathGeometry(&geometry));
        ComPtr<ID2D1GeometrySink> sink;
        Check(geometry->Open(&sink));
        const float* p = points->Data;
        const int* cnt = counts->Data;
        unsigned nc = counts->Length;
        for (unsigned c = 0; c < nc; c++)
        {
            int n = cnt[c];
            if (n >= 2)
            {
                sink->BeginFigure(D2D1::Point2F(p[0], p[1]), D2D1_FIGURE_BEGIN_HOLLOW);
                sink->AddLines(reinterpret_cast<const D2D1_POINT_2F*>(p + 2), static_cast<UINT32>(n - 1));
                sink->EndFigure(D2D1_FIGURE_END_OPEN);
            }
            p += 2 * n;
        }
        Check(sink->Close());
        SetBrush(m_impl->brush.Get(), colorArgb, opacity);
        m_impl->dc->DrawGeometry(geometry.Get(), m_impl->brush.Get(), width, style.Get());
    }

    Platform::Array<int>^ TileRasterizer::Readback(int x, int y, int w, int h)
    {
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > m_bufSize || y + h > m_bufSize) throw ref new Platform::InvalidArgumentException();
        m_impl->context->CopyResource(m_impl->staging.Get(), m_impl->target.Get());
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(m_impl->context->Map(m_impl->staging.Get(), 0, D3D11_MAP_READ, 0, &mapped));
        auto result = ref new Platform::Array<int>(static_cast<unsigned>(w) * static_cast<unsigned>(h));
        const unsigned char* src = static_cast<const unsigned char*>(mapped.pData) + static_cast<size_t>(y) * mapped.RowPitch + static_cast<size_t>(x) * 4;
        for (int row = 0; row < h; row++)
        {
            memcpy(result->Data + static_cast<size_t>(row) * w, src, static_cast<size_t>(w) * 4);
            src += mapped.RowPitch;
        }
        m_impl->context->Unmap(m_impl->staging.Get(), 0);
        return result;
    }
} }
