using Microsoft.AspNetCore.Mvc;
using PsnMgrService.Services;
using PsnMgrService.Services.Attendance;

namespace PsnMgrService.Controllers.Attendance;

/// <summary>
/// 考勤管理-统计报表（日报、月报、年报、快照与作业通用，共 18 个规定接口 + 辅助导出/快照/下载路由）。
/// 业务规则全部位于 Services/Attendance 共享层，与 Net48 BsAttendanceReportController 一一对应。
/// </summary>
[ApiController]
[Route("api/attendance/reports")]
public class AttendanceReportController : ControllerBase
{
    private string CurrentUser => HttpContext?.User.GetUserNo() ?? string.Empty;
    private string KqAccount => Request.Headers["X-KQ-Account"].ToString().Trim();

    private IActionResult Envelope(AttResult result)
    {
        if (result.FileBytes != null)
            return File(result.FileBytes, result.ContentType ?? "application/octet-stream", result.FileName ?? "download.bin");
        return new ObjectResult(new ApiEnvelope<object?>
        {
            Code = result.Code,
            Message = result.Message,
            Data = result.Data,
            Warning = result.Warning,
        })
        { StatusCode = result.Status };
    }

    private KqFilterRequest QueryFilter() => KqFilterBinder.Bind(k => Request.Query.TryGetValue(k, out var v) ? v.ToString() : null);
    private bool AccountsExplicitInQuery => Request.Query.ContainsKey("accounts") || Request.Query.ContainsKey("accountCodes");

    private KqFilterRequest BodyOrQuery(KqFilterRequest body)
    {
        if (body == null) return QueryFilter();
        var q = QueryFilter();
        if (string.IsNullOrWhiteSpace(body.DateBgn)) body.DateBgn = q.DateBgn;
        if (string.IsNullOrWhiteSpace(body.DateEnd)) body.DateEnd = q.DateEnd;
        if (string.IsNullOrWhiteSpace(body.Month)) body.Month = q.Month;
        if (body.DeptId == null) body.DeptId = q.DeptId;
        if (body.DeptIds == null || body.DeptIds.Count == 0) body.DeptIds = q.DeptIds;
        if (body.PersonId == null) body.PersonId = q.PersonId;
        if (body.PersonIds == null || body.PersonIds.Count == 0) body.PersonIds = q.PersonIds;
        if (body.Accounts == null) body.Accounts = q.Accounts;
        if (body.Columns == null || body.Columns.Count == 0) body.Columns = q.Columns;
        if (string.IsNullOrWhiteSpace(body.Keyword)) body.Keyword = q.Keyword;
        if (string.IsNullOrWhiteSpace(body.ClassNo)) body.ClassNo = q.ClassNo;
        if (string.IsNullOrWhiteSpace(body.ExceptionType)) body.ExceptionType = q.ExceptionType;
        if (string.IsNullOrWhiteSpace(body.ExportMode)) body.ExportMode = q.ExportMode;
        return body;
    }

    /* ==================== 日报表（4 个） ==================== */

