using Microsoft.AspNetCore.Mvc;
using PsnMgrService.Services;

namespace PsnMgrService.Controllers.SystemAdmin;

/// <summary>
/// 日志归档：把超过保留期的 BS 侧日志迁入归档表（先插后删），并留下 BS_MaintJob 作业记录。
/// 归档只迁移、不丢数据；CS 的 ST_SysLog / ST_OptLog 不参与归档（由 CS 清理策略负责）。
/// 卡务入口与系统管理入口共用本接口，卡务侧凭 card:log:export 触发。
/// </summary>
[Route("api/system/logs/archive")]
[ApiController]
public class LogArchiveController : ControllerBase
{
    /// <summary>GET api/system/logs/archive/policy：保留期、上次归档时间与在线/归档行数。</summary>
    [HttpGet("policy")]
    [RequirePermission("system:log:system", "system:maintain:view", "card:log:view")]
    public IActionResult Policy()
    {
        using var db = SqlAccess.Open();
        var policies = db.QueryRows(
            @"SELECT Log_Type, Retain_Days, Archive_Enabled, Last_Archive_Time FROM dbo.BS_LogPolicy ORDER BY Log_Type");

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OPER"] = "操作日志",
            ["LOGIN"] = "登录日志",
            ["SYNC"] = "同步日志",
            ["SYSTEM"] = "系统日志",
        };

        var items = new List<object>();
        foreach (var row in policies)
        {
            var type = MaintValue.Text(row, "Log_Type") ?? "";
            var days = MaintValue.Int(MaintValue.Text(row, "Retain_Days"));
            items.Add(new
            {
                logType = type,
                logName = map.TryGetValue(type, out var name) ? name : type,
                retainDays = days,
                retainMonths = days / 30,
                archiveEnabled = string.Equals(MaintValue.Text(row, "Archive_Enabled"), "True", StringComparison.OrdinalIgnoreCase),
                lastArchiveTime = MaintValue.Text(row, "Last_Archive_Time"),
                onlineRows = OnlineRows(db, type),
                archiveRows = ArchiveRows(db, type),
                archiveTable = ArchiveTable(type),
            });
        }

