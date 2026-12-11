using System.Text;
using System.Xml;
using DeviceHaven.Server.Data;

namespace DeviceHaven.Server.Imaging;

/// <summary>What the answer file needs to enrol a new PC with this server.</summary>
public sealed record EnrollInfo(string ServerUrl, string Fingerprint, string Code);

/// <summary>An extra local account and its password.</summary>
public sealed record UnattendAccount(string Name, bool Admin, string Password);

/// <summary>
/// More for the answer file: other local accounts, the wallpaper's path in the image, and the PC's
/// name when it's already known (a network install whose name comes from a pattern).
/// </summary>
public sealed record UnattendExtras(IReadOnlyList<UnattendAccount>? Accounts = null, string? WallpaperPath = null, string? ComputerName = null,
    string? DomainPassword = null);

/// <summary>
/// Writes autounattend.xml: the answer file Windows Setup reads so it installs with nobody at the PC.
/// It wipes and partitions the first drive (if asked), skips every setup question, creates the local
/// admin account, and installs the DeviceHaven agent (already inside the image) so the PC enrols itself.
/// Only Windows' own setup and msiexec run; no scripts.
/// </summary>
public static class Unattend
{
    private const string Ns = "urn:schemas-microsoft-com:unattend";
    private const string Wcm = "http://schemas.microsoft.com/WMIConfig/2002/State";

