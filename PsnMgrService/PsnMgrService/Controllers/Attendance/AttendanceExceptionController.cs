using Microsoft.AspNetCore.Mvc;
using PsnMgrService.Services;
using PsnMgrService.Services.Attendance;

namespace PsnMgrService.Controllers.Attendance;

/// <summary>
/// 考勤管理-异常处理 RESTful 接口（6 模块 / 40 接口 + 解锁、元数据、编辑上下文辅助接口）。
/// 业务规则全部位于 Services/Attendance 共享层，本控制器只负责路由、鉴权与信封转换，保证与 Net48 版行为一致。
/// </summary>
[ApiController]
[Route("api/attendance")]
public class AttendanceExceptionController : ControllerBase
{
    private string CurrentUser => HttpContext?.User.GetUserNo() ?? string.Empty;
    private string KqAccount => Request.Headers["X-KQ-Account"].ToString().Trim();

    private IActionResult Envelope(AttResult result)
    {
        return new ObjectResult(new ApiEnvelope<object?>
        {
            Code = result.Code,
            Message = result.Message,
            Data = result.Data,
            Warning = result.Warning,
        })
        { StatusCode = result.Status };
    }

    private const string ViewAll = "attendance:leave:view";
    private const string ViewAttrs = "attendance:leave:view,attendance:adjust:view,attendance:makeup:view,attendance:overtime:view,attendance:makeupCard:view,attendance:supplement:view,attendance:apply:audit";

    /* ==================== 请假登记（7） ==================== */

