using System.Buffers.Binary;
using System.IO.BACnet;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace BacnetBrowser.Core;

/// <summary>
/// BACnet/SC (ASHRAE 135 Annex AB) as a node: one secure WebSocket to the primary hub, or to the failover
/// hub while the primary cannot be reached. The connection is made in the background and remade if it is
/// lost. Direct connections between nodes are optional in the standard and are not offered.
/// </summary>
internal sealed class ScTransport : BacnetTransportBase
{
    private const int MaxNpdu = 1497, MaxMessage = 1600;
    private const ushort DuplicateVmac = 151, NotSupported = 45, UnknownFunction = 143, UnknownProprietary = 144, HeaderNotUnderstood = 146;
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10), Idle = TimeSpan.FromSeconds(30), PrimaryRetry = TimeSpan.FromSeconds(60);

    private readonly BrowserSettings _settings;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _retryNow = new(0);
    private readonly object _lock = new();
    private TaskCompletionSource<string?> _attempt = NewAttempt();
    private ScCredentials? _credentials;
    private byte[] _vmac = NewVmac();
    private Task? _loop;
    private bool _resting; // between attempts
    private volatile Link? _link;
    private int _nextId = Random.Shared.Next(65536);

    static ScTransport()
    {
        // .NET only offers TLS 1.3 on macOS if asked to, and only before the first secure connection.
        if (OperatingSystem.IsMacOS()) AppContext.SetSwitch("System.Net.Security.UseNetworkFramework", true);
    }

    public ScTransport(BrowserSettings settings)
    {
        _settings = settings;
        Type = BacnetAddressTypes.None; // the library has no type of its own for these addresses
        HeaderLength = 0;
        MaxBufferLength = MaxNpdu;
        MaxAdpuLength = BacnetMaxAdpu.MAX_APDU1476;
    }

    /// <summary>One line on the state of the connection. Raised on a background thread.</summary>
    public event Action<string>? StateChanged;

    private static TaskCompletionSource<string?> NewAttempt() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A random address. The low half of the first byte marks it as one (AB.1.5.2).</summary>
    private static byte[] NewVmac()
    {
        var v = RandomNumberGenerator.GetBytes(6);
        v[0] = (byte)(v[0] & 0xF0 | 2);
        return v;
    }

    public override void Start()
    {
        _credentials = ScCredentials.Load(_settings);
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Waits for a connection, trying at once if the last attempt failed.</summary>
    /// <exception cref="InvalidOperationException">No hub could be reached. The message says why.</exception>
    public async Task WaitUntilConnectedAsync(CancellationToken ct)
    {
        Task<string?> attempt;
        lock (_lock)
        {
            if (_link is not null) return;
            attempt = _attempt.Task;
            if (_resting && _retryNow.CurrentCount == 0) _retryNow.Release();
        }
        if (await attempt.WaitAsync(ct).ConfigureAwait(false) is { } problem) throw new InvalidOperationException(problem);
    }

    public override BacnetAddress GetBroadcastAddress() => new(BacnetAddressTypes.None, 0xFFFF, (byte[])ScMessage.Broadcast.Clone());

    public override int Send(byte[] buffer, int offset, int dataLength, BacnetAddress address, bool waitForTransmission, int timeout)
    {
        var link = _link ?? throw new InvalidOperationException("Not connected to the BACnet/SC hub.");
        if (dataLength > link.MaxNpdu) throw new InvalidOperationException($"The message is too large for the hub, which takes {link.MaxNpdu} bytes.");
        link.Outgoing.Writer.TryWrite(new ScMessage(ScFunction.EncapsulatedNpdu, NextId(), null, address.adr, buffer.AsSpan(offset, dataLength).ToArray()).Encode());
        return dataLength;
    }

    private ushort NextId() => (ushort)Interlocked.Increment(ref _nextId);

    public override void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        // Long enough to say goodbye to a hub that answers, without holding the window up for one that does not.
        var ended = _loop is null || _loop.Wait(TimeSpan.FromMilliseconds(600));
        if (ended) _credentials?.Dispose();
        else _loop!.ContinueWith(_ => _credentials?.Dispose(), TaskScheduler.Default);
    }

    // ---- staying connected ----

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        var wait = TimeSpan.FromSeconds(5);
        Link? next = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? problem = null;
                if (next is null) (next, problem) = await TryHubsAsync(ct).ConfigureAwait(false);
                TaskCompletionSource<string?> finished;
                lock (_lock)
                {
                    _link = next;
                    _resting = next is null;
                    (finished, _attempt) = (_attempt, NewAttempt());
                }
                if (next is null)
                {
                    StateChanged?.Invoke("BACnet/SC, not connected");
                    finished.SetResult(problem);
                    // Backs off so that a hub coming back to life is not swamped, unless someone is waiting.
                    if (await _retryNow.WaitAsync(wait, ct).ConfigureAwait(false)) wait = TimeSpan.FromSeconds(5);
                    else wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 60));
                    lock (_lock) _resting = false;
                    continue;
                }

                wait = TimeSpan.FromSeconds(5);
                StateChanged?.Invoke($"BACnet/SC, {(next.IsFailover ? "failover" : "primary")} hub {next.Uri.Authority}");
                finished.SetResult(null);
                var link = next;
                try { next = await ServeAsync(link, ct).ConfigureAwait(false); }
                finally
                {
                    lock (_lock) _link = null;
                    await CloseAsync(link).ConfigureAwait(false);
                }
                if (next is null && !ct.IsCancellationRequested)
                {
                    StateChanged?.Invoke("BACnet/SC, connection lost, reconnecting...");
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (next is not null) await CloseAsync(next).ConfigureAwait(false);
            _attempt.TrySetCanceled(CancellationToken.None);
        }
    }

    private async Task<(Link?, string?)> TryHubsAsync(CancellationToken ct)
    {
        var problems = new List<string>();
        foreach (var (text, isFailover) in new[] { (_settings.ScHub, false), (_settings.ScFailoverHub, true) })
        {
            if (text.Length == 0) continue;
            var uri = new Uri(text);
            StateChanged?.Invoke($"BACnet/SC, connecting to {uri.Authority}...");
            try { return (await OpenAsync(uri, isFailover, ct).ConfigureAwait(false), null); }
            catch (InvalidOperationException e) { problems.Add(problems.Count == 0 ? e.Message : $"Failover hub: {e.Message}"); }
        }
        return (null, string.Join(" ", problems));
    }

    // ---- connecting ----

    /// <exception cref="InvalidOperationException">It failed. The message says why.</exception>
    private async Task<Link> OpenAsync(Uri uri, bool isFailover, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            string? distrust = null;
            var secured = false;
            var handler = new SocketsHttpHandler
            {
                UseProxy = false, // hubs are on the building's network, which a web proxy does not serve
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls13, // required by the standard
                    ClientCertificateContext = SslStreamCertificateContext.Create(_credentials!.Certificate, _credentials.Chain, offline: true),
                    RemoteCertificateValidationCallback = (_, certificate, chain, _) =>
                    {
                        distrust = _credentials.Distrust(certificate as X509Certificate2, chain?.ChainPolicy.ExtraStore ?? []);
                        secured = distrust is null;
                        return secured;
                    },
                },
            };
            var socket = new ClientWebSocket();
            socket.Options.AddSubProtocol("hub.bsc.bacnet.org");
            socket.Options.KeepAliveInterval = TimeSpan.Zero; // BACnet/SC has a heartbeat of its own
            var invoker = new HttpMessageInvoker(handler);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(OpenTimeout);
            try
            {
                await socket.ConnectAsync(uri, invoker, timeout.Token).ConfigureAwait(false);
                if (socket.SubProtocol != "hub.bsc.bacnet.org") throw new InvalidOperationException($"{uri.Authority} did not answer as a BACnet/SC hub.");

                var payload = new byte[26];
                _vmac.CopyTo(payload, 0);
                DeviceIdentity.Uuid.CopyTo(payload, 6);
                BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(22), MaxMessage);
                BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(24), MaxNpdu);
                var request = new ScMessage(ScFunction.ConnectRequest, NextId(), null, null, payload);
                await socket.SendAsync(request.Encode(), WebSocketMessageType.Binary, true, timeout.Token).ConfigureAwait(false);

                while (true)
                {
                    if (await ReceiveAsync(socket, timeout.Token).ConfigureAwait(false) is not { } data) throw new InvalidOperationException($"{uri.Authority} closed the connection when asked to accept this program as a node.");
                    if (ScMessage.Decode(data) is not { } reply || reply.Id != request.Id) continue;
                    if (reply.Function == ScFunction.ConnectAccept && reply.Payload.Length >= 26)
                        return new Link(socket, invoker, uri, isFailover, BinaryPrimitives.ReadUInt16BigEndian(reply.Payload.Span[24..]));
                    if (reply.RefusalOf(ScFunction.ConnectRequest) is not { } refusal) continue;
                    if (refusal.Code == DuplicateVmac && attempt < 4) { _vmac = NewVmac(); break; }
                    throw new InvalidOperationException($"{uri.Authority} refused this program as a node (error {refusal.Code}{(refusal.Details.Length > 0 ? $", {refusal.Details}" : "")}).");
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                socket.Dispose();
                invoker.Dispose();
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                if (e is InvalidOperationException) throw;
                throw new InvalidOperationException(distrust ?? Explain(e, uri, secured, timeout.IsCancellationRequested));
            }
            socket.Dispose(); // another node has our address: go round again with a new one
            invoker.Dispose();
        }
    }

    private static string Explain(Exception e, Uri uri, bool secured, bool timedOut)
    {
        var hub = uri.Authority;
        var all = new List<Exception>();
        for (var x = e; x is not null; x = x.InnerException) all.Add(x);

        if (all.OfType<SocketException>().FirstOrDefault() is { } s && !secured)
            return s.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => $"The name {uri.Host} could not be found.",
                SocketError.ConnectionRefused => $"{uri.Host} is there, but nothing is listening on TCP port {uri.Port}.",
                SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable => $"{hub} could not be reached.",
                _ => $"The connection to {hub} failed: {s.Message}",
            };
        if (timedOut) return secured ? $"{hub} accepted a secure connection but then did not respond." : $"{hub} did not answer within {OpenTimeout.TotalSeconds:0} seconds.";
        if (all.OfType<WebSocketException>().FirstOrDefault(w => w.WebSocketErrorCode == WebSocketError.NotAWebSocket) is { } refused && secured && !all.Any(x => x is IOException))
            return $"{hub} is not accepting BACnet/SC nodes at this address ({refused.Message.TrimEnd('.')}).";
        // With TLS 1.3 the hub only judges our certificate after our side of the handshake is complete.
        if (secured) return $"{hub} closed the connection after seeing this program's certificate. Check that the hub trusts the CA that issued it.";
        if (OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build < 20348)
            return "BACnet/SC needs TLS 1.3, which this version of Windows does not provide. Use Windows 11, or Windows Server 2022 or later.";
        if (all.OfType<AuthenticationException>().LastOrDefault() is { } a)
            return $"No secure connection could be agreed with {hub}. It must support TLS 1.3. ({(a.InnerException ?? a).Message.TrimEnd('.')})";
        return $"No secure connection could be made to {hub}: {all[^1].Message}";
    }

    // ---- while connected ----

    private sealed class Link(ClientWebSocket socket, HttpMessageInvoker invoker, Uri uri, bool isFailover, int maxNpdu)
    {
        public ClientWebSocket Socket => socket;
        public HttpMessageInvoker Invoker => invoker;
        public Uri Uri => uri;
        public bool IsFailover => isFailover;
        public int MaxNpdu => maxNpdu;
        public Channel<byte[]> Outgoing { get; } = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });

        /// <summary>Set once the hub has asked to disconnect or the connection has failed, so there is nobody to say goodbye to.</summary>
        public bool Ended { get; set; }
    }

    /// <summary>Runs a connection until it ends. Returns a connection to the primary hub if it was given up for that.</summary>
    private async Task<Link?> ServeAsync(Link link, CancellationToken ct)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sending = SendQueuedAsync(link);
        var primary = link.IsFailover ? WaitForPrimaryAsync(ending.Token) : null;
        Link? better = null;
        try
        {
            var receiving = ReceiveAsync(link.Socket, CancellationToken.None);
            var waitingForHeartbeat = false;
            while (true)
            {
                // Silence is checked with a heartbeat, and a heartbeat that goes unanswered ends the connection.
                var quiet = Task.Delay(waitingForHeartbeat ? OpenTimeout : Idle, ending.Token);
                var first = await Task.WhenAny(primary is null ? [receiving, quiet, sending] : [receiving, quiet, sending, primary]).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return null;
                if (first == sending) { link.Ended = true; return null; }
                if (first == primary) return better = await primary!.ConfigureAwait(false);
                if (first == quiet)
                {
                    if (waitingForHeartbeat) { link.Ended = true; return null; }
                    waitingForHeartbeat = true;
                    Reply(link, new ScMessage(ScFunction.HeartbeatRequest, NextId(), null, null, default));
                    continue;
                }

                byte[]? data;
                try { data = await receiving.ConfigureAwait(false); }
                catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { data = null; }
                if (data is null) { link.Ended = true; return null; }
                waitingForHeartbeat = false;
                if (ScMessage.Decode(data) is { } message && !Handle(link, message))
                {
                    await Task.Delay(100, ct).ConfigureAwait(false); // lets the acknowledgement go out
                    link.Ended = true;
                    return null;
                }
                receiving = ReceiveAsync(link.Socket, CancellationToken.None);
            }
        }
        finally
        {
            ending.Cancel();
            if (primary is not null && better is null)
                _ = primary.ContinueWith(async t => { if (t.IsCompletedSuccessfully) await CloseAsync(t.Result).ConfigureAwait(false); }, TaskScheduler.Default);
        }
    }

    private async Task<Link> WaitForPrimaryAsync(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(PrimaryRetry, ct).ConfigureAwait(false);
            try { return await OpenAsync(new Uri(_settings.ScHub), false, ct).ConfigureAwait(false); }
            catch (InvalidOperationException) { /* still away */ }
        }
    }

    private static void Reply(Link link, ScMessage message) => link.Outgoing.Writer.TryWrite(message.Encode());

    /// <summary>Returns false if the hub is ending the connection.</summary>
    private bool Handle(Link link, ScMessage m)
    {
        // Nobody answers a broadcast with a refusal, or the whole network would at once.
        var answer = !m.IsBroadcast;
        if (m.NotUnderstood != 0)
        {
            if (answer && m.Function is not ScFunction.Result) Reply(link, m.Refuse(HeaderNotUnderstood, m.NotUnderstood));
            return true;
        }
        switch (m.Function)
        {
            case ScFunction.EncapsulatedNpdu:
                if (m.Origin is null || m.Payload.IsEmpty) return true;
                var npdu = m.Payload.ToArray();
                try { InvokeMessageRecieved(npdu, 0, npdu.Length, new BacnetAddress(BacnetAddressTypes.None, 0, m.Origin)); }
                catch (Exception e) when (e is not OutOfMemoryException) { /* one bad message must not end the connection */ }
                return true;
            case ScFunction.HeartbeatRequest:
                Reply(link, new ScMessage(ScFunction.HeartbeatAck, m.Id, null, m.Origin, default));
                return true;
            case ScFunction.DisconnectRequest:
                Reply(link, new ScMessage(ScFunction.DisconnectAck, m.Id, null, m.Origin, default));
                return false;
            case ScFunction.AdvertisementSolicitation:
                // Hub in use, no direct connections, and the largest message and NPDU taken.
                Reply(link, new ScMessage(ScFunction.Advertisement, NextId(), null, m.Origin, new byte[]
                    { (byte)(link.IsFailover ? 2 : 1), 0, MaxMessage >> 8, MaxMessage & 255, MaxNpdu >> 8, MaxNpdu & 255 }));
                return true;
            case ScFunction.AddressResolution:
                if (answer) Reply(link, m.Refuse(NotSupported));
                return true;
            case ScFunction.Proprietary:
                if (answer) Reply(link, m.Refuse(UnknownProprietary));
                return true;
            case > ScFunction.Proprietary:
                if (answer) Reply(link, m.Refuse(UnknownFunction));
                return true;
            default:
                return true;
        }
    }

    private static async Task SendQueuedAsync(Link link)
    {
        try
        {
            await foreach (var message in link.Outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                using var timeout = new CancellationTokenSource(OpenTimeout);
                await link.Socket.SendAsync(message, WebSocketMessageType.Binary, true, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
    }

    private async Task CloseAsync(Link link)
    {
        try
        {
            if (!link.Ended)
            {
                Reply(link, new ScMessage(ScFunction.DisconnectRequest, NextId(), null, null, default));
                await Task.Delay(150).ConfigureAwait(false);
            }
            link.Outgoing.Writer.TryComplete();
            using var timeout = new CancellationTokenSource(300);
            if (link.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await link.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
        link.Socket.Dispose();
        link.Invoker.Dispose();
    }

    /// <summary>One whole message, or null if the hub has closed the connection.</summary>
    private static async Task<byte[]?> ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[65536]; // far above what we say we accept, and the most the standard allows
        var length = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            length += part.Count;
            if (part.EndOfMessage) return buffer[..length];
            if (length == buffer.Length) return null;
        }
    }
}
