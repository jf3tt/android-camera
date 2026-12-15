#pragma once
#include <memory>
#include <wil/resource.h>

// Activation attributes shared by the producer and the Frame Server COM source.
inline constexpr GUID CameraPipeId = {0x41060fe3,0xbac2,0x426d,{0x86,0x08,0x24,0x3f,0xee,0xa8,0xf5,0xb7}};
inline constexpr GUID CameraSize = {0xef81ed44,0x2612,0x43fb,{0xb2,0xa0,0x14,0x72,0x4d,0xc4,0x79,0x71}};

class FrameReader
{
public:
    HRESULT Initialize(IMFAttributes* attributes);
    HRESULT Read(IMF2DBuffer* destination);
    void Disconnect() { pipe.reset(); }
    UINT32 width{}, height{};
private:
    wchar_t name[96]{};
    wil::unique_hfile pipe;
    wil::unique_handle event;
    std::unique_ptr<BYTE[]> frame;
    DWORD length{};
};