    [HttpGet("daily")]
    [RequirePermission("attendance:report:daily")]
    public IActionResult Daily([FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        => Envelope(KqReportDaily.List(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

    [HttpGet("daily/person-day")]
    [RequirePermission("attendance:report:daily")]
    public IActionResult DailyPersonDay([FromQuery] int personId, [FromQuery] string? date = null)
        => Envelope(KqReportDaily.PersonDay(KqAccount, CurrentUser, personId, date));

    [HttpPost("daily/export")]
    [RequirePermission("attendance:report:export")]
    public IActionResult DailyExport([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest body)
        => Envelope(KqReportExport.Export(KqAccount, CurrentUser, "KqDaily", BodyOrQuery(body), false));

    [HttpPost("daily/snapshot")]
    [RequirePermission("attendance:report:snapshot")]
    public IActionResult DailySnapshot([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest body)
        => Envelope(KqReportExport.SnapshotCreate(KqAccount, CurrentUser, "KqDaily", BodyOrQuery(body), false));

    /* ==================== 月报表（6 个 + 导出/快照辅助） ==================== */

    [HttpGet("monthly")]
    [RequirePermission("attendance:report:month")]
    public IActionResult Monthly([FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        => Envelope(KqReportMonthly.List(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

    [HttpGet("monthly/adjust-logs")]
    [RequirePermission("attendance:report:month")]
    public IActionResult MonthlyAdjustLogs([FromQuery] int? personId, [FromQuery] int? action, [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        => Envelope(KqReportMonthly.AdjustLogs(KqAccount, CurrentUser, personId, action, dateBgn, dateEnd, page, pageSize));

    [HttpGet("monthly/{personId:int}")]
    [RequirePermission("attendance:report:month")]
    public IActionResult MonthlyDetail(int personId)
        => Envelope(KqReportMonthly.Detail(KqAccount, CurrentUser, personId));

    [HttpPost("monthly/calc/preview")]
    [RequirePermission("attendance:report:month:calc")]
    public IActionResult MonthlyCalcPreview([FromBody] KqMonthlyCalcRequest req)
        => Envelope(KqReportMonthly.CalcPreview(KqAccount, CurrentUser, req));

    [HttpPost("monthly/calc")]
    [RequirePermission("attendance:report:month:calc")]
    public IActionResult MonthlyCalc([FromBody] KqMonthlyCalcRequest req)
        => Envelope(KqReportMonthly.CreateCalc(KqAccount, CurrentUser, req));

    [HttpPost("monthly/adjust")]
    [RequirePermission("attendance:report:month:adjust")]
    public IActionResult MonthlyAdjust([FromBody] KqMonthlyAdjustRequest req)
        => Envelope(KqReportMonthly.Adjust(KqAccount, CurrentUser, req));

    [HttpPost("monthly/export")]
    [RequirePermission("attendance:report:export")]
    public IActionResult MonthlyExport([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest body)
        => Envelope(KqReportExport.Export(KqAccount, CurrentUser, "KqMonthly", BodyOrQuery(body), false));

    [HttpPost("monthly/snapshot")]
    [RequirePermission("attendance:report:snapshot")]
    public IActionResult MonthlySnapshot([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest body)
        => Envelope(KqReportExport.SnapshotCreate(KqAccount, CurrentUser, "KqMonthly", BodyOrQuery(body), false));

    /* ==================== 年报表（5 个 + 快照辅助） ==================== */

    [HttpGet("yearly")]
    [RequirePermission("attendance:report:year")]
    public IActionResult Yearly([FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        => Envelope(KqReportYearly.List(KqAccount, CurrentUser, QueryFilter(), AccountsExplicitInQuery, page, pageSize));

    [HttpGet("yearly/accounts")]
    [RequirePermission("attendance:report:year")]
    public IActionResult YearlyAccounts()
        => Envelope(KqReportYearly.Accounts(KqAccount, CurrentUser));

    [HttpPost("yearly/total/preview")]
    [RequirePermission("attendance:report:year:total")]
    public IActionResult YearlyTotalPreview([FromBody] KqYearTotalRequest req)
        => Envelope(KqReportYearly.TotalPreview(KqAccount, CurrentUser, req));

    [HttpPost("yearly/total")]
    [RequirePermission("attendance:report:year:total")]
    public IActionResult YearlyTotal([FromBody] KqYearTotalRequest req)
        => Envelope(KqReportYearly.TotalCreate(KqAccount, CurrentUser, req));

    [HttpPost("yearly/export")]
    [RequirePermission("attendance:report:export")]
    public IActionResult YearlyExport([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest body)
        => Envelope(KqReportExport.Export(KqAccount, CurrentUser, "KqYearly", BodyOrQuery(body), body?.Accounts != null || AccountsExplicitInQuery));

    [HttpPost("yearly/snapshot")]
    [RequirePermission("attendance:report:snapshot")]
    public IActionResult YearlySnapshot([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest body)
        => Envelope(KqReportExport.SnapshotCreate(KqAccount, CurrentUser, "KqYearly", BodyOrQuery(body), body?.Accounts != null || AccountsExplicitInQuery));

    /* ==================== 通用：快照与作业（3 个 + 下载辅助） ==================== */

    [HttpGet("snapshots")]
    [RequirePermission("attendance:report:daily", "attendance:report:month", "attendance:report:year", "attendance:report:snapshot")]
    public IActionResult Snapshots([FromQuery] string? reportType = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        => Envelope(KqReportExport.Snapshots(KqAccount, reportType, page, pageSize));

    [HttpGet("snapshots/{snapshotId:long}/download")]
    [RequirePermission("attendance:report:daily", "attendance:report:month", "attendance:report:year", "attendance:report:snapshot")]
    public IActionResult SnapshotDownload(long snapshotId)
        => Envelope(KqReportExport.SnapshotDownload(snapshotId));

    [HttpGet("jobs/{jobId}")]
    [RequirePermission("attendance:report:daily", "attendance:report:month", "attendance:report:year", "attendance:report:export", "attendance:report:month:calc", "attendance:report:year:total")]
    public IActionResult Job(string jobId)
        => Envelope(KqJobs.GetJob(jobId, CurrentUser));

    [HttpPost("jobs/{jobId}/cancel")]
    [RequirePermission("attendance:report:export", "attendance:report:month:calc", "attendance:report:year:total", "attendance:report:daily", "attendance:report:month", "attendance:report:year")]
    public IActionResult CancelJob(string jobId)
        => Envelope(KqJobs.CancelJob(jobId, CurrentUser));

    [HttpGet("jobs/{jobId}/download")]
    [RequirePermission("attendance:report:daily", "attendance:report:month", "attendance:report:year", "attendance:report:export")]
    public IActionResult JobDownload(string jobId)
        => Envelope(KqJobs.Download(jobId));
}
