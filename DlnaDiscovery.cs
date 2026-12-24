using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LanCast;

public static class DlnaDiscovery
{
    private const string MulticastAddress = "239.255.255.250";

    public static async Task<IReadOnlyList<DlnaRenderer>> FindRenderersAsync(
        bool queryCapabilities = true, CancellationToken cancellationToken = default)
    {
        var interfaces = GetDiscoveryInterfaces();
        if (interfaces.Count == 0) throw new InvalidOperationException("没有可用的 IPv4 网卡，请检查以太网或 Wi-Fi 连接。");
        var found = new System.Collections.Concurrent.ConcurrentDictionary<Uri, byte>();
        await Task.WhenAll(interfaces.Select(item => SearchInterfaceAsync(item.Name, item.Address, found, cancellationToken)));
        cancellationToken.ThrowIfCancellationRequested();
        var renderers = new Dictionary<string, DlnaRenderer>(StringComparer.OrdinalIgnoreCase);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };

        foreach (var location in found.Keys)
        {
            try
            {
                if (!IsOnLocalSubnet(location.Host))
                    continue;

                try
                {
                    using var descriptionResponse = await http.GetAsync(location, cancellationToken);
                    if (!descriptionResponse.IsSuccessStatusCode) continue;
                    await using var body = await descriptionResponse.Content.ReadAsStreamAsync(cancellationToken);
                    using var reader = XmlReader.Create(body, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                    var document = XDocument.Load(reader);
                    var device = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "device");
                    var name = device?.Elements().FirstOrDefault(element => element.Name.LocalName == "friendlyName")?.Value.Trim();
                    var id = device?.Elements().FirstOrDefault(element => element.Name.LocalName == "UDN")?.Value.Trim();
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)) continue;

                    var baseText = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "URLBase")?.Value;
                    var baseUri = Uri.TryCreate(baseText, UriKind.Absolute, out var parsedBase) ? parsedBase : location;
                    var services = document.Descendants().Where(element => element.Name.LocalName == "service").ToArray();
                    Uri? transportControlUrl = null;
                    string? transportServiceType = null;
                    Uri? connectionManagerControlUrl = null;
                    string? connectionManagerServiceType = null;
                    foreach (var service in services)
                    {
                        var serviceType = service.Elements().FirstOrDefault(element => element.Name.LocalName == "serviceType")?.Value.Trim();
                        var control = service.Elements().FirstOrDefault(element => element.Name.LocalName == "controlURL")?.Value.Trim();
                        if (serviceType is null ||
                            string.IsNullOrWhiteSpace(control) || !Uri.TryCreate(baseUri, control, out var controlUrl) ||
                            controlUrl.Scheme != Uri.UriSchemeHttp || !IsOnLocalSubnet(controlUrl.Host)) continue;

                        if (serviceType.Contains(":service:AVTransport:", StringComparison.OrdinalIgnoreCase))
                        {
                            transportControlUrl = controlUrl;
                            transportServiceType = serviceType;
                        }
                        else if (serviceType.Contains(":service:ConnectionManager:", StringComparison.OrdinalIgnoreCase))
                        {
                            connectionManagerControlUrl = controlUrl;
                            connectionManagerServiceType = serviceType;
                        }
                    }

                    if (transportControlUrl is not null && transportServiceType is not null)
                    {
                        var sinkProtocols = queryCapabilities
                            ? await ReadSinkProtocolsAsync(http, connectionManagerControlUrl, connectionManagerServiceType, cancellationToken)
                            : Array.Empty<string>();

                        renderers.TryAdd(id, new DlnaRenderer(id, name, location, transportControlUrl, transportServiceType,
                            connectionManagerControlUrl, connectionManagerServiceType, sinkProtocols));
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                catch (HttpRequestException) { }
                catch (XmlException) { }
                catch (IOException) { }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }

        return renderers.Values.OrderBy(renderer => renderer.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static async Task<IReadOnlyList<string>> ReadSinkProtocolsAsync(HttpClient http, Uri? controlUrl,
        string? serviceType, CancellationToken cancellationToken)
    {
        if (controlUrl is null || string.IsNullOrWhiteSpace(serviceType)) return [];
        try
        {
            XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
            XNamespace service = serviceType;
            var envelope = new XDocument(new XElement(soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", soap),
                new XElement(soap + "Body", new XElement(service + "GetProtocolInfo"))));
            using var request = new HttpRequestMessage(HttpMethod.Post, controlUrl);
            request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#GetProtocolInfo\"");
            request.Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml");
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return [];
            var document = XDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var sink = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Sink")?.Value;
            var protocols = (sink ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            return protocols;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or XmlException or TaskCanceledException)
        {
            return [];
        }
    }

    public static IReadOnlyList<(string Name, IPAddress Address)> GetDiscoveryInterfaces() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel && adapter.SupportsMulticast)
            .OrderBy(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 : 1)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses
                .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address.Address))
                .Select(address => (adapter.Name, address.Address))).Distinct().ToArray();

    private static async Task SearchInterfaceAsync(string name, IPAddress address,
        System.Collections.Concurrent.ConcurrentDictionary<Uri, byte> found, CancellationToken cancellationToken)
    {
        try
        {
            using var socket = new UdpClient(AddressFamily.InterNetwork);
            socket.Client.Bind(new IPEndPoint(address, 0));
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);

            using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            window.CancelAfter(TimeSpan.FromSeconds(6));
            var receive = ReceiveAsync();
            for (var round = 0; round < 2; round++)
            {
                foreach (var target in new[] { "urn:schemas-upnp-org:device:MediaRenderer:1", "urn:schemas-upnp-org:service:AVTransport:1", "ssdp:all" })
                {
                    var request = Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: {MulticastAddress}:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {target}\r\n\r\n");
                    await socket.SendAsync(request, new IPEndPoint(IPAddress.Parse(MulticastAddress), 1900), window.Token);
                }
                if (round == 0) await Task.Delay(1000, cancellationToken);
            }
            await receive;

            async Task ReceiveAsync()
            {
                try
                {
                    while (!window.IsCancellationRequested)
                    {
                        var response = await socket.ReceiveAsync(window.Token);
                        var headers = ParseHeaders(Encoding.ASCII.GetString(response.Buffer));
                        if (headers.TryGetValue("location", out var value) && Uri.TryCreate(value, UriKind.Absolute, out var location) &&
                            location.Scheme == Uri.UriSchemeHttp)
                        {
                            found.TryAdd(location, 0);
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }
        }
        catch (SocketException) { }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    private static Dictionary<string, string> ParseHeaders(string response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in response.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return headers;
    }

    private static bool IsOnLocalSubnet(string host)
    {
        if (!IPAddress.TryParse(host, out var address))
        {
            try { address = Dns.GetHostAddresses(host).FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)!; }
            catch (SocketException) { return false; }
        }

        if (address is null || address.AddressFamily != AddressFamily.InterNetwork) return false;
        if (IPAddress.IsLoopback(address)) return true;

        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var prefixLength = unicast.PrefixLength;
                var mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
                var local = ToUInt32(unicast.Address);
                if ((local & mask) == (ToUInt32(address) & mask)) return true;
            }
        }
        return false;
    }

    private static uint ToUInt32(IPAddress address) =>
        ((uint)address.GetAddressBytes()[0] << 24) | ((uint)address.GetAddressBytes()[1] << 16) |
        ((uint)address.GetAddressBytes()[2] << 8) | address.GetAddressBytes()[3];
}
