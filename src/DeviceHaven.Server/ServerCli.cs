using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;

namespace DeviceHaven.Server;

/// <summary>
/// Break-glass tools, run on the server from an administrator prompt. They
/// work only for someone who can already open the server's locked-down data
/// folder, so they add no new way in.
///   DeviceHaven.Server.exe reset-admin --username alex
///   DeviceHaven.Server.exe reset-mfa --username alex
///   DeviceHaven.Server.exe create-api-key --name "Backup script" --role viewer
/// </summary>
public static class ServerCli
{
    public static bool IsCommand(string arg) => arg is "reset-admin" or "reset-mfa" or "create-api-key" or "setup-code" or "fingerprint" or "backup" or "restore" or "help" or "--help";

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

            case "reset-mfa":
            {
                if (!options.TryGetValue("username", out var name))
                {
                    var people = users.ListUsers().Select(u => u.Username).ToList();
                    Console.WriteLine(people.Count == 0 ? "There are no accounts yet." : $"Accounts: {string.Join(", ", people)}\nRun again with --username <name>.");
                    return people.Count == 0 ? 0 : 2;
                }
                if (users.FindUserId(name) is not { } id) { Console.Error.WriteLine($"No account called '{name}'."); return 1; }
                users.ResetMfa(id);
                store.Audit("server-console", "user.mfa_reset_from_server", name, "Authenticator app, passkeys and recovery codes removed; password kept");
                Console.WriteLine($"Two-step sign-in reset for '{name}'. Their password is unchanged.");
                Console.WriteLine("Sign in with it and set up an authenticator app or a passkey again.");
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

            case "backup":
            case "restore":
            {
                if (!options.TryGetValue("file", out var file))
                {
                    Console.Error.WriteLine($"Usage: {args[0]} --file <path>{(args[0] == "backup" ? " [--packages]" : "")}");
                    return 2;
                }
                var password = Environment.GetEnvironmentVariable("DEVICEHAVEN_BACKUP_PASSWORD") ?? ReadPassword("Backup password: ");
                var backups = services.GetRequiredService<BackupService>();
                try
                {
                    if (args[0] == "backup")
                    {
                        using var output = File.Create(file);
                        backups.CreateAsync(output, password, options.ContainsKey("packages"), CancellationToken.None).GetAwaiter().GetResult();
                        store.Audit("server-console", "backup.created", Path.GetFileName(file), "from the command line");
                        Console.WriteLine($"Backup written to {file}. Keep the password safe: it can't be recovered.");
                    }
                    else
                    {
                        using var input = File.OpenRead(file);
                        var manifest = backups.StageRestoreAsync(input, password, CancellationToken.None).GetAwaiter().GetResult();
                        store.Audit("server-console", "backup.restore_started", manifest.Machine, $"from the command line, backup of {manifest.CreatedAt:u}");
                        Console.WriteLine($"Backup from {manifest.Machine} ({manifest.CreatedAt.ToLocalTime():g}, {manifest.Devices} PCs) is ready.");
                        Console.WriteLine(OperatingSystem.IsWindows()
                            ? "Restart the server to finish: Restart-Service DeviceHavenServer"
                            : "Restart the server to finish: systemctl restart devicehaven-server");
                    }
                    return 0;
                }
                catch (BackupException ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return 1;
                }
            }

            default:
                Console.WriteLine("""
                    DeviceHaven Server tools (run from an administrator prompt):
                      setup-code                        The one-time code for creating the first admin from another PC
                      fingerprint                       The server's certificate fingerprint (agents need it)
                      reset-mfa --username <name>       Removes that account's authenticator app, passkeys and recovery codes;
                                                        the password stays, and they set up two-step sign-in again
                      reset-admin --username <name>     New temporary password and two-step sign-in, and makes the account an admin
                      backup --file <path> [--packages] An encrypted backup of the server (asks for a password)
                      restore --file <path>             Gets a backup ready; it's applied when the server next starts
                      create-api-key --name <name> [--role admin|viewer]
                                                        A key for scripts: send it as 'Authorization: Bearer <key>'
                    """);
                return 0;
        }
    }

    private static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var text = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
        Console.WriteLine();
        return text.ToString();
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            // A flag with no value (like --packages) is just "on".
            var hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
            result[args[i][2..]] = hasValue ? args[++i] : "true";
        }
        return result;
    }
}
