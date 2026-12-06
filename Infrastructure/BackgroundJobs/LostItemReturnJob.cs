namespace Infrastructure.BackgroundJobs;

using Application.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Mỗi 2 phút: hoàn tất các yêu cầu tìm đồ mà khách đã mở tủ trả đồ lấy xong, và chuyển các yêu cầu
/// quá hạn nhận qua tủ sang biên bản tài sản bỏ quên (4 mắt).
/// </summary>
public class LostItemReturnJob(IServiceScopeFactory scopeFactory, ILogger<LostItemReturnJob> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var workflow = scope.ServiceProvider.GetRequiredService<ILostItemWorkflowService>();
        return await workflow.SyncAsync(null, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var changed = await RunOnceAsync(stoppingToken);
                if (changed > 0) logger.LogInformation("Lost-item return sync updated {Count} case(s).", changed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Lost-item return sync failed."); }
            await Task.Delay(Interval, stoppingToken);
        }
    }
}
