namespace Infrastructure.BackgroundJobs;

using Application.Interfaces;
using Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Mỗi 30 giây: tìm ô tủ để mở cửa quá ngưỡng (DoorAlert:OpenMinutes, mặc định 3 phút) và báo cho nhân viên.
/// </summary>
public class DoorLeftOpenJob(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<DoorLeftOpenJob> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public TimeSpan Threshold
    {
        get
        {
            var minutes = configuration.GetValue<int?>("DoorAlert:OpenMinutes") ?? (int)DoorLeftOpenService.DefaultThreshold.TotalMinutes;
            return TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 60));
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IDoorLeftOpenService>();
        return await service.ScanAsync(DateTime.UtcNow, Threshold, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(25), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var reported = await RunOnceAsync(stoppingToken);
                if (reported > 0) logger.LogWarning("Door-left-open check reported {Count} locker(s).", reported);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Door-left-open check failed."); }
            await Task.Delay(Interval, stoppingToken);
        }
    }
}