    [HttpGet("leaves")]
    [RequirePermission("attendance:leave:view", "attendance:leave:create", "attendance:leave:update", "attendance:leave:delete", "attendance:leave:batch")]
    public IActionResult Leaves([FromQuery] int? deptId = null, [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null, [FromQuery] string? keyword = null,
        [FromQuery] string? kindNo = null, [FromQuery] string? source = null, [FromQuery] int? auditState = null, [FromQuery] int? personId = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(AttendanceExceptionLeaves.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, kindNo, source, auditState, personId, page, pageSize));

    [HttpGet("leaves/{id:int}")]
    [RequirePermission("attendance:leave:view", "attendance:leave:create", "attendance:leave:update", "attendance:leave:delete", "attendance:leave:batch")]
    public IActionResult LeaveDetail(int id) => Envelope(AttendanceExceptionLeaves.Get(id));

    [HttpPost("leaves")]
    [RequirePermission("attendance:leave:create")]
    public IActionResult CreateLeave([FromBody] AttLeaveRequest request) => Envelope(AttendanceExceptionLeaves.Create(request, KqAccount, CurrentUser));

    [HttpPut("leaves/{id:int}")]
    [RequirePermission("attendance:leave:update")]
    public IActionResult UpdateLeave(int id, [FromBody] AttLeaveRequest request, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionLeaves.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete("leaves/{id:int}")]
    [RequirePermission("attendance:leave:delete")]
    public IActionResult DeleteLeave(int id, [FromQuery] bool confirm = false, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionLeaves.Delete(id, new AttExceptionDeleteRequest { Confirm = confirm }, KqAccount, CurrentUser, unlockToken));

    [HttpPost("leaves/batch/preview")]
    [RequirePermission("attendance:leave:batch")]
    public IActionResult LeavesBatchPreview([FromBody] AttLeaveBatchRequest request) => Envelope(AttendanceExceptionLeaves.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost("leaves/batch")]
    [RequirePermission("attendance:leave:batch")]
    public IActionResult LeavesBatch([FromBody] AttLeaveBatchRequest request) => Envelope(AttendanceExceptionLeaves.Batch(request, KqAccount, CurrentUser));

    /* ==================== 班次调整（8） ==================== */

    [HttpGet("class-adjustments")]
    [RequirePermission("attendance:adjust:view", "attendance:adjust:update", "attendance:adjust:batch")]
    public IActionResult ClassAdjustments([FromQuery] int? deptId = null, [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null, [FromQuery] string? keyword = null,
        [FromQuery] string? classNo = null, [FromQuery] string? source = null, [FromQuery] int? auditState = null, [FromQuery] int? personId = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(AttendanceExceptionClassAdjust.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, classNo, source, auditState, personId, page, pageSize));

    [HttpPost("class-adjustments")]
    [RequirePermission("attendance:adjust:update")]
    public IActionResult CreateClassAdjustment([FromBody] AttClassAdjustRequest request) => Envelope(AttendanceExceptionClassAdjust.Create(request, KqAccount, CurrentUser));

    [HttpPut("class-adjustments/{id:int}")]
    [RequirePermission("attendance:adjust:update")]
    public IActionResult UpdateClassAdjustment(int id, [FromBody] AttClassAdjustRequest request, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionClassAdjust.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete("class-adjustments/{id:int}")]
    [RequirePermission("attendance:adjust:update")]
    public IActionResult DeleteClassAdjustment(int id, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionClassAdjust.Delete(id, new AttExceptionDeleteRequest(), KqAccount, CurrentUser, unlockToken));

    [HttpGet("class-adjustments/calendar")]
    [RequirePermission("attendance:adjust:view", "attendance:adjust:update", "attendance:adjust:batch")]
    public IActionResult ClassAdjustmentCalendar([FromQuery] string? startDate = null, [FromQuery] int? deptId = null, [FromQuery] string? keyword = null, [FromQuery] int limit = 200)
        => Envelope(AttendanceExceptionClassAdjust.Calendar(KqAccount, CurrentUser, startDate, deptId, keyword, limit));

    [HttpPost("class-adjustments/batch/preview")]
    [RequirePermission("attendance:adjust:batch")]
    public IActionResult ClassAdjustmentBatchPreview([FromBody] AttClassAdjustBatchRequest request) => Envelope(AttendanceExceptionClassAdjust.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost("class-adjustments/batch")]
    [RequirePermission("attendance:adjust:batch")]
    public IActionResult ClassAdjustmentBatch([FromBody] AttClassAdjustBatchRequest request) => Envelope(AttendanceExceptionClassAdjust.Batch(request, KqAccount, CurrentUser));

    [HttpPost("class-adjustments/batch/delete")]
    [RequirePermission("attendance:adjust:batch")]
    public IActionResult ClassAdjustmentBatchDelete([FromBody] AttClassBatchDeleteRequest request) => Envelope(AttendanceExceptionClassAdjust.BatchDelete(request, KqAccount, CurrentUser));

    /* ==================== 调休补班（6） ==================== */

    [HttpGet("rest-adjustments")]
    [RequirePermission("attendance:makeup:view", "attendance:makeup:create", "attendance:makeup:update", "attendance:makeup:delete", "attendance:makeup:batch")]
    public IActionResult RestAdjustments([FromQuery] int? deptId = null, [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null, [FromQuery] string? keyword = null,
        [FromQuery] int? adjustClass = null, [FromQuery] string? source = null, [FromQuery] int? auditState = null, [FromQuery] int? personId = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(AttendanceExceptionRest.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, adjustClass, source, auditState, personId, page, pageSize));

    [HttpPost("rest-adjustments")]
    [RequirePermission("attendance:makeup:create")]
    public IActionResult CreateRestAdjustment([FromBody] AttRestAdjustRequest request) => Envelope(AttendanceExceptionRest.Create(request, KqAccount, CurrentUser));

    [HttpPut("rest-adjustments/{id:int}")]
    [RequirePermission("attendance:makeup:update")]
    public IActionResult UpdateRestAdjustment(int id, [FromBody] AttRestAdjustRequest request, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionRest.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete("rest-adjustments/{id:int}")]
    [RequirePermission("attendance:makeup:delete")]
    public IActionResult DeleteRestAdjustment(int id, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionRest.Delete(id, new AttExceptionDeleteRequest(), KqAccount, CurrentUser, unlockToken));

    [HttpPost("rest-adjustments/batch/preview")]
    [RequirePermission("attendance:makeup:batch")]
    public IActionResult RestBatchPreview([FromBody] AttRestBatchRequest request) => Envelope(AttendanceExceptionRest.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost("rest-adjustments/batch")]
    [RequirePermission("attendance:makeup:batch")]
    public IActionResult RestBatch([FromBody] AttRestBatchRequest request) => Envelope(AttendanceExceptionRest.Batch(request, KqAccount, CurrentUser));

    /* ==================== 加班登记（4） ==================== */

    [HttpGet("overtimes")]
    [RequirePermission("attendance:overtime:view", "attendance:overtime:create", "attendance:overtime:update", "attendance:overtime:delete", "attendance:overtime:batch")]
    public IActionResult Overtimes([FromQuery] int? deptId = null, [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null, [FromQuery] string? keyword = null,
        [FromQuery] string? source = null, [FromQuery] int? auditState = null, [FromQuery] int? personId = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(AttendanceExceptionOvertime.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, source, auditState, personId, page, pageSize));

    [HttpPost("overtimes")]
    [RequirePermission("attendance:overtime:create")]
    public IActionResult CreateOvertime([FromBody] AttOvertimeRequest request) => Envelope(AttendanceExceptionOvertime.Create(request, KqAccount, CurrentUser));

    [HttpPut("overtimes/{id:int}")]
    [RequirePermission("attendance:overtime:update")]
    public IActionResult UpdateOvertime(int id, [FromBody] AttOvertimeRequest request, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionOvertime.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete("overtimes/{id:int}")]
    [RequirePermission("attendance:overtime:delete")]
    public IActionResult DeleteOvertime(int id, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionOvertime.Delete(id, new AttExceptionDeleteRequest(), KqAccount, CurrentUser, unlockToken));

    [HttpPost("overtimes/batch/preview")]
    [RequirePermission("attendance:overtime:batch")]
    public IActionResult OvertimeBatchPreview([FromBody] AttExtraBatchRequest request) => Envelope(AttendanceExceptionOvertime.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost("overtimes/batch")]
    [RequirePermission("attendance:overtime:batch")]
    public IActionResult OvertimeBatch([FromBody] AttExtraBatchRequest request) => Envelope(AttendanceExceptionOvertime.Batch(request, KqAccount, CurrentUser));

    /* ==================== 增补刷卡（6） ==================== */

    [HttpGet("supplies")]
    [RequirePermission("attendance:makeupCard:view", "attendance:makeupCard:create", "attendance:makeupCard:update", "attendance:makeupCard:delete", "attendance:makeupCard:batch")]
    public IActionResult Supplies([FromQuery] int? deptId = null, [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null, [FromQuery] string? keyword = null,
        [FromQuery] int? supplyClass = null, [FromQuery] string? source = null, [FromQuery] int? auditState = null, [FromQuery] int? personId = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(AttendanceExceptionSupply.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, supplyClass, source, auditState, personId, page, pageSize));

    [HttpGet("supplies/pending-applies")]
    [RequirePermission("attendance:makeupCard:view", "attendance:makeupCard:create", "attendance:makeupCard:update", "attendance:makeupCard:delete", "attendance:apply:audit")]
    public IActionResult PendingSupplyApplies() => Envelope(AttendanceExceptionSupply.PendingApplies());

    [HttpGet("supplies/{id:int}")]
    [RequirePermission("attendance:makeupCard:view", "attendance:makeupCard:create", "attendance:makeupCard:update", "attendance:makeupCard:delete")]
    public IActionResult SupplyDetail(int id) => Envelope(AttendanceExceptionSupply.Get(id));

    [HttpPost("supplies")]
    [RequirePermission("attendance:makeupCard:create")]
    public IActionResult CreateSupply([FromBody] AttSupplyRequest request) => Envelope(AttendanceExceptionSupply.Create(request, KqAccount, CurrentUser));

    [HttpPut("supplies/{id:int}")]
    [RequirePermission("attendance:makeupCard:update")]
    public IActionResult UpdateSupply(int id, [FromBody] AttSupplyRequest request, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionSupply.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete("supplies/{id:int}")]
    [RequirePermission("attendance:makeupCard:delete")]
    public IActionResult DeleteSupply(int id, [FromQuery] bool confirm = false, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionSupply.Delete(id, new AttExceptionDeleteRequest { Confirm = confirm }, KqAccount, CurrentUser, unlockToken));

    [HttpPost("supplies/batch/preview")]
    [RequirePermission("attendance:makeupCard:batch")]
    public IActionResult SupplyBatchPreview([FromBody] AttExtraBatchRequest request) => Envelope(AttendanceExceptionSupply.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost("supplies/batch")]
    [RequirePermission("attendance:makeupCard:batch")]
    public IActionResult SupplyBatch([FromBody] AttExtraBatchRequest request) => Envelope(AttendanceExceptionSupply.Batch(request, KqAccount, CurrentUser));

    /* ==================== 补出勤补加班（4） ==================== */

    [HttpGet("fills")]
    [RequirePermission("attendance:supplement:view", "attendance:supplement:create", "attendance:supplement:update", "attendance:supplement:delete", "attendance:supplement:batch")]
    public IActionResult Fills([FromQuery] int? deptId = null, [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null, [FromQuery] string? keyword = null,
        [FromQuery] int? fillClass = null, [FromQuery] string? source = null, [FromQuery] int? auditState = null, [FromQuery] int? personId = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(AttendanceExceptionFill.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, fillClass, source, auditState, personId, page, pageSize));

    [HttpPost("fills")]
    [RequirePermission("attendance:supplement:create")]
    public IActionResult CreateFill([FromBody] AttFillRequest request) => Envelope(AttendanceExceptionFill.Create(request, KqAccount, CurrentUser));

    [HttpPut("fills/{id:int}")]
    [RequirePermission("attendance:supplement:update")]
    public IActionResult UpdateFill(int id, [FromBody] AttFillRequest request, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionFill.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete("fills/{id:int}")]
    [RequirePermission("attendance:supplement:delete")]
    public IActionResult DeleteFill(int id, [FromQuery] string? unlockToken = null)
        => Envelope(AttendanceExceptionFill.Delete(id, new AttExceptionDeleteRequest(), KqAccount, CurrentUser, unlockToken));

    [HttpPost("fills/batch/preview")]
    [RequirePermission("attendance:supplement:batch")]
    public IActionResult FillBatchPreview([FromBody] AttExtraBatchRequest request) => Envelope(AttendanceExceptionFill.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost("fills/batch")]
    [RequirePermission("attendance:supplement:batch")]
    public IActionResult FillBatch([FromBody] AttExtraBatchRequest request) => Envelope(AttendanceExceptionFill.Batch(request, KqAccount, CurrentUser));

    /* ==================== 申请审批（3） ==================== */

    [HttpGet("applies")]
    [RequirePermission("attendance:apply:audit", "attendance:leave:view", "attendance:makeupCard:view", "attendance:adjust:view", "attendance:makeup:view", "attendance:overtime:view", "attendance:supplement:view")]
    public IActionResult Applies([FromQuery] int? status = null, [FromQuery] string? type = null, [FromQuery] string? keyword = null,
        [FromQuery] string? dateBgn = null, [FromQuery] string? dateEnd = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Envelope(AttendanceExceptionApplies.List(KqAccount, status, type, keyword, dateBgn, dateEnd, page, pageSize));

    [HttpPost("applies/{applyNo}/approve")]
    [RequirePermission("attendance:apply:audit")]
    public IActionResult ApproveApply(string applyNo, [FromBody] AttApplyAuditRequest? request)
        => Envelope(AttendanceExceptionApplies.Approve(applyNo, request ?? new AttApplyAuditRequest(), KqAccount, CurrentUser));

    [HttpPost("applies/{applyNo}/reject")]
    [RequirePermission("attendance:apply:audit")]
    public IActionResult RejectApply(string applyNo, [FromBody] AttApplyAuditRequest? request)
        => Envelope(AttendanceExceptionApplies.Reject(applyNo, request ?? new AttApplyAuditRequest(), KqAccount, CurrentUser));

    /* ==================== 批量作业（2） ==================== */

    [HttpGet("batch-jobs/{jobId:long}")]
    [RequirePermission("attendance:leave:view", "attendance:adjust:view", "attendance:makeup:view", "attendance:overtime:view", "attendance:makeupCard:view", "attendance:supplement:view",
        "attendance:leave:batch", "attendance:adjust:batch", "attendance:makeup:batch", "attendance:overtime:batch", "attendance:makeupCard:batch", "attendance:supplement:batch")]
    public IActionResult BatchJob(long jobId) => Envelope(AttendanceExceptionJobs.GetJob(jobId, KqAccount));

    [HttpPost("batch-jobs/{jobId:long}/cancel")]
    [RequirePermission("attendance:leave:batch", "attendance:adjust:batch", "attendance:makeup:batch", "attendance:overtime:batch", "attendance:makeupCard:batch", "attendance:supplement:batch")]
    public IActionResult CancelBatchJob(long jobId) => Envelope(AttendanceExceptionJobs.CancelJob(jobId, KqAccount, CurrentUser));

    /* ==================== 辅助：解锁 / 元数据 / 编辑上下文 ==================== */

    [HttpPost("exceptions/{table}/{id:int}/unlock")]
    [RequirePermission("attendance:exception:unlock")]
    public IActionResult Unlock(string table, int id, [FromBody] AttUnlockRequest request) => Envelope(Exc.Unlock(table, id, request, CurrentUser));

    [HttpGet("exceptions/meta")]
    [RequirePermission("attendance:leave:view", "attendance:adjust:view", "attendance:makeup:view", "attendance:overtime:view", "attendance:makeupCard:view", "attendance:supplement:view")]
    public IActionResult Meta() => Envelope(AttendanceExceptionMeta.Meta(KqAccount, CurrentUser));

    [HttpGet("exceptions/context")]
    [RequirePermission("attendance:leave:view", "attendance:adjust:view", "attendance:makeup:view", "attendance:overtime:view", "attendance:makeupCard:view", "attendance:supplement:view", "attendance:leave:create", "attendance:adjust:update", "attendance:makeup:create", "attendance:overtime:create", "attendance:makeupCard:create", "attendance:supplement:create")]
    public IActionResult Context([FromQuery] int personId = 0, [FromQuery] string? date = null) => Envelope(AttendanceExceptionMeta.Context(KqAccount, personId, date));
}
