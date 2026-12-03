using DeviceHaven.Server.Data;
using DeviceHaven.Server.Endpoints;
using DeviceHaven.Server.Security;

namespace DeviceHaven.Server.Imaging;

/// <summary>
/// Builds images set to rebuild monthly again, a few days after Microsoft's Patch Tuesday (the second
/// Tuesday), so new PCs always start with that month's update. One try a month: a build that fails
/// shows on the Imaging page as any build would.
/// </summary>
public sealed class ImageRebuilder(IServiceProvider services, TimeProvider time, ILogger<ImageRebuilder> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { RunDue(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Monthly image rebuild check failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(10), time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>The second Tuesday of the month.</summary>
    public static DateOnly PatchTuesday(int year, int month)
    {
        var first = new DateOnly(year, month, 1);
        var toTuesday = ((int)DayOfWeek.Tuesday - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(toTuesday + 7);
    }

    /// <summary>When this month's rebuild is due (10:00 UTC, the days after Patch Tuesday).</summary>
    public static DateTimeOffset DueFor(DateTimeOffset now, int daysAfter) =>
        new(PatchTuesday(now.Year, now.Month).AddDays(daysAfter).ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero);

    public void RunDue()
    {
        var store = services.GetRequiredService<Store>();
        var now = time.GetUtcNow();
        foreach (var image in store.ListImages())
        {
            if (image.Settings.Rebuild is not { } rebuild || image.Status is "building" or "inspecting") continue;
            var due = DueFor(now, rebuild.DaysAfterPatchTuesday);
            if (now < due || image.BuiltAt >= due || image.RebuildTriedAt >= due) continue;
            store.MarkRebuildTried(image.Id);
            var problem = ImagingEndpoints.StartBuild(image, new ImageBuildRequest(rebuild.BuilderId), "monthly rebuild", store,
                services.GetRequiredService<AgentPackage>(), services.GetRequiredService<ImagingFiles>(), services.GetRequiredService<BootHelper>(),
                services.GetRequiredService<CertificateProvider>(), services.GetRequiredService<ServerAddresses>());
            if (problem is null) log.LogInformation("Monthly rebuild of {Image} sent", image.Name);
            else
            {
                store.Audit("monthly rebuild", "imaging.rebuild_not_sent", image.Name, "The build PC or the server wasn't ready; see the Imaging page.");
                log.LogWarning("Monthly rebuild of {Image} wasn't sent", image.Name);
            }
        }
    }
}
