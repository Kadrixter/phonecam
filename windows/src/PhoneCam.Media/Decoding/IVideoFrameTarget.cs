namespace PhoneCam.Media.Decoding;

/// <summary>Odbiorca klatek GPU z pipeline (renderer widoku). Metody wołane z wątku dekodera – nie blokować.</summary>
internal interface IVideoFrameTarget
{
    /// <summary>Nowa klatka. Odbiorca robi AddRef, jeśli chce ją zatrzymać.</summary>
    void OnFrame(VideoFrame frame);

    /// <summary>Strumień przerwany – wyczyść obraz (brak sygnału).</summary>
    void OnStreamReset();
}
