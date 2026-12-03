using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using PsnMgrService.Models;
using PsnMgrService.Services;

namespace PsnMgrService.Controllers.SystemAdmin;

/// <summary>
/// 数据维护：备份、整理、清理与结算、上传下载。
/// 高危作业（清理/结算）必须维护模式 + 已完成备份 + 确认短语，且无 CS 活跃会话。
/// </summary>
[Route("api/system/maintenance")]
[ApiController]
public class MaintenanceController : ControllerBase
{
    private const byte StatusPending = 0;
    private const byte StatusRunning = 1;
    private const byte StatusSuccess = 2;
    private const byte StatusFailed = 3;
    private const byte StatusCancelled = 4;

    /* ---------------- 作业 ---------------- */

    /// <summary>GET api/system/maintenance/jobs</summary>
    [HttpGet("jobs")]
    [RequirePermission("system:maintain:view", "card:backup:view", "card:clean:view", "card:settlement:view")]
    public IActionResult Jobs([FromQuery] string? jobType, [FromQuery] int? status,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize <= 0 ? 20 : pageSize, 1, 100);

        using var db = SqlAccess.Open();
        var sql = @"SELECT Job_ID AS jobId, Job_Type AS jobType, Job_Name AS jobName, Params_Json AS paramsJson,
                           Status AS status, Progress AS progress, Message AS message, Backup_Job_ID AS backupJobId,
                           Create_User AS createUser, Create_Time AS createTime, Start_Time AS startTime,
                           Finish_Time AS finishTime, Trace_ID AS traceId
                      FROM dbo.BS_MaintJob WHERE 1 = 1";
        var parameters = new List<Microsoft.Data.SqlClient.SqlParameter>();
        if (!string.IsNullOrWhiteSpace(jobType))
        {
            sql += " AND Job_Type = @t";
            parameters.Add(SqlSession.P("@t", jobType.Trim()));
        }
        if (status.HasValue)
        {
            sql += " AND Status = @s";
            parameters.Add(SqlSession.P("@s", (byte)status.Value));
        }
        sql += " ORDER BY Job_ID DESC";

