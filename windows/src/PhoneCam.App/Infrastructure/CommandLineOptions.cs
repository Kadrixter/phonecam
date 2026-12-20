using System.Globalization;

namespace PhoneCam.App.Infrastructure;

/// <summary>
/// Przełączniki wiersza poleceń:
///   --minimized             start schowany do zasobnika (używane przez autostart),
///   --connect HOST[:PORT]   po starcie połącz przez LAN (TLS) z podanym adresem,
///   --usb SERIAL            po starcie połącz przez USB z telefonem o numerze seryjnym adb,
///   --pin 123456            PIN wpisywany automatycznie przy pierwszej próbie parowania,
///   --page NAZWA            strona startowa: podglad, urzadzenia, wyjscia, ustawienia, oprogramie,
///   --profile KATALOG       osobny katalog na ustawienia, tożsamość i zaufane telefony (testy).
/// Gdy PhoneCam już działa, argumenty trafiają do działającej instancji (np. --page ustawienia, --connect).
/// </summary>
public sealed class CommandLineOptions
{
    public bool Minimized { get; private set; }
    public string? ConnectHost { get; private set; }
    public int ConnectPort { get; private set; } = 47100;
    public string? UsbSerial { get; private set; }
    public string? Pin { get; private set; }
    public string? Page { get; private set; }
    public string? ProfileDir { get; private set; }

    public static CommandLineOptions Parse(IReadOnlyList<string> args)
    {
        var o = new CommandLineOptions();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i].Trim();
            string? Next() => i + 1 < args.Count ? args[++i] : null;
            switch (a.ToLowerInvariant())
            {
                case "--minimized":
                case "/minimized":
                    o.Minimized = true;
                    break;
                case "--connect":
                    if (Next() is { } target) o.SetConnect(target);
                    break;
                case "--usb":
                    o.UsbSerial = Next();
                    break;
                case "--pin":
                    o.Pin = Next();
                    break;
                case "--page":
                    o.Page = Next()?.ToLowerInvariant();
                    break;
                case "--profile":
                    if (Next() is { } dir) o.ProfileDir = Path.GetFullPath(dir);
                    break;
            }
        }
        return o;
    }

    private void SetConnect(string target)
    {
        target = target.Trim();
        int colon = target.LastIndexOf(':');
        // IPv6 bez nawiasów zostawiamy bez portu.
        if (colon > 0 && target.IndexOf(':') == colon &&
            int.TryParse(target[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is > 0 and < 65535)
        {
            ConnectHost = target[..colon];
            ConnectPort = port;
        }
        else
        {
            ConnectHost = target.Trim('[', ']');
        }
    }
}
