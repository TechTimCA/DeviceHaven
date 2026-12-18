using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Tray;

/// <summary>
/// Build check, run on the Windows build machine: open the app window and the tray panel
/// with sample details, and save a picture of each page (proves the WebView2 loader is
/// linked in, the page loads and draws, and messages go both ways).
/// </summary>
internal static class PortalSelfTest
{
    public static int Run(string resultPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(resultPath)) ?? ".";
        Directory.CreateDirectory(dir);
        var runtime = WebView2.RuntimeVersion();
        var files = new List<string>();
        string? error = null;

        if (runtime is null)
        {
            error = "The WebView2 Runtime isn't installed on this machine";
        }
        else
        {
            var host = PortalHost.Instance;
            host.StatusSource = Sample;
            var steps = new Queue<(string Mode, string Page)>([("window", "home"), ("window", "mypc"), ("window", "apps"), ("window", "help"), ("panel", "home")]);
            using var finished = new ManualResetEventSlim();
            var busy = false;

            void Next()
            {
                if (steps.Count == 0) { finished.Set(); return; }
                var (mode, page) = steps.Peek();
                if (mode == "panel") host.OpenPanel();
                else host.Open(page);
            }

            host.Rendered = (mode, page) =>
            {
                if (busy || steps.Count == 0 || steps.Peek() != (mode, page)) return;
                busy = true;
                var file = Path.Combine(dir, $"portal-{(mode == "panel" ? "panel" : page)}.png");
                // A moment for fonts and the logo to settle, then the picture.
                Task.Delay(700).ContinueWith(_ => host.RunOnThread(() =>
                {
                    var w = mode == "panel" ? host.PanelWindow : host.MainWindow;
                    if (w is null) { error = $"The {mode} closed before its picture"; finished.Set(); return; }
                    w.Capture(file, hr =>
                    {
                        if (hr < 0) { error = $"Capturing {page} failed (0x{hr:X8})"; finished.Set(); return; }
                        files.Add(Path.GetFileName(file));
                        steps.Dequeue();
                        busy = false;
                        Next();
                    });
                }), TaskScheduler.Default);
            };

            Next();
            if (!finished.Wait(TimeSpan.FromSeconds(90)))
                error ??= $"Timed out waiting for the {(steps.Count > 0 ? steps.Peek().Page : "last")} page to draw";
        }

        using var buffer = new MemoryStream();
        using (var j = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            j.WriteStartObject();
            j.WriteBoolean("ok", error is null);
            j.WriteString("runtime", runtime);
            if (error is not null) j.WriteString("error", error);
            j.WriteStartArray("files");
            foreach (var f in files) j.WriteStringValue(f);
            j.WriteEndArray();
            j.WriteEndObject();
        }
        File.WriteAllText(resultPath, Encoding.UTF8.GetString(buffer.ToArray()));
        return error is null ? 0 : 1;
    }

    /// <summary>A believable PC, so the pictures show every part of each page.</summary>
    private static TrayStatus Sample()
    {
        var now = DateTimeOffset.UtcNow;
        var app = new WindowsAppSettings("Contoso IT", "#0F6CBD", "Welcome! Install the apps you need for work, and find help here.", true, null,
            "+1 555 0100", "help@contoso.example", "https://help.contoso.example", "Mon–Fri 8am–6pm");
        var device = new PortalDevice("Dell Inc.", "Latitude 7450", "8KQ2Z44", "Windows 11 Pro", "10.0.26100", "26100.2605", "CONTOSO\\amira",
            12, "Intel Core Ultra 7 165U", 17_179_869_184,
            [new DiskInfo("C:\\", 511_101_108_224, 146_028_888_064, true)],
            [new BatteryInfo("Primary", 57_000, 51_870, 210)],
            [new NetworkAdapter("Wi-Fi", "00-11-22-33-44-55", ["10.20.4.117"], [], "10.20.4.1", "Wi-Fi", 866)],
            true, 0, true, true, true, now.AddMinutes(-20));
        return new TrayStatus("HO-DESK-17", "https://dh.example.com", true, true, now.AddMinutes(-1), true, 2,
            new RestartInfo(now.AddDays(3), "Windows security update KB5048667 and a driver need a restart.", false),
            [
                new TrayNotification(Guid.NewGuid(), NotificationKinds.UpdatesInstalled, "2 updates installed", "Restart to finish.", now.AddHours(-4)),
                new TrayNotification(Guid.NewGuid(), NotificationKinds.Message, "Message from Contoso IT", "The office Wi-Fi password changes on Monday. Your PC will get it by itself.", now.AddHours(-1)),
                new TrayNotification(Guid.NewGuid(), NotificationKinds.UpdatesInstalling, "Zoom Workplace installed", "Zoom Workplace is ready to use.", now.AddMinutes(-5)),
            ],
            true,
            [new CatalogApp("Zoom.Zoom", "Zoom Workplace"), new CatalogApp("Adobe.Acrobat.Reader.64-bit", "Adobe Acrobat Reader"),
             new CatalogApp("AgileBits.1Password", "1Password"), new CatalogApp("Mozilla.Firefox", "Mozilla Firefox")],
            ["1Password"], false, null, null,
            new PortalInfo(app, null, device, "dh.example.com"), app.DisplayName,
            [
                new PortalApp("Zoom.Zoom", "Zoom Workplace", "Zoom", "Chat, email and meetings", "6.3.5", "available", "installed", null, "6.3.5"),
                new PortalApp("Microsoft.Teams", "Microsoft Teams", "Microsoft", "Chat, email and meetings", "25001.1", "available"),
                new PortalApp("AgileBits.1Password", "1Password", "AgileBits", "Security and passwords", "8.10.60", "available"),
                new PortalApp("Adobe.Acrobat.Reader.64-bit", "Adobe Acrobat Reader", "Adobe", "Office and productivity", "25.001", "available", "failed", "The installer exited with code 1603."),
                new PortalApp("VideoLAN.VLC", "VLC media player", "VideoLAN", "Audio and video", "3.0.21", "available"),
                new PortalApp("Greenshot.Greenshot", "Greenshot", "Greenshot", "Utilities", "1.3", "available"),
                new PortalApp("DeviceHaven.Package.0f1e2d3c4b5a69788796a5b4c3d2e1f0", "UniFi Endpoint", null, null, "1.2.0", "required"),
                new PortalApp("Mozilla.Firefox", "Mozilla Firefox", "Mozilla", "Browsers", "134.0", "required", "installed", null, "133.0.3"),
            ],
            ["VideoLAN.VLC"]);
    }
}
