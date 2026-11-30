using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>Writes agent.json from installer arguments, checking them first.</summary>
public static class Setup
{
    public static int Configure(string[] args, AgentStore store)
    {
        string? server = null, fingerprint = null, code = null, allowScripts = null;
        for (var i = 0; i < args.Length - 1; i += 2)
        {
            var value = args[i + 1];
            switch (args[i].ToLowerInvariant())
            {
                case "--server": server = value; break;
                case "--fingerprint": fingerprint = value; break;
                case "--code": code = value; break;
                case "--allow-scripts": allowScripts = value; break;
                default:
                    Console.Error.WriteLine($"Unknown option {args[i]}");
                    return 2;
            }
        }

        // Upgrade that only changes the scripts lock.
        if (server is null && fingerprint is null && allowScripts?.Trim() is "0" or "1")
        {
            var existing = store.LoadConfig();
            existing.AllowScripts = allowScripts.Trim() == "1";
            store.SaveConfig(existing);
            Console.WriteLine($"Scripts and remote tools {(existing.ScriptsAllowed ? "allowed" : "blocked")} on this PC.");
            return 0;
        }

        if (server is null || !Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            Console.Error.WriteLine("--server must be an https:// address, e.g. https://devicehaven:8443");
            return 2;
        }
        if (fingerprint is null || Fingerprint.Normalize(fingerprint).Length != 64)
        {
            Console.Error.WriteLine("--fingerprint must be the server's SHA-256 fingerprint, shown with each enrolment code.");
            return 2;
        }

        var config = store.LoadConfig();
        config.ServerUrl = uri.GetLeftPart(UriPartial.Authority);
        config.Fingerprint = Fingerprint.Normalize(fingerprint);
        if (!string.IsNullOrWhiteSpace(code)) config.EnrollmentCode = code.Trim();
        // Only change the lock when the installer says so; an upgrade without ALLOWSCRIPTS keeps it.
        if (allowScripts?.Trim() is "0" or "1") config.AllowScripts = allowScripts.Trim() == "1";
        store.SaveConfig(config);
        if (OperatingSystem.IsWindows()) new RegistryPendingConfigSource().MarkConfigured();
        Console.WriteLine("DeviceHaven Agent configured.");
        return 0;
    }
}
