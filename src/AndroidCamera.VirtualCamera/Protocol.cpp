#include "pch.h"

HRESULT FrameReader::Initialize(IMFAttributes* attributes)
{
    GUID id{};
    RETURN_IF_FAILED(attributes->GetGUID(CameraPipeId, &id));
    RETURN_IF_FAILED(MFGetAttributeSize(attributes, CameraSize, &width, &height));
    RETURN_HR_IF(E_INVALIDARG, !(width == 1280 && height == 720) && !(width == 1920 && height == 1080));
    wchar_t guid[40]{};
    StringFromGUID2(id, guid, ARRAYSIZE(guid));
    swprintf_s(name, L"\\\\.\\pipe\\AndroidCamera-%s", guid);
    length = width * height * 3 / 2;
    frame.reset(new(std::nothrow) BYTE[length]);
    RETURN_IF_NULL_ALLOC(frame);
    event.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    RETURN_LAST_ERROR_IF(!event);
    return S_OK;
}

HRESULT FrameReader::Read(IMF2DBuffer* destination)
{
    if (!pipe)
    {
        pipe.reset(CreateFileW(name, GENERIC_READ, 0, nullptr, OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS, nullptr));
        RETURN_LAST_ERROR_IF(!pipe);
    }
    DWORD received = 0;
    auto deadline = GetTickCount64() + 1500;
    while (received < length)
    {
        OVERLAPPED op{};
        op.hEvent = event.get();
        ResetEvent(op.hEvent);
        DWORD count = 0;
        if (!ReadFile(pipe.get(), frame.get() + received, length - received, &count, &op))
        {
            auto error = GetLastError();
            if (error == ERROR_IO_PENDING)
            {
                auto now = GetTickCount64();
                DWORD wait = now >= deadline ? 0 : static_cast<DWORD>(deadline - now);
                if (WaitForSingleObject(op.hEvent, wait) != WAIT_OBJECT_0)
                    CancelIoEx(pipe.get(), &op);
                if (GetOverlappedResult(pipe.get(), &op, &count, TRUE))
                    error = ERROR_SUCCESS;
                else
                    error = GetLastError();
            }
            if (error != ERROR_SUCCESS)
            {
                Disconnect();
                return HRESULT_FROM_WIN32(error);
            }
        }
        if (!count)
        {
            Disconnect();
            return HRESULT_FROM_WIN32(ERROR_BROKEN_PIPE);
        }
        received += count;
    }
    return destination->ContiguousCopyFrom(frame.get(), length);
}

extern "C" __declspec(dllexport) HRESULT CameraOpen(GUID pipeId, UINT32 width, UINT32 height, IMFVirtualCamera** result)
{
    *result = nullptr;
    RETURN_IF_FAILED(MFStartup(MF_VERSION));
    auto shutdown = wil::scope_exit([] { MFShutdown(); });
    wil::com_ptr_nothrow<IMFVirtualCamera> camera;
    RETURN_IF_FAILED(MFCreateVirtualCamera(MFVirtualCameraType_SoftwareCameraSource, MFVirtualCameraLifetime_Session,
        MFVirtualCameraAccess_CurrentUser, L"Android USB Camera", L"{CE5284AF-13F1-45AC-B1BD-57883B5CED8A}",
        nullptr, 0, &camera));
    RETURN_IF_FAILED(camera->SetGUID(CameraPipeId, pipeId));
    RETURN_IF_FAILED(MFSetAttributeSize(camera.get(), CameraSize, width, height));
    RETURN_IF_FAILED(camera->Start(nullptr));
    *result = camera.detach();
    shutdown.release();
    return S_OK;
}

extern "C" __declspec(dllexport) void CameraClose(IMFVirtualCamera* camera)
{
    camera->Stop();
    camera->Shutdown();
    camera->Release();
    MFShutdown();
}
