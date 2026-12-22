using System.Net;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server;

public sealed record WakeResult(bool Sent, IReadOnlyList<string> Via, string Message);

/// <summary>
/// Turns PCs on with Wake-on-LAN. The server sends the packet itself when the PC is on its
/// network; for PCs elsewhere (your parents' house) it asks another PC that's online there to send it.
/// "There" is the device's own network, not the address it reached the server from: a host on a VPN looks
/// like a neighbour of the server, but its VPN is off too when it's off.
/// </summary>
public sealed class WakeService(Store store, LiveHub live, Discovery.INetworkProbe probe, TimeProvider time, ILogger<WakeService> log)
{
    public async Task<WakeResult> WakeAsync(Guid deviceId, string actor, CancellationToken ct)
    {
        if (store.GetDevice(deviceId) is not { Device.Revoked: false } detail)
            return new WakeResult(false, [], "That PC isn't enrolled.");
        var device = detail.Device;
        // Real network cards only: containers, VPNs and other virtual adapters can't be woken or reached.
        var all = (detail.Inventory?.Networks ?? []).Where(a => WakeOnLan.ParseMac(a.MacAddress) is not null).ToList();
        var adapters = all.Where(a => !Discovery.SystemNetworkProbe.IsVirtual(a.Name)).ToList();
        if (adapters.Count == 0) adapters = all;
        var macs = adapters.Select(a => WakeOnLan.ParseMac(a.MacAddress)).OfType<byte[]>().Select(WakeOnLan.FormatMac).Distinct().ToList();
        if (macs.Count == 0)
            return new WakeResult(false, [], "DeviceHaven doesn't know this PC's network card address yet. It's read with the PC's inventory.");

        var own = adapters.SelectMany(a => a.Ipv4).Append(device.PrimaryIp).Where(ip => WakeOnLan.SubnetBroadcast(ip) is not null).Distinct().ToList();
        if (own.Count == 0 && device.LastIp is not null) own.Add(device.LastIp);
        var networks = own.Select(WakeOnLan.SubnetBroadcast).OfType<string>().Distinct().Take(WakeOnLan.MaxBroadcasts - 1).ToList();
        var broadcasts = networks.Append("255.255.255.255").ToList();
        // Seen from the internet: only devices behind the same internet address are at the same place.
        var internet = IPAddress.TryParse(device.LastIp, out var seen) && !WakeOnLan.IsPrivate(seen.IsIPv4MappedToIPv6 ? seen.MapToIPv4() : seen) && !IPAddress.IsLoopback(seen) ? device.LastIp : null;

        var via = new List<string>();
        if (internet is null && own.Any(ip => probe.LocalAddresses().Any(l => SameNetwork(l.Address, l.Prefix, ip!))))
        {
            try
            {
                if (await WakeOnLan.SendAsync(macs, broadcasts, ct).ConfigureAwait(false) > 0) via.Add("the server");
            }
            catch (System.Net.Sockets.SocketException ex) { log.LogWarning(ex, "Couldn't send a wake-up from the server"); }
        }

        // Other devices online on the same network. One seen from a different internet address is at another
        // place that happens to use the same addresses; one on a VPN can't be told apart, and asking it does no harm.
        var recently = time.GetUtcNow() - TimeSpan.FromMinutes(15);
        var relays = store.ListDevices()
            .Where(d => d.Id != device.Id && !d.Revoked && (live.IsConnected(d.Id) || d.LastSeen > recently))
            .Where(d => networks.Contains(WakeOnLan.SubnetBroadcast(d.PrimaryIp) ?? ""))
            .Where(d => internet is null || d.LastIp == device.LastIp || WakeOnLan.SubnetBroadcast(d.LastIp) is not null)
            .OrderByDescending(d => d.LastIp == device.LastIp).ThenByDescending(d => live.IsConnected(d.Id)).ThenByDescending(d => d.LastSeen)
            .Take(2).ToList();
        var payload = JsonSerializer.Serialize(new WakePayload(macs, broadcasts, device.Hostname), ProtocolJson.Default.WakePayload);
        foreach (var relay in relays)
        {
            store.CreateCommand(relay.Id, CommandKinds.SendWake, payload, actor);
            via.Add(relay.Hostname);
        }

        store.Audit(actor, "device.wake", device.Hostname, via.Count > 0 ? $"via {string.Join(", ", via)}" : "nothing on its network could send it");
        return via.Count > 0
            ? new WakeResult(true, via, $"Wake-up sent by {string.Join(" and ", via)}. A PC set up for Wake-on-LAN starts in a minute or two.")
            : new WakeResult(false, [], "Nothing on that PC's network can send the wake-up: the server isn't there, and no other PC there is online.");
    }

    private static bool SameNetwork(IPAddress server, int prefix, string address) =>
        IPAddress.TryParse(address, out var ip) && prefix is >= 8 and <= 32 && new IPNetwork(Mask(server, prefix), prefix).Contains(ip);

    private static IPAddress Mask(IPAddress address, int prefix)
    {
        var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()) & (uint.MaxValue << (32 - prefix));
        var bytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }
}
