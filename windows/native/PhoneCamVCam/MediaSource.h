// Źródło mediów dla wirtualnej kamery (Frame Server Custom Media Source).
// Jeden strumień wideo (MediaStream). Źródło jest "live": nie ma czasu trwania ani seek.
#pragma once

#include "Common.h"
#include "MediaStream.h"

namespace phonecam
{
    class MediaSource final
        : public Microsoft::WRL::RuntimeClass<
              Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>,
              Microsoft::WRL::FtmBase,
              Microsoft::WRL::ChainInterfaces<IMFMediaSourceEx, IMFMediaSource, IMFMediaEventGenerator>,
              IMFGetService,
              IKsControl,
              IMFSampleAllocatorControl>,
          private ModuleObject
    {
    public:
        HRESULT RuntimeClassInitialize();
        ~MediaSource();

        // IMFMediaEventGenerator
        IFACEMETHODIMP GetEvent(DWORD flags, IMFMediaEvent** event) override;
        IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) override;
        IFACEMETHODIMP EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) override;
        IFACEMETHODIMP QueueEvent(MediaEventType type, REFGUID extendedType, HRESULT status, const PROPVARIANT* eventValue) override;

        // IMFMediaSource
        IFACEMETHODIMP GetCharacteristics(DWORD* characteristics) override;
        IFACEMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor** descriptor) override;
        IFACEMETHODIMP Start(IMFPresentationDescriptor* descriptor, const GUID* timeFormat, const PROPVARIANT* startPosition) override;
        IFACEMETHODIMP Stop() override;
        IFACEMETHODIMP Pause() override;
        IFACEMETHODIMP Shutdown() override;

        // IMFMediaSourceEx
        IFACEMETHODIMP GetSourceAttributes(IMFAttributes** attributes) override;
        IFACEMETHODIMP GetStreamAttributes(DWORD streamIdentifier, IMFAttributes** attributes) override;
        IFACEMETHODIMP SetD3DManager(IUnknown* manager) override;

        // IMFGetService
        IFACEMETHODIMP GetService(REFGUID service, REFIID riid, LPVOID* object) override;

        // IKsControl – brak własnych właściwości KS (sterowanie idzie przez aplikację PhoneCam).
        IFACEMETHODIMP KsProperty(PKSPROPERTY property, ULONG propertyLength, LPVOID propertyData,
                                             ULONG dataLength, ULONG* bytesReturned) override;
        IFACEMETHODIMP KsMethod(PKSMETHOD method, ULONG methodLength, LPVOID methodData,
                                           ULONG dataLength, ULONG* bytesReturned) override;
        IFACEMETHODIMP KsEvent(PKSEVENT event, ULONG eventLength, LPVOID eventData,
                                          ULONG dataLength, ULONG* bytesReturned) override;

        // IMFSampleAllocatorControl
        IFACEMETHODIMP SetDefaultAllocator(DWORD outputStreamId, IUnknown* allocator) override;
        IFACEMETHODIMP GetAllocatorUsage(DWORD outputStreamId, DWORD* inputStreamId, MFSampleAllocatorUsage* usage) override;

    private:
        enum class State
        {
            Stopped,
            Started,
            Paused,
            Shutdown,
        };

        HRESULT CheckShutdown() const noexcept { return m_state == State::Shutdown ? MF_E_SHUTDOWN : S_OK; }
        static HRESULT CreateNv12Type(UINT32 width, UINT32 height, IMFMediaType** mediaType);
        static HRESULT ValidateMediaType(IMFMediaType* mediaType);
        HRESULT CreateSourceAttributes();

        std::mutex m_lock;
        State m_state = State::Stopped;
        ComPtr<IMFMediaEventQueue> m_queue;
        ComPtr<IMFAttributes> m_attributes;
        ComPtr<IMFPresentationDescriptor> m_descriptor;
        ComPtr<MediaStream> m_stream;
        ComPtr<IUnknown> m_d3dManager;
        ComPtr<IUnknown> m_defaultAllocator;
    };
}
