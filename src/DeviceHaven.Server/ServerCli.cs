using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;

namespace DeviceHaven.Server;

/// <summary>
/// Break-glass tools, run on the server from an administrator prompt. They
/// work only for someone who can already open the server's locked-down data
/// folder, so they add no new way in.
///   DeviceHaven.Server.exe reset-admin --username tim
///   DeviceHaven.Server.exe create-api-key --name "Backup script" --role viewer
/// </summary>
public static class ServerCli
{
    public static bool IsCommand(string arg) => arg is "reset-admin" or "create-api-key" or "setup-code" or "fingerprint" or "help" or "--help";

    public static int Run(string[] args, IServiceProvider services)
    {
        var options = Parse(args.Skip(1).ToArray());
        var users = services.GetRequiredService<AuthService>();
        var store = services.GetRequiredService<Store>();

        switch (args[0])
        {
            case "reset-admin":
            {
                if (!options.TryGetValue("username", out var name))
                {
                    var admins = users.ListUsers().Where(u => u.Role == Roles.Admin).Select(u => u.Username).ToList();
                    Console.WriteLine(admins.Count == 0
                        ? "There are no accounts yet: open https://localhost:<port> on this server to create the first admin."
                        : $"Admins: {string.Join(", ", admins)}\nRun again with --username <name> to reset one.");
                    return admins.Count == 0 ? 0 : 2;
                }
                if (users.FindUserId(name) is not { } id) { Console.Error.WriteLine($"No account called '{name}'."); return 1; }
                var password = Passwords.NewRandom();
                users.SetPassword(id, password);
                users.ResetMfa(id);
                users.SetRole(id, Roles.Admin);
                store.Audit("server-console", "user.reset_from_server", name, "Password and two-step sign-in reset");
                Console.WriteLine($"Account '{name}' reset. Temporary password: {password}");
                Console.WriteLine("Sign in with it, set up two-step sign-in again, then change the password.");
                return 0;
            }

            case "setup-code":
            {
                if (users.AnyUsers())
                {
                    Console.WriteLine("Setup is already done. To get back in, use: reset-admin --username <name>");
                    return 0;
                }
                Console.WriteLine(services.GetRequiredService<SetupCode>().Get());
                return 0;
            }

            case "fingerprint":
            {
                var certs = services.GetRequiredService<CertificateProvider>();
                Console.WriteLine(Shared.Fingerprint.Display(certs.Fingerprint));
                return 0;
            }

            case "create-api-key":
            {
                var name = options.GetValueOrDefault("name") ?? "API key";
                var role = options.GetValueOrDefault("role") ?? Roles.Admin;
                if (!Roles.IsValid(role)) { Console.Error.WriteLine("--role must be admin or viewer."); return 2; }
                var (_, key) = users.CreateApiKey(name, role, "server-console");
                store.Audit("server-console", "api_key.created", name, $"Role {role}");
                Console.WriteLine(key);
                return 0;
            }

            default:
                Console.WriteLine("""
                    DeviceHaven Server tools (run from an administrator prompt):
                      setup-code                        The one-time code for creating the first admin from another PC
                      fingerprint                       The server's certificate fingerprint (agents need it)
                      reset-admin --username <name>     New temporary password and two-step sign-in for that account
                      create-api-key --name <name> [--role admin|viewer]
                                                        A key for scripts: send it as 'Authorization: Bearer <key>'
                    """);
                return 0;
        }
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < args.Length; i += 2)
            if (args[i].StartsWith("--", StringComparison.Ordinal)) result[args[i][2..]] = args[i + 1];
        return result;
    }
}
