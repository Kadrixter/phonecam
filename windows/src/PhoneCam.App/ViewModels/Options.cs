namespace PhoneCam.App.ViewModels;

/// <summary>Pozycja listy wyboru: wartość + etykieta po polsku.</summary>
public sealed record Option<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Rozdzielczość na liście.</summary>
public sealed record SizeOption(int Width, int Height)
{
    public string Label => $"{Width} × {Height}{Suffix}";

    private string Suffix => Height switch
    {
        2160 => " (4K)",
        1440 => " (1440p)",
        1080 => " (Full HD)",
        720 => " (HD)",
        540 or 480 => " (SD)",
        _ => "",
    };

    public override string ToString() => Label;
}
