using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TclRemote;

internal static class TvDiscovery
{
    private static readonly IPEndPoint SsdpEndpoint = new(IPAddress.Parse("239.255.255.250"), 1900);
    private static readonly byte[] DialSearch = Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\n" +
        "HOST: 239.255.255.250:1900\r\n" +
        "MAN: \"ssdp:discover\"\r\n" +
        "MX: 1\r\n" +
        "ST: urn:dial-multiscreen-org:service:dial:1\r\n\r\n");

    internal static async Task<string[]> FindAddressesAsync(CancellationToken cancellationToken)
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.SupportsMulticast)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork &&
                AdbClient.NormalizeEndpoint(address.ToString()) is not null)
            .Distinct()
            .ToArray();

        var replies = await Task.WhenAll(addresses.Select(address => SearchAsync(address, cancellationToken)));
        var locations = replies.SelectMany(reply => reply).Distinct().ToArray();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(2),
            MaxResponseContentBufferSize = 32 * 1024
        };
        var matches = await Task.WhenAll(locations.Select(location => IdentifyTclAsync(client, location, cancellationToken)));
        return matches.OfType<string>().Distinct().ToArray();
    }

    private static async Task<HashSet<Uri>> SearchAsync(IPAddress address, CancellationToken cancellationToken)
    {
        var locations = new HashSet<Uri>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1800));
        try
        {
            using var socket = new UdpClient(new IPEndPoint(address, 0));
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            await socket.SendAsync(DialSearch, SsdpEndpoint, deadline.Token);

            while (!deadline.IsCancellationRequested)
            {
                var response = await socket.ReceiveAsync(deadline.Token);
                var source = response.RemoteEndPoint.Address;
                if (source.Equals(address) || AdbClient.NormalizeEndpoint(source.ToString()) is null)
                    continue;

                var lines = Encoding.ASCII.GetString(response.Buffer).Split("\r\n");
                if (!lines[0].StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase))
                    continue;

                var header = lines.FirstOrDefault(line => line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase));
                if (header is not null
                    && Uri.TryCreate(header["LOCATION:".Length..].Trim(), UriKind.Absolute, out var location)
                    && location.Scheme == Uri.UriSchemeHttp && location.UserInfo.Length == 0
                    && IPAddress.TryParse(location.Host, out var host) && host.Equals(source))
                    locations.Add(location);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (SocketException) { }

        return locations;
    }

    private static async Task<string?> IdentifyTclAsync(HttpClient client, Uri location, CancellationToken cancellationToken)
    {
        try
        {
            var xml = await client.GetStringAsync(location, cancellationToken);
            using var contents = new System.IO.StringReader(xml);
            using var reader = XmlReader.Create(contents, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var root = XDocument.Load(reader).Root;
            if (root is null)
                return null;

            var device = root.Element(root.Name.Namespace + "device");
            var manufacturer = device?.Element(root.Name.Namespace + "manufacturer")?.Value;
            var model = device?.Element(root.Name.Namespace + "modelName")?.Value;
            return manufacturer?.Contains("TCL", StringComparison.OrdinalIgnoreCase) == true
                || string.Equals(model, "Smart TV Pro", StringComparison.OrdinalIgnoreCase)
                ? location.Host : null;
        }
        catch (Exception error) when (error is HttpRequestException or XmlException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
