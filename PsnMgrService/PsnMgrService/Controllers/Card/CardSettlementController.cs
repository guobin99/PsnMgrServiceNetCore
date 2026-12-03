using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using PsnMgrService.Services;

namespace PsnMgrService.Controllers.Card;

/// <summary>
/// 卡务中心 - 财务结算（只读部分）。结算口径完全复用 CS 的 uFinancialSettle，
/// BS 只读 ST_Settle 求上次结算日期、展示门禁状态与结算记录；建单与回填在
/// /api/system/maintenance/settle 下（与设计文档接口清单一致）。
/// </summary>
[Route("api/card/settlement")]
[ApiController]
public class CardSettlementController : ControllerBase
{
    /// <summary>GET api/card/settlement/last-date：上次结算日期与本次可结算区间。</summary>
    [HttpGet("last-date")]
    [RequirePermission("card:settlement:view", "system:maintain:view")]
    public IActionResult LastDate()
    {
        using var db = SqlAccess.Open();
        var minDays = SysConfigStore.GetInt(db, "Settle.MinDaysBefore", 5);
        var last = SettlementStore.LastSettleDate(db);
        var today = DateTime.Today;
        var earliest = today.AddDays(-minDays);

        return Api.Ok(new
        {
            lastDate = last?.ToString("yyyy-MM-dd"),
            hasLast = last.HasValue,
            nextFrom = (last ?? earliest).AddDays(1).ToString("yyyy-MM-dd"),
            earliestCutoff = earliest.ToString("yyyy-MM-dd"),
            minDaysBefore = minDays,
            tableExists = SettlementStore.SettleTableExists(db),
            message = last.HasValue
                ? $"上次结算日期 {last:yyyy-MM-dd}，本次从 {last!.Value.AddDays(1):yyyy-MM-dd} 起算"
                : "未查到历史结算记录，首次结算需在 CS 结算程序中执行",
        });
    }

