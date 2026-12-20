namespace PhoneCam.Outputs.VirtualCamera;

/// <summary>
/// Układ pamięci współdzielonej między aplikacją (producent) a źródłem mediów wirtualnej
/// kamery w usłudze Frame Server (konsument). Musi być identyczny z SharedFrame.h w
/// windows\native\PhoneCamVCam. Nagłówek 4096 B, potem dwa bufory ciasnego NV12 (max 1920x1080).
/// Czas we wszystkich polu "...Ms" to GetTickCount64 (= Environment.TickCount64), wspólny dla procesów.
/// </summary>
public static class SharedFrameLayout
{
    public const string DefaultNamespace = @"Global\";
    public const string MappingBaseName = "PhoneCamVCam_Frame_v1";
    public const string MutexBaseName = "PhoneCamVCam_Mutex_v1";

    /// <summary>SYSTEM, LOCAL SERVICE, Administratorzy, użytkownicy interaktywni + etykieta Low/No-Write-Up.</summary>
    public const string SecurityDescriptorSddl = "D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GA;;;IU)S:(ML;;NW;;;LW)";

    public const uint Magic = 0x43564350; // 'PCVC'
    public const uint Version = 1;
    public const int HeaderSize = 4096;
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    public const int BufferCapacity = MaxWidth * MaxHeight * 3 / 2;
    public const long TotalSize = HeaderSize + 2L * BufferCapacity;

    /// <summary>Po tylu ms bez klatki źródło pokazuje ekran "brak sygnału".</summary>
    public const int StaleFrameTimeoutMs = 500;

    /// <summary>Konsument uznawany za aktywnego, jeśli jego heartbeat jest młodszy niż ta wartość.</summary>
    public const int ConsumerTimeoutMs = 2000;

    // Przesunięcia pól nagłówka (bajty).
    public const int OffMagic = 0;
    public const int OffVersion = 4;
    public const int OffHeaderSize = 8;
    public const int OffBufferCapacity = 12;
    public const int OffMaxWidth = 16;
    public const int OffMaxHeight = 20;
    public const int OffRequestedWidth = 24;
    public const int OffRequestedHeight = 28;
    public const int OffConsumerState = 32;
    public const int OffConsumerPid = 36;
    public const int OffConsumerHeartbeatMs = 40;
    public const int OffLatestIndex = 48;
    public const int OffProducerPid = 52;
    public const int OffFrameNumber = 56;
    public const int OffFrameTimestampMs = 64;
    public const int OffProducerHeartbeatMs = 72;
    public const int OffBufferWidth0 = 80;
    public const int OffBufferHeight0 = 88;
    public const int OffSourceTimestampUs = 96;

    public const uint ConsumerStateIdle = 0;
    public const uint ConsumerStateStreaming = 1;

    public static string MappingName(string prefix) => prefix + MappingBaseName;
    public static string MutexName(string prefix) => prefix + MutexBaseName;
}
