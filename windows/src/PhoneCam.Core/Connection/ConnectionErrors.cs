using System.Net.Sockets;
using System.Security.Authentication;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

/// <summary>Zamiana wyjątków sieciowych na <see cref="PhoneCamException"/> z polskim komunikatem.</summary>
internal static class ConnectionErrors
{
    public static PhoneCamException Map(Exception ex, ConnectionTarget target, CancellationToken userCt)
    {
        switch (ex)
        {
            case PhoneCamException pce:
                return pce;
            case OperationCanceledException when userCt.IsCancellationRequested:
                return new PhoneCamException(ErrorKind.Cancelled, ErrorMessages.Cancelled, ex);
            case OperationCanceledException:
            case TimeoutException:
                return new PhoneCamException(ErrorKind.Timeout, ErrorMessages.Timeout, ex);
            case SocketException se:
                return MapSocket(se, target);
            case AuthenticationException:
                return target.Transport == TransportKind.Usb
                    ? new PhoneCamException(ErrorKind.AppNotRunning, ErrorMessages.AppNotRunning, ex)
                    : new PhoneCamException(ErrorKind.ProtocolError, ErrorMessages.TlsFailed, ex);
            case ProtocolFormatException:
                return new PhoneCamException(ErrorKind.ProtocolError, $"Telefon przysłał nieprawidłowe dane: {ex.Message}", ex);
            case IOException io when io.InnerException is SocketException se:
                return MapSocket(se, target);
            case IOException:
            case ObjectDisposedException:
                // Przez USB adb przyjmuje połączenie nawet gdy na telefonie nic nie słucha, i od razu je zamyka.
                return target.Transport == TransportKind.Usb
                    ? new PhoneCamException(ErrorKind.AppNotRunning, ErrorMessages.AppNotRunning, ex)
                    : new PhoneCamException(ErrorKind.NetworkError, ErrorMessages.NetworkError, ex);
            default:
                Log.Error("Session", "Nieoczekiwany błąd połączenia", ex);
                return new PhoneCamException(ErrorKind.Unknown, $"Nieoczekiwany błąd: {ex.Message}", ex);
        }
    }

    private static PhoneCamException MapSocket(SocketException se, ConnectionTarget target) => se.SocketErrorCode switch
    {
        SocketError.ConnectionRefused => target.Transport == TransportKind.Usb
            ? new PhoneCamException(ErrorKind.AppNotRunning, ErrorMessages.AppNotRunning, se)
            : new PhoneCamException(ErrorKind.ConnectionRefused, ErrorMessages.ConnectionRefused, se),
        SocketError.TimedOut => new PhoneCamException(ErrorKind.Timeout, ErrorMessages.Timeout, se),
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostNotFound or SocketError.AddressNotAvailable
            => new PhoneCamException(ErrorKind.NetworkError, ErrorMessages.HostUnreachable, se),
        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown
            => target.Transport == TransportKind.Usb
                ? new PhoneCamException(ErrorKind.AppNotRunning, ErrorMessages.AppNotRunning, se)
                : new PhoneCamException(ErrorKind.NetworkError, ErrorMessages.NetworkError, se),
        _ => new PhoneCamException(ErrorKind.NetworkError, $"{ErrorMessages.NetworkError} ({se.SocketErrorCode})", se),
    };
}
