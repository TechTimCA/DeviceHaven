using System.Xml.Linq;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Tests;

/// <summary>The answer file DeviceHaven writes from an image's settings, and your own answer file with DeviceHaven's parts added.</summary>
public sealed class AnswerFileTests
{
    private static readonly XNamespace U = "urn:schemas-microsoft-com:unattend";
    private static readonly EnrollInfo Enroll = new("https://dh.example.com:8443", new string('A', 64), "ABCD-EFGH");

    private static XElement Component(XDocument doc, string pass, string name) =>
        doc.Root!.Elements(U + "settings").Single(s => (string?)s.Attribute("pass") == pass)
            .Elements(U + "component").Single(c => (string?)c.Attribute("name") == name);

    [Fact]
    public void Generated_file_has_the_new_out_of_box_choices()
    {
        var setup = new ImageSetup(Locale: "en-CA", DisplayLanguage: "en-US", Keyboard: "1009:00000409", Keyboards: ["0c0c:00001009"],
            HomeLocation: 39, Privacy: "ask", ShowNetworkScreen: true, AutoLogonCount: 1, PasswordsNeverExpire: true, Organization: "Contoso",
            SetupCommands: ["cmd /c echo setup"], FirstLogonCommands: ["powershell -Command \"Write-Output hi\""], TimeZone: "Canada Central Standard Time");
        var doc = XDocument.Parse(Unattend.Write(setup, "Professional", "x64", "a long password", Enroll));

        var international = Component(doc, "oobeSystem", "Microsoft-Windows-International-Core");
        Assert.Equal("en-US", international.Element(U + "UILanguage")!.Value);
        Assert.Equal("en-CA", international.Element(U + "UserLocale")!.Value);
        Assert.Equal("en-CA", international.Element(U + "SystemLocale")!.Value);
        Assert.Equal("1009:00000409;0c0c:00001009", international.Element(U + "InputLocale")!.Value);

        var commands = Component(doc, "specialize", "Microsoft-Windows-Deployment").Descendants(U + "Path").Select(p => p.Value).ToList();
        Assert.Contains(commands, c => c.Contains("DeviceRegion /t REG_DWORD /d 39", StringComparison.Ordinal));
        Assert.Contains("net.exe accounts /maxpwage:UNLIMITED", commands);
        Assert.Contains("cmd /c echo setup", commands);
        Assert.EndsWith("/qn /norestart", commands[^1], StringComparison.Ordinal);   // the agent goes last
        Assert.Equal(Enumerable.Range(1, commands.Count).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            Component(doc, "specialize", "Microsoft-Windows-Deployment").Descendants(U + "Order").Select(o => o.Value));
        Assert.Equal("Contoso", Component(doc, "specialize", "Microsoft-Windows-Shell-Setup").Element(U + "RegisteredOrganization")!.Value);

        var shell = Component(doc, "oobeSystem", "Microsoft-Windows-Shell-Setup");
        var oobe = shell.Element(U + "OOBE")!;
        Assert.Null(oobe.Element(U + "ProtectYourPC"));                        // "ask" shows the privacy screen
        Assert.Equal("false", oobe.Element(U + "HideWirelessSetupInOOBE")!.Value);
        Assert.Equal("true", oobe.Element(U + "HideOnlineAccountScreens")!.Value);
        var auto = shell.Element(U + "AutoLogon")!;
        Assert.Equal("1", auto.Element(U + "LogonCount")!.Value);
        Assert.Equal("Admin", auto.Element(U + "Username")!.Value);
        Assert.DoesNotContain("a long password", doc.ToString(), StringComparison.Ordinal);
        var firstLogon = shell.Descendants(U + "CommandLine").Select(c => c.Value).ToList();
        Assert.Equal("powershell -Command \"Write-Output hi\"", firstLogon[0]);
        Assert.Contains(firstLogon, c => c.Contains("AutoLogonCount /t REG_DWORD /d 0", StringComparison.Ordinal));

        // Defaults: no commands of its own, privacy off, every screen hidden.
        var plain = XDocument.Parse(Unattend.Write(new ImageSetup(), "Professional", "x64", "pw", null));
        Assert.Empty(plain.Descendants(U + "RunSynchronousCommand"));
        Assert.Empty(plain.Descendants(U + "AutoLogon"));
        Assert.Equal("3", plain.Descendants(U + "ProtectYourPC").Single().Value);
    }

