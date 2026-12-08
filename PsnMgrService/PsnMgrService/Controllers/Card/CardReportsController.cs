using System.Data;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using PsnMgrService.Services;

namespace PsnMgrService.Controllers.Card;

/// <summary>
/// 卡务中心-结算与报表（第五章至第八章，菜单 910401–910405）。
///
/// 五个报表共用一套契约：列定义 + 数据行 + 合计 + 分页（3.4）。
/// 报表全部只读；唯一写入是导出任务（BS_ReportJob），不触碰 CS 业务表。
/// 除文档 10.1 的 15 个接口外，另有两个页面必需的只读接口：
///   GET roster/{personId}/qrcode —— 花名册二维码缩略图（需鉴权，不能直接给 img src）；
///   GET jobs/{jobNo}/download    —— 异步导出文件流下载。
/// </summary>
[Route("api/card/reports")]
[ApiController]
public class CardReportsController : ControllerBase
{
    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private readonly AuditService _audit;

    public CardReportsController(AuditService audit)
    {
        _audit = audit;
    }

    private string CurrentUser => HttpContext?.User.GetUserNo() ?? string.Empty;

    /* ================= 一、会计出纳报表（4.4） ================= */

    /// <summary>GET api/card/reports/cashier：收支汇总 + 押金卡费两段数据。</summary>
    [HttpGet("cashier")]
    [RequirePermission("card:report:cashier:view")]
    public IActionResult Cashier([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        var preparsed = Prepare(db, query, "card.report.cashier", out var error);
        if (error != null) return error;

        try
        {
            var result = CardReportBiz.Cashier(db, preparsed!, query);
            var body = result.Income.ToBody();
            body["from"] = result.From;
            body["to"] = result.To;
            body["cashierNo"] = result.CashierNo;
            body["cashierName"] = result.CashierName;
            body["subsidyAsCash"] = result.SubsidyAsCash;
            body["cards"] = result.Cards;
            body["foregift"] = result.Foregift.ToBody();

            _audit.LogAndSave(HttpContext, "card-report", "query", "card.report.cashier", null,
                new { query.From, query.To, query.CashierNo, query.DeptNos, query.IncludeDeleted, query.SubsidyAsCash },
                new { rows = result.Income.Rows.Count });
            return Api.Ok(body);
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/cashier/voucher-text：凭证摘要文本（不落库）。</summary>
    [HttpGet("cashier/voucher-text")]
    [RequirePermission("card:report:cashier:view")]
    public IActionResult CashierVoucher([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        var preparsed = Prepare(db, query, "card.report.cashier", out var error);
        if (error != null) return error;

        try
        {
            var (text, netCash, from, to) = CardReportBiz.VoucherText(db, preparsed!, query);
            _audit.LogAndSave(HttpContext, "card-report", "voucher-text", "card.report.cashier", null,
                new { query.From, query.To, query.CashierNo }, new { netCash });
            return Api.Ok(new { text, netCash, from, to });
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/cashier/export：导出 xlsx，超过阈值转异步。</summary>
    [HttpGet("cashier/export")]
    [RequirePermission("card:report:cashier:export")]
    public IActionResult CashierExport([FromQuery] ReportQuery query)
    {
        return Export("card.report.cashier", null, query);
    }

    /* ================= 二、账户余额表（5.5） ================= */

    /// <summary>GET api/card/reports/balance/summary：部门汇总（人数、余额、占比）。</summary>
    [HttpGet("balance/summary")]
    [RequirePermission("card:report:balance:view")]
    public IActionResult BalanceSummary([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        if (string.IsNullOrWhiteSpace(query.AsOf)) query.AsOf = ReportUtil.DateText(DateTime.Today);
        var preparsed = Prepare(db, query, "card.report.balance", out var error);
        if (error != null) return error;

        try
        {
            var payload = CardReportBiz.BalanceSummary(db, preparsed!, query);
            if (!preparsed!.HasPermission)
            {
                _audit.LogAndSave(HttpContext, "card-report", "query-empty", "card.report.balance", null,
                    new { query.AsOf }, new { reason = "no-dept-right" });
                return Api.Fail(409, "40904", "未配置部门权限，请联系管理员");
            }

            var body = payload.ToBody();
            body["asOf"] = payload.AsOf;
            _audit.LogAndSave(HttpContext, "card-report", "query", "card.report.balance", "summary",
                new { query.AsOf, query.DeptNos, query.IncludeDeleted },
                new { rows = payload.Rows.Count, basis = payload.Basis });
            return Api.Ok(body);
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/balance/detail：人员明细（分页）。</summary>
    [HttpGet("balance/detail")]
    [RequirePermission("card:report:balance:view")]
    public IActionResult BalanceDetail([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        if (string.IsNullOrWhiteSpace(query.AsOf)) query.AsOf = ReportUtil.DateText(DateTime.Today);
        query.Page = query.Page <= 0 ? 1 : query.Page;
        query.PageSize = query.PageSize <= 0 ? 50 : Math.Min(query.PageSize, 200);
        var preparsed = Prepare(db, query, "card.report.balance", out var error);
        if (error != null) return error;

        try
        {
            var payload = CardReportBiz.BalanceDetail(db, preparsed!, query);
            if (!preparsed!.HasPermission)
                return Api.Fail(409, "40904", "未配置部门权限，请联系管理员");

            var body = payload.ToBody();
            body["asOf"] = payload.AsOf;
            _audit.LogAndSave(HttpContext, "card-report", "query", "card.report.balance", "detail",
                new { query.AsOf, query.DeptNos, query.Keyword, query.Page, query.PageSize },
                new { rows = payload.Rows.Count, total = payload.Total });
            return Api.Ok(body);
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/balance/export：导出当前视图。</summary>
    [HttpGet("balance/export")]
    [RequirePermission("card:report:balance:export")]
    public IActionResult BalanceExport([FromQuery] ReportQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.AsOf)) query.AsOf = ReportUtil.DateText(DateTime.Today);
        var viewMode = ReportScope.SplitList(query.ViewColumns)
            .Any(item => item.Equals("view:detail", StringComparison.OrdinalIgnoreCase))
            ? "detail"
            : "summary";
        return Export("card.report.balance", viewMode, query);
    }

    /* ================= 三、卡状态统计表（6.4） ================= */

    /// <summary>GET api/card/reports/card-state：按部门/卡类的状态统计。</summary>
    [HttpGet("card-state")]
    [RequirePermission("card:report:cardState:view")]
    public IActionResult CardState([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        var preparsed = Prepare(db, query, "card.report.cardState", out var error);
        if (error != null) return error;

        try
        {
            if (string.IsNullOrWhiteSpace(query.From)) query.From = ReportUtil.DateText(new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1));
            if (string.IsNullOrWhiteSpace(query.To)) query.To = ReportUtil.DateText(DateTime.Today);

            var payload = CardReportBiz.CardState(db, preparsed!, query);
            _audit.LogAndSave(HttpContext, "card-report", "query", "card.report.cardState", null,
                new { query.From, query.To, query.DeptNos, query.TypeNos, query.Mode, query.Compare },
                new { rows = payload.Rows.Count });
            return Api.Ok(payload.ToBody());
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/card-state/trend：近 12 期趋势。</summary>
    [HttpGet("card-state/trend")]
    [RequirePermission("card:report:cardState:view")]
    public IActionResult CardStateTrend([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        var preparsed = Prepare(db, query, "card.report.cardState", out var error);
        if (error != null) return error;

        try
        {
            var payload = CardReportBiz.CardStateTrend(db, preparsed!, query);
            return Api.Ok(payload.ToBody());
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/card-state/export：导出。</summary>
    [HttpGet("card-state/export")]
    [RequirePermission("card:report:cardState:export")]
    public IActionResult CardStateExport([FromQuery] ReportQuery query)
    {
        return Export("card.report.cardState", null, query);
    }

    /* ================= 四、资金明细报表（7.5） ================= */

    /// <summary>GET api/card/reports/fund-detail：明细分页查询。</summary>
    [HttpGet("fund-detail")]
    [RequirePermission("card:report:fundDetail:view")]
    public IActionResult FundDetail([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        query.Page = query.Page <= 0 ? 1 : Math.Min(query.Page, 200);
        query.PageSize = query.PageSize <= 0 ? 50 : Math.Min(query.PageSize, 200);
        var preparsed = PrepareRange(db, query, out var error);
        if (error != null) return error;

        try
        {
            var payload = CardReportBiz.FundDetail(db, preparsed!, query);
            _audit.LogAndSave(HttpContext, "card-report", "query", "card.report.fundDetail", null,
                new { query.From, query.To, query.Types, query.Direction, query.DeptNos, query.Keyword, query.Page },
                new { rows = payload.Rows.Count, total = payload.Total });
            return Api.Ok(payload.ToBody());
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/fund-detail/summary：四类合计与净额。</summary>
    [HttpGet("fund-detail/summary")]
    [RequirePermission("card:report:fundDetail:view")]
    public IActionResult FundDetailSummary([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        var preparsed = PrepareRange(db, query, out var error);
        if (error != null) return error;

        try
        {
            var summary = CardReportBiz.FundSummary(db, preparsed!, query);
            return Api.Ok(summary);
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/fund-detail/export：导出。</summary>
    [HttpGet("fund-detail/export")]
    [RequirePermission("card:report:fundDetail:export")]
    public IActionResult FundDetailExport([FromQuery] ReportQuery query)
    {
        return Export("card.report.fundDetail", null, query);
    }

    /* ================= 五、人员花名册（8.4） ================= */

    /// <summary>GET api/card/reports/roster：花名册分页查询。</summary>
    [HttpGet("roster")]
    [RequirePermission("card:report:roster:view")]
    public IActionResult Roster([FromQuery] ReportQuery query)
    {
        using var db = SqlAccess.Open();
        query.Page = query.Page <= 0 ? 1 : query.Page;
        query.PageSize = query.PageSize <= 0 ? 50 : Math.Min(query.PageSize, 200);
        var preparsed = Prepare(db, query, "card.report.roster", out var error);
        if (error != null) return error;

        try
        {
            var payload = CardReportBiz.Roster(db, preparsed!, query);
            _audit.LogAndSave(HttpContext, "card-report", "query", "card.report.roster", null,
                new { query.DeptNos, query.IncludeDeleted, query.OnlyWithCard, query.Keyword, query.Page },
                new { rows = payload.Rows.Count, total = payload.Total });
            return Api.Ok(payload.ToBody());
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>GET api/card/reports/roster/{personId}/qrcode：照片二维码缩略图。</summary>
    [HttpGet("roster/{personId:int}/qrcode")]
    [RequirePermission("card:report:roster:view")]
    public IActionResult RosterQr(int personId)
    {
        using var db = SqlAccess.Open();
        var bytes = CardReportBiz.RosterQr(db, personId);
        if (bytes == null || bytes.Length == 0) return NotFound();
        return File(bytes, "image/png");
    }

    /// <summary>GET api/card/reports/roster/export：导出 xlsx。</summary>
    [HttpGet("roster/export")]
    [RequirePermission("card:report:roster:export")]
    public IActionResult RosterExport([FromQuery] ReportQuery query)
    {
        return Export("card.report.roster", null, query);
    }

    /* ================= 六、导出任务（10.1 第 15 项） ================= */

    /// <summary>GET api/card/reports/jobs/{jobNo}：导出任务进度。</summary>
    [HttpGet("jobs/{jobNo}")]
    [RequirePermission(
        "card:report:cashier:export", "card:report:balance:export", "card:report:cardState:export",
        "card:report:fundDetail:export", "card:report:roster:export")]
    public IActionResult Job(string jobNo)
    {
        using var db = SqlAccess.Open();
        var job = ReportJobService.Get(db, jobNo);
        if (job == null) return Api.Fail(409, "40906", "导出任务不存在或已过期");

        // 越权：只允许发起人本人或管理员查看（12.3）
        if (!CanAccess(db, job))
            return Api.Forbidden("只能查看本人发起的导出任务");

        return Api.Ok(JobBody(job));
    }

    /// <summary>GET api/card/reports/jobs/{jobNo}/download：下载导出文件。</summary>
    [HttpGet("jobs/{jobNo}/download")]
    [RequirePermission(
        "card:report:cashier:export", "card:report:balance:export", "card:report:cardState:export",
        "card:report:fundDetail:export", "card:report:roster:export")]
    public IActionResult JobDownload(string jobNo)
    {
        using var db = SqlAccess.Open();
        var job = ReportJobService.Get(db, jobNo);
        if (job == null) return Api.Fail(409, "40906", "导出任务不存在或已过期");
        if (!CanAccess(db, job)) return Api.Forbidden("只能下载本人发起的导出任务");
        if (job.Status != 2) return Api.Fail(409, "40906", "任务尚未成功，当前状态：" + ReportJobService.StatusText(job.Status));
        if (job.ExpireTime != null && job.ExpireTime.Value < DateTime.Now)
            return Api.Fail(409, "40906", "导出文件已过期，请重新生成");
        // File_Path 只从任务记录读取，绝不接受前端传入，防止路径穿越（12.3）
        if (string.IsNullOrWhiteSpace(job.FilePath) || !System.IO.File.Exists(job.FilePath))
            return Api.Fail(409, "40907", "导出文件缺失，请重新生成");

        var bytes = System.IO.File.ReadAllBytes(job.FilePath);
        _audit.LogAndSave(HttpContext, "card-report", "download", job.ReportKey, job.JobNo, null,
            new { job.RowCount, job.FileName });
        return File(bytes, XlsxContentType, string.IsNullOrWhiteSpace(job.FileName) ? "报表.xlsx" : job.FileName);
    }

    /* ================= 公共实现 ================= */

    /// <summary>统一导出：同步直接回流，异步写任务并返回 jobNo（3.5、11.3）。</summary>
    private IActionResult Export(string reportKey, string? viewMode, ReportQuery query)
    {
        using var db = SqlAccess.Open();
        var scope = Prepare(db, query, reportKey, out var error);
        if (error != null) return error;

        try
        {
            var syncLimit = CardReportExport.SyncLimit(db);
            var maxRows = CardReportExport.MaxRows(db);
            var estimated = CardReportExport.EstimateRows(db, scope!, reportKey, viewMode, query);

            if (estimated > maxRows)
            {
                return Api.Fail(409, "40905", "导出结果超过 " + maxRows +
                    " 行，请按部门或缩短时间范围分批导出");
            }

            if (estimated == 0 || estimated <= syncLimit)
            {
                var payload = CardReportExport.Generate(db, scope!, reportKey, viewMode, query);
                var sheet = CardReportExport.BuildSheet(payload, query);
                var bytes = CardXlsx.Build(payload.ReportName, sheet);
                var fileName = CardReportExport.FileName(reportKey, query, ReportJobService.IsSensitive(reportKey));

                _audit.LogAndSave(HttpContext, "card-report", "export", reportKey, "sync",
                    new { query.From, query.To, query.AsOf, query.DeptNos, viewMode },
                    new { rows = payload.Rows.Count, fileName });
                return File(bytes, XlsxContentType, fileName);
            }

            var job = ReportJobService.Create(db, reportKey, viewMode, query, CurrentUser, estimated);
            _audit.LogAndSave(HttpContext, "card-report", "export-async", reportKey, job.JobNo,
                new { query.From, query.To, query.AsOf, query.DeptNos, viewMode },
                new { rows = estimated });
            return Api.Ok(new { jobNo = job.JobNo, rowCount = estimated, message = "数据量较大，已转为后台导出" });
        }
        catch (Exception ex)
        {
            return ReportError(ex);
        }
    }

    /// <summary>查询前置：日期区间、依赖对象、数据权限。</summary>
    private ReportScope? Prepare(SqlSession db, ReportQuery query, string reportKey, out IActionResult? error)
    {
        error = null;
        var missing = CardReportBiz.MissingObject(db, reportKey);
        if (missing != null)
        {
            error = Api.Fail(409, "40902",
                "缺少报表数据库对象 " + missing + "，请先执行 CS 升级脚本（ST_CreateObject.SQL）");
            return null;
        }
        return ReportScope.Build(db, CurrentUser, query.DeptNos);
    }

    /// <summary>资金明细前置：除权限外还要校验时间跨度（40905）。</summary>
    private ReportScope? PrepareRange(SqlSession db, ReportQuery query, out IActionResult? error)
    {
        error = null;
        var from = ReportUtil.ParseDate(query.From) ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var to = ReportUtil.ParseDate(query.To) ?? DateTime.Today;
        var message = ReportUtil.ValidateRange(from, to);
        if (message != null)
        {
            error = Api.Fail(409, "40905", message);
            return null;
        }
        query.From = ReportUtil.DateText(from);
        query.To = ReportUtil.DateText(to);
        return Prepare(db, query, "card.report.fundDetail", out error);
    }

    private bool CanAccess(SqlSession db, ReportJobRow job)
    {
        if (string.Equals(job.CreateUser, CurrentUser, StringComparison.OrdinalIgnoreCase)) return true;
        var roleNo = string.Empty;
        try
        {
            roleNo = (db.Scalar("SELECT TOP 1 Role_No FROM dbo.ST_UserInfo WHERE User_No = @u",
                SqlSession.P("@u", CurrentUser)) as string ?? string.Empty).Trim();
        }
        catch
        {
            roleNo = string.Empty;
        }
        return string.Equals(roleNo, "Administrators", StringComparison.OrdinalIgnoreCase)
               || string.Equals(CurrentUser, "Admin", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, object?> JobBody(ReportJobRow job)
    {
        return new Dictionary<string, object?>
        {
            ["jobNo"] = job.JobNo,
            ["reportKey"] = job.ReportKey,
            ["reportName"] = job.ReportName,
            ["status"] = job.Status,
            ["statusText"] = ReportJobService.StatusText(job.Status),
            ["rowCount"] = job.RowCount,
            ["fileName"] = job.FileName,
            ["fileSize"] = job.FileSize,
            ["errorMsg"] = job.ErrorMsg,
            ["createUser"] = job.CreateUser,
            ["createTime"] = job.CreateTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["startTime"] = job.StartTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["finishTime"] = job.FinishTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["expireTime"] = job.ExpireTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["downloadUrl"] = job.Status == 2 ? "/api/card/reports/jobs/" + job.JobNo + "/download" : null,
        };
    }

    /// <summary>异常映射：超时 40903、扫描行数 40908、其余按 500 返回（10.3）。</summary>
    private IActionResult ReportError(Exception ex)
    {
        if (ex is ReportScanLimitException)
            return Api.Fail(409, "40908", ex.Message);
        if (ex is ReportExportException export)
            return Api.Fail(409, export.Code, export.Message);
        if (ex is SqlException sql && sql.Number == -2)
            return Api.Fail(409, "40903", "统计超时，请缩小日期范围");

        return Api.Fail(500, "40999", "报表查询失败：" + ex.Message);
    }
}
