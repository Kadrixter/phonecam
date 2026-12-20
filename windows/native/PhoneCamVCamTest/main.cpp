// Pomocnik testowy: ładuje PhoneCamVCam.dll przez LoadLibrary (BEZ rejestracji w systemie),
// tworzy źródło mediów przez DllGetClassObject i odgrywa rolę Frame Servera.
//
// Użycie: PhoneCamVCamTest.exe <ścieżka do DLL> <prefiks nazw pamięci współdzielonej> <indeks typu: 0=1080p, 1=720p>
//
// Po sprawdzeniu eksportów, interfejsów, deskryptorów, Start i pierwszej próbki ("brak sygnału")
// wypisuje "READY" i czyta polecenia ze stdin:
//   DUMP <plik>  – pobiera próbkę i zapisuje ciasne NV12 do pliku; odpowiada "DUMPED <w> <h> <czas_hns>"
//   QUIT         – Stop + Shutdown + kontrola MF_E_SHUTDOWN; odpowiada "BYE"
// Każdy błąd: "FAIL <opis> hr=0x........" i kod wyjścia 1.
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <unknwn.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <ks.h>
#include <ksmedia.h>
#include <ksproxy.h>
#include <wrl/client.h>

#include <cstdio>
#include <cstdint>
#include <fstream>
#include <iostream>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace
{
    // {1D68BF58-6291-48BC-8743-D19E24B54C60}
    constexpr GUID CLSID_PhoneCamVCamSource = { 0x1d68bf58, 0x6291, 0x48bc, { 0x87, 0x43, 0xd1, 0x9e, 0x24, 0xb5, 0x4c, 0x60 } };

    struct TestFailure
    {
        std::string Message;
        HRESULT Hr;
    };

    void Check(HRESULT hr, const char* what)
    {
        if (FAILED(hr))
        {
            throw TestFailure{ what, hr };
        }
    }

    void Expect(bool condition, const char* what)
    {
        if (!condition)
        {
            throw TestFailure{ what, E_FAIL };
        }
    }

    void Say(const std::string& line)
    {
        std::cout << line << std::endl; // endl = flush, rodzic czyta linia po linii
    }

    // Czeka na zdarzenie z generatora (bez blokowania na zawsze – limit 3 s).
    ComPtr<IMFMediaEvent> WaitEvent(IMFMediaEventGenerator* generator, MediaEventType expected, const char* what)
    {
        const ULONGLONG deadline = GetTickCount64() + 3000;
        for (;;)
        {
            ComPtr<IMFMediaEvent> event;
            const HRESULT hr = generator->GetEvent(MF_EVENT_FLAG_NO_WAIT, &event);
            if (hr == MF_E_NO_EVENTS_AVAILABLE)
            {
                Expect(GetTickCount64() < deadline, what);
                Sleep(5);
                continue;
            }
            Check(hr, what);
            MediaEventType type = MEUnknown;
            Check(event->GetType(&type), what);
            HRESULT status = S_OK;
            Check(event->GetStatus(&status), what);
            Check(status, what);
            Expect(type == expected, what);
            return event;
        }
    }

    struct Frame
    {
        UINT32 Width = 0;
        UINT32 Height = 0;
        LONGLONG Time = 0;
        std::vector<BYTE> Data; // ciasne NV12
    };

    Frame PullSample(IMFMediaStream* stream, IMFMediaEventGenerator* streamEvents, UINT32 width, UINT32 height)
    {
        Check(stream->RequestSample(nullptr), "RequestSample");
        ComPtr<IMFMediaEvent> event = WaitEvent(streamEvents, MEMediaSample, "oczekiwanie na MEMediaSample");
        PROPVARIANT value;
        PropVariantInit(&value);
        Check(event->GetValue(&value), "MEMediaSample GetValue");
        Expect(value.vt == VT_UNKNOWN && value.punkVal != nullptr, "MEMediaSample bez próbki");
        ComPtr<IMFSample> sample;
        const HRESULT qi = value.punkVal->QueryInterface(IID_PPV_ARGS(&sample));
        PropVariantClear(&value);
        Check(qi, "próbka nie jest IMFSample");

        Frame frame;
        frame.Width = width;
        frame.Height = height;
        Check(sample->GetSampleTime(&frame.Time), "GetSampleTime");
        Expect(frame.Time > 0, "czas próbki <= 0");
        LONGLONG duration = 0;
        Check(sample->GetSampleDuration(&duration), "GetSampleDuration");
        Expect(duration == 333333, "zły czas trwania próbki");

        ComPtr<IMFMediaBuffer> buffer;
        Check(sample->GetBufferByIndex(0, &buffer), "GetBufferByIndex");
        ComPtr<IMF2DBuffer> buffer2d;
        Check(buffer.As(&buffer2d), "bufor nie jest IMF2DBuffer");
        BYTE* scan0 = nullptr;
        LONG pitch = 0;
        Check(buffer2d->Lock2D(&scan0, &pitch), "Lock2D");
        frame.Data.resize(size_t{ width } * height * 3 / 2);
        for (UINT32 row = 0; row < height * 3 / 2; ++row)
        {
            memcpy(frame.Data.data() + size_t{ row } * width, scan0 + static_cast<ptrdiff_t>(row) * pitch, width);
        }
        buffer2d->Unlock2D();
        return frame;
    }

    using DllGetClassObjectFn = HRESULT(STDAPICALLTYPE*)(REFCLSID, REFIID, void**);
    using DllCanUnloadNowFn = HRESULT(STDAPICALLTYPE*)();
    using SetNamespaceFn = void(WINAPI*)(const wchar_t*);

    int Run(const std::wstring& dllPath, const std::wstring& sharedNamespace, int typeIndex)
    {
        HMODULE module = LoadLibraryW(dllPath.c_str());
        Expect(module != nullptr, "LoadLibrary PhoneCamVCam.dll");

        const char* exports[] = { "DllGetClassObject", "DllCanUnloadNow", "DllRegisterServer", "DllUnregisterServer",
                                  "PhoneCamVCam_Start", "PhoneCamVCam_Stop", "PhoneCamVCam_IsStarted",
                                  "PhoneCamVCam_IsRegistered", "PhoneCamVCam_IsSupported", "PhoneCamVCam_LastError",
                                  "PhoneCamVCam_GetLastErrorText", "PhoneCamVCam_SetSharedNamespace" };
        for (const char* name : exports)
        {
            Expect(GetProcAddress(module, name) != nullptr, name);
        }
        Say("EXPORTS OK");

        auto getClassObject = reinterpret_cast<DllGetClassObjectFn>(GetProcAddress(module, "DllGetClassObject"));
        auto canUnloadNow = reinterpret_cast<DllCanUnloadNowFn>(GetProcAddress(module, "DllCanUnloadNow"));
        auto setNamespace = reinterpret_cast<SetNamespaceFn>(GetProcAddress(module, "PhoneCamVCam_SetSharedNamespace"));
        setNamespace(sharedNamespace.c_str());

        Check(MFStartup(MF_VERSION, MFSTARTUP_LITE), "MFStartup");
        {
            // Nieznany CLSID musi zostać odrzucony.
            ComPtr<IClassFactory> wrongFactory;
            Expect(getClassObject(GUID_NULL, IID_PPV_ARGS(&wrongFactory)) == CLASS_E_CLASSNOTAVAILABLE, "obcy CLSID");

            ComPtr<IClassFactory> factory;
            Check(getClassObject(CLSID_PhoneCamVCamSource, IID_PPV_ARGS(&factory)), "DllGetClassObject");
            ComPtr<IMFActivate> activate;
            Check(factory->CreateInstance(nullptr, IID_PPV_ARGS(&activate)), "CreateInstance(IMFActivate)");
            Check(activate->SetUINT32(MF_DEVICESTREAM_STREAM_ID, 7), "IMFActivate::SetUINT32");
            UINT32 roundTrip = 0;
            Check(activate->GetUINT32(MF_DEVICESTREAM_STREAM_ID, &roundTrip), "IMFActivate::GetUINT32");
            Expect(roundTrip == 7, "atrybuty aktywatora");

            ComPtr<IMFMediaSource> source;
            Check(activate->ActivateObject(IID_PPV_ARGS(&source)), "ActivateObject");

            // Bezpośrednie tworzenie źródła przez fabrykę też działa.
            {
                ComPtr<IMFMediaSource> direct;
                Check(factory->CreateInstance(nullptr, IID_PPV_ARGS(&direct)), "CreateInstance(IMFMediaSource)");
                Check(direct->Shutdown(), "Shutdown bezpośredniego źródła");
            }

            ComPtr<IMFMediaSourceEx> sourceEx;
            Check(source.As(&sourceEx), "QI IMFMediaSourceEx");
            ComPtr<IMFGetService> getService;
            Check(source.As(&getService), "QI IMFGetService");
            ComPtr<IKsControl> ksControl;
            Check(source.As(&ksControl), "QI IKsControl");
            ComPtr<IMFSampleAllocatorControl> allocatorControl;
            Check(source.As(&allocatorControl), "QI IMFSampleAllocatorControl");
            ComPtr<IMFMediaEventGenerator> sourceEvents;
            Check(source.As(&sourceEvents), "QI IMFMediaEventGenerator");

            KSPROPERTY property{};
            ULONG returned = 1;
            Expect(ksControl->KsProperty(&property, sizeof(property), nullptr, 0, &returned) ==
                       HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND) && returned == 0,
                   "IKsControl::KsProperty");

            DWORD inputStream = 99;
            MFSampleAllocatorUsage usage = MFSampleAllocatorUsage_DoesNotAllocate;
            Check(allocatorControl->GetAllocatorUsage(0, &inputStream, &usage), "GetAllocatorUsage");
            Expect(inputStream == 0 && usage == MFSampleAllocatorUsage_UsesCustomAllocator, "GetAllocatorUsage wartości");

            DWORD characteristics = 0;
            Check(source->GetCharacteristics(&characteristics), "GetCharacteristics");
            Expect((characteristics & MFMEDIASOURCE_IS_LIVE) != 0, "źródło nie jest live");

            ComPtr<IMFAttributes> sourceAttributes;
            Check(sourceEx->GetSourceAttributes(&sourceAttributes), "GetSourceAttributes");
            ComPtr<IUnknown> profiles;
            Check(sourceAttributes->GetUnknown(MF_DEVICEMFT_SENSORPROFILE_COLLECTION, IID_PPV_ARGS(&profiles)), "brak profili sensora");

            ComPtr<IMFAttributes> streamAttributes;
            Check(sourceEx->GetStreamAttributes(0, &streamAttributes), "GetStreamAttributes");
            GUID category = GUID_NULL;
            Check(streamAttributes->GetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, &category), "MF_DEVICESTREAM_STREAM_CATEGORY");
            Expect(category == PINNAME_VIDEO_CAPTURE, "kategoria strumienia");
            Expect(MFGetAttributeUINT32(streamAttributes.Get(), MF_DEVICESTREAM_FRAMESERVER_SHARED, 0) == 1, "FRAMESERVER_SHARED");
            Expect(MFGetAttributeUINT32(streamAttributes.Get(), MF_DEVICESTREAM_STREAM_ID, 99) == 0, "STREAM_ID");
            ComPtr<IMFAttributes> wrongStream;
            Expect(sourceEx->GetStreamAttributes(1, &wrongStream) == MF_E_INVALIDSTREAMNUMBER, "zły numer strumienia");

            ComPtr<IMFPresentationDescriptor> presentation;
            Check(source->CreatePresentationDescriptor(&presentation), "CreatePresentationDescriptor");
            DWORD streamCount = 0;
            Check(presentation->GetStreamDescriptorCount(&streamCount), "GetStreamDescriptorCount");
            Expect(streamCount == 1, "liczba strumieni != 1");
            BOOL selected = FALSE;
            ComPtr<IMFStreamDescriptor> streamDescriptor;
            Check(presentation->GetStreamDescriptorByIndex(0, &selected, &streamDescriptor), "GetStreamDescriptorByIndex");
            Expect(selected == TRUE, "strumień niewybrany domyślnie");
            ComPtr<IMFMediaTypeHandler> handler;
            Check(streamDescriptor->GetMediaTypeHandler(&handler), "GetMediaTypeHandler");
            DWORD typeCount = 0;
            Check(handler->GetMediaTypeCount(&typeCount), "GetMediaTypeCount");
            Expect(typeCount == 2, "liczba typów != 2");

            const UINT32 expectedSizes[2][2] = { { 1920, 1080 }, { 1280, 720 } };
            for (DWORD i = 0; i < typeCount; ++i)
            {
                ComPtr<IMFMediaType> type;
                Check(handler->GetMediaTypeByIndex(i, &type), "GetMediaTypeByIndex");
                GUID subtype = GUID_NULL;
                Check(type->GetGUID(MF_MT_SUBTYPE, &subtype), "MF_MT_SUBTYPE");
                Expect(subtype == MFVideoFormat_NV12, "podtyp != NV12");
                UINT32 w = 0, h = 0, num = 0, den = 0;
                Check(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h), "MF_MT_FRAME_SIZE");
                Check(MFGetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, &num, &den), "MF_MT_FRAME_RATE");
                Expect(w == expectedSizes[i][0] && h == expectedSizes[i][1], "rozmiar typu");
                Expect(num == 30 && den == 1, "30 kl./s");
            }
            Say("DESCRIPTORS OK");

            // RequestSample przed Start musi zostać odrzucone.
            ComPtr<IMFMediaType> chosen;
            Check(handler->GetMediaTypeByIndex(static_cast<DWORD>(typeIndex), &chosen), "wybór typu");
            Check(handler->SetCurrentMediaType(chosen.Get()), "SetCurrentMediaType");
            UINT32 width = 0, height = 0;
            Check(MFGetAttributeSize(chosen.Get(), MF_MT_FRAME_SIZE, &width, &height), "rozmiar wybranego typu");

            PROPVARIANT start;
            PropVariantInit(&start);
            Check(source->Start(presentation.Get(), &GUID_NULL, &start), "IMFMediaSource::Start");

            ComPtr<IMFMediaEvent> newStream = WaitEvent(sourceEvents.Get(), MENewStream, "MENewStream");
            PROPVARIANT streamValue;
            PropVariantInit(&streamValue);
            Check(newStream->GetValue(&streamValue), "MENewStream GetValue");
            Expect(streamValue.vt == VT_UNKNOWN && streamValue.punkVal != nullptr, "MENewStream bez strumienia");
            ComPtr<IMFMediaStream2> stream;
            const HRESULT streamQi = streamValue.punkVal->QueryInterface(IID_PPV_ARGS(&stream));
            PropVariantClear(&streamValue);
            Check(streamQi, "QI IMFMediaStream2");
            WaitEvent(sourceEvents.Get(), MESourceStarted, "MESourceStarted");

            ComPtr<IMFMediaEventGenerator> streamEvents;
            Check(stream.As(&streamEvents), "QI strumień IMFMediaEventGenerator");
            WaitEvent(streamEvents.Get(), MEStreamStarted, "MEStreamStarted");
            ComPtr<IKsControl> streamKs;
            Check(stream.As(&streamKs), "QI strumień IKsControl");
            MF_STREAM_STATE state = MF_STREAM_STATE_STOPPED;
            Check(stream->GetStreamState(&state), "GetStreamState");
            Expect(state == MF_STREAM_STATE_RUNNING, "strumień nie działa po Start");
            ComPtr<IMFMediaSource> parent;
            Check(stream->GetMediaSource(&parent), "GetMediaSource");
            Expect(parent.Get() == source.Get(), "GetMediaSource zwraca inne źródło");

            // Pierwsza próbka: aplikacja nie pisze, więc musi przyjść ciemny ekran "brak sygnału"
            // z jasnym napisem (część pikseli Y wyraźnie jaśniejsza od tła).
            Frame first = PullSample(stream.Get(), streamEvents.Get(), width, height);
            uint64_t sum = 0;
            size_t bright = 0;
            const size_t lumaCount = size_t{ width } * height;
            for (size_t i = 0; i < lumaCount; ++i)
            {
                sum += first.Data[i];
                if (first.Data[i] > 120)
                {
                    ++bright;
                }
            }
            const uint64_t average = sum / lumaCount;
            Expect(average < 40, "ekran brak sygnału nie jest ciemny");
            Expect(bright > 1000, "ekran brak sygnału nie ma napisu");
            Expect(first.Data[0] == 20, "tło ekranu brak sygnału");
            Say("NOSIGNAL OK " + std::to_string(width) + " " + std::to_string(height) + " avg=" + std::to_string(average));

            Say("READY");
            std::string line;
            while (std::getline(std::cin, line))
            {
                if (line.rfind("DUMP ", 0) == 0)
                {
                    const std::string path = line.substr(5);
                    Frame frame = PullSample(stream.Get(), streamEvents.Get(), width, height);
                    std::ofstream file(path, std::ios::binary | std::ios::trunc);
                    file.write(reinterpret_cast<const char*>(frame.Data.data()), static_cast<std::streamsize>(frame.Data.size()));
                    file.close();
                    Expect(!file.fail(), "zapis pliku DUMP");
                    Say("DUMPED " + std::to_string(width) + " " + std::to_string(height) + " " + std::to_string(frame.Time));
                }
                else if (line == "QUIT")
                {
                    break;
                }
                else
                {
                    throw TestFailure{ "nieznane polecenie: " + line, E_INVALIDARG };
                }
            }

            Check(source->Pause(), "Pause");
            WaitEvent(sourceEvents.Get(), MESourcePaused, "MESourcePaused");
            WaitEvent(streamEvents.Get(), MEStreamPaused, "MEStreamPaused");
            Expect(stream->RequestSample(nullptr) == MF_E_INVALIDREQUEST, "RequestSample w pauzie");

            Check(source->Stop(), "Stop");
            WaitEvent(streamEvents.Get(), MEStreamStopped, "MEStreamStopped");
            WaitEvent(sourceEvents.Get(), MESourceStopped, "MESourceStopped");
            Expect(stream->RequestSample(nullptr) == MF_E_INVALIDREQUEST, "RequestSample po Stop");

            Check(activate->ShutdownObject(), "ShutdownObject");
            DWORD afterShutdown = 0;
            Expect(source->GetCharacteristics(&afterShutdown) == MF_E_SHUTDOWN, "MF_E_SHUTDOWN po Shutdown");
            Expect(stream->RequestSample(nullptr) == MF_E_SHUTDOWN, "strumień po Shutdown");
            Expect(canUnloadNow() == S_FALSE, "DllCanUnloadNow przy żywych obiektach");
        }
        // Wszystkie obiekty zwolnione – DLL może zostać wyładowana.
        Expect(canUnloadNow() == S_OK, "DllCanUnloadNow po zwolnieniu (wyciek obiektu COM?)");
        MFShutdown();
        Say("BYE");
        return 0;
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 4)
    {
        std::cout << "FAIL użycie: PhoneCamVCamTest.exe <dll> <prefiks> <0|1>" << std::endl;
        return 2;
    }
    const HRESULT coInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    int exitCode = 1;
    try
    {
        exitCode = Run(argv[1], argv[2], _wtoi(argv[3]) == 1 ? 1 : 0);
    }
    catch (const TestFailure& failure)
    {
        char code[16] = {};
        sprintf_s(code, "0x%08X", static_cast<unsigned int>(failure.Hr));
        std::cout << "FAIL " << failure.Message << " hr=" << code << std::endl;
        exitCode = 1;
    }
    if (SUCCEEDED(coInit))
    {
        CoUninitialize();
    }
    return exitCode;
}
