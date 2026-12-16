using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Imaging;

/// <summary>One thing the check found in your own answer file: ok, info, warn or error.</summary>
public sealed record AnswerFileFinding(string Level, string Text);

/// <summary>
/// Your own answer file (from Windows System Image Manager, an online generator or a USB install you already use),
/// used instead of the one DeviceHaven builds. It's kept as it is, comments, Extensions and all; DeviceHaven only adds
/// what it needs: the commands that install its agent and enrol the PC, the PC's name, and a domain join if you set one.
/// </summary>
public static class AnswerFiles
{
    public const int MaxLength = 1_000_000;
    private static readonly XNamespace Ns = "urn:schemas-microsoft-com:unattend";
    private static readonly XNamespace Wcm = "http://schemas.microsoft.com/WMIConfig/2002/State";

    /// <summary>Reads the file safely (no DTDs, nothing fetched) and checks it's an answer file.</summary>
    public static (XDocument? Doc, string? Problem) Parse(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return (null, "The answer file is empty.");
        if (xml.Length > MaxLength) return (null, "The answer file is too big (1 MB at most).");
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxLength * 2L,
            });
            var doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            if (doc.Root?.Name != Ns + "unattend")
                return (null, "That isn't a Windows answer file: it must start with <unattend xmlns=\"urn:schemas-microsoft-com:unattend\">.");
            return (doc, null);
        }
        catch (XmlException e)
        {
            return (null, $"The answer file isn't valid XML: {e.Message}");
        }
    }

    private static IEnumerable<XElement> Pass(XDocument doc, string pass) =>
        doc.Root!.Elements(Ns + "settings").Where(e => (string?)e.Attribute("pass") == pass);

    private static IEnumerable<XElement> Components(XDocument doc, string pass, string name) =>
        Pass(doc, pass).Elements(Ns + "component").Where(c => (string?)c.Attribute("name") == name);

    private static string? Value(IEnumerable<XElement> components, string element) =>
        components.Elements(Ns + element).Select(e => e.Value.Trim()).FirstOrDefault();

    private static bool True(string? value) => value?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>What happens to each part of the file when DeviceHaven installs it, and what it adds.</summary>
    public static IReadOnlyList<AnswerFileFinding> Check(string? xml, ImageSetup setup, string? imageArch = null, string? groupName = null)
    {
        var (doc, problem) = Parse(xml);
        if (doc is null) return [new("error", problem!)];
        var found = new List<AnswerFileFinding>();
        void Add(string level, string text) => found.Add(new(level, text));

        // Architecture: a file for 64-bit Intel/AMD PCs does nothing on ARM ones.
        var cpu = imageArch?.Equals("ARM64", StringComparison.OrdinalIgnoreCase) == true ? "arm64" : "amd64";
        var archs = doc.Descendants(Ns + "component").Select(c => (string?)c.Attribute("processorArchitecture")).OfType<string>()
            .Select(a => a.ToLowerInvariant()).Distinct().ToList();
        if (imageArch is not null && archs.Count > 0 && !archs.Contains(cpu))
            Add("error", $"It's written for {string.Join(" and ", archs)} PCs, but this image is {cpu}. Windows would ignore every setting in it.");

        if (Pass(doc, "windowsPE").Any(p => p.HasElements))
            Add("info", "Its windowsPE part (disk layout, edition, product key, Windows PE commands) is skipped when DeviceHaven's installer puts Windows on the PC, "
                + "because the installer already partitions the disk and applies the image. It's still used if a USB drive runs Windows Setup.");

        // Commands while Windows sets itself up.
        var run = Components(doc, "specialize", "Microsoft-Windows-Deployment").Elements(Ns + "RunSynchronous").Elements(Ns + "RunSynchronousCommand").ToList();
        if (run.Count > 0) Add("ok", $"Runs {run.Count} command{(run.Count == 1 ? "" : "s")} as SYSTEM while Windows sets itself up (the specialize pass).");
        if (setup.Enroll)
            Add("ok", $"DeviceHaven adds {Unattend.AgentCommandCount} commands after {(run.Count > 0 ? "them" : "that")} to install its agent and enrol the PC"
                + (groupName is null ? "." : $" into the group {groupName}."));
        else
            Add("warn", "Enrolment is off, so PCs installed with this file won't show up in DeviceHaven.");
        var tooLong = doc.Descendants(Ns + "RunSynchronousCommand").Select(c => c.Element(Ns + "Path")?.Value ?? "")
            .Count(p => p.Length > Unattend.MaxCommandLength);
        if (tooLong > 0)
            Add("error", $"{tooLong} command{(tooLong == 1 ? " is" : "s are")} longer than {Unattend.MaxCommandLength} characters. Windows refuses the whole file (\"the answer file is invalid\").");

        // The PC's name.
        var shell = Components(doc, "specialize", "Microsoft-Windows-Shell-Setup").ToList();
        var name = Value(shell, "ComputerName");
        var pattern = setup.ComputerName is { Length: > 0 } p0 ? p0 : null;
        if (name is { Length: > 0 } && name != "*")
            Add("info", $"Names every PC {name}. DeviceHaven still uses the name of a PC you reinstall or pre-staged"
                + (pattern is null ? "." : $"; otherwise your naming pattern ({pattern}) isn't used."));
        else if (pattern is not null)
            Add("ok", $"DeviceHaven names each PC from your pattern ({pattern}).");
        else
            Add("info", "Has no computer name, so Windows picks one like DESKTOP-4F7Q2ZK (unless the PC was pre-staged with a name).");

        // Domain join.
        var joins = Components(doc, "specialize", "Microsoft-Windows-UnattendedJoin").Any();
        if (joins) Add("info", "Joins a domain itself" + (setup.Domain is null ? "." : ", so DeviceHaven's domain join isn't added."));
        else if (setup.Domain is { } domain) Add("ok", $"DeviceHaven adds the join to {domain.Name}.");

        // Accounts and passwords.
        var oobeShell = Components(doc, "oobeSystem", "Microsoft-Windows-Shell-Setup").ToList();
        var accounts = oobeShell.Elements(Ns + "UserAccounts").Elements(Ns + "LocalAccounts").Elements(Ns + "LocalAccount").ToList();
        if (accounts.Count > 0)
            Add("ok", "Creates local account" + (accounts.Count == 1 ? " " : "s ") + string.Join(", ", accounts.Select(a =>
                $"{a.Element(Ns + "Name")?.Value.Trim()} ({a.Element(Ns + "Group")?.Value.Trim() ?? "Users"})")) + ".");
        foreach (var password in doc.Descendants(Ns + "Password").Concat(doc.Descendants(Ns + "AdministratorPassword")))
        {
            if (!True(password.Element(Ns + "PlainText")?.Value) || string.IsNullOrEmpty(password.Element(Ns + "Value")?.Value)) continue;
            var owner = password.Parent?.Element(Ns + "Name")?.Value ?? password.Parent?.Element(Ns + "Username")?.Value ?? password.Parent?.Name.LocalName;
            Add("warn", $"Has a password in plain text ({owner}). Anyone who can read the file, the USB drive or this console can read it.");
        }
        foreach (var account in accounts.Where(a => string.IsNullOrEmpty(a.Element(Ns + "Password")?.Element(Ns + "Value")?.Value)))
            Add("warn", $"{account.Element(Ns + "Name")?.Value.Trim()} has no password. Set one in Windows (or with a policy) after setup.");
        if (oobeShell.Elements(Ns + "AutoLogon").FirstOrDefault() is { } auto && True(auto.Element(Ns + "Enabled")?.Value))
        {
            var count = auto.Element(Ns + "LogonCount")?.Value.Trim() ?? "1";
            Add("info", $"Signs in by itself as {auto.Element(Ns + "Username")?.Value.Trim()} {(count == "1" ? "once" : count + " times")}.");
        }
        var first = oobeShell.Elements(Ns + "FirstLogonCommands").Elements(Ns + "SynchronousCommand").Count();
        if (first > 0) Add("ok", $"Runs {first} command{(first == 1 ? "" : "s")} when someone first signs in.");

        // Screens setup would stop at.
        var oobe = oobeShell.Elements(Ns + "OOBE").ToList();
        if (!True(Value(oobe, "HideEULAPage"))) Add("warn", "Setup stops at the licence agreement until someone at the PC accepts it (HideEULAPage isn't true).");
        if (accounts.Count == 0 && !True(Value(oobe, "HideOnlineAccountScreens")))
            Add("info", "Creates no local account, so setup asks the person at the PC to sign in with a work, school or Microsoft account.");
        if (!True(Value(oobe, "HideWirelessSetupInOOBE")))
            Add("info", "Setup may ask the person at the PC to connect to a network" + (setup.WifiSsid is null ? "." : $" (the image's Wi-Fi network, {setup.WifiSsid}, is added before that)."));
        if (Value(oobe, "ProtectYourPC") is null) Add("info", "Setup shows the privacy settings screen (ProtectYourPC isn't set).");

        if (doc.Root!.Elements().Any(e => e.Name.LocalName == "Extensions"))
            Add("ok", "Keeps its Extensions (extra files and scripts) as they are. Scripts that read C:\\Windows\\Panther\\unattend.xml find them there, because DeviceHaven puts the file there.");

        Add("info", "The image's other out-of-box settings (admin account, region, time zone, OOBE screens, commands) aren't used: this file's own are.");
        return found;
    }

    /// <summary>
    /// Your file with what DeviceHaven needs added: the PC's name (or * for a name pattern the installer fills in),
    /// a domain join, and the agent commands after the file's own specialize commands.
    /// </summary>
    public static string Merge(string xml, ImageSetup setup, string arch, EnrollInfo? enroll, UnattendExtras? extras)
    {
        var (doc, problem) = Parse(xml);
        if (doc is null) throw new InvalidOperationException(problem);
        var root = doc.Root!;
        if (root.Attributes().All(a => !(a.IsNamespaceDeclaration && a.Value == Wcm.NamespaceName)))
            root.Add(new XAttribute(XNamespace.Xmlns + "wcm", Wcm.NamespaceName));
        var cpu = root.Descendants(Ns + "component").Select(c => (string?)c.Attribute("processorArchitecture")).OfType<string>().FirstOrDefault()
            ?? (arch.Equals("ARM64", StringComparison.OrdinalIgnoreCase) ? "arm64" : "amd64");

        var specialize = Pass(doc, "specialize").FirstOrDefault();
        if (specialize is null)
        {
            specialize = new XElement(Ns + "settings", new XAttribute("pass", "specialize"));
            var before = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Extensions"
                || (e.Name == Ns + "settings" && (string?)e.Attribute("pass") is "auditSystem" or "auditUser" or "oobeSystem"));
            if (before is null) root.Add(specialize); else before.AddBeforeSelf(specialize);
        }
        XElement Component(string name)
        {
            var c = specialize.Elements(Ns + "component").FirstOrDefault(e => (string?)e.Attribute("name") == name);
            if (c is not null) return c;
            c = new XElement(Ns + "component", new XAttribute("name", name), new XAttribute("processorArchitecture", cpu),
                new XAttribute("publicKeyToken", "31bf3856ad364e35"), new XAttribute("language", "neutral"), new XAttribute("versionScope", "nonSxS"));
            specialize.Add(c);
            return c;
        }

        // The name: a known one wins; a pattern needs * for the installer to replace; otherwise the file's own.
        var wanted = extras?.ComputerName
            ?? (setup.ComputerName is { Length: > 0 } n ? (ComputerNames.IsPattern(n) ? "*" : n) : null);
        if (wanted is not null)
        {
            var shell = Component("Microsoft-Windows-Shell-Setup");
            var current = shell.Element(Ns + "ComputerName");
            if (current is null) shell.AddFirst(new XElement(Ns + "ComputerName", wanted));
            else if (extras?.ComputerName is not null || current.Value.Trim() is "" or "*") current.Value = wanted;
        }

        if (setup.Domain is { } domain && extras?.DomainPassword is { } domainPassword
            && specialize.Elements(Ns + "component").All(c => (string?)c.Attribute("name") != "Microsoft-Windows-UnattendedJoin"))
        {
            var join = Component("Microsoft-Windows-UnattendedJoin");
            var identification = new XElement(Ns + "Identification",
                new XElement(Ns + "Credentials",
                    new XElement(Ns + "Domain", domain.Name),
                    new XElement(Ns + "Password", domainPassword),
                    new XElement(Ns + "Username", domain.Username)),
                new XElement(Ns + "JoinDomain", domain.Name));
            if (domain.OrganizationalUnit is { Length: > 0 } ou) identification.Add(new XElement(Ns + "MachineObjectOU", ou));
            join.Add(identification);
        }

        if (enroll is not null)
        {
            var deployment = Component("Microsoft-Windows-Deployment");
            var run = deployment.Element(Ns + "RunSynchronous");
            if (run is null) deployment.Add(run = new XElement(Ns + "RunSynchronous"));
            var order = run.Elements(Ns + "RunSynchronousCommand")
                .Select(c => int.TryParse(c.Element(Ns + "Order")?.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : 0)
                .DefaultIfEmpty(0).Max();
            foreach (var (description, path) in Unattend.AgentCommands(enroll))
                run.Add(new XElement(Ns + "RunSynchronousCommand", new XAttribute(Wcm + "action", "add"),
                    new XElement(Ns + "Order", (++order).ToString(CultureInfo.InvariantCulture)),
                    new XElement(Ns + "Description", description),
                    new XElement(Ns + "Path", path)));
        }

        var body = doc.Root!.ToString(SaveOptions.DisableFormatting);
        var leading = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
        // Comments and processing instructions before the root element (generators put their settings link there).
        foreach (var node in doc.Nodes().TakeWhile(nd => nd != doc.Root)) leading.Append(node.ToString(SaveOptions.DisableFormatting)).Append('\n');
        return leading + body;
    }
}