        return Api.Ok(new
        {
            items,
            batchSize = 10000,
            scheduleHint = "默认每月 1 日 03:30 由调度任务 LOG_ARCHIVE 执行，可在系统参数中关闭",
        });
    }

    /// <summary>
    /// POST api/system/logs/archive：立即执行一次归档，并建 archive 作业留痕。
    /// 单线程执行，与备份/清理/结算互斥（有运行中作业时返回 40913）。
    /// </summary>
    [HttpPost]
    [RequirePermission("system:maintain:execute", "card:log:export")]
    public IActionResult Run([FromQuery] string? domain, [FromQuery] bool dryRun = false)
    {
        using var db = SqlAccess.Open();

        if (!dryRun)
        {
            var busy = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");
            if (busy > 0) return Api.Fail(409, "40913", "有作业正在执行，请等待完成后再归档");
        }

        var isCard = string.Equals(domain, "card", StringComparison.OrdinalIgnoreCase);
        var jobId = 0;
        if (!dryRun)
        {
            jobId = CreateJob(db, "archive", "日志归档", new
            {
                domain = isCard ? "card" : "system",
                batchSize = 10000,
                trigger = "manual",
            });
            db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE(), Progress = 10 WHERE Job_ID = @id",
                SqlSession.P("@id", jobId));
        }

        try
        {
            var before = new
            {
                oper = OnlineRows(db, "OPER"),
                login = OnlineRows(db, "LOGIN"),
                sync = OnlineRows(db, "SYNC"),
            };

            var moved = LogArchiver.Run(db);

            var after = new
            {
                oper = OnlineRows(db, "OPER"),
                login = OnlineRows(db, "LOGIN"),
                sync = OnlineRows(db, "SYNC"),
            };

            var detail = new
            {
                oper = Math.Max(0, before.oper - after.oper),
                login = Math.Max(0, before.login - after.login),
                sync = Math.Max(0, before.sync - after.sync),
            };

            if (!dryRun)
            {
                WriteStep(db, jobId, "ARCHIVE", $"迁移 {moved} 行（操作 {detail.oper}、登录 {detail.login}、同步 {detail.sync}）", moved);
                db.Exec(
                    @"UPDATE dbo.BS_MaintJob SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m
                       WHERE Job_ID = @id",
                    SqlSession.P("@m", MaintValue.Truncate($"归档完成，迁移 {moved} 行", 1000)),
                    SqlSession.P("@id", jobId));
                ConfigAudit.Write(HttpContext, isCard ? "card.log" : "system", "archive", "log", null, null,
                    new { jobId, moved });
            }

            return Api.Ok(new { jobId, moved, detail, before, after, dryRun }, $"已归档 {moved} 行");
        }
        catch (Exception ex)
        {
            if (!dryRun)
            {
                db.Exec(
                    @"UPDATE dbo.BS_MaintJob SET Status = 3, Progress = 100, Finish_Time = GETDATE(), Message = @m
                       WHERE Job_ID = @id",
                    SqlSession.P("@m", MaintValue.Truncate(ex.Message, 1000)), SqlSession.P("@id", jobId));
                WriteStep(db, jobId, "FAIL", ex.Message, null);
            }
            return Api.Fail(500, "40922", "归档失败：" + ex.Message);
        }
    }

    /* ---------------- 内部 ---------------- */

    private static string ArchiveTable(string logType)
    {
        return logType.ToUpperInvariant() switch
        {
            "OPER" => "BS_OperLogArchive",
            "LOGIN" => "BS_LoginLogArchive",
            "SYNC" => "BS_SyncLogArchive",
            _ => "",
        };
    }

    private static int OnlineRows(SqlSession db, string logType)
    {
        var table = logType.ToUpperInvariant() switch
        {
            "OPER" => "BS_OperLog",
            "LOGIN" => "BS_LoginLog",
            "SYNC" => "BS_SyncLog",
            _ => "",
        };
        if (table.Length == 0) return 0;
        if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL THEN 0 ELSE 1 END", SqlSession.P("@t", "dbo." + table)) == 0)
            return 0;
        return db.ScalarInt($"SELECT COUNT(1) FROM dbo.{table}");
    }

    private static int ArchiveRows(SqlSession db, string logType)
    {
        var table = ArchiveTable(logType);
        if (table.Length == 0) return 0;
        if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL THEN 0 ELSE 1 END", SqlSession.P("@t", "dbo." + table)) == 0)
            return 0;
        return db.ScalarInt($"SELECT COUNT(1) FROM dbo.{table}");
    }

    private int CreateJob(SqlSession db, string jobType, string jobName, object parameters)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(parameters, new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        db.Exec(
            @"INSERT INTO dbo.BS_MaintJob (Job_Type, Job_Name, Params_Json, Status, Progress, Create_User, Create_Time, Trace_ID)
              VALUES (@type, @name, @json, 0, 0, @user, GETDATE(), @trace)",
            SqlSession.P("@type", jobType), SqlSession.P("@name", MaintValue.Truncate(jobName, 100)),
            SqlSession.P("@json", json), SqlSession.P("@user", HttpContext.User.GetUserNo()),
            SqlSession.P("@trace", Guid.NewGuid().ToString("N")));
        return Convert.ToInt32(db.Scalar("SELECT MAX(Job_ID) FROM dbo.BS_MaintJob"));
    }

    private static void WriteStep(SqlSession db, int jobId, string step, string message, int? affected)
    {
        db.Exec(
            "INSERT INTO dbo.BS_MaintLog (Job_ID, Step, Message, Affected, Log_Time) VALUES (@id, @step, @msg, @affected, GETDATE())",
            SqlSession.P("@id", jobId), SqlSession.P("@step", MaintValue.Truncate(step, 100)),
            SqlSession.P("@msg", MaintValue.Truncate(message, 1000)), SqlSession.P("@affected", (object?)affected));
    }
}
