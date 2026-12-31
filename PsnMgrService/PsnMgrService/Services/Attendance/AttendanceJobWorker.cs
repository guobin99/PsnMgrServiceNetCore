using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PsnMgrService.Services.Attendance;

/// <summary>后台排班作业轮询器：每秒尝试处理一个排队中/超时的按班次安排作业（分片事务、可取消）。</summary>
public sealed class AttendanceJobWorker : BackgroundService
{
    private readonly ILogger<AttendanceJobWorker> _logger;

    public AttendanceJobWorker(ILogger<AttendanceJobWorker> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(1500, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    // 排班作业与异常处理批量作业共用该轮询器，任一有处理结果就立即继续
                    var worked = false;
                    while (!stoppingToken.IsCancellationRequested && AttendanceSchedules.ProcessPendingJobs()) worked = true;
                    while (!stoppingToken.IsCancellationRequested && AttendanceExceptionJobs.ProcessPendingJobs()) worked = true;
                    while (!stoppingToken.IsCancellationRequested && AttendanceDataJobs.ProcessPendingJobs()) worked = true;
                    if (!worked) break;
                    await Task.Yield();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "考勤排班后台作业执行失败，将在下个周期重试");
            }
            try
            {
                await Task.Delay(800, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
