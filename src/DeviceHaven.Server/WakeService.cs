using System.Net;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server;

public sealed record WakeResult(bool Sent, IReadOnlyList<string> Via, string Message);

/// <summary>
/// Turns PCs on with Wake-on-LAN. The server sends the packet itself when the PC is on its
/// network; for PCs elsewhere (your parents' house) it asks another PC that's online there to send it.
/// </summary>
public sealed class WakeService(Store store, LiveHub live, TimeProvider time, ILogger<WakeService> log)
{
    public async Task<WakeResult> WakeAsync(Guid deviceId, string actor, CancellationToken ct)
    {
        if (store.GetDevice(deviceId) is not { Device.Revoked: false } detail)
            return new WakeResult(false, [], "That PC isn't enrolled.");
        var device = detail.Device;
        var adapters = detail.Inventory?.Networks ?? [];
        var macs = adapters.Select(a => WakeOnLan.ParseMac(a.MacAddress)).OfType<byte[]>().Select(WakeOnLan.FormatMac).Distinct().ToList();
        if (macs.Count == 0)
            return new WakeResult(false, [], "DeviceHaven doesn't know this PC's network card address yet. It's read with the PC's inventory.");

        var broadcasts = adapters.SelectMany(a => a.Ipv4).Append(device.PrimaryIp).Append(device.LastIp)
            .Select(WakeOnLan.SubnetBroadcast).OfType<string>().Distinct().Take(WakeOnLan.MaxBroadcasts - 1).Append("255.255.255.255").ToList();

        var via = new List<string>();
        // The PC reached the server without going through a router (a private address): the server is on its network.
        if (IPAddress.TryParse(device.LastIp, out var seen) && WakeOnLan.IsPrivate(seen))
        {
            try
            {
                if (await WakeOnLan.SendAsync(macs, broadcasts, ct).ConfigureAwait(false) > 0) via.Add("the server");
            }
            catch (System.Net.Sockets.SocketException ex) { log.LogWarning(ex, "Couldn't send a wake-up from the server"); }
        }

        // Other PCs online at the same place: behind the same internet address, or on the same private network.
        var site = WakeOnLan.SubnetBroadcast(device.LastIp);
        var recently = time.GetUtcNow() - TimeSpan.FromMinutes(15);
        var relays = store.ListDevices()
            .Where(d => d.Id != device.Id && !d.Revoked && (live.IsConnected(d.Id) || d.LastSeen > recently))
            .Where(d => (d.LastIp is not null && d.LastIp == device.LastIp && site is null) || (site is not null && WakeOnLan.SubnetBroadcast(d.LastIp) == site))
            .Where(d => broadcasts.Contains(WakeOnLan.SubnetBroadcast(d.PrimaryIp) ?? ""))
            .OrderByDescending(d => live.IsConnected(d.Id)).ThenByDescending(d => d.LastSeen)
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
}
