using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using LanBridge.Protocol;

namespace LanBridge.Service;

internal sealed record SiteRegistration(Site Site, string[] AllowedUsers);
internal readonly record struct Ipv4Network(uint Start, uint End, int Prefix)
{
    public static Ipv4Network Parse(string text)
    {
        var parts = text.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var prefix) || prefix is < 1 or > 30)
            throw new FormatException();
        return From(Number(parts[0]), prefix);
    }

    public static uint Number(string text)
    {
        if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new FormatException();
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
    }

    public static Ipv4Network From(uint address, int prefix)
    {
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        return new(address & mask, address | ~mask, prefix);
    }

    public bool ContainsHost(string address)
    {
        var number = Number(address);
        return number > Start && number < End;
    }

    public bool Overlaps(Ipv4Network other) => Start <= other.End && other.Start <= End;
    public string Mask => new IPAddress(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(uint.MaxValue << (32 - Prefix))).ToString();
}

internal static class SiteStore
{
    public static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LanBridge");
    private static readonly string Profiles = Path.Combine(Root, "profiles");
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static Site[] ForUser(string sid)
    {
        var file = Path.Combine(Profiles, "sites.json");
        if (!File.Exists(file))
            return [];
        var registrations = JsonSerializer.Deserialize<SiteRegistration[]>(File.ReadAllText(file), Json)
            ?? throw new InvalidDataException();
        if (registrations.Length > 200)
            throw new InvalidDataException();
        return registrations.Where(item => item.AllowedUsers.Contains(sid, StringComparer.OrdinalIgnoreCase))
            .Select(item => Validate(item.Site)).ToArray();
    }

    private static Site Validate(Site site)
    {
        if (!Regex.IsMatch(site.Id, "^[a-z0-9][a-z0-9-]{0,47}$") || string.IsNullOrWhiteSpace(site.Name) ||
            site.Name.Length > 64 || site.Location.Length > 96 || site.Port is < 0 or > 65535 ||
            (site.Target is not null && site.Port == 0))
            throw new InvalidDataException();
        var network = Ipv4Network.Parse(site.Network);
        if (!network.ContainsHost(site.Address) || (site.Target is not null && !network.ContainsHost(site.Target)))
            throw new InvalidDataException();
        return site;
    }

    public static string ProfilePath(Site site) => Path.Combine(Profiles, site.Id + ".ovpn");

    public static NetworkInterface? Tap() => NetworkInterface.GetAllNetworkInterfaces()
        .FirstOrDefault(adapter => adapter.Name.Equals(BridgePipe.Adapter, StringComparison.OrdinalIgnoreCase) &&
            adapter.Description.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase));

    public static string? Overlap(Site site)
    {
        var network = Ipv4Network.Parse(site.Network);
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.Name.Equals(BridgePipe.Adapter, StringComparison.OrdinalIgnoreCase) ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback || adapter.OperationalStatus != OperationalStatus.Up)
                continue;
            foreach (var ip in adapter.GetIPProperties().UnicastAddresses.Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                if (network.Overlaps(Ipv4Network.From(Ipv4Network.Number(ip.Address.ToString()), ip.PrefixLength)))
                    return $"{adapter.Name}（{ip.Address}/{ip.PrefixLength}）";
            }
        }
        return null;
    }
}


