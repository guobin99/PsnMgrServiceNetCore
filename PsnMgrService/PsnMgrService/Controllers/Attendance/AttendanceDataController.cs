using Microsoft.AspNetCore.Mvc;
using PsnMgrService.Services;
using PsnMgrService.Services.Attendance;
using System.IO;
using System.Linq;
using System.Text;

namespace PsnMgrService.Controllers.Attendance;

/// <summary>
/// 考勤管理-考勤数据（6 模块 / 34 接口 + meta / 文件下载）。
/// 业务规则全部位于 Services/Attendance 共享层，本控制器只负责路由、权限与信封/文件流转换，与 Net48 版保持一致。
/// </summary>
[ApiController]
[Route("api/attendance/data")]
public class AttendanceDataController : ControllerBase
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

        [HttpGet("meta")]
    [RequirePermission("attendance:download:view", "attendance:raw:view", "attendance:out:view", "attendance:daily:view", "attendance:history:view", "attendance:biometric:view", "attendance:report:daily", "attendance:report:month", "attendance:report:year")]
    public IActionResult Meta() => Envelope(KqDataMeta.Meta(KqAccount, CurrentUser));

    /* ==================== 1. 考勤数据导入与整理 ==================== */

    [HttpGet("download/service-status")]
    [RequirePermission("attendance:download:view", "attendance:download:import", "attendance:download:deal")]
    public IActionResult ServiceStatus() => Envelope(KqDataImport.ServiceStatus(KqAccount));

    [HttpPost("download/import")]
    [RequirePermission("attendance:download:import")]
    [RequestSizeLimit(100L * 1024 * 1024)]
    public async Task<IActionResult> Import([FromQuery] bool preview = false)
    {
        byte[] bytes = null; string content = null; string fileName = null; string formatConfig = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync();
            var f = form.Files.FirstOrDefault(x => x.Name == "file") ?? form.Files.FirstOrDefault();
            if (f != null && f.Length > 0)
            {
                using var ms = new MemoryStream();
                await f.CopyToAsync(ms);
                bytes = ms.ToArray();
                fileName = f.FileName;
            }
            content = form["content"].FirstOrDefault();
            fileName = fileName ?? form["fileName"].FirstOrDefault();
            formatConfig = form["formatConfig"].FirstOrDefault();
            var pv = form["preview"].FirstOrDefault();
            if (pv == "1" || string.Equals(pv, "true", StringComparison.OrdinalIgnoreCase)) preview = true;
        }
        else
        {
            using var sr = new StreamReader(Request.Body, Encoding.UTF8);
            var text = await sr.ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(text))
            {
                var body = KqCommon.JsonParse<KqImportBody>(text, null);
                if (body != null && (body.Content != null || body.FileName != null)) { content = body.Content; fileName = body.FileName; preview = preview || body.Preview; formatConfig = body.FormatConfig; }
                else content = text;
            }
        }
        return Envelope(KqDataImport.Import(KqAccount, CurrentUser, fileName, bytes, content, preview, formatConfig));
    }

    [HttpGet("download/import-format")]
    [RequirePermission("attendance:download:import")]
    public IActionResult GetImportFormat() => Envelope(KqImportFormat.GetConfig(KqAccount));

    [HttpPost("download/import-format")]
    [RequirePermission("attendance:download:import")]
    public async Task<IActionResult> SaveImportFormat()
    {
        string text;
        using (var sr = new StreamReader(Request.Body, Encoding.UTF8)) text = await sr.ReadToEndAsync();
        return Envelope(KqImportFormat.SaveConfig(KqAccount, CurrentUser, text));
    }

    [HttpPost("download/import/preview")]
    [RequirePermission("attendance:download:import")]
    public Task<IActionResult> ImportPreview([FromQuery] bool preview = true) => Import(true);

    [HttpPost("download/deal/preview")]
    [RequirePermission("attendance:download:deal")]
    public IActionResult DealPreview([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqDealRequest? req = null) => Envelope(KqDataImport.DealPreview(KqAccount, CurrentUser, req));

    [HttpPost("download/deal")]
    [RequirePermission("attendance:download:deal")]
    public IActionResult Deal([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqDealRequest? req = null) => Envelope(KqDataImport.Deal(KqAccount, CurrentUser, req));

    [HttpGet("download/records")]
    [RequirePermission("attendance:download:view", "attendance:download:import", "attendance:download:deal")]
    public IActionResult DownloadRecords([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(KqDataQuery.RawList(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

    [HttpGet("download/jobs")]
    [RequirePermission("attendance:download:view", "attendance:download:import", "attendance:download:deal")]
    public IActionResult DownloadJobs([FromQuery] string? mode = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(KqDataImport.Jobs(KqAccount, CurrentUser, mode, page, pageSize));

    /* ==================== 2. 原始刷卡数据 ==================== */

    [HttpGet("raw")]
    [RequirePermission("attendance:raw:view")]
    public IActionResult Raw([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(KqDataQuery.RawList(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

    [HttpGet("raw/summary")]
    [RequirePermission("attendance:raw:view")]
    public IActionResult RawSummary() => Envelope(KqDataQuery.RawSummary(KqAccount, CurrentUser, QueryFilter()));

    [HttpGet("raw/by-person")]
    [RequirePermission("attendance:raw:view")]
    public IActionResult RawByPerson([FromQuery] int? personId = null, [FromQuery] string? cardNo = null, [FromQuery] string? date = null)
        => Envelope(KqDataQuery.RawByPerson(KqAccount, CurrentUser, personId, cardNo, date));

    [HttpPost("raw/export")]
    [RequirePermission("attendance:raw:view")]
    public IActionResult RawExport([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest? filter = null)
        => Envelope(KqJobs.CreateExport(KqAccount, CurrentUser, "KqRaw", filter ?? QueryFilter(), "csv", "原始刷卡数据"));

    /* ==================== 3. 外进外出数据 ==================== */

    [HttpGet("inout")]
    [RequirePermission("attendance:out:view")]
    public IActionResult InOut([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(KqDataQuery.InOutList(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

    [HttpGet("inout/summary")]
    [RequirePermission("attendance:out:view")]
    public IActionResult InOutSummary() => Envelope(KqDataQuery.InOutSummary(KqAccount, CurrentUser, QueryFilter()));

    [HttpPost("inout/export")]
    [RequirePermission("attendance:out:view")]
    public IActionResult InOutExport([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest? filter = null)
        => Envelope(KqJobs.CreateExport(KqAccount, CurrentUser, "KqInOut", filter ?? QueryFilter(), "csv", "外进外出数据"));

    [HttpPost("inout/rebuild")]
    [RequirePermission("attendance:download:deal")]
    public IActionResult InOutRebuild([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqDealRequest? req = null) => Envelope(KqDataImport.Deal(KqAccount, CurrentUser, req));

    /* ==================== 4. 每日考勤与重算 ==================== */

    [HttpGet("daily")]
    [RequirePermission("attendance:daily:view", "attendance:daily:calc")]
    public IActionResult Daily([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(KqDataQuery.DailyList(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

    [HttpGet("daily/summary")]
    [RequirePermission("attendance:daily:view", "attendance:daily:calc")]
    public IActionResult DailySummary() => Envelope(KqDataQuery.DailySummary(KqAccount, CurrentUser, QueryFilter()));

    [HttpPost("daily/calc/preview")]
    [RequirePermission("attendance:daily:calc")]
    public IActionResult CalcPreview([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqCalcRequest? req = null) => Envelope(KqDataDailyCalc.CalcPreview(KqAccount, CurrentUser, req));

    [HttpPost("daily/calc")]
    [RequirePermission("attendance:daily:calc")]
    public IActionResult CalcCreate([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqCalcRequest? req = null) => Envelope(KqDataDailyCalc.CreateCalc(KqAccount, CurrentUser, req));

    [HttpPost("daily/export")]
    [RequirePermission("attendance:daily:view", "attendance:daily:calc")]
    public IActionResult DailyExport([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest? filter = null)
        => Envelope(KqJobs.CreateExport(KqAccount, CurrentUser, "KqDailyData", filter ?? QueryFilter(), "csv", "每日考勤"));

    /* ==================== 5. 历史考勤 ==================== */

    [HttpGet("history/accounts")]
    [RequirePermission("attendance:history:view")]
    public IActionResult HistoryAccounts() => Envelope(KqDataQuery.HistoryAccounts(CurrentUser));

    [HttpGet("history/daily")]
    [RequirePermission("attendance:history:view")]
    public IActionResult HistoryDaily([FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(KqDataQuery.HistoryDaily(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

    [HttpGet("history/person-day")]
    [RequirePermission("attendance:history:view")]
    public IActionResult HistoryPersonDay([FromQuery] int personId = 0, [FromQuery] string? date = null)
        => Envelope(KqDataQuery.HistoryPersonDay(KqAccount, CurrentUser, personId, date));

    [HttpPost("history/export")]
    [RequirePermission("attendance:history:view")]
    public IActionResult HistoryExport([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqFilterRequest? filter = null)
        => Envelope(KqJobs.CreateExport(KqAccount, CurrentUser, "KqHistory", filter ?? QueryFilter(), "csv", "历史考勤"));

    /* ==================== 6. 生物识别考勤机管理 ==================== */

    [HttpGet("biometric/terminals")]
    [RequirePermission("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
    public IActionResult BioTerminals([FromQuery] string? keyword = null, [FromQuery] int? mocType = null, [FromQuery] int? online = null)
        => Envelope(KqDataBio.Terminals(KqAccount, CurrentUser, keyword, mocType, online));

    [HttpGet("biometric/terminals/{mocNo}")]
    [RequirePermission("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
    public IActionResult BioTerminalDetail(string mocNo) => Envelope(KqDataBio.TerminalDetail(KqAccount, CurrentUser, mocNo));

    [HttpGet("biometric/persons")]
    [RequirePermission("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
    public IActionResult BioPersons([FromQuery] int? deptId = null, [FromQuery] string? personIds = null, [FromQuery] string? keyword = null,
        [FromQuery] bool? missingOnly = null, [FromQuery] bool includeLeft = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        => Envelope(KqDataBio.Persons(KqAccount, CurrentUser, deptId, KqCommon.ParseIntList(personIds), keyword, missingOnly, includeLeft, page, pageSize));

    [HttpPost("biometric/sync/preview")]
    [RequirePermission("attendance:biometric:sync")]
    public IActionResult BioSyncPreview([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.SyncPreview(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpPost("biometric/terminals/{mocNo}/sync")]
    [RequirePermission("attendance:biometric:sync")]
    public IActionResult BioSync(string mocNo, [FromBody] KqBioSyncRequest? req = null) => Envelope(KqDataBio.Sync(KqAccount, CurrentUser, req ?? new KqBioSyncRequest(), mocNo));

    [HttpPost("biometric/terminals/batch-sync")]
    [RequirePermission("attendance:biometric:sync")]
    public IActionResult BioBatchSync([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.BatchSync(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpGet("biometric/logs")]
    [RequirePermission("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
    public IActionResult BioLogs([FromQuery] string? mocNo = null, [FromQuery] int? opType = null, [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(KqDataBio.Logs(KqAccount, mocNo, opType, dateBgn, dateEnd, page, pageSize));

    [HttpPost("biometric/readback")]
    [RequirePermission("attendance:download:import")]
    public IActionResult BioReadback([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.Readback(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpPost("biometric/collect-offline")]
    [RequirePermission("attendance:download:import")]
    public IActionResult BioCollectOffline([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.CollectOffline(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpPost("biometric/download-persons")]
    [RequirePermission("attendance:biometric:sync")]
    public IActionResult BioDownloadPersons([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.DownloadPersons(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpPost("biometric/clear")]
    [RequirePermission("attendance:biometric:delete")]
    public IActionResult BioClear([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.ClearPersons(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpPost("biometric/remove")]
    [RequirePermission("attendance:biometric:delete")]
    public IActionResult BioRemove([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.Remove(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpPost("biometric/persons/unenroll")]
    [RequirePermission("attendance:biometric:delete")]
    public IActionResult BioUnenroll([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.Unenroll(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpPost("biometric/persons/user-type")]
    [RequirePermission("attendance:biometric:sync")]
    public IActionResult BioSetUserType([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.SetUserType(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    [HttpGet("biometric/name-logs")]
    [RequirePermission("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
    public IActionResult BioNameLogs([FromQuery] string? mocNo = null, [FromQuery] string? from = null, [FromQuery] int? state = null,
        [FromQuery] string? keyword = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        => Envelope(KqDataBio.NameLogs(KqAccount, CurrentUser, mocNo, from, state, keyword, page, pageSize));

    [HttpPost("biometric/name-logs/retry")]
    [RequirePermission("attendance:biometric:sync")]
    public IActionResult BioNameRetry([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KqBioSyncRequest? req = null) => Envelope(KqDataBio.NameRetry(KqAccount, CurrentUser, req ?? new KqBioSyncRequest()));

    /* ==================== 通用作业 ==================== */

    [HttpGet("jobs/{jobId}")]
    [RequirePermission("attendance:download:view", "attendance:raw:view", "attendance:out:view", "attendance:daily:view", "attendance:history:view", "attendance:biometric:view", "attendance:report:daily", "attendance:report:month", "attendance:report:year")]
    public IActionResult JobGet(string jobId) => Envelope(KqJobs.GetJob(jobId, CurrentUser));

    [HttpPost("jobs/{jobId}/cancel")]
    [RequirePermission("attendance:download:import", "attendance:download:deal", "attendance:daily:calc", "attendance:biometric:sync", "attendance:download:view", "attendance:report:month:calc", "attendance:report:year:total")]
    public IActionResult JobCancel(string jobId) => Envelope(KqJobs.CancelJob(jobId, CurrentUser));

    [HttpGet("jobs/{jobId}/download")]
    [RequirePermission("attendance:download:view", "attendance:raw:view", "attendance:out:view", "attendance:daily:view", "attendance:history:view", "attendance:biometric:view", "attendance:report:daily", "attendance:report:month", "attendance:report:year")]
    public IActionResult JobDownload(string jobId) => Envelope(KqJobs.Download(jobId));

    [HttpGet("jobs/file/{fileName}")]
    [RequirePermission("attendance:biometric:delete")]
    public IActionResult BioFileDownload(string fileName) => Envelope(KqDataBio.DownloadFile(fileName));
}