    // The shape online generators write: Windows PE commands, specialize commands that read the file back from Panther,
    // an account with a blank password, and an Extensions block with scripts whose whitespace matters.
    private const string Generated = """
        <?xml version="1.0" encoding="utf-8"?>
        <unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
        	<!--made by a generator-->
        	<settings pass="windowsPE">
        		<component name="Microsoft-Windows-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
        			<RunSynchronous><RunSynchronousCommand wcm:action="add"><Order>1</Order><Path>cmd.exe /c echo pe</Path></RunSynchronousCommand></RunSynchronous>
        		</component>
        	</settings>
        	<settings pass="specialize">
        		<component name="Microsoft-Windows-Deployment" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
        			<RunSynchronous>
        				<RunSynchronousCommand wcm:action="add"><Order>1</Order><Path>powershell.exe -Command "$xml = [xml]::new(); $xml.Load('C:\Windows\Panther\unattend.xml')"</Path></RunSynchronousCommand>
        				<RunSynchronousCommand wcm:action="add"><Order>2</Order><Path>reg.exe load "HKU\DefaultUser" "C:\Users\Default\NTUSER.DAT"</Path></RunSynchronousCommand>
        			</RunSynchronous>
        		</component>
        		<component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
        			<TimeZone>Mountain Standard Time</TimeZone>
        		</component>
        	</settings>
        	<settings pass="oobeSystem">
        		<component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
        			<UserAccounts><LocalAccounts><LocalAccount wcm:action="add"><Name>ItAdmin</Name><Group>Administrators</Group><Password><Value></Value><PlainText>true</PlainText></Password></LocalAccount></LocalAccounts></UserAccounts>
        			<OOBE><ProtectYourPC>3</ProtectYourPC><HideEULAPage>true</HideEULAPage><HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE></OOBE>
        			<FirstLogonCommands><SynchronousCommand wcm:action="add"><Order>1</Order><CommandLine>cmd /c echo first</CommandLine></SynchronousCommand></FirstLogonCommands>
        		</component>
        	</settings>
        	<Extensions xmlns="https://example.com/generator/">
        		<File path="C:\Windows\Setup\Scripts\Specialize.ps1">
        if ($true) {
            Write-Output 'indented &amp; kept'
        }
        		</File>
        	</Extensions>
        </unattend>
        """;

