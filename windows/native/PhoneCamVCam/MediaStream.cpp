#include "MediaStream.h"
#include "NoSignal.h"

namespace phonecam
{
    HRESULT MediaStream::RuntimeClassInitialize(IMFMediaSource* source, IMFMediaType** mediaTypes, DWORD mediaTypeCount)
    {
        if (source == nullptr || mediaTypes == nullptr || mediaTypeCount == 0)
        {
            return E_INVALIDARG;
        }
        m_source = source;

        PC_RETURN_IF_FAILED(MFCreateEventQueue(&m_queue));

        // Atrybuty wymagane przez Frame Server dla strumienia kamery.
        PC_RETURN_IF_FAILED(MFCreateAttributes(&m_attributes, 8));
        PC_RETURN_IF_FAILED(m_attributes->SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, PINNAME_VIDEO_CAPTURE));
        PC_RETURN_IF_FAILED(m_attributes->SetUINT32(MF_DEVICESTREAM_STREAM_ID, StreamId));
        PC_RETURN_IF_FAILED(m_attributes->SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1));
        PC_RETURN_IF_FAILED(m_attributes->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color));

        PC_RETURN_IF_FAILED(MFCreateStreamDescriptor(StreamId, mediaTypeCount, mediaTypes, &m_descriptor));
        ComPtr<IMFMediaTypeHandler> handler;
        PC_RETURN_IF_FAILED(m_descriptor->GetMediaTypeHandler(&handler));
        PC_RETURN_IF_FAILED(handler->SetCurrentMediaType(mediaTypes[0]));

        // Te same atrybuty muszą być widoczne także na deskryptorze strumienia.
        PC_RETURN_IF_FAILED(m_attributes->CopyAllItems(m_descriptor.Get()));
        return S_OK;
    }

    // ---- IMFMediaEventGenerator -------------------------------------------------------------

    IFACEMETHODIMP MediaStream::GetEvent(DWORD flags, IMFMediaEvent** event)
    {
        // GetEvent może blokować – kolejkę pobieramy pod blokadą, czekamy już bez niej.
        ComPtr<IMFMediaEventQueue> queue;
        {
            std::lock_guard lock(m_lock);
            PC_RETURN_IF_FAILED(CheckShutdown());
            queue = m_queue;
        }
        return queue->GetEvent(flags, event);
    }

    IFACEMETHODIMP MediaStream::BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_queue->BeginGetEvent(callback, state);
    }

    IFACEMETHODIMP MediaStream::EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_queue->EndGetEvent(result, event);
    }

    IFACEMETHODIMP MediaStream::QueueEvent(MediaEventType type, REFGUID extendedType, HRESULT status, const PROPVARIANT* eventValue)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_queue->QueueEventParamVar(type, extendedType, status, eventValue);
    }

    // ---- IMFMediaStream ---------------------------------------------------------------------

    IFACEMETHODIMP MediaStream::GetMediaSource(IMFMediaSource** source)
    {
        if (source == nullptr)
        {
            return E_POINTER;
        }
        *source = nullptr;
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        if (m_source == nullptr)
        {
            return MF_E_SHUTDOWN;
        }
        m_source->AddRef();
        *source = m_source;
        return S_OK;
    }

    IFACEMETHODIMP MediaStream::GetStreamDescriptor(IMFStreamDescriptor** descriptor)
    {
        if (descriptor == nullptr)
        {
            return E_POINTER;
        }
        *descriptor = nullptr;
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        return m_descriptor.CopyTo(descriptor);
    }

    IFACEMETHODIMP MediaStream::RequestSample(IUnknown* token)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        if (m_state != MF_STREAM_STATE_RUNNING || m_width == 0 || m_height == 0)
        {
            return MF_E_INVALIDREQUEST;
        }

        // Świeża klatka z aplikacji albo ekran "brak sygnału" (gdy aplikacja milczy > 500 ms).
        const bool haveFrame = m_consumer.AcquireLatestFrame(m_width, m_height, m_frame);
        if (!haveFrame && m_noSignal.empty())
        {
            try
            {
                RenderNoSignalFrame(m_width, m_height, m_noSignal);
            }
            catch (const std::bad_alloc&)
            {
                return E_OUTOFMEMORY;
            }
        }

        ComPtr<IMFSample> sample;
        PC_RETURN_IF_FAILED(CreateSample(sample));
        PC_RETURN_IF_FAILED(FillSample(sample.Get(), haveFrame ? m_frame.data() : m_noSignal.data()));

        // Czas próbki: zegar systemowy MF (Frame Server sam synchronizuje na tej podstawie).
        PC_RETURN_IF_FAILED(sample->SetSampleTime(MFGetSystemTime()));
        PC_RETURN_IF_FAILED(sample->SetSampleDuration(FrameDurationHns));
        if (token != nullptr)
        {
            PC_RETURN_IF_FAILED(sample->SetUnknown(MFSampleExtension_Token, token));
        }
        else
        {
            // Próbki z puli są używane wielokrotnie – nie zostawiamy tokenu z poprzedniego żądania.
            sample->DeleteItem(MFSampleExtension_Token);
        }
        return m_queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.Get());
    }

    // ---- IMFMediaStream2 --------------------------------------------------------------------

    IFACEMETHODIMP MediaStream::SetStreamState(MF_STREAM_STATE state)
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        if (state == m_state)
        {
            return S_OK;
        }

        switch (state)
        {
        case MF_STREAM_STATE_PAUSED:
            if (m_state != MF_STREAM_STATE_RUNNING)
            {
                return MF_E_INVALID_STATE_TRANSITION;
            }
            break;
        case MF_STREAM_STATE_RUNNING:
            if (m_currentType == nullptr)
            {
                // Uruchomienie bez wcześniejszego Start: bierzemy typ ustawiony na deskryptorze.
                ComPtr<IMFMediaTypeHandler> handler;
                ComPtr<IMFMediaType> currentType;
                PC_RETURN_IF_FAILED(m_descriptor->GetMediaTypeHandler(&handler));
                PC_RETURN_IF_FAILED(handler->GetCurrentMediaType(&currentType));
                PC_RETURN_IF_FAILED(ApplyMediaTypeLocked(currentType.Get()));
            }
            break;
        case MF_STREAM_STATE_STOPPED:
            m_consumer.EndStreaming();
            break;
        default:
            return MF_E_INVALID_STATE_TRANSITION;
        }

        m_state = state;
        if (m_state == MF_STREAM_STATE_RUNNING)
        {
            BeginStreamingLocked();
        }
        return S_OK;
    }

    IFACEMETHODIMP MediaStream::GetStreamState(MF_STREAM_STATE* state)
    {
        if (state == nullptr)
        {
            return E_POINTER;
        }
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        *state = m_state;
        return S_OK;
    }

    // ---- IKsControl -------------------------------------------------------------------------

    IFACEMETHODIMP MediaStream::KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG* bytesReturned)
    {
        if (bytesReturned != nullptr)
        {
            *bytesReturned = 0;
        }
        return KsSetNotFound;
    }

    IFACEMETHODIMP MediaStream::KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG* bytesReturned)
    {
        if (bytesReturned != nullptr)
        {
            *bytesReturned = 0;
        }
        return KsSetNotFound;
    }

    IFACEMETHODIMP MediaStream::KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG* bytesReturned)
    {
        if (bytesReturned != nullptr)
        {
            *bytesReturned = 0;
        }
        return KsSetNotFound;
    }

    // ---- Sterowanie z MediaSource -----------------------------------------------------------

    HRESULT MediaStream::Start(IMFMediaType* mediaType, const PROPVARIANT& startTime)
    {
        if (mediaType == nullptr)
        {
            return E_INVALIDARG;
        }
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        PC_RETURN_IF_FAILED(ApplyMediaTypeLocked(mediaType));

        m_state = MF_STREAM_STATE_RUNNING;
        BeginStreamingLocked();
        return m_queue->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, &startTime);
    }

    HRESULT MediaStream::ApplyMediaTypeLocked(IMFMediaType* mediaType)
    {
        UINT32 width = 0;
        UINT32 height = 0;
        PC_RETURN_IF_FAILED(MFGetAttributeSize(mediaType, MF_MT_FRAME_SIZE, &width, &height));
        if (width == 0 || height == 0 || width > SharedMaxWidth || height > SharedMaxHeight || (width | height) & 1u)
        {
            return MF_E_INVALIDMEDIATYPE;
        }

        if (width != m_width || height != m_height || m_allocator == nullptr)
        {
            m_width = width;
            m_height = height;
            m_noSignal.clear();
            m_frame.clear();

            // Własny alokator w pamięci systemowej. Gdy się nie uda, CreateSample tworzy
            // próbki ręcznie – strumień działa tak czy inaczej.
            m_allocator.Reset();
            ComPtr<IMFVideoSampleAllocatorEx> allocator;
            if (SUCCEEDED(MFCreateVideoSampleAllocatorEx(IID_PPV_ARGS(&allocator))) &&
                SUCCEEDED(allocator->InitializeSampleAllocator(10, mediaType)))
            {
                m_allocator = allocator;
            }
        }
        m_currentType = mediaType;
        return S_OK;
    }

    HRESULT MediaStream::Stop()
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        m_state = MF_STREAM_STATE_STOPPED;
        m_consumer.EndStreaming();
        return m_queue->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
    }

    HRESULT MediaStream::Pause()
    {
        std::lock_guard lock(m_lock);
        PC_RETURN_IF_FAILED(CheckShutdown());
        m_state = MF_STREAM_STATE_PAUSED;
        return m_queue->QueueEventParamVar(MEStreamPaused, GUID_NULL, S_OK, nullptr);
    }

    void MediaStream::Shutdown()
    {
        std::lock_guard lock(m_lock);
        if (m_shutdown)
        {
            return;
        }
        m_shutdown = true;
        m_state = MF_STREAM_STATE_STOPPED;
        m_consumer.EndStreaming();
        if (m_queue != nullptr)
        {
            m_queue->Shutdown();
        }
        m_queue.Reset();
        m_source = nullptr;
        m_allocator.Reset();
        m_currentType.Reset();
        m_frame.clear();
        m_noSignal.clear();
    }

    bool MediaStream::IsActive()
    {
        std::lock_guard lock(m_lock);
        return !m_shutdown && m_state != MF_STREAM_STATE_STOPPED;
    }

    void MediaStream::BeginStreamingLocked()
    {
        m_consumer.BeginStreaming(m_width, m_height);
    }

    HRESULT MediaStream::CreateSample(ComPtr<IMFSample>& sample)
    {
        // Pula alokatora ma 10 próbek. Gdy Frame Server trzyma wszystkie, nie czekamy –
        // tworzymy jednorazową próbkę z własnym buforem 2D.
        if (m_allocator != nullptr && SUCCEEDED(m_allocator->AllocateSample(&sample)))
        {
            return S_OK;
        }

        ComPtr<IMFMediaBuffer> buffer;
        PC_RETURN_IF_FAILED(MFCreate2DMediaBuffer(m_width, m_height, MFVideoFormat_NV12.Data1, FALSE, &buffer));
        PC_RETURN_IF_FAILED(MFCreateSample(&sample));
        return sample->AddBuffer(buffer.Get());
    }

    HRESULT MediaStream::FillSample(IMFSample* sample, const BYTE* frame)
    {
        ComPtr<IMFMediaBuffer> buffer;
        PC_RETURN_IF_FAILED(sample->GetBufferByIndex(0, &buffer));
        ComPtr<IMF2DBuffer2> buffer2d;
        PC_RETURN_IF_FAILED(buffer.As(&buffer2d));

        BYTE* scanline0 = nullptr;
        LONG pitch = 0;
        BYTE* bufferStart = nullptr;
        DWORD bufferLength = 0;
        PC_RETURN_IF_FAILED(buffer2d->Lock2DSize(MF2DBuffer_LockFlags_Write, &scanline0, &pitch, &bufferStart, &bufferLength));

        HRESULT hr = S_OK;
        const SIZE_T rowPitch = static_cast<SIZE_T>(pitch);
        const SIZE_T requiredBytes = rowPitch * m_height * 3 / 2;
        const SIZE_T availableBytes = bufferLength - static_cast<SIZE_T>(scanline0 - bufferStart);
        if (pitch < static_cast<LONG>(m_width) || requiredBytes > availableBytes)
        {
            hr = MF_E_BUFFERTOOSMALL;
        }
        else
        {
            // NV12: płaszczyzna Y (m_height wierszy), zaraz po niej przeplecione UV (m_height / 2).
            const BYTE* source = frame;
            BYTE* destination = scanline0;
            const UINT32 rows = m_height + m_height / 2;
            for (UINT32 row = 0; row < rows; ++row)
            {
                memcpy(destination, source, m_width);
                destination += rowPitch;
                source += m_width;
            }
        }

        buffer2d->Unlock2D();
        PC_RETURN_IF_FAILED(hr);

        DWORD contiguousLength = 0;
        if (SUCCEEDED(buffer2d->GetContiguousLength(&contiguousLength)))
        {
            buffer->SetCurrentLength(contiguousLength);
        }
        return S_OK;
    }
}
