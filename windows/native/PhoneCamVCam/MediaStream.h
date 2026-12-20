// Jedyny strumień wideo źródła PhoneCam: NV12, 1920x1080 lub 1280x720, 30 kl./s.
// Frame Server "ciągnie" próbki przez RequestSample; odpowiadamy natychmiast najświeższą
// klatką z pamięci współdzielonej albo ekranem "brak sygnału" – nigdy nie czekamy na producenta.
#pragma once

#include "Common.h"
#include "SharedFrame.h"

namespace phonecam
{
    class MediaStream final
        : public Microsoft::WRL::RuntimeClass<
              Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>,
              Microsoft::WRL::FtmBase,
              Microsoft::WRL::ChainInterfaces<IMFMediaStream2, IMFMediaStream, IMFMediaEventGenerator>,
              IKsControl>,
          private ModuleObject
    {
    public:
        static constexpr DWORD StreamId = 0;

        HRESULT RuntimeClassInitialize(IMFMediaSource* source, IMFMediaType** mediaTypes, DWORD mediaTypeCount);

        // IMFMediaEventGenerator
        IFACEMETHODIMP GetEvent(DWORD flags, IMFMediaEvent** event) override;
        IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) override;
        IFACEMETHODIMP EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) override;
        IFACEMETHODIMP QueueEvent(MediaEventType type, REFGUID extendedType, HRESULT status, const PROPVARIANT* eventValue) override;

        // IMFMediaStream
        IFACEMETHODIMP GetMediaSource(IMFMediaSource** source) override;
        IFACEMETHODIMP GetStreamDescriptor(IMFStreamDescriptor** descriptor) override;
        IFACEMETHODIMP RequestSample(IUnknown* token) override;

        // IMFMediaStream2
        IFACEMETHODIMP SetStreamState(MF_STREAM_STATE state) override;
        IFACEMETHODIMP GetStreamState(MF_STREAM_STATE* state) override;

        // IKsControl – strumień nie obsługuje żadnych właściwości KS.
        IFACEMETHODIMP KsProperty(PKSPROPERTY property, ULONG propertyLength, LPVOID propertyData,
                                             ULONG dataLength, ULONG* bytesReturned) override;
        IFACEMETHODIMP KsMethod(PKSMETHOD method, ULONG methodLength, LPVOID methodData,
                                           ULONG dataLength, ULONG* bytesReturned) override;
        IFACEMETHODIMP KsEvent(PKSEVENT event, ULONG eventLength, LPVOID eventData,
                                          ULONG dataLength, ULONG* bytesReturned) override;

        // Wywoływane przez MediaSource (pod jego blokadą).
        HRESULT Start(IMFMediaType* mediaType, const PROPVARIANT& startTime);
        HRESULT Stop();
        HRESULT Pause();
        void Shutdown();
        bool IsActive();
        IMFAttributes* Attributes() const noexcept { return m_attributes.Get(); }
        IMFStreamDescriptor* Descriptor() const noexcept { return m_descriptor.Get(); }

    private:
        HRESULT CheckShutdown() const noexcept { return m_shutdown ? MF_E_SHUTDOWN : S_OK; }
        HRESULT ApplyMediaTypeLocked(IMFMediaType* mediaType);
        HRESULT CreateSample(ComPtr<IMFSample>& sample);
        HRESULT FillSample(IMFSample* sample, const BYTE* frame);
        void BeginStreamingLocked();

        std::mutex m_lock;
        bool m_shutdown = false;
        MF_STREAM_STATE m_state = MF_STREAM_STATE_STOPPED;

        ComPtr<IMFMediaEventQueue> m_queue;
        ComPtr<IMFStreamDescriptor> m_descriptor;
        ComPtr<IMFAttributes> m_attributes;
        // Słaba referencja do źródła (bez AddRef), żeby nie było cyklu źródło <-> strumień.
        // Źródło zeruje ją przez Shutdown() – także w swoim destruktorze.
        IMFMediaSource* m_source = nullptr;
        ComPtr<IMFVideoSampleAllocatorEx> m_allocator;
        ComPtr<IMFMediaType> m_currentType;

        UINT32 m_width = 0;
        UINT32 m_height = 0;
        SharedFrameConsumer m_consumer;
        std::vector<BYTE> m_frame;      // ostatnia klatka z aplikacji
        std::vector<BYTE> m_noSignal;   // gotowy ekran "brak sygnału" dla bieżącego rozmiaru
    };
}