    [Fact]
    public void Own_file_keeps_everything_and_gets_the_agent_and_name_added()
    {
        var setup = new ImageSetup(ComputerName: "NCS-{serial}", AnswerFile: Generated);
        var merged = AnswerFiles.Merge(Generated, setup, "x64", Enroll, null);
        var doc = XDocument.Parse(merged);

        var run = Component(doc, "specialize", "Microsoft-Windows-Deployment").Descendants(U + "RunSynchronousCommand").ToList();
        Assert.Equal(2 + Unattend.AgentCommandCount, run.Count);
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], run.Select(c => c.Element(U + "Order")!.Value));
        Assert.Contains("$xml.Load('C:\\Windows\\Panther\\unattend.xml')", run[0].Element(U + "Path")!.Value, StringComparison.Ordinal);
        Assert.EndsWith("/qn /norestart", run[^1].Element(U + "Path")!.Value, StringComparison.Ordinal);
        Assert.Equal("add", run[^1].Attribute(XName.Get("action", "http://schemas.microsoft.com/WMIConfig/2002/State"))!.Value);

        // A name pattern: * for the installer to replace, exactly as it looks for it.
        Assert.Contains("<ComputerName>*</ComputerName>", merged, StringComparison.Ordinal);
        Assert.Contains("<ComputerName>NCS-ABC123</ComputerName>", ComputerNames.Apply(merged, "NCS-ABC123"), StringComparison.Ordinal);

        // Everything else is untouched: Windows PE, accounts, first sign-in commands, the comment and the script's whitespace.
        Assert.Contains("cmd.exe /c echo pe", merged, StringComparison.Ordinal);
        Assert.Contains("<!--made by a generator-->", merged, StringComparison.Ordinal);
        Assert.Contains("cmd /c echo first", merged, StringComparison.Ordinal);
        Assert.Contains("\nif ($true) {\n    Write-Output 'indented &amp; kept'\n}\n", merged.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", merged, StringComparison.Ordinal);

        // A known name (a reinstall or a pre-staged PC) replaces even a name the file sets.
        var named = Generated.Replace("<TimeZone>", "<ComputerName>FIXED</ComputerName><TimeZone>", StringComparison.Ordinal);
        Assert.Contains("<ComputerName>LAB-07</ComputerName>",
            AnswerFiles.Merge(named, setup, "x64", Enroll, new UnattendExtras(ComputerName: "LAB-07")), StringComparison.Ordinal);
        Assert.Contains("<ComputerName>FIXED</ComputerName>", AnswerFiles.Merge(named, setup, "x64", Enroll, null), StringComparison.Ordinal);

        // No enrolment, no name: the file comes back with nothing added.
        var untouched = XDocument.Parse(AnswerFiles.Merge(Generated, new ImageSetup(Enroll: false), "x64", null, null));
        Assert.Equal(2, untouched.Descendants(U + "RunSynchronousCommand").Count(c => c.Parent!.Parent!.Attribute("name")!.Value == "Microsoft-Windows-Deployment"
            && c.Ancestors(U + "settings").Single().Attribute("pass")!.Value == "specialize"));
        Assert.Empty(untouched.Descendants(U + "ComputerName"));
    }

    [Fact]
    public void Own_file_without_a_specialize_pass_gets_one()
    {
        const string minimal = """<unattend xmlns="urn:schemas-microsoft-com:unattend"><settings pass="oobeSystem"/></unattend>""";
        var doc = XDocument.Parse(AnswerFiles.Merge(minimal, new ImageSetup(Domain: new DomainJoin("corp.contoso.com", "joiner")), "ARM64", Enroll,
            new UnattendExtras(DomainPassword: "join secret")));
        var passes = doc.Root!.Elements(U + "settings").Select(s => s.Attribute("pass")!.Value).ToList();
        Assert.Equal(["specialize", "oobeSystem"], passes);
        Assert.Equal("arm64", Component(doc, "specialize", "Microsoft-Windows-Deployment").Attribute("processorArchitecture")!.Value);
        Assert.Equal(Unattend.AgentCommandCount, doc.Descendants(U + "RunSynchronousCommand").Count());
        Assert.Equal("corp.contoso.com", Component(doc, "specialize", "Microsoft-Windows-UnattendedJoin").Descendants(U + "JoinDomain").Single().Value);
    }

    [Fact]
    public void Check_explains_what_happens_and_refuses_what_windows_would()
    {
        var findings = AnswerFiles.Check(Generated, new ImageSetup(ComputerName: "NCS-{serial}"), "x64", "Laptops");
        string All(string level) => string.Join("\n", findings.Where(f => f.Level == level).Select(f => f.Text));
        Assert.Contains("windowsPE part", All("info"), StringComparison.Ordinal);
        Assert.Contains("Runs 2 commands", All("ok"), StringComparison.Ordinal);
        Assert.Contains("into the group Laptops", All("ok"), StringComparison.Ordinal);
        Assert.Contains("NCS-{serial}", All("ok"), StringComparison.Ordinal);
        Assert.Contains("ItAdmin (Administrators)", All("ok"), StringComparison.Ordinal);
        Assert.Contains("ItAdmin has no password", All("warn"), StringComparison.Ordinal);
        Assert.Contains("Extensions", All("ok"), StringComparison.Ordinal);
        Assert.DoesNotContain(findings, f => f.Level == "error");

        Assert.Contains(AnswerFiles.Check(Generated, new ImageSetup(), "ARM64"), f => f.Level == "error" && f.Text.Contains("arm64", StringComparison.Ordinal));
        var longCommand = Generated.Replace("cmd.exe /c echo pe", "cmd.exe /c echo " + new string('x', 300), StringComparison.Ordinal);
        Assert.Contains(AnswerFiles.Check(longCommand, new ImageSetup()), f => f.Level == "error" && f.Text.Contains("259", StringComparison.Ordinal));
        var plain = Generated.Replace("<Value></Value>", "<Value>Secret1!</Value>", StringComparison.Ordinal);
        Assert.Contains(AnswerFiles.Check(plain, new ImageSetup()), f => f.Level == "warn" && f.Text.Contains("plain text", StringComparison.Ordinal));
        Assert.Contains(AnswerFiles.Check(Generated.Replace("<HideEULAPage>true</HideEULAPage>", "", StringComparison.Ordinal), new ImageSetup()),
            f => f.Level == "warn" && f.Text.Contains("licence agreement", StringComparison.Ordinal));

        Assert.Equal("error", AnswerFiles.Check("<html/>", new ImageSetup()).Single().Level);
        Assert.Equal("error", AnswerFiles.Check("<unattend", new ImageSetup()).Single().Level);
        // No DTDs: no entity expansion, nothing fetched.
        const string dtd = """<?xml version="1.0"?><!DOCTYPE u [<!ENTITY a "aaaa">]><unattend xmlns="urn:schemas-microsoft-com:unattend">&a;</unattend>""";
        Assert.NotNull(AnswerFiles.Parse(dtd).Problem);
    }
}
