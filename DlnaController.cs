using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace LanCast;

public sealed class DlnaController : IDisposable
{
    public const string DefaultLiveStreamProtocolInfo = "http-get:*:video/mpeg:DLNA.ORG_OP=00;DLNA.ORG_CI=1";
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(8) };

    public async Task PlayAsync(DlnaRenderer renderer, Uri mediaUrl, string mediaProtocolInfo, CancellationToken cancellationToken = default)
    {
        XNamespace didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
        XNamespace dlna = "urn:schemas-dlna-org:metadata-1-0/";
        var didlXml = new XDocument(new XElement(didl + "DIDL-Lite",
            new XAttribute(XNamespace.Xmlns + "dc", dc), new XAttribute(XNamespace.Xmlns + "upnp", upnp),
            new XAttribute(XNamespace.Xmlns + "dlna", dlna),
            new XElement(didl + "item", new XAttribute("id", "0"), new XAttribute("parentID", "-1"), new XAttribute("restricted", "1"),
                new XElement(dc + "title", "LanCast · 电脑屏幕"),
                new XElement(upnp + "class", "object.item.videoItem"),
                new XElement(didl + "res",
                    new XAttribute("protocolInfo", mediaProtocolInfo),
                    mediaUrl.AbsoluteUri))));

        var metadata = didlXml.ToString(SaveOptions.DisableFormatting);
        var escapedMetadata = SecurityElementEscape(metadata);
        await SendActionAsync(renderer, "SetAVTransportURI",
            $"<InstanceID>0</InstanceID><CurrentURI>{SecurityElementEscape(mediaUrl.AbsoluteUri)}</CurrentURI><CurrentURIMetaData>{escapedMetadata}</CurrentURIMetaData>", cancellationToken);
        await SendActionAsync(renderer, "Play", "<InstanceID>0</InstanceID><Speed>1</Speed>", cancellationToken);
    }

    public Task StopAsync(DlnaRenderer renderer, CancellationToken cancellationToken = default) =>
        SendActionAsync(renderer, "Stop", "<InstanceID>0</InstanceID>", cancellationToken);

    public async Task<IReadOnlyList<string>> GetSinkProtocolsAsync(DlnaRenderer renderer, CancellationToken cancellationToken = default)
    {
        if (renderer.ConnectionManagerControlUrl is null || string.IsNullOrWhiteSpace(renderer.ConnectionManagerServiceType))
            return [];

        var result = await SendActionAsync(renderer, "GetProtocolInfo", "", cancellationToken,
            renderer.ConnectionManagerControlUrl, renderer.ConnectionManagerServiceType);
        var sink = result?.Descendants().FirstOrDefault(element => element.Name.LocalName == "Sink")?.Value;
        var protocols = (sink ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return protocols;
    }

    public async Task<string> SelectVideoProtocolInfoAsync(DlnaRenderer renderer, CancellationToken cancellationToken = default)
    {
        var protocols = renderer.SinkProtocols;
        if (protocols is null || protocols.Count == 0)
        {
            protocols = await GetSinkProtocolsAsync(renderer, cancellationToken);
            if (protocols.Count == 0) return DefaultLiveStreamProtocolInfo;
        }

        return SelectVideoProtocolInfo(renderer.Name, protocols);
    }

    public static string SelectVideoProtocolInfo(string rendererName, IReadOnlyList<string> protocols)
    {
        var declared = protocols.SelectMany(value => value.Split(':', StringSplitOptions.None).Length >= 4
                ? new[] { value }
                : Array.Empty<string>())
            .ToArray();

        // A named DLNA profile is only valid if the TV explicitly advertises it.
        var compatibleAvcProfile = declared.FirstOrDefault(value =>
        {
            var fields = value.Split(':', StringSplitOptions.None);
            return fields.Length >= 4 && fields[0].Equals("http-get", StringComparison.OrdinalIgnoreCase) &&
                fields[2].Equals("video/mpeg", StringComparison.OrdinalIgnoreCase) &&
                fields[3].Contains("DLNA.ORG_PN=AVC_TS_MP_HD_AAC_MULT5_ISO", StringComparison.OrdinalIgnoreCase);
        });
        if (compatibleAvcProfile is not null)
        {
            var fields = compatibleAvcProfile.Split(':', StringSplitOptions.None);
            var selected = $"{fields[0]}:{fields[1]}:{fields[2]}:DLNA.ORG_PN=AVC_TS_MP_HD_AAC_MULT5_ISO;DLNA.ORG_OP=00;DLNA.ORG_CI=1;DLNA.ORG_FLAGS=01700000000000000000000000000000";

            return selected;
        }

        // Prefer the explicit MPEG-2 TS MIME type when advertised. Some DLNA
        // clients otherwise treat video/mpeg as a file and prebuffer aggressively.
        var genericTransportStream = declared.FirstOrDefault(value =>
        {
            var fields = value.Split(':', StringSplitOptions.None);
            return fields.Length >= 4 && fields[0].Equals("http-get", StringComparison.OrdinalIgnoreCase) &&
                fields[2].Equals("video/MP2T", StringComparison.OrdinalIgnoreCase) &&
                (fields[3] == "*" || (!fields[3].Contains("DLNA.ORG_PN=", StringComparison.OrdinalIgnoreCase) &&
                    !fields[3].Contains("DLNA.ORG_CI=", StringComparison.OrdinalIgnoreCase)));
        });
        if (genericTransportStream is not null)
        {
            var fields = genericTransportStream.Split(':', StringSplitOptions.None);
            var selected = $"{fields[0]}:{fields[1]}:{fields[2]}:DLNA.ORG_OP=00;DLNA.ORG_CI=1;DLNA.ORG_FLAGS=01700000000000000000000000000000";

            return selected;
        }

        var genericMpeg = declared.FirstOrDefault(value =>
        {
            var fields = value.Split(':', StringSplitOptions.None);
            return fields.Length >= 4 && fields[0].Equals("http-get", StringComparison.OrdinalIgnoreCase) &&
                fields[2].Equals("video/mpeg", StringComparison.OrdinalIgnoreCase) &&
                (fields[3] == "*" || (!fields[3].Contains("DLNA.ORG_PN=", StringComparison.OrdinalIgnoreCase) &&
                    !fields[3].Contains("DLNA.ORG_CI=", StringComparison.OrdinalIgnoreCase)));
        });
        if (genericMpeg is not null)
        {
            var fields = genericMpeg.Split(':', StringSplitOptions.None);
            var selected = $"{fields[0]}:{fields[1]}:{fields[2]}:DLNA.ORG_OP=00;DLNA.ORG_CI=1;DLNA.ORG_FLAGS=01700000000000000000000000000000";

            return selected;
        }

        throw new InvalidOperationException($"电视“{rendererName}”未声明支持 H.264 MPEG-TS。请改用电视的官方屏幕镜像/投屏接收协议。");
    }

    private async Task<XDocument?> SendActionAsync(DlnaRenderer renderer, string action, string arguments,
        CancellationToken cancellationToken, Uri? controlUrl = null, string? serviceType = null)
    {
        controlUrl ??= renderer.ControlUrl;
        serviceType ??= renderer.ServiceType;

        var soap = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:{action} xmlns:u=\"{serviceType}\">{arguments}</u:{action}></s:Body></s:Envelope>";
        using var request = new HttpRequestMessage(HttpMethod.Post, controlUrl);
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#{action}\"");
        request.Content = new StringContent(soap, Encoding.UTF8, "text/xml");
        using var response = await _http.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"电视未接受 {action} 命令（HTTP {(int)response.StatusCode}）。{ExtractSoapFault(detail)}");
        }

        if (action == "GetProtocolInfo")
        {
            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            return XDocument.Parse(xml);
        }

        return null;
    }

    private static string SecurityElementEscape(string value) =>
        System.Security.SecurityElement.Escape(value) ?? value;

    private static string ExtractSoapFault(string xml)
    {
        try
        {
            var fault = XDocument.Parse(xml).Descendants().FirstOrDefault(element => element.Name.LocalName is "errorDescription" or "faultstring");
            return string.IsNullOrWhiteSpace(fault?.Value) ? string.Empty : $"电视提示：{fault.Value}";
        }
        catch (System.Xml.XmlException) { return string.Empty; }
    }

    public void Dispose() => _http.Dispose();
}
