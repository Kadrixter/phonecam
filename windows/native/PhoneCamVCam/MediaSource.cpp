#include "MediaSource.h"

namespace phonecam
{
    namespace
    {
        // Obsługiwane rozmiary (wszystkie 30 kl./s, NV12). Pierwszy jest domyślny.
        struct FrameSize
        {
            UINT32 Width;
            UINT32 Height;
        };
        constexpr FrameSize SupportedSizes[] = { { 1920, 1080 }, { 1280, 720 } };
    }

    HRESULT MediaSource::RuntimeClassInitialize()
    {
        PC_RETURN_IF_FAILED(MFCreateEventQueue(&m_queue));
        PC_RETURN_IF_FAILED(CreateSourceAttributes());

        ComPtr<IMFMediaType> mediaTypes[ARRAYSIZE(SupportedSizes)];
        IMFMediaType* rawTypes[ARRAYSIZE(SupportedSizes)] = {};
        for (size_t i = 0; i < ARRAYSIZE(SupportedSizes); ++i)
        {
            PC_RETURN_IF_FAILED(CreateNv12Type(SupportedSizes[i].Width, SupportedSizes[i].Height, &mediaTypes[i]));
            rawTypes[i] = mediaTypes[i].Get();
        }

        PC_RETURN_IF_FAILED(Microsoft::WRL::MakeAndInitialize<MediaStream>(
            &m_stream, static_cast<IMFMediaSource*>(this), rawTypes, static_cast<DWORD>(ARRAYSIZE(rawTypes))));

        IMFStreamDescriptor* streamDescriptors[] = { m_stream->Descriptor() };
        HRESULT hr = MFCreatePresentationDescriptor(1, streamDescriptors, &m_descriptor);
        if (SUCCEEDED(hr))
        {
            hr = m_descriptor->SelectStream(0);
        }
        return hr;
    }

    MediaSource::~MediaSource()
    {
        // Gdy klient zwolnił źródło bez Shutdown(), strumień nie może dalej wskazywać na nas.
        if (m_stream != nullptr)
        {
            m_stream->Shutdown();
        }
    }

    HRESULT MediaSource::CreateSourceAttributes()
    {
        PC_RETURN_IF_FAILED(MFCreateAttributes(&m_attributes, 4));

        // Profile kamery: aplikacje korzystające z profili (np. Teams/Windows Studio) oczekują
        // co najmniej profilu "Legacy". Filtr "RES==;FRT<=30,1;SUT==" = dowolna rozdzielczość
        // do 30 kl./s, bez ograniczenia podtypu.
        ComPtr<IMFSensorProfileCollection> profiles;
        PC_RETURN_IF_FAILED(MFCreateSensorProfileCollection(&profiles));
        ComPtr<IMFSensorProfile> legacy;
        PC_RETURN_IF_FAILED(MFCreateSensorProfile(KSCAMERAPROFILE_Legacy, 0, nullptr, &legacy));
        PC_RETURN_IF_FAILED(legacy->AddProfileFilter(MediaStream::StreamId, L"((RES==;FRT<=30,1;SUT==))"));
        PC_RETURN_IF_FAILED(profiles->AddProfile(legacy.Get()));
        PC_RETURN_IF_FAILED(m_attributes->SetUnknown(MF_DEVICEMFT_SENSORPROFILE_COLLECTION, profiles.Get()));
        return S_OK;
    }