        var all = db.Query<MaintJobDto>(sql, parameters.ToArray());
        return Api.Ok(new { total = all.Count, items = all.Skip((page - 1) * pageSize).Take(pageSize).ToList() });
    }

    /// <summary>GET api/system/maintenance/jobs/{id}：作业详情与步骤日志。</summary>
    [HttpGet("jobs/{id:int}")]
    [RequirePermission("system:maintain:view", "card:backup:view", "card:clean:view", "card:settlement:view")]
    public IActionResult JobDetail(int id)
    {
        using var db = SqlAccess.Open();
        var job = db.QuerySingle<MaintJobDto>(
            @"SELECT Job_ID AS jobId, Job_Type AS jobType, Job_Name AS jobName, Params_Json AS paramsJson,
                     Status AS status, Progress AS progress, Message AS message, Backup_Job_ID AS backupJobId,
                     Create_User AS createUser, Create_Time AS createTime, Start_Time AS startTime,
                     Finish_Time AS finishTime, Trace_ID AS traceId
                FROM dbo.BS_MaintJob WHERE Job_ID = @id", SqlSession.P("@id", id));
        if (job == null) return Api.NotFound("作业不存在");

        var steps = db.Query<MaintStepDto>(
            @"SELECT ID_KEY AS idKey, Job_ID AS jobId, Step AS step, Message AS message, Affected AS affected, Log_Time AS logTime
                FROM dbo.BS_MaintLog WHERE Job_ID = @id ORDER BY ID_KEY", SqlSession.P("@id", id));
        return Api.Ok(new { job, steps });
    }

    /* ---------------- 维护模式 ---------------- */

    /// <summary>GET api/system/maintenance/mode</summary>
    [HttpGet("mode")]
    [RequirePermission("system:maintain:view", "card:backup:view", "card:clean:view")]
    public IActionResult GetMode()
    {
        using var db = SqlAccess.Open();
        var enabled = SysConfigStore.IsMaintenanceMode(db);
        var until = SysConfigStore.Get(db, SysConfigStore.MaintenanceUntilKey);
        var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");
        var activeSessions = ActiveSessions(db);
        return Api.Ok(new { enabled, until, runningJobs = running, activeSessions, sessionBlocked = activeSessions > 0 });
    }

    /// <summary>PUT api/system/maintenance/mode：开启需无运行中作业且无 CS 活跃会话，默认两小时自动关闭。</summary>
    [HttpPut("mode")]
    [RequirePermission("system:maintain:execute", "card:backup:create", "card:clean:execute")]
    public IActionResult SetMode([FromBody] MaintModeRequest request)
    {
        using var db = SqlAccess.Open();
        var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");

        if (request?.Enabled == true)
        {
            if (running > 0) return Api.Fail(409, "40905", $"存在运行中的维护作业（{running} 个），请先等待完成");
            if (ActiveSessions(db) > 0)
                return Api.StateConflict("CS 端仍有 24 小时内的活跃会话，请先让相关人员退出后再开启维护模式");
            var hours = Math.Clamp(request.Hours is > 0 ? request.Hours!.Value : 2, 1, 12);
            var until = DateTime.Now.AddHours(hours);
            SysConfigStore.Set(db, SysConfigStore.MaintenanceModeKey, "1");
            SysConfigStore.Set(db, SysConfigStore.MaintenanceUntilKey, until.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            ConfigAudit.Write(HttpContext, "system", "maintenanceOn", "mode", null, new { enabled = false }, new { enabled = true, until });
            return Api.Ok(new { enabled = true, until = until.ToString("yyyy-MM-dd HH:mm:ss") }, "维护模式已开启，将自动关闭");
        }

        if (running > 0) return Api.Fail(409, "40905", "存在运行中的维护作业，暂不能关闭维护模式");
        SysConfigStore.Set(db, SysConfigStore.MaintenanceModeKey, "0", "维护模式：0 关闭、1 开启");
        SysConfigStore.Set(db, SysConfigStore.MaintenanceUntilKey, "");
        ConfigAudit.Write(HttpContext, "system", "maintenanceOff", "mode", null, new { enabled = true }, new { enabled = false });
        return Api.Ok(new { enabled = false }, "维护模式已关闭");
    }

    /* ---------------- 备份 ---------------- */

    /// <summary>POST api/system/maintenance/backups：创建并立即执行完整备份。</summary>
    [HttpPost("backups")]
    [RequirePermission("system:maintain:backup", "card:backup:create")]
    public IActionResult CreateBackup([FromBody] BackupRequest request)
    {
        using var db = SqlAccess.Open();
        var database = (db.Scalar("SELECT DB_NAME()") ?? "").ToString()!;
        var whitelist = (SysConfigStore.Get(db, "Backup.Path.Whitelist") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim()).Where(p => p.Length > 0).ToList();

        var kind = (request?.BackupType ?? "full").Trim().ToLowerInvariant();
        if (kind != "full" && kind != "diff") return Api.BadRequest("备份类型只支持 full 或 diff");

        var path = (request?.TargetPath ?? "").Trim().Replace('/', '\\');
        var defaultName = $"{database}_{DateTime.Now:yyyyMMdd_HHmmss}_{kind.ToUpperInvariant()}.bak";
        if (path.Length == 0)
        {
            var root = whitelist.FirstOrDefault() ?? Path.GetTempPath();
            path = Path.Combine(root, defaultName);
        }
        else
        {
            // 填入目录（已存在、以分隔符结尾或末段无扩展名）时补默认文件名，
            // 保证 BACKUP TO DISK 收到的始终是完整文件路径，避免把目录当文件导致 Msg 3201。
            var leaf = Path.GetFileName(path.TrimEnd('\\'));
            var looksLikeDir = Directory.Exists(path)
                               || path.EndsWith("\\", StringComparison.Ordinal)
                               || !leaf.Contains(".");
            if (looksLikeDir) path = Path.Combine(path, defaultName);
            var dir = Path.GetDirectoryName(path) ?? "";
            if (!Directory.Exists(dir)) return Api.BadRequest("备份目录不存在：" + dir);
        }

        var dbPath = path.Replace('/', '\\');
        if (!whitelist.Any(prefix => dbPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return Api.BadRequest("备份路径不在白名单内，请先在系统参数中配置 Backup.Path.Whitelist");

        var jobId = CreateJob(db, "backup", Path.GetFileName(path), new { path, kind, compress = request?.Compression ?? true });
        db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE(), Progress = 5 WHERE Job_ID = @id", SqlSession.P("@id", jobId));

        var name = $"{database}_{DateTime.Now:yyyyMMdd_HHmmss}_{kind.ToUpperInvariant()}";
        var options = (request?.Compression ?? true) ? "COMPRESSION, " : "";
        if (request?.Verify == true) options += "CHECKSUM, ";
        var sql = kind == "diff"
            ? $"BACKUP DATABASE [{database}] TO DISK = @path WITH DIFFERENTIAL, {options}STATS = 25, NAME = @name"
            : $"BACKUP DATABASE [{database}] TO DISK = @path WITH {options}STATS = 25, NAME = @name";

        try
        {
            db.Exec(sql, SqlSession.P("@path", dbPath), SqlSession.P("@name", name));
            var size = System.IO.File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
            db.Exec("UPDATE dbo.BS_MaintJob SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                SqlSession.P("@m", $"备份成功，{size / 1024 / 1024} MB"), SqlSession.P("@id", jobId));
            WriteStep(db, jobId, "BACKUP", $"文件：{dbPath}，大小 {size / 1024 / 1024} MB", null);
            ConfigAudit.Write(HttpContext, "maintain", "backup", "database", database, null, new { jobId, path = dbPath, kind });
            return Api.Ok(new { jobId, path = dbPath, sizeBytes = size, backupType = kind }, "备份已完成");
        }
        catch (Exception ex)
        {
            db.Exec("UPDATE dbo.BS_MaintJob SET Status = 3, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                SqlSession.P("@m", Truncate(ex.Message, 1000)), SqlSession.P("@id", jobId));
            WriteStep(db, jobId, "BACKUP", ex.Message, null);
            ConfigAudit.Write(HttpContext, "maintain", "backup", "database", database, null,
                new { jobId, path = dbPath, error = ex.Message }, false, ex.Message);
            return Api.Fail(500, "50002", "备份失败：" + ex.Message);
        }
    }

    /// <summary>GET api/system/maintenance/backups：备份历史（备份类作业）。</summary>
    [HttpGet("backups")]
    [RequirePermission("system:maintain:view", "card:backup:view")]
    public IActionResult Backups([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize <= 0 ? 20 : pageSize, 1, 100);
        using var db = SqlAccess.Open();
        var all = db.Query<MaintJobDto>(
            @"SELECT Job_ID AS jobId, Job_Type AS jobType, Job_Name AS jobName, Params_Json AS paramsJson,
                     Status AS status, Progress AS progress, Message AS message, Create_User AS createUser,
                     Create_Time AS createTime, Start_Time AS startTime, Finish_Time AS finishTime
                FROM dbo.BS_MaintJob WHERE Job_Type = 'backup' ORDER BY Job_ID DESC");
        return Api.Ok(new { total = all.Count, items = all.Skip((page - 1) * pageSize).Take(pageSize).ToList() });
    }

    /* ---------------- 整理 ---------------- */

    /// <summary>GET api/system/maintenance/fragmentation：全部索引碎片率；tableName 支持模糊匹配（含 schema 前缀）。</summary>
    [HttpGet("fragmentation")]
    [RequirePermission("system:maintain:view", "card:backup:view")]
    public IActionResult Fragmentation([FromQuery] string? tableName)
    {
        using var db = SqlAccess.Open();
        // 不再用 TOP 500 / 碎片阈值裁剪：否则小碎片表、低页数表以及筛选结果都会消失。
        // 返回当前库全部用户索引（heap 无索引，不参与重建），由前端按需筛选/排序。
        var sql = @"SELECT s.name AS schemaName, t.name AS tableName, i.name AS indexName,
                           CAST(ps.avg_fragmentation_in_percent AS FLOAT) AS avgFragmentation, ps.page_count AS pageCount
                      FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'SAMPLED') ps
                      JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
                      JOIN sys.tables t ON t.object_id = ps.object_id
                      JOIN sys.schemas s ON s.schema_id = t.schema_id
                     WHERE i.index_id > 0";
        var parameters = new List<Microsoft.Data.SqlClient.SqlParameter>();
        if (!string.IsNullOrWhiteSpace(tableName))
        {
            // 模糊匹配并转义 LIKE 通配符，保证 ST_Person 之类的下划线按字面匹配。
            var like = "%" + tableName.Trim().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
            sql += " AND (t.name LIKE @t ESCAPE '!' OR s.name + '.' + t.name LIKE @t ESCAPE '!')";
            parameters.Add(SqlSession.P("@t", like));
        }
        sql += " ORDER BY ps.avg_fragmentation_in_percent DESC, t.name, i.name";
        return Api.Ok(db.Query<FragmentationDto>(sql, parameters.ToArray()));
    }

    /// <summary>POST api/system/maintenance/rebuild：重建指定索引。</summary>
    [HttpPost("rebuild")]
    [RequirePermission("system:maintain:rebuild")]
    public IActionResult Rebuild([FromBody] MaintObjectRequest request)
    {
        var targets = request?.Items ?? new List<MaintObject>();
        if (targets.Count == 0) return Api.BadRequest("请选择要重建的索引");

        using var db = SqlAccess.Open();
        var jobId = CreateJob(db, "rebuild", $"索引重建 {targets.Count} 项", new { items = targets });
        db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE() WHERE Job_ID = @id", SqlSession.P("@id", jobId));

        var succeeded = 0;
        var failed = 0;
        var messages = new List<string>();
        var index = 0;
        foreach (var item in targets)
        {
            index++;
            var table = Sanitize(item.TableName);
            var indexName = Sanitize(item.IndexName);
            if (table.Length == 0 || indexName.Length == 0) { failed++; continue; }
            try
            {
                var started = DateTime.Now;
                db.Exec($"ALTER INDEX [{indexName}] ON [dbo].[{table}] REBUILD");
                var elapsed = (int)(DateTime.Now - started).TotalMilliseconds;
                WriteStep(db, jobId, $"REBUILD {table}.{indexName}", $"耗时 {elapsed} ms", null);
                succeeded++;
            }
            catch (Exception ex)
            {
                failed++;
                messages.Add($"{table}.{indexName}：{ex.Message}");
                WriteStep(db, jobId, $"REBUILD {table}.{indexName}", ex.Message, null);
            }
            db.Exec("UPDATE dbo.BS_MaintJob SET Progress = @p WHERE Job_ID = @id",
                SqlSession.P("@p", (int)(index * 100.0 / targets.Count)), SqlSession.P("@id", jobId));
        }

        var status = failed == 0 ? StatusSuccess : (succeeded > 0 ? StatusSuccess : StatusFailed);
        var message = $"成功 {succeeded} 项，失败 {failed} 项";
        db.Exec("UPDATE dbo.BS_MaintJob SET Status = @s, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
            SqlSession.P("@s", status), SqlSession.P("@m", message), SqlSession.P("@id", jobId));
        ConfigAudit.Write(HttpContext, "maintain", "rebuild", "index", null, null, new { jobId, succeeded, failed });
        return Api.Ok(new { jobId, succeeded, failed, messages }, message);
    }

    /// <summary>POST api/system/maintenance/stats：更新统计信息。</summary>
    [HttpPost("stats")]
    [RequirePermission("system:maintain:rebuild")]
    public IActionResult UpdateStats([FromBody] MaintObjectRequest request)
    {
        var tables = (request?.Tables ?? new List<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();
        if (tables.Count == 0) return Api.BadRequest("请选择要更新统计信息的表");

        using var db = SqlAccess.Open();
        var jobId = CreateJob(db, "stats", $"更新统计信息 {tables.Count} 张表", new { tables });
        db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE() WHERE Job_ID = @id", SqlSession.P("@id", jobId));

        var succeeded = 0;
        var failed = 0;
        foreach (var table in tables)
        {
            var name = Sanitize(table);
            if (name.Length == 0) { failed++; continue; }
            try
            {
                db.Exec($"UPDATE STATISTICS [dbo].[{name}]");
                WriteStep(db, jobId, $"STATS {name}", "已更新", null);
                succeeded++;
            }
            catch (Exception ex)
            {
                failed++;
                WriteStep(db, jobId, $"STATS {name}", ex.Message, null);
            }
        }

        db.Exec("UPDATE dbo.BS_MaintJob SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
            SqlSession.P("@m", $"成功 {succeeded} 张，失败 {failed} 张"), SqlSession.P("@id", jobId));
        ConfigAudit.Write(HttpContext, "maintain", "stats", "table", null, null, new { jobId, succeeded, failed });
        return Api.Ok(new { jobId, succeeded, failed }, $"成功 {succeeded} 张，失败 {failed} 张");
    }

    /* ---------------- 清理与结算 ---------------- */

    /// <summary>GET api/system/maintenance/cleanup/preview：只统计不删除（兼容旧页面）。</summary>
    [HttpGet("cleanup/preview")]
    [RequirePermission("system:maintain:view", "card:clean:view")]
    public IActionResult CleanupPreviewGet([FromQuery] string? cutoffDate) => CleanupPreviewCore(cutoffDate);

    /// <summary>POST api/system/maintenance/cleanup/preview：预检并写入 BS_CleanPlan 快照。</summary>
    [HttpPost("cleanup/preview")]
    [RequirePermission("system:maintain:view", "card:clean:view")]
    public IActionResult CleanupPreviewPost([FromBody] CleanupPreviewRequest? request) =>
        CleanupPreviewCore(request?.CutoffDate);

    /// <summary>
    /// 预检：按设计文档的 10 步口径统计每一步预计行数，写入 BS_CleanPlan。
    /// 执行时必须引用同一份快照，且截止日期一致，避免范围漂移。
    /// </summary>
    private IActionResult CleanupPreviewCore(string? cutoffDate)
    {
        using var db = SqlAccess.Open();
        var defaultDays = SysConfigStore.GetInt(db, "Clean.DefaultDays", 365);
        var cutoff = DateTime.Today.AddDays(-defaultDays).Date;
        if (!string.IsNullOrWhiteSpace(cutoffDate))
        {
            if (!DateTime.TryParse(cutoffDate, out cutoff))
                return Api.BadRequest("截止日期格式不正确（yyyy-MM-dd）");
            cutoff = cutoff.Date;
        }

        var steps = BuildCleanSteps(db, cutoff);
        var totalRows = steps.Sum(s => s.rows);
        var json = JsonSerializer.Serialize(steps, JsonOptions);
        var validHours = Math.Clamp(SysConfigStore.GetInt(db, "Clean.PlanValidHours", 24), 1, 168);
        var expire = DateTime.Now.AddHours(validHours);

        db.Exec(
            @"INSERT INTO dbo.BS_CleanPlan (Cutoff_Date, Plan_Json, Total_Rows, Status, Create_User, Create_Time, Expire_Time)
              VALUES (@cutoff, @json, @rows, 0, @user, GETDATE(), @expire)",
            SqlSession.P("@cutoff", cutoff), SqlSession.P("@json", json), SqlSession.P("@rows", (long)totalRows),
            SqlSession.P("@user", HttpContext.User.GetUserNo()), SqlSession.P("@expire", expire));
        var planId = Convert.ToInt32(db.Scalar("SELECT MAX(Plan_ID) FROM dbo.BS_CleanPlan"));

        var affectedPersons = db.ScalarInt(
            "SELECT COUNT(DISTINCT Person_ID) FROM dbo.XF_Consume WHERE Consume_Time < @end",
            SqlSession.P("@end", cutoff.AddDays(1)));
        var backup = LastBackup(db, SysConfigStore.GetInt(db, "Backup.ValidHours", 24));

        return Api.Ok(new
        {
            planId,
            cutoffDate = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            expireTime = expire.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            planValidHours = validHours,
            totalRows,
            affectedPersons,
            steps,
            // 兼容既有系统页字段
            tables = steps,
            activeSessions = ActiveSessions(db),
            runningJobs = TableExists(db, "BS_MaintJob")
                ? db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1")
                : 0,
            maintenanceMode = SysConfigStore.IsMaintenanceMode(db),
            confirmText = SysConfigStore.Get(db, "Clean.ConfirmText") ?? "确认清理",
            confirmPhrase = $"确认清理至 {cutoff:yyyy-MM-dd}",
            backupJobId = backup?.jobId,
            backupTime = backup?.finishTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            backupValid = backup?.valid ?? false,
            warning = "清理不可撤销，失败需从备份恢复；清理期间系统不可用，完成后需重新登录。",
        });
    }

    /// <summary>POST api/system/maintenance/cleanup：按预检快照顺序结转并删除，事务内执行。</summary>
    [HttpPost("cleanup")]
    [RequirePermission("system:maintain:cleanup", "card:clean:execute")]
    public IActionResult Cleanup([FromBody] CleanupRequest request)
    {
        using var db = SqlAccess.Open();
        if (!TableExists(db, "BS_MaintJob") || !TableExists(db, "BS_CleanPlan"))
            return Api.Fail(500, "50001", "数据库缺少 BS_MaintJob / BS_CleanPlan，请先执行数据库升级脚本");
        var defaultDays = SysConfigStore.GetInt(db, "Clean.DefaultDays", 365);

        // —— 预检快照：有 planId 必须引用同一份快照 ——
        DateTime cutoff;
        var planId = request?.PlanId ?? 0;
        if (planId > 0)
        {
            var plan = db.QuerySingle<CleanPlanRow>(
                @"SELECT Plan_ID AS planId, Cutoff_Date AS cutoffDate, Total_Rows AS totalRows, Status AS status,
                         Create_User AS createUser, Create_Time AS createTime, Expire_Time AS expireTime
                    FROM dbo.BS_CleanPlan WHERE Plan_ID = @id", SqlSession.P("@id", planId));
            if (plan == null) return Api.Fail(404, "40412", "预检记录不存在，请重新预检");
            if (plan.status != 0) return Api.Fail(409, "40931", "该预检记录已执行或已失效，请重新预检");
            if (plan.expireTime.HasValue && plan.expireTime.Value <= DateTime.Now)
                return Api.Fail(409, "40931", "预检已超过有效期，请重新预检以避免范围漂移");

            cutoff = (plan.cutoffDate ?? DateTime.Today.AddDays(-defaultDays)).Date;
            if (!string.IsNullOrWhiteSpace(request!.CutoffDate) && DateTime.TryParse(request.CutoffDate, out var given)
                && given.Date != cutoff)
                return Api.Fail(409, "40931", "截止日期与预检记录不一致，请重新预检");
        }
        else
        {
            if (!DateTime.TryParse(request?.CutoffDate, out cutoff))
                return Api.BadRequest("请指定截止日期（yyyy-MM-dd）");
            cutoff = cutoff.Date;
        }

        // —— 确认短语：配置化管理，兼容旧页面的日期短语 ——
        var confirmText = (SysConfigStore.Get(db, "Clean.ConfirmText") ?? "确认清理").Trim();
        var typed = (request!.ConfirmText ?? request.ConfirmPhrase ?? "").Trim();
        var legacyPhrase = $"确认清理至 {cutoff:yyyy-MM-dd}";
        if (typed.Length == 0
            || (!string.Equals(typed, confirmText, StringComparison.Ordinal)
                && !string.Equals(typed, legacyPhrase, StringComparison.Ordinal)))
            return Api.Fail(400, "40018", $"确认短语不正确，应输入：{confirmText}");

        // —— 四道门禁 ——
        if (!SysConfigStore.IsMaintenanceMode(db)) return Api.Fail(409, "40904", "请先开启维护模式");
        if (db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1") > 0)
            return Api.Fail(409, "40905", "存在运行中的维护作业，请等待完成");
        if (ActiveSessions(db) > 0) return Api.Fail(409, "40907", "CS 端仍有 24 小时内的活跃会话，请先退出");

        var backup = ResolveBackup(db, request.BackupJobId, request.BackupDone == true);
        if (backup == null) return Api.Fail(409, "40906", "执行清理前必须完成一次有效的数据库备份");

        var steps = BuildCleanSteps(db, cutoff);
        var jobId = CreateJob(db, "cleanup", $"数据清理至 {cutoff:yyyy-MM-dd}",
            new { cutoff = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), planId, backupJobId = backup.jobId, note = request.Note });
        db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE(), Backup_Job_ID = @b WHERE Job_ID = @id",
            SqlSession.P("@b", backup.jobId), SqlSession.P("@id", jobId));

        var end = cutoff.AddDays(1);
        var details = new List<object>();
        db.Begin();
        try
        {
            foreach (var step in steps)
            {
                var tableName = Sanitize(step.tableName);
                if (tableName.Length == 0) continue;
                var started = DateTime.Now;
                int affected;

                switch (step.kind)
                {
                    case "history":
                    {
                        var history = Sanitize(step.historyTable);
                        if (history.Length == 0 || !TableExists(db, history))
                            throw new InvalidOperationException($"缺少历史表 {tableName}History，已整体回滚");
                        var dateField = Sanitize(step.dateField);
                        db.Exec($"INSERT INTO [dbo].[{history}] SELECT * FROM [dbo].[{tableName}] WHERE [{dateField}] < @end",
                            SqlSession.P("@end", end));
                        affected = db.Exec($"DELETE FROM [dbo].[{tableName}] WHERE [{dateField}] < @end",
                            SqlSession.P("@end", end));
                        break;
                    }
                    case "person":
                        affected = db.Exec(
                            $"DELETE FROM [dbo].[{tableName}] WHERE Person_ID IN (SELECT Person_ID FROM dbo.ST_Person WHERE Is_Del = 1)");
                        break;
                    case "personRoot":
                        affected = db.Exec("DELETE FROM dbo.ST_Person WHERE Is_Del = 1");
                        break;
                    case "dept":
                        affected = db.Exec("DELETE FROM dbo.ST_Department WHERE Is_Del = 1");
                        break;
                    default:
                        continue;
                }

                var elapsed = (int)(DateTime.Now - started).TotalMilliseconds;
                WriteStep(db, jobId, $"{step.no}. {tableName}", $"影响 {affected} 行，耗时 {elapsed} ms", affected);
                details.Add(new
                {
                    no = step.no, step = step.step, tableName, step.condition,
                    planned = step.rows, affected, elapsedMs = elapsed,
                });
                db.Exec("UPDATE dbo.BS_MaintJob SET Progress = @p WHERE Job_ID = @id",
                    SqlSession.P("@p", (int)(step.no * 100.0 / Math.Max(1, steps.Count))), SqlSession.P("@id", jobId));
            }

            db.Exec("UPDATE dbo.BS_MaintJob SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                SqlSession.P("@m", $"清理完成，共 {details.Count} 步"), SqlSession.P("@id", jobId));
            if (planId > 0)
                db.Exec("UPDATE dbo.BS_CleanPlan SET Status = 1 WHERE Plan_ID = @id", SqlSession.P("@id", planId));
            db.Commit();
        }
        catch (Exception ex)
        {
            db.Rollback();
            db.Exec("UPDATE dbo.BS_MaintJob SET Status = 3, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                SqlSession.P("@m", Truncate(ex.Message, 1000)), SqlSession.P("@id", jobId));
            WriteStep(db, jobId, "ROLLBACK", ex.Message, null);
            ConfigAudit.Write(HttpContext, "maintain", "cleanup", "database", null, null,
                new { jobId, error = ex.Message }, false, ex.Message);
            return Api.Fail(500, "50002", "清理失败，已整体回滚：" + ex.Message);
        }

        ConfigAudit.Write(HttpContext, "maintain", "cleanup", "database", null,
            new { cutoff = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), planId }, new { jobId, steps = details });
        return Api.Ok(new
        {
            jobId,
            planId,
            cutoffDate = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            backupJobId = backup.jobId,
            steps = details,
            tables = details,
        }, "清理已完成");
    }

    /// <summary>
    /// POST api/system/maintenance/settle：创建结算作业并写 BS_SettleRun。
    /// 规则：截止日期须早于今天 Settle.MinDaysBefore 天；不得重复结算；须晚于上次结算日。
    /// </summary>
    [HttpPost("settle")]
    [RequirePermission("system:maintain:execute", "card:settlement:execute")]
    public IActionResult Settle([FromBody] CleanupRequest request)
    {
        using var db = SqlAccess.Open();
        if (!TableExists(db, "BS_MaintJob") || !TableExists(db, "BS_SettleRun"))
            return Api.Fail(500, "50001", "数据库缺少 BS_MaintJob / BS_SettleRun，请先执行数据库升级脚本");
        var minDays = SysConfigStore.GetInt(db, "Settle.MinDaysBefore", 5);
        var today = DateTime.Today;

        if (!DateTime.TryParse(request?.CutoffDate, out var cutoff))
            return Api.BadRequest("请指定结算截止日期（yyyy-MM-dd）");
        cutoff = cutoff.Date;

        // 规则 1：日期下限
        var earliest = today.AddDays(-minDays);
        if (cutoff > earliest)
            return Api.Fail(400, "40019", $"结算截止日期必须早于当前日期 {minDays} 天（最晚 {earliest:yyyy-MM-dd}），以避开未落库的在途交易");

        // 规则 3：顺序
        var last = SettlementStore.LastSettleDate(db);
        if (last.HasValue && cutoff <= last.Value)
            return Api.Fail(409, "40935", $"结算日期必须晚于上次结算日期 {last:yyyy-MM-dd}");

        // 规则 2：防重复
        var existing = SettlementStore.FindRun(db, cutoff);
        if (existing != null)
            return Api.Fail(409, "40934", $"截止日期 {cutoff:yyyy-MM-dd} 已存在结算记录（Run {existing.Run_ID}，状态 {(existing.Status == 2 ? "已完成" : "待执行")}）");

        // 门禁
        if (!SysConfigStore.IsMaintenanceMode(db)) return Api.Fail(409, "40904", "请先开启维护模式");
        if (db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1") > 0)
            return Api.Fail(409, "40905", "存在运行中的维护作业，请等待完成");
        if (ActiveSessions(db) > 0) return Api.Fail(409, "40907", "CS 端仍有 24 小时内的活跃会话，请先退出");

        var confirmText = (SysConfigStore.Get(db, "Settle.ConfirmText") ?? "确认结算").Trim();
        var typed = (request!.ConfirmText ?? request.ConfirmPhrase ?? "").Trim();
        if (typed.Length == 0 || !string.Equals(typed, confirmText, StringComparison.Ordinal))
            return Api.Fail(400, "40018", $"确认短语不正确，应输入：{confirmText}");

        var backup = ResolveBackup(db, request.BackupJobId, request.BackupDone == true);
        if (backup == null) return Api.Fail(409, "40906", "执行结算前必须完成一次有效的数据库备份");

        // 区间：起为上次结算日次（首次取上月首日），止为截止日期 23:59:59
        var from = last?.AddDays(1) ?? new DateTime(cutoff.Year, cutoff.Month, 1);
        if (from > cutoff) return Api.Fail(422, "42211", $"结算区间不合法：起 {from:yyyy-MM-dd} 晚于止 {cutoff:yyyy-MM-dd}");
        var to = cutoff.AddDays(1).AddSeconds(-1);

        var jobId = CreateJob(db, "settle", $"财务结算至 {cutoff:yyyy-MM-dd}",
            new
            {
                cutoff = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                last = last?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                mode = SettlementStore.ModeCs,
                backupJobId = backup.jobId,
                note = request.Note ?? "结算计算口径复用 CS uFinancialSettle",
            });
        var runId = 0;
        db.Begin();
        try
        {
            runId = SettlementStore.CreateRun(db, cutoff, from, to, SettlementStore.ModeCs,
                HttpContext.User.GetUserNo(), jobId);
            db.Exec(@"UPDATE dbo.BS_MaintJob
                         SET Status = 1, Start_Time = GETDATE(), Backup_Job_ID = @b,
                             Message = N'待 CS 执行：请在 CS 结算程序中执行同一截止日期'
                       WHERE Job_ID = @id",
                SqlSession.P("@b", backup.jobId), SqlSession.P("@id", jobId));
            WriteStep(db, jobId, "CREATE", $"结算任务已创建（Run {runId}），区间 {from:yyyy-MM-dd} 至 {cutoff:yyyy-MM-dd}，等待 CS 执行", null);
            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        ConfigAudit.Write(HttpContext, "maintain", "settle", "settleRun", runId.ToString(CultureInfo.InvariantCulture),
            null, new { jobId, runId, cutoff = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), from, to });
        return Api.Ok(new
        {
            jobId,
            runId,
            status = 1,
            settleDate = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            to = to.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            lastDate = last?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            backupJobId = backup.jobId,
        }, "结算任务已创建，请在 CS 结算程序中执行");
    }

    /// <summary>POST api/system/maintenance/settle/{id}/backfill：回填 CS 结算结果，仅管理员可调用。</summary>
    [HttpPost("settle/{id:int}/backfill")]
    [RequirePermission("system:maintain:execute", "card:settlement:execute")]
    public IActionResult SettleBackfill(int id, [FromBody] SettleBackfillRequest request)
    {
        using var db = SqlAccess.Open();
        if (!IsAdministrator(db, HttpContext.User.GetUserNo()))
            return Api.Fail(403, "40301", "回填结算结果仅限管理员操作");

        var run = db.QuerySingle<SettleRunRow>(
            @"SELECT Run_ID, Settle_Date, From_Date, To_Date, Run_Mode, Status, Person_Count, Supply_Total,
                     Consume_Total, Job_ID, Message, Create_User, Create_Time, Finish_Time
                FROM dbo.BS_SettleRun WHERE Run_ID = @id", SqlSession.P("@id", id));
        if (run == null) return Api.Fail(404, "40412", "结算记录不存在");
        if (run.Status != 1) return Api.Fail(409, "40934", "该结算记录不是待执行状态，无需回填");

        var settleDate = run.Settle_Date?.Date;
        if (!string.IsNullOrWhiteSpace(request?.SettleDate) && DateTime.TryParse(request.SettleDate, out var given)
            && settleDate.HasValue && given.Date != settleDate.Value)
            return Api.Fail(400, "40019", "回填的截止日期与结算记录不一致");

        var personCount = Math.Max(0, request?.PersonCount ?? 0);
        var supply = request?.SupplyTotal ?? 0m;
        var consume = request?.ConsumeTotal ?? 0m;

        // 对账：BS_SettleRun 合计与 ST_PersonAccount 累计比对，差异只提示不修正。
        var ledger = db.QuerySingle<AccountLedger>(
            @"SELECT ISNULL(SUM(ISNULL(Supply_Fund, 0)), 0) AS supply,
                     ISNULL(SUM(ISNULL(XF_ConsumeFund, 0) + ISNULL(EM_ConsumeFund, 0)), 0) AS consume
                FROM dbo.ST_PersonAccount");
        var supplyDiff = Math.Round(supply - (ledger?.supply ?? 0m), 2);
        var consumeDiff = Math.Round(consume - (ledger?.consume ?? 0m), 2);
        var needReview = Math.Abs(supplyDiff) > 0.01m || Math.Abs(consumeDiff) > 0.01m;
        var message = needReview
            ? $"回填完成，需复核：充值差异 {supplyDiff:0.00}，消费差异 {consumeDiff:0.00}"
            : $"回填完成，与 ST_PersonAccount 累计一致（差异 ≤ 0.01）";

        db.Begin();
        try
        {
            SettlementStore.Backfill(db, id, personCount, supply, consume, Truncate(message, 500));
            if (run.Job_ID is > 0)
                db.Exec(@"UPDATE dbo.BS_MaintJob
                             SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m
                           WHERE Job_ID = @id",
                    SqlSession.P("@m", Truncate(message, 1000)), SqlSession.P("@id", run.Job_ID!.Value));
            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        ConfigAudit.Write(HttpContext, "maintain", "settleBackfill", "settleRun", id.ToString(CultureInfo.InvariantCulture),
            new { status = run.Status }, new { personCount, supply, consume, needReview, op = request?.Operator });
        return Api.Ok(new
        {
            runId = id,
            status = 2,
            personCount,
            supplyTotal = ReportText.Money(supply),
            consumeTotal = ReportText.Money(consume),
            supplyDiff = supplyDiff.ToString("0.00", CultureInfo.InvariantCulture),
            consumeDiff = consumeDiff.ToString("0.00", CultureInfo.InvariantCulture),
            needReview,
            message,
        }, needReview ? "回填完成，存在差异需复核" : "回填完成");
    }

    /* ---------------- 上传下载 ---------------- */

    /// <summary>POST api/system/maintenance/transfer：创建上传/下载任务（由调度器或 5501 服务执行）。</summary>
    [HttpPost("transfer")]
    [RequirePermission("system:maintain:execute")]
    public IActionResult Transfer([FromBody] TransferRequest request)
    {
        var direction = (request?.Direction ?? "down").Trim().ToLowerInvariant();
        if (direction != "up" && direction != "down") return Api.BadRequest("方向只支持 up 或 down");
        var taskCode = (request?.TaskCode ?? "").Trim();
        if (taskCode.Length == 0) return Api.BadRequest("请选择同步任务");

        using var db = SqlAccess.Open();
        var task = db.QuerySingle<SyncTaskDto>(
            "SELECT Task_ID AS taskId, Task_Code AS taskCode, Task_Type AS taskType FROM dbo.BS_SyncTask WHERE Task_Code = @c",
            SqlSession.P("@c", taskCode));
        if (task == null) return Api.NotFound("同步任务不存在");

        var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SyncLog WHERE Task_Code = @c AND Status = 0", SqlSession.P("@c", taskCode));
        if (running > 0) return Api.Fail(409, "40905", "该任务正在执行中，请稍后再试");

        // 先入队拿到同步记录号，再建作业并把 syncLogId 写进参数，执行器据此回写作业进度
        var syncId = Convert.ToInt64(db.Scalar(
            @"INSERT INTO dbo.BS_SyncLog (Task_Code, Sync_Type, Direction, Target, Target_Key, Status, Message, Trace_ID, Create_Time)
              OUTPUT INSERTED.ID_KEY
              VALUES (@code, @type, @dir, @target, @key, 0, N'已提交，等待执行', @trace, GETDATE())",
            SqlSession.P("@code", taskCode), SqlSession.P("@type", task.taskType), SqlSession.P("@dir", direction),
            SqlSession.P("@target", request.Target), SqlSession.P("@key", request.TargetKey),
            SqlSession.P("@trace", HttpContext.TraceIdentifier)));

        var jobId = CreateJob(db, "transfer", $"{taskCode} {(direction == "up" ? "上传" : "下载")}",
            new { taskCode, direction, target = request!.TargetKey, syncLogId = syncId });
        db.Exec("UPDATE dbo.BS_MaintJob SET Status = 0, Message = N'任务已提交' WHERE Job_ID = @id", SqlSession.P("@id", jobId));

        ConfigAudit.Write(HttpContext, "maintain", "transfer", "syncTask", taskCode, null, new { jobId, direction });
        return Api.Ok(new { jobId, direction, taskCode }, "任务已提交");
    }

    /* ---------------- 内部 ---------------- */

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public sealed class CleanStepRow
    {
        public int no { get; set; }
        public string step { get; set; } = "";
        public string tableName { get; set; } = "";
        public string dateField { get; set; } = "";
        public string kind { get; set; } = "";
        public string condition { get; set; } = "";
        public int rows { get; set; }
        public string? historyTable { get; set; }
        public bool historyExists { get; set; }
    }

    private sealed class CleanPlanRow
    {
        public int planId { get; set; }
        public DateTime? cutoffDate { get; set; }
        public long totalRows { get; set; }
        public byte status { get; set; }
        public string? createUser { get; set; }
        public DateTime? createTime { get; set; }
        public DateTime? expireTime { get; set; }
    }

    private sealed class NameRow
    {
        public string? name { get; set; }
    }

    private sealed class BackupPoint
    {
        public int jobId { get; set; }
        public DateTime? finishTime { get; set; }
        public bool valid { get; set; }
    }

    private sealed class AccountLedger
    {
        public decimal supply { get; set; }
        public decimal consume { get; set; }
    }

    /// <summary>清理步骤：前七步走 ST_ClearTable 配置结转历史表，第 8~10 步按设计文档口径。</summary>
    private static List<CleanStepRow> BuildCleanSteps(SqlSession db, DateTime cutoff)
    {
        var steps = new List<CleanStepRow>();
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var end = cutoff.AddDays(1);
        var no = 0;

        foreach (var table in LoadClearTables(db))
        {
            var tableName = Sanitize(table.tableName);
            var dateField = Sanitize(table.dateField);
            if (tableName.Length == 0 || dateField.Length == 0) continue;
            if (!TableExists(db, tableName)) continue;

            var history = tableName + "History";
            steps.Add(new CleanStepRow
            {
                no = ++no,
                step = "结转并清理历史流水",
                tableName = tableName,
                dateField = dateField,
                kind = "history",
                condition = $"{dateField} <= {cutoff:yyyy-MM-dd}",
                rows = db.ScalarInt($"SELECT COUNT(1) FROM [dbo].[{tableName}] WHERE [{dateField}] < @end",
                    SqlSession.P("@end", end)),
                historyTable = history,
                historyExists = TableExists(db, history),
            });
            handled.Add(tableName);
        }

        // 第 8 步：动态发现含 Person_ID 的用户表，清理已注销人员的数据（ST_Person 自身除外）
        var personTables = db.Query<NameRow>(
            @"SELECT t.name AS name
                FROM sys.tables t
                JOIN sys.columns c ON c.object_id = t.object_id AND c.name = 'Person_ID'
               WHERE t.is_ms_shipped = 0 AND t.name <> 'ST_Person'
               ORDER BY t.name");
        foreach (var item in personTables)
        {
            var tableName = Sanitize(item.name);
            if (tableName.Length == 0 || handled.Contains(tableName)) continue;
            var rows = db.ScalarInt(
                $"SELECT COUNT(1) FROM [dbo].[{tableName}] WHERE Person_ID IN (SELECT Person_ID FROM dbo.ST_Person WHERE Is_Del = 1)");
            if (rows == 0) continue;
            steps.Add(new CleanStepRow
            {
                no = ++no,
                step = "清理注销人员关联数据",
                tableName = tableName,
                dateField = "Person_ID",
                kind = "person",
                condition = "Person_ID 属于已注销人员",
                rows = rows,
            });
            handled.Add(tableName);
        }

        // 第 9 步：注销人员
        if (TableExists(db, "ST_Person"))
        {
            steps.Add(new CleanStepRow
            {
                no = ++no,
                step = "删除注销人员",
                tableName = "ST_Person",
                dateField = "Is_Del",
                kind = "personRoot",
                condition = "Is_Del = 1",
                rows = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Person WHERE Is_Del = 1"),
            });
        }

        // 第 10 步：停用部门（部分库没有 Is_Del 列，缺失时跳过）
        if (TableExists(db, "ST_Department")
            && db.ScalarInt("SELECT CASE WHEN COL_LENGTH('dbo.ST_Department', 'Is_Del') IS NULL THEN 0 ELSE 1 END") == 1)
        {
            steps.Add(new CleanStepRow
            {
                no = ++no,
                step = "删除停用部门",
                tableName = "ST_Department",
                dateField = "Is_Del",
                kind = "dept",
                condition = "Is_Del = 1",
                rows = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Department WHERE Is_Del = 1"),
            });
        }

        return steps;
    }

    private static bool TableExists(SqlSession db, string tableName) =>
        db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL THEN 0 ELSE 1 END",
            SqlSession.P("@t", "dbo." + tableName)) == 1;

    /// <summary>最近一次成功备份；超过 Backup.ValidHours 视为失效但依旧返回供页面提示。</summary>
    private static BackupPoint? LastBackup(SqlSession db, int validHours)
    {
        // 早期库未安装维护作业表时直接返回空，页面据此提示「请先备份」
        if (!TableExists(db, "BS_MaintJob")) return null;
        var row = db.QuerySingle<BackupPoint>(
            @"SELECT TOP 1 Job_ID AS jobId, Finish_Time AS finishTime
                FROM dbo.BS_MaintJob WHERE Job_Type = 'backup' AND Status = 2
               ORDER BY Job_ID DESC");
        if (row == null) return null;
        row.valid = row.finishTime.HasValue
                    && (DateTime.Now - row.finishTime.Value).TotalHours <= Math.Max(1, validHours);
        return row;
    }

    /// <summary>解析前置备份：指定 backupJobId 时必须是一次成功的备份作业；未指定则回落到最近有效备份。</summary>
    private static BackupPoint? ResolveBackup(SqlSession db, int? backupJobId, bool backupDoneFlag)
    {
        var validHours = SysConfigStore.GetInt(db, "Backup.ValidHours", 24);
        if (!TableExists(db, "BS_MaintJob")) return null;
        if (backupJobId is > 0)
        {
            var job = db.QuerySingle<BackupPoint>(
                @"SELECT Job_ID AS jobId, Finish_Time AS finishTime
                    FROM dbo.BS_MaintJob WHERE Job_ID = @id AND Job_Type = 'backup' AND Status = 2",
                SqlSession.P("@id", backupJobId!.Value));
            if (job == null) return null;
            job.valid = true;
            return job;
        }

        if (!backupDoneFlag) return null;
        var last = LastBackup(db, validHours);
        return last != null && last.valid ? last : null;
    }

    private static bool IsAdministrator(SqlSession db, string? userNo)
    {
        if (string.IsNullOrWhiteSpace(userNo)) return false;
        if (string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase)) return true;
        var role = db.Scalar(
            "SELECT TOP 1 Role_No FROM dbo.ST_UserInfo WHERE User_No = @u AND ISNULL(Is_Del, 0) = 0",
            SqlSession.P("@u", userNo))?.ToString();
        return string.Equals(role, "Administrators", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class ClearTableRow
    {
        public string tableName { get; set; } = "";
        public string dateField { get; set; } = "";
        public int deleteIndex { get; set; }
    }

    private int CreateJob(SqlSession db, string jobType, string jobName, object parameters)
    {
        var json = JsonSerializer.Serialize(parameters, JsonOptions);
        db.Exec(
            @"INSERT INTO dbo.BS_MaintJob (Job_Type, Job_Name, Params_Json, Status, Progress, Create_User, Create_Time, Trace_ID)
              VALUES (@type, @name, @json, 0, 0, @user, GETDATE(), @trace)",
            SqlSession.P("@type", jobType), SqlSession.P("@name", Truncate(jobName, 100)),
            SqlSession.P("@json", json), SqlSession.P("@user", HttpContext.User.GetUserNo()),
            SqlSession.P("@trace", Guid.NewGuid().ToString("N")));
        return Convert.ToInt32(db.Scalar("SELECT MAX(Job_ID) FROM dbo.BS_MaintJob"));
    }

    private void WriteStep(SqlSession db, int jobId, string step, string message, int? affected)
    {
        db.Exec(
            "INSERT INTO dbo.BS_MaintLog (Job_ID, Step, Message, Affected, Log_Time) VALUES (@id, @step, @msg, @affected, GETDATE())",
            SqlSession.P("@id", jobId), SqlSession.P("@step", Truncate(step, 100)),
            SqlSession.P("@msg", Truncate(message, 1000)), SqlSession.P("@affected", (object?)affected));
    }

    private static List<ClearTableRow> LoadClearTables(SqlSession db)
    {
        return db.Query<ClearTableRow>(
            @"SELECT Table_Name AS tableName, Date_Field AS dateField, ISNULL(Delete_Index, 0) AS deleteIndex
                FROM dbo.ST_ClearTable ORDER BY ISNULL(Delete_Index, 0)");
    }

    private static int ActiveSessions(SqlSession db)
    {
        return db.ScalarInt(
            "SELECT COUNT(1) FROM dbo.ST_UserInfo WHERE Is_Using = 1 AND Login_Time > DATEADD(hour, -24, GETDATE())");
    }

    private static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        return new string(name.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
    }

    private static string Truncate(string? value, int max)
    {
        if (value == null) return "";
        return value.Length <= max ? value : value[..max];
    }
}
