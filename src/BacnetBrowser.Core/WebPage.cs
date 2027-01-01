using System.Net;
using System.Net.Sockets;

namespace BacnetBrowser.Core;

/// <summary>Finds the web page that many BACnet/IP devices also serve.</summary>
public static class WebPage
{
    /// <summary>The page on port 80, or on 443 if that does not answer, or null if neither does.</summary>
    public static async Task<Uri?> FindAsync(IPAddress address, int timeout = 3000, CancellationToken ct = default, int http = 80, int https = 443)
    {
        if (await AnswersAsync(address, http, timeout, ct).ConfigureAwait(false)) return new UriBuilder("http", address.ToString(), http).Uri;
        if (await AnswersAsync(address, https, timeout, ct).ConfigureAwait(false)) return new UriBuilder("https", address.ToString(), https).Uri;
        return null;
    }

    private static async Task<bool> AnswersAsync(IPAddress address, int port, int timeout, CancellationToken ct)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        try
        {
            await client.ConnectAsync(address, port, wait.Token).ConfigureAwait(false);
            return true;
        }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }
}