    /// <summary>GET api/card/settlement/gates：四项门禁实时状态。</summary>
    [HttpGet("gates")]
    [RequirePermission("card:settlement:view", "system:maintain:view")]
    public IActionResult Gates()
    {
        using var db = SqlAccess.Open();
        var minDays = SysConfigStore.GetInt(db, "Settle.MinDaysBefore", 5);
        var validHours = SysConfigStore.GetInt(db, "Backup.ValidHours", 24);
        var last = SettlementStore.LastSettleDate(db);
        var today = DateTime.Today;

        var maintenanceMode = SysConfigStore.IsMaintenanceMode(db);
        // 早期库可能还没有维护作业表（update.sql 第 13 节），先判存在再统计，避免整页 500
        var hasJobTable = TableExists(db, "dbo.BS_MaintJob");
        var runningJobs = hasJobTable ? db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1") : 0;

        // ST_UserInfo 不一定存在（早期库），先判存在再统计，避免整页 500。
        var hasUserTable = db.ScalarInt(
            "SELECT CASE WHEN OBJECT_ID('dbo.ST_UserInfo', 'U') IS NULL THEN 0 ELSE 1 END") == 1;
        var activeSessions = hasUserTable
            ? db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_UserInfo WHERE Is_Using = 1 AND Login_Time > DATEADD(hour, -24, GETDATE())")
            : 0;

        var backup = hasJobTable
            ? db.QuerySingle<BackupPoint>(
                @"SELECT TOP 1 Job_ID AS jobId, Job_Name AS jobName, Finish_Time AS finishTime
                    FROM dbo.BS_MaintJob WHERE Job_Type = 'backup' AND Status = 2
                   ORDER BY Job_ID DESC")
            : null;

        var backupAgeHours = backup?.finishTime == null
            ? (double?)null
            : Math.Round((DateTime.Now - backup.finishTime.Value).TotalHours, 1);
        var backupValid = backupAgeHours.HasValue && backupAgeHours.Value <= validHours;

        var warnings = TableExists(db, "dbo.BS_SettleRun")
            ? db.ScalarInt("SELECT ISNULL(COUNT(1), 0) FROM dbo.BS_SettleRun WHERE Status = 1")
            : 0;

        return Api.Ok(new
        {
            minDaysBefore = minDays,
            earliestCutoff = today.AddDays(-minDays).ToString("yyyy-MM-dd"),
            lastDate = last?.ToString("yyyy-MM-dd"),
            nextFrom = (last ?? today.AddDays(-minDays)).AddDays(1).ToString("yyyy-MM-dd"),
            confirmText = SysConfigStore.Get(db, "Settle.ConfirmText") ?? "确认结算",
            backupValidHours = validHours,
            items = new object[]
            {
                new { key = "maintenance", name = "维护模式已开启", passed = maintenanceMode,
                      detail = maintenanceMode ? "已开启" : "未开启，请先到数据备份页开启维护模式", action = "/card/backup" },
                new { key = "backup", name = "已完成有效备份", passed = backupValid,
                      detail = !hasJobTable
                          ? "维护作业表 BS_MaintJob 未安装，请先执行数据库升级脚本"
                          : backup == null
                              ? "暂无成功的备份记录"
                              : $"最近成功备份：作业 {backup.jobId}，{backup.finishTime:yyyy-MM-dd HH:mm}（{backupAgeHours} 小时前，有效期 {validHours} 小时）",
                      action = "/card/backup" },
                new { key = "session", name = "CS 端已全部退出", passed = activeSessions == 0,
                      detail = activeSessions == 0 ? "无活跃会话" : $"仍有 {activeSessions} 个 24 小时内活跃会话",
                      action = (string?)null },
                new { key = "job", name = "无运行中的维护作业", passed = runningJobs == 0,
                      detail = runningJobs == 0 ? "空闲" : $"有 {runningJobs} 个作业正在运行", action = "/card/backup" },
            },
            pendingRuns = warnings,
        });
    }

    /// <summary>GET api/card/settlement/runs：结算执行记录。</summary>
    [HttpGet("runs")]
    [RequirePermission("card:settlement:view", "system:maintain:view")]
    public IActionResult Runs([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize <= 0 ? 20 : pageSize, 1, 100);
        using var db = SqlAccess.Open();
        var items = SettlementStore.List(db, page, pageSize, out var total);
        return Api.Ok(new
        {
            total,
            page,
            pageSize,
            items = items.Select(r => new
            {
                runId = r.Run_ID,
                settleDate = r.Settle_Date?.ToString("yyyy-MM-dd"),
                fromDate = r.From_Date?.ToString("yyyy-MM-dd"),
                toDate = r.To_Date?.ToString("yyyy-MM-dd"),
                runMode = r.Run_Mode,
                status = r.Status,
                statusText = r.Status switch { 1 => "待 CS 执行", 2 => "已完成", 3 => "失败", _ => "未知" },
                personCount = r.Person_Count ?? 0,
                supplyTotal = ReportText.Money(r.Supply_Total ?? 0m),
                consumeTotal = ReportText.Money(r.Consume_Total ?? 0m),
                jobId = r.Job_ID,
                message = r.Message,
                createUser = r.Create_User,
                createTime = ReportText.Time(r.Create_Time),
                finishTime = ReportText.Time(r.Finish_Time),
                canBackfill = r.Status == 1,
            }).ToList(),
        });
    }

    /// <summary>GET api/card/settlement/summary：结算累计视图（ST_PersonAccount 汇总，只读核对用）。</summary>
    [HttpGet("summary")]
    [RequirePermission("card:settlement:view", "system:maintain:view")]
    public IActionResult Summary([FromQuery] string? deptNos)
    {
        using var db = SqlAccess.Open();
        if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.ST_PersonAccount', 'U') IS NULL THEN 0 ELSE 1 END") == 0)
            return Api.Fail(404, "40411", "未安装 ST_PersonAccount，无法核对结算累计");

        var parameters = new List<SqlParameter>();
        var where = new System.Text.StringBuilder("ISNULL(P.Is_Del, 0) = 0");
        var depts = (deptNos ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (depts.Count > 0)
        {
            var names = new List<string>();
            for (var i = 0; i < depts.Count; i++)
            {
                names.Add("@d" + i);
                parameters.Add(SqlSession.P("@d" + i, depts[i]));
            }
            where.Append(" AND D.Dept_No IN (" + string.Join(", ", names) + ")");
        }

        var row = db.QuerySingle<AccountTotal>(
            $@"SELECT COUNT(1) AS personCount,
                      ISNULL(SUM(ISNULL(A.Supply_Fund, 0)), 0) AS supply,
                      ISNULL(SUM(ISNULL(A.Take_Fund, 0)), 0) AS take,
                      ISNULL(SUM(ISNULL(A.XF_ConsumeFund, 0) + ISNULL(A.EM_ConsumeFund, 0)), 0) AS consume,
                      ISNULL(SUM(ISNULL(A.Subsidy_Fund, 0)), 0) AS subsidy,
                      ISNULL(SUM(ISNULL(A.Account_Balance, 0)), 0) AS balance
                 FROM dbo.ST_Person P
                 JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                 LEFT JOIN dbo.ST_PersonAccount A ON A.Person_ID = P.Person_ID
                WHERE {where}", parameters.ToArray());

        return Api.Ok(new
        {
            personCount = row?.personCount ?? 0,
            supply = ReportText.Money(row?.supply ?? 0m),
            take = ReportText.Money(row?.take ?? 0m),
            consume = ReportText.Money(row?.consume ?? 0m),
            subsidy = ReportText.Money(row?.subsidy ?? 0m),
            balance = ReportText.Money(row?.balance ?? 0m),
            minDaysBefore = SysConfigStore.GetInt(db, "Settle.MinDaysBefore", 5),
            lastDate = SettlementStore.LastSettleDate(db)?.ToString("yyyy-MM-dd"),
        });
    }

    /// <summary>表是否存在：早期库缺少维护作业表时，门户页需要降级而不是报错</summary>
    private static bool TableExists(SqlSession db, string name) =>
        db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@name, 'U') IS NULL THEN 0 ELSE 1 END",
            SqlSession.P("@name", name)) == 1;

    private sealed class BackupPoint
    {
        public int jobId { get; set; }
        public string? jobName { get; set; }
        public DateTime? finishTime { get; set; }
    }

    private sealed class AccountTotal
    {
        public int personCount { get; set; }
        public decimal supply { get; set; }
        public decimal take { get; set; }
        public decimal consume { get; set; }
        public decimal subsidy { get; set; }
        public decimal balance { get; set; }
    }
}