    /// <summary>Microsoft's published generic keys: they choose the edition during setup and never activate on their own.</summary>
    public static readonly IReadOnlyDictionary<string, string> GenericKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Core"] = "YTMG3-N6DKC-DKB77-7M9GH-8HVX7",
        ["CoreSingleLanguage"] = "BT79Q-G7N6G-PGBYW-4YWX6-6F4BT",
        ["Professional"] = "VK7JG-NPHTM-C97JM-9MPGT-3V66T",
        ["ProfessionalWorkstation"] = "DXG7C-N36C4-C4HTG-X4T3X-2YV77",
        ["ProfessionalEducation"] = "8PTT6-RNW4C-6V7J2-C2D3X-MHBPB",
        ["Education"] = "YNMGQ-8RYV3-4PGQ3-C8XTP-7CFBY",
        ["Enterprise"] = "XGVPP-NMH47-7TTHJ-W3FW7-8HV2C",
    };

    public const string AgentPathInImage = @"C:\Windows\Setup\DeviceHaven\DeviceHaven-Agent.msi";

    public static string Write(ImageSetup setup, string? editionId, string arch, string? adminPassword, EnrollInfo? enroll, UnattendExtras? extras = null)
    {
        var inputLocales = string.Join(';', new[] { setup.Locale }.Concat(setup.Keyboards ?? []).Distinct(StringComparer.OrdinalIgnoreCase));
        var cpu = arch.Equals("ARM64", StringComparison.OrdinalIgnoreCase) ? "arm64" : "amd64";
        var key = setup.ProductKey ?? (editionId is not null && GenericKeys.TryGetValue(editionId, out var k) ? k : null);
        var sb = new StringBuilder();
        using (var x = XmlWriter.Create(sb, new XmlWriterSettings { Indent = true, Encoding = Encoding.UTF8 }))
        {
            x.WriteStartDocument();
            x.WriteStartElement("unattend", Ns);
            x.WriteAttributeString("xmlns", "wcm", null, Wcm);

            // ---- windowsPE: language, disk, image, licence ----
            Pass(x, "windowsPE");
            Component(x, "Microsoft-Windows-International-Core-WinPE", cpu);
            x.WriteStartElement("SetupUILanguage", Ns);
            El(x, "UILanguage", setup.Locale);
            x.WriteEndElement();
            Locales(x, setup.Locale);
            x.WriteEndElement();

            Component(x, "Microsoft-Windows-Setup", cpu);
            if (setup.EraseDisk)
            {
                x.WriteStartElement("DiskConfiguration", Ns);
                x.WriteStartElement("Disk", Ns);
                Add(x);
                El(x, "DiskID", "0");
                El(x, "WillWipeDisk", "true");
                x.WriteStartElement("CreatePartitions", Ns);
                Partition(x, "CreatePartition", 1, ("Type", "EFI"), ("Size", "300"));
                Partition(x, "CreatePartition", 2, ("Type", "MSR"), ("Size", "16"));
                Partition(x, "CreatePartition", 3, ("Type", "Primary"), ("Extend", "true"));
                x.WriteEndElement();
                x.WriteStartElement("ModifyPartitions", Ns);
                Partition(x, "ModifyPartition", 1, ("PartitionID", "1"), ("Format", "FAT32"), ("Label", "System"));
                Partition(x, "ModifyPartition", 2, ("PartitionID", "2"));
                Partition(x, "ModifyPartition", 3, ("PartitionID", "3"), ("Format", "NTFS"), ("Label", "Windows"), ("Letter", "C"));
                x.WriteEndElement();
                x.WriteEndElement();
                x.WriteEndElement();
            }
            x.WriteStartElement("ImageInstall", Ns);
            x.WriteStartElement("OSImage", Ns);
            x.WriteStartElement("InstallFrom", Ns);
            x.WriteStartElement("MetaData", Ns);
            Add(x);
            El(x, "Key", "/IMAGE/INDEX");
            El(x, "Value", "1");
            x.WriteEndElement();
            x.WriteEndElement();
            if (setup.EraseDisk)
            {
                x.WriteStartElement("InstallTo", Ns);
                El(x, "DiskID", "0");
                El(x, "PartitionID", "3");
                x.WriteEndElement();
            }
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteStartElement("UserData", Ns);
            El(x, "AcceptEula", "true");
            if (key is not null)
            {
                x.WriteStartElement("ProductKey", Ns);
                El(x, "Key", key);
                El(x, "WillShowUI", "OnError");
                x.WriteEndElement();
            }
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();

            // ---- specialize: name, time zone, the agent ----
            Pass(x, "specialize");
            Component(x, "Microsoft-Windows-Shell-Setup", cpu);
            // A pattern (FAM-{serial}) is filled in at the PC: until then Windows would pick a name.
            El(x, "ComputerName", extras?.ComputerName
                ?? (string.IsNullOrWhiteSpace(setup.ComputerName) || DeviceHaven.Shared.ComputerNames.IsPattern(setup.ComputerName) ? "*" : setup.ComputerName));
            El(x, "TimeZone", setup.TimeZone);
            x.WriteEndElement();
            if (setup.Domain is { } domain && extras?.DomainPassword is { } domainPassword)
            {
                // Windows removes this password from its copies of the answer file once setup has used it.
                Component(x, "Microsoft-Windows-UnattendedJoin", cpu);
                x.WriteStartElement("Identification", Ns);
                x.WriteStartElement("Credentials", Ns);
                El(x, "Domain", domain.Name);
                El(x, "Password", domainPassword);
                El(x, "Username", domain.Username);
                x.WriteEndElement();
                El(x, "JoinDomain", domain.Name);
                if (domain.OrganizationalUnit is { Length: > 0 } ou) El(x, "MachineObjectOU", ou);
                x.WriteEndElement();
                x.WriteEndElement();
            }
            if (enroll is not null)
            {
                Component(x, "Microsoft-Windows-Deployment", cpu);
                x.WriteStartElement("RunSynchronous", Ns);
                var order = 0;
                foreach (var (description, path) in AgentCommands(enroll))
                {
                    x.WriteStartElement("RunSynchronousCommand", Ns);
                    Add(x);
                    El(x, "Order", (++order).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    El(x, "Description", description);
                    El(x, "Path", path);
                    x.WriteEndElement();
                }
                x.WriteEndElement();
                x.WriteEndElement();
            }
            x.WriteEndElement();

            // ---- oobeSystem: skip every question, create the admin account ----
            Pass(x, "oobeSystem");
            Component(x, "Microsoft-Windows-International-Core", cpu);
            Locales(x, setup.Locale, inputLocales);
            x.WriteEndElement();
            Component(x, "Microsoft-Windows-Shell-Setup", cpu);
            x.WriteStartElement("OOBE", Ns);
            El(x, "HideEULAPage", "true");
            El(x, "HideOEMRegistrationScreen", "true");
            El(x, "HideOnlineAccountScreens", "true");
            El(x, "HideWirelessSetupInOOBE", "true");
            El(x, "HideLocalAccountScreen", "true");
            El(x, "ProtectYourPC", "3");
            x.WriteEndElement();
            if (extras?.WallpaperPath is { } wallpaper)
            {
                x.WriteStartElement("Themes", Ns);
                El(x, "ThemeName", "DeviceHaven");
                El(x, "DesktopBackground", wallpaper);
                x.WriteEndElement();
            }
            var accounts = new List<UnattendAccount>();
            if (!string.IsNullOrEmpty(adminPassword)) accounts.Add(new UnattendAccount(setup.AdminName, true, adminPassword));
            accounts.AddRange(extras?.Accounts ?? []);
            if (accounts.Count > 0)
            {
                x.WriteStartElement("UserAccounts", Ns);
                x.WriteStartElement("LocalAccounts", Ns);
                foreach (var account in accounts)
                {
                    x.WriteStartElement("LocalAccount", Ns);
                    Add(x);
                    x.WriteStartElement("Password", Ns);
                    // Windows' own (reversible) encoding: base64 of UTF-16 password + "Password". Keep the USB drive safe.
                    El(x, "Value", Convert.ToBase64String(Encoding.Unicode.GetBytes(account.Password + "Password")));
                    El(x, "PlainText", "false");
                    x.WriteEndElement();
                    El(x, "Name", account.Name);
                    El(x, "DisplayName", account.Name);
                    El(x, "Group", account.Admin ? "Administrators" : "Users");
                    x.WriteEndElement();
                }
                x.WriteEndElement();
                x.WriteEndElement();
            }
            El(x, "TimeZone", setup.TimeZone);
            x.WriteEndElement();
            x.WriteEndElement();

            x.WriteEndElement();
            x.WriteEndDocument();
        }
        return sb.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"", StringComparison.Ordinal);
    }

    /// <summary>Windows refuses the whole answer file when one command is longer than this.</summary>
    public const int MaxCommandLength = 259;
    private const string PendingKey = @"HKLM\SOFTWARE\DeviceHaven\Agent\Pending";

    /// <summary>
    /// Installs the agent and points it at this server. One msiexec line with every setting on it is too long
    /// for Windows once a server has a home and an internet address (Windows then stops with "the answer
    /// file is invalid" for the specialize pass). So the settings go where the MSI itself leaves them
    /// (HKLM\SOFTWARE\DeviceHaven\Agent\Pending, which the agent reads and deletes when it starts), each
    /// with its own short command, and "Configured" lets the MSI install without them on its command line.
    /// This runs before anyone can sign in. Addresses that don't fit are left out: the agent learns every
    /// address of its server when it first checks in.
    /// </summary>
    internal static IReadOnlyList<(string Description, string Path)> AgentCommands(EnrollInfo enroll)
    {
        static string Value(string name, string data) => $"reg.exe add \"{PendingKey}\" /v {name} /t REG_SZ /d \"{data}\" /f";
        var urls = enroll.ServerUrl.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var fitting = new List<string>();
        foreach (var url in urls)
            if (Value("ServerUrl", string.Join(' ', fitting.Append(url))).Length <= MaxCommandLength) fitting.Add(url);
        if (fitting.Count == 0) throw new InvalidOperationException("The server's address is too long for Windows Setup.");
        return
        [
            ("DeviceHaven server", Value("ServerUrl", string.Join(' ', fitting))),
            ("DeviceHaven certificate", Value("Fingerprint", enroll.Fingerprint)),
            ("DeviceHaven enrolment", Value("EnrollmentCode", enroll.Code)),
            ("DeviceHaven agent settings", "reg.exe add \"HKLM\\SOFTWARE\\DeviceHaven\\Agent\" /v Configured /t REG_DWORD /d 1 /f"),
            ("DeviceHaven agent", $"msiexec.exe /i \"{AgentPathInImage}\" /qn /norestart"),
        ];
    }

    private static void Pass(XmlWriter x, string name)
    {
        x.WriteStartElement("settings", Ns);
        x.WriteAttributeString("pass", name);
    }

    private static void Component(XmlWriter x, string name, string cpu)
    {
        x.WriteStartElement("component", Ns);
        x.WriteAttributeString("name", name);
        x.WriteAttributeString("processorArchitecture", cpu);
        x.WriteAttributeString("publicKeyToken", "31bf3856ad364e35");
        x.WriteAttributeString("language", "neutral");
        x.WriteAttributeString("versionScope", "nonSxS");
    }

    private static void Locales(XmlWriter x, string locale, string? inputLocales = null)
    {
        El(x, "InputLocale", inputLocales ?? locale);
        El(x, "SystemLocale", locale);
        El(x, "UILanguage", locale);
        El(x, "UserLocale", locale);
    }

    private static void Partition(XmlWriter x, string element, int order, params (string Name, string Value)[] values)
    {
        x.WriteStartElement(element, Ns);
        Add(x);
        El(x, "Order", order.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (n, v) in values) El(x, n, v);
        x.WriteEndElement();
    }

    private static void Add(XmlWriter x) => x.WriteAttributeString("action", Wcm, "add");

    private static void El(XmlWriter x, string name, string value) => x.WriteElementString(name, Ns, value);
}
