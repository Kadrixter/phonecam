using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.ViewModels.Outputs;
using PhoneCam.Core;
using PhoneCam.Outputs.Ndi;

namespace PhoneCam.App.ViewModels;

/// <summary>Strona "O programie": wersja, licencje komponentów, atrybucja NDI.</summary>
public sealed class AboutViewModel
{
    public AboutViewModel()
    {
        var asm = Assembly.GetExecutingAssembly();
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? asm.GetName().Version?.ToString() ?? "";
        int plus = info.IndexOf('+');
        Version = plus > 0 ? info[..plus] : info;
        Runtime = $"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})";
        Notices = LoadNotices();
        OpenNdiCommand = new RelayCommand(() => NdiViewModel.OpenUrl("https://ndi.video/"));
    }

    public string Version { get; }
    public string Runtime { get; }
    public string Notices { get; }
    public string NdiAttribution => NdiOutput.Attribution + " Wyjście NDI korzysta z NDI Runtime firmy Vizrt, instalowanego osobno.";
    public ICommand OpenNdiCommand { get; }

    private static string LoadNotices()
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("PhoneCam.App.ThirdPartyNotices.txt");
            if (s == null) return "Brak pliku z informacjami o licencjach.";
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
        catch (Exception ex)
        {
            Log.Warn("UI", "Nie udało się wczytać informacji o licencjach", ex);
            return "Nie udało się wczytać informacji o licencjach.";
        }
    }
}