    HRESULT MediaSource::CreateNv12Type(UINT32 width, UINT32 height, IMFMediaType** mediaType)
    {
        ComPtr<IMFMediaType> type;
        PC_RETURN_IF_FAILED(MFCreateMediaType(&type));
        PC_RETURN_IF_FAILED(type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        PC_RETURN_IF_FAILED(type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12));
        PC_RETURN_IF_FAILED(MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, width, height));
        PC_RETURN_IF_FAILED(MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, FrameRateNumerator, FrameRateDenominator));
        PC_RETURN_IF_FAILED(MFSetAttributeRatio(type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_FIXED_SIZE_SAMPLES, TRUE));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_DEFAULT_STRIDE, width));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_SAMPLE_SIZE, width * height * 3 / 2));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_AVG_BITRATE, width * height * 3 / 2 * 8 * FrameRateNumerator / FrameRateDenominator));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709));
        PC_RETURN_IF_FAILED(type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709));
        *mediaType = type.Detach();
        return S_OK;
    }

    HRESULT MediaSource::ValidateMediaType(IMFMediaType* mediaType)
    {
        GUID subtype = GUID_NULL;
        PC_RETURN_IF_FAILED(mediaType->GetGUID(MF_MT_SUBTYPE, &subtype));
        UINT32 width = 0;
        UINT32 height = 0;
        PC_RETURN_IF_FAILED(MFGetAttributeSize(mediaType, MF_MT_FRAME_SIZE, &width, &height));
        if (subtype != MFVideoFormat_NV12)
        {
            return MF_E_INVALIDMEDIATYPE;
        }
        for (const FrameSize& size : SupportedSizes)
        {
            if (size.Width == width && size.Height == height)
            {
                return S_OK;
            }
        }
        return MF_E_INVALIDMEDIATYPE;
    }

    // ---- IMFMediaEventGenerator -------------------------------------------------------------

    IFACEMETHODIMP MediaSource::GetEvent(DWORD flags, IMFMediaEvent** event)
    {
        ComPtr<IMFMediaEventQueue> queue;
        {
            std::lock_guard lock(m_lock);
            PC_RETURN_IF_FAILED(CheckShutdown());
            queue = m_queue;
        }
        return queue->GetEvent(flags, event);
    }

    IFACEMETHODIMP MediaSource::BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_queue->BeginGetEvent(callback, state);
    }

    IFACEMETHODIMP MediaSource::EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_queue->EndGetEvent(result, event);
    }

    IFACEMETHODIMP MediaSource::QueueEvent(MediaEventType type, REFGUID extendedType, HRESULT status, const PROPVARIANT* eventValue)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_queue->QueueEventParamVar(type, extendedType, status, eventValue);
    }

    // ---- IMFMediaSource ---------------------------------------------------------------------

    IFACEMETHODIMP MediaSource::GetCharacteristics(DWORD* characteristics)
    {
        if (characteristics == nullptr)
        {
            return E_POINTER;
        }
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        *characteristics = MFMEDIASOURCE_IS_LIVE;
        return S_OK;
    }

    IFACEMETHODIMP MediaSource::CreatePresentationDescriptor(IMFPresentationDescriptor** descriptor)
    {
        if (descriptor == nullptr)
        {
            return E_POINTER;
        }
        *descriptor = nullptr;
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_descriptor->Clone(descriptor);
    }

    IFACEMETHODIMP MediaSource::Start(IMFPresentationDescriptor* descriptor, const GUID* timeFormat, const PROPVARIANT* startPosition)
    {
        if (descriptor == nullptr || startPosition == nullptr)
        {
            return E_INVALIDARG;
        }
        if (timeFormat != nullptr && *timeFormat != GUID_NULL)
        {
            return MF_E_UNSUPPORTED_TIME_FORMAT;
        }
        // Źródło na żywo: akceptujemy tylko "od teraz" (VT_EMPTY) albo czas VT_I8 (ignorowany).
        if (startPosition->vt != VT_EMPTY && startPosition->vt != VT_I8)
        {
            return MF_E_UNSUPPORTED_TIME_FORMAT;
        }

        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());

        DWORD streamCount = 0;
        PC_RETURN_IF_FAILED(descriptor->GetStreamDescriptorCount(&streamCount));
        if (streamCount != 1)
        {
            return MF_E_INVALIDREQUEST;
        }

        BOOL selected = FALSE;
        ComPtr<IMFStreamDescriptor> streamDescriptor;
        PC_RETURN_IF_FAILED(descriptor->GetStreamDescriptorByIndex(0, &selected, &streamDescriptor));
        DWORD streamId = 0;
        PC_RETURN_IF_FAILED(streamDescriptor->GetStreamIdentifier(&streamId));
        if (streamId != MediaStream::StreamId)
        {
            return MF_E_INVALIDSTREAMNUMBER;
        }

        PROPVARIANT startTime;
        PropVariantInit(&startTime);
        startTime.vt = VT_I8;
        startTime.hVal.QuadPart = MFGetSystemTime();

        const bool wasActive = m_stream->IsActive();
        if (selected)
        {
            ComPtr<IMFMediaTypeHandler> handler;
            PC_RETURN_IF_FAILED(streamDescriptor->GetMediaTypeHandler(&handler));
            ComPtr<IMFMediaType> mediaType;
            PC_RETURN_IF_FAILED(handler->GetCurrentMediaType(&mediaType));
            PC_RETURN_IF_FAILED(ValidateMediaType(mediaType.Get()));

            // Zgodnie z kontraktem IMFMediaSource::Start: najpierw MENewStream/MEUpdatedStream,
            // potem MEStreamStarted na strumieniu i MESourceStarted na źródle.
            ComPtr<IUnknown> streamUnknown;
            PC_RETURN_IF_FAILED(m_stream.As(&streamUnknown));
            PC_RETURN_IF_FAILED(m_queue->QueueEventParamUnk(wasActive ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK,
                                                            streamUnknown.Get()));
            PC_RETURN_IF_FAILED(m_stream->Start(mediaType.Get(), startTime));
        }
        else if (wasActive)
        {
            PC_RETURN_IF_FAILED(m_stream->Stop());
        }

        m_state = State::Started;
        return m_queue->QueueEventParamVar(MESourceStarted, GUID_NULL, S_OK, &startTime);
    }

    IFACEMETHODIMP MediaSource::Stop()
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        if (m_stream->IsActive())
        {
            PC_RETURN_IF_FAILED(m_stream->Stop());
        }
        m_state = State::Stopped;
        return m_queue->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, nullptr);
    }

    IFACEMETHODIMP MediaSource::Pause()
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        if (m_state != State::Started)
        {
            return MF_E_INVALID_STATE_TRANSITION;
        }
        if (m_stream->IsActive())
        {
            PC_RETURN_IF_FAILED(m_stream->Pause());
        }
        m_state = State::Paused;
        return m_queue->QueueEventParamVar(MESourcePaused, GUID_NULL, S_OK, nullptr);
    }

    IFACEMETHODIMP MediaSource::Shutdown()
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        m_state = State::Shutdown;

        if (m_stream != nullptr)
        {
            m_stream->Shutdown();
        }
        if (m_queue != nullptr)
        {
            m_queue->Shutdown();
        }
        m_stream.Reset();
        m_queue.Reset();
        m_descriptor.Reset();
        m_d3dManager.Reset();
        m_defaultAllocator.Reset();
        return S_OK;
    }

    // ---- IMFMediaSourceEx -------------------------------------------------------------------

    IFACEMETHODIMP MediaSource::GetSourceAttributes(IMFAttributes** attributes)
    {
        if (attributes == nullptr)
        {
            return E_POINTER;
        }
        *attributes = nullptr;
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_attributes.CopyTo(attributes);
    }

    IFACEMETHODIMP MediaSource::GetStreamAttributes(DWORD streamIdentifier, IMFAttributes** attributes)
    {
        if (attributes == nullptr)
        {
            return E_POINTER;
        }
        *attributes = nullptr;
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        if (streamIdentifier != MediaStream::StreamId)
        {
            return MF_E_INVALIDSTREAMNUMBER;
        }
        ComPtr<IMFAttributes> streamAttributes = m_stream->Attributes();
        *attributes = streamAttributes.Detach();
        return S_OK;
    }

    IFACEMETHODIMP MediaSource::SetD3DManager(IUnknown* manager)
    {
        // Próbki są w pamięci systemowej (NV12), więc menedżera D3D tylko przechowujemy.
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        m_d3dManager = manager;
        return S_OK;
    }

    // ---- IMFGetService ----------------------------------------------------------------------

    IFACEMETHODIMP MediaSource::GetService(REFGUID, REFIID, LPVOID* object)
    {
        if (object == nullptr)
        {
            return E_POINTER;
        }
        *object = nullptr;
        return MF_E_UNSUPPORTED_SERVICE;
    }

    // ---- IKsControl -------------------------------------------------------------------------

    IFACEMETHODIMP MediaSource::KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG* bytesReturned)
    {
        if (bytesReturned != nullptr)
        {
            *bytesReturned = 0;
        }
        return KsSetNotFound;
    }

    IFACEMETHODIMP MediaSource::KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG* bytesReturned)
    {
        if (bytesReturned != nullptr)
        {
            *bytesReturned = 0;
        }
        return KsSetNotFound;
    }

    IFACEMETHODIMP MediaSource::KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG* bytesReturned)
    {
        if (bytesReturned != nullptr)
        {
            *bytesReturned = 0;
        }
        return KsSetNotFound;
    }

    // ---- IMFSampleAllocatorControl ----------------------------------------------------------

    IFACEMETHODIMP MediaSource::SetDefaultAllocator(DWORD outputStreamId, IUnknown* allocator)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        if (outputStreamId != MediaStream::StreamId)
        {
            return MF_E_INVALIDSTREAMNUMBER;
        }
        // Używamy własnego alokatora w pamięci systemowej (patrz GetAllocatorUsage).
        m_defaultAllocator = allocator;
        return S_OK;
    }

    IFACEMETHODIMP MediaSource::GetAllocatorUsage(DWORD outputStreamId, DWORD* inputStreamId, MFSampleAllocatorUsage* usage)
    {
        if (inputStreamId == nullptr || usage == nullptr)
        {
            return E_POINTER;
        }
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        if (outputStreamId != MediaStream::StreamId)
        {
            return MF_E_INVALIDSTREAMNUMBER;
        }
        *inputStreamId = outputStreamId;
        *usage = MFSampleAllocatorUsage_UsesCustomAllocator;
        return S_OK;
    }
}
