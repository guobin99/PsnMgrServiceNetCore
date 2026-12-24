using Microsoft.AspNetCore.Mvc;
using PsnMgrService.Services;
using PsnMgrService.Services.Attendance;

namespace PsnMgrService.Controllers.Attendance;

/// <summary>
/// 考勤管理-基础设置 RESTful 接口（8 模块 / 52 接口）。
/// 业务规则位于 Services/Attendance 共享层，本控制器只做路由、鉴权与信封转换，保证与 Net 版行为一致。
/// </summary>
[ApiController]
[Route("api/attendance")]
public class AttendanceController : ControllerBase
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

    /* ==================== 1. 账套管理（9） ==================== */

    [HttpGet("accounts")]
    [RequirePermission("attendance:account:view", "attendance:account:create", "attendance:account:carry", "attendance:account:delete", "attendance:account:export")]
    public IActionResult Accounts() => Envelope(AttendanceAccounts.List(KqAccount));

    [HttpGet("accounts/{code}")]
    [RequirePermission("attendance:account:view", "attendance:account:create", "attendance:account:carry", "attendance:account:delete", "attendance:account:export")]
    public IActionResult AccountDetail(string code) => Envelope(AttendanceAccounts.Detail(code, KqAccount));

    [HttpPost("accounts")]
    [RequirePermission("attendance:account:create")]
    public IActionResult CreateAccount([FromBody] AttAccountCreateRequest request) => Envelope(AttendanceAccounts.Create(request, CurrentUser));

    [HttpPost("accounts/{code}/carry-forward/preview")]
    [RequirePermission("attendance:account:carry")]
    public IActionResult CarryForwardPreview(string code, [FromBody] AttCarryForwardRequest? request) => Envelope(AttendanceAccounts.CarryForwardPreview(code, request ?? new AttCarryForwardRequest()));

    [HttpPost("accounts/{code}/carry-forward")]
    [RequirePermission("attendance:account:carry")]
    public IActionResult CarryForward(string code, [FromBody] AttCarryForwardRequest? request) => Envelope(AttendanceAccounts.CarryForward(code, request, CurrentUser));

    [HttpPost("accounts/{code}/carry-in/preview")]
    [RequirePermission("attendance:account:carry")]
    public IActionResult CarryInPreview(string code) => Envelope(AttendanceAccounts.CarryInPreview(code));

    [HttpPost("accounts/{code}/carry-in")]
    [RequirePermission("attendance:account:carry")]
    public IActionResult CarryIn(string code, [FromBody] AttCarryInRequest? request) => Envelope(AttendanceAccounts.CarryIn(code, request, CurrentUser));

    [HttpDelete("accounts/{code}")]
    [RequirePermission("attendance:account:delete")]
    public IActionResult DeleteAccount(string code, [FromBody] AttConfirmRequest? request) => Envelope(AttendanceAccounts.Delete(code, request, KqAccount, CurrentUser));

    [HttpGet("accounts/{code}/ops")]
    [RequirePermission("attendance:account:view", "attendance:account:create", "attendance:account:carry", "attendance:account:delete", "attendance:account:export")]
    public IActionResult AccountOps(string code, [FromQuery] int page = 1, [FromQuery] int pageSize = 20) => Envelope(AttendanceAccounts.Ops(code, page, pageSize));

    /* ==================== 2. 考勤规则（3） ==================== */

    [HttpGet("rules")]
    [RequirePermission("attendance:rule:view", "attendance:rule:edit")]
    public IActionResult Rules()
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceRules.GetRules());
    }

    [HttpGet("rules/meta")]
    [RequirePermission("attendance:rule:view", "attendance:rule:edit")]
    public IActionResult RulesMeta()
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceRules.GetMeta());
    }

    [HttpPut("rules")]
    [RequirePermission("attendance:rule:edit")]
    public IActionResult SaveRules([FromBody] AttRuleSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceRules.Save(request, CurrentUser));
    }

    /* ==================== 3. 假种定义（5） ==================== */

    [HttpGet("leave-types")]
    [RequirePermission("attendance:leaveType:view", "attendance:leaveType:create", "attendance:leaveType:update", "attendance:leaveType:delete")]
    public IActionResult LeaveTypes([FromQuery] string? keyword = null, [FromQuery] bool? enabled = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.List(keyword, enabled, page, pageSize));
    }

    [HttpPost("leave-types")]
    [RequirePermission("attendance:leaveType:create")]
    public IActionResult CreateLeaveType([FromBody] AttLeaveTypeRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.Create(request, CurrentUser));
    }

    [HttpPut("leave-types/{kindNo}")]
    [RequirePermission("attendance:leaveType:update")]
    public IActionResult UpdateLeaveType(string kindNo, [FromBody] AttLeaveTypeRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.Update(kindNo, request, CurrentUser));
    }

    [HttpDelete("leave-types/{kindNo}")]
    [RequirePermission("attendance:leaveType:delete")]
    public IActionResult DeleteLeaveType(string kindNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.Delete(kindNo, CurrentUser));
    }

    [HttpGet("leave-types/{kindNo}/usage")]
    [RequirePermission("attendance:leaveType:view", "attendance:leaveType:create", "attendance:leaveType:update", "attendance:leaveType:delete")]
    public IActionResult LeaveTypeUsage(string kindNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.Usage(kindNo));
    }

    /* ==================== 4. 法定假定义（6） ==================== */

    [HttpGet("holidays")]
    [RequirePermission("attendance:holiday:view", "attendance:holiday:create", "attendance:holiday:update", "attendance:holiday:delete", "attendance:holiday:import")]
    public IActionResult HolidaysCyclic()
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.ListCyclic());
    }

    [HttpPost("holidays")]
    [RequirePermission("attendance:holiday:create")]
    public IActionResult CreateHoliday([FromBody] AttHolidayRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.CreateCyclic(request, CurrentUser));
    }

    [HttpPut("holidays/{date}")]
    [RequirePermission("attendance:holiday:update")]
    public IActionResult UpdateHoliday(string date, [FromBody] AttHolidayRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.UpdateCyclic(date, request, CurrentUser));
    }

    [HttpDelete("holidays/{date}")]
    [RequirePermission("attendance:holiday:delete")]
    public IActionResult DeleteHoliday(string date, [FromBody] AttConfirmRequest? request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.DeleteCyclic(date, request, CurrentUser));
    }

    [HttpGet("holidays/{year:int}")]
    [RequirePermission("attendance:holiday:view", "attendance:holiday:create", "attendance:holiday:update", "attendance:holiday:delete", "attendance:holiday:import")]
    public IActionResult HolidayYear(int year)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.GetYear(year));
    }

    [HttpPost("holidays/{year:int}/import")]
    [RequirePermission("attendance:holiday:import", "attendance:holiday:create", "attendance:holiday:update")]
    public IActionResult ImportHolidayYear(int year, [FromBody] AttHolidayImportRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.ImportYear(year, request, CurrentUser));
    }

    /* ==================== 5. 考勤机设置（6） ==================== */

    [HttpGet("terminals")]
    [RequirePermission("attendance:terminal:view", "attendance:terminal:create", "attendance:terminal:update", "attendance:terminal:delete", "attendance:terminal:test")]
    public IActionResult Terminals([FromQuery] string? keyword = null, [FromQuery] int? mocType = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.List(keyword, mocType, page, pageSize));
    }

    [HttpPost("terminals")]
    [RequirePermission("attendance:terminal:create")]
    public IActionResult CreateTerminal([FromBody] AttTerminalRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Create(request, CurrentUser));
    }

    [HttpPut("terminals/{mocNo}")]
    [RequirePermission("attendance:terminal:update")]
    public IActionResult UpdateTerminal(string mocNo, [FromBody] AttTerminalRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Update(mocNo, request, CurrentUser));
    }

    [HttpDelete("terminals/{mocNo}")]
    [RequirePermission("attendance:terminal:delete")]
    public IActionResult DeleteTerminal(string mocNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Delete(mocNo, CurrentUser));
    }

    [HttpPost("terminals/{mocNo}/test")]
    [RequirePermission("attendance:terminal:test")]
    public IActionResult TestTerminal(string mocNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Test(mocNo, CurrentUser));
    }

    [HttpGet("terminals/{mocNo}/usage")]
    [RequirePermission("attendance:terminal:view", "attendance:terminal:create", "attendance:terminal:update", "attendance:terminal:delete", "attendance:terminal:test")]
    public IActionResult TerminalUsage(string mocNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Usage(mocNo));
    }

    /* ==================== 6. 人员考勤信息（6） ==================== */

    [HttpGet("persons")]
    [RequirePermission("attendance:person:view", "attendance:person:update", "attendance:person:batch", "attendance:person:sync")]
    public IActionResult Persons([FromQuery] int? deptId = null, [FromQuery] string? keyword = null, [FromQuery] string? classNo = null,
        [FromQuery] int? state = null, [FromQuery] bool? unassigned = null, [FromQuery] bool includeDisabled = false,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.List(deptId, keyword, classNo, state, unassigned, includeDisabled, page, pageSize, CurrentUser));
    }

    [HttpGet("persons/sync/status")]
    [RequirePermission("attendance:person:view", "attendance:person:update", "attendance:person:batch", "attendance:person:sync")]
    public IActionResult PersonSyncStatus()
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.SyncStatus());
    }

    [HttpPut("persons/{personId:int}")]
    [RequirePermission("attendance:person:update")]
    public IActionResult UpdatePerson(int personId, [FromBody] AttPersonUpdateRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.Update(personId, request, CurrentUser));
    }

    [HttpPost("persons/batch-update")]
    [RequirePermission("attendance:person:batch")]
    public IActionResult BatchUpdatePersons([FromBody] AttPersonBatchRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.BatchUpdate(request, CurrentUser));
    }

    [HttpPost("persons/sync")]
    [RequirePermission("attendance:person:sync")]
    public IActionResult SyncPersons([FromBody] AttPersonSyncRequest? request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.Sync(request ?? new AttPersonSyncRequest(), CurrentUser));
    }

    [HttpGet("persons/{personId:int}/logs")]
    [RequirePermission("attendance:person:view", "attendance:person:update", "attendance:person:batch", "attendance:person:sync")]
    public IActionResult PersonLogs(int personId, [FromQuery] string? from = null, [FromQuery] string? to = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.Logs(personId, from, to, page, pageSize));
    }

    /* ==================== 7. 班次设置（9） ==================== */

    [HttpGet("shifts")]
    [RequirePermission("attendance:shift:view", "attendance:shift:create", "attendance:shift:update", "attendance:shift:delete", "attendance:shift:preview")]
    public IActionResult Shifts([FromQuery] string? type = null, [FromQuery] string? keyword = null)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.List(type, keyword));
    }

    [HttpPost("shifts/preview")]
    [RequirePermission("attendance:shift:preview", "attendance:shift:view")]
    public IActionResult PreviewShift([FromBody] AttShiftPreviewRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Preview(request));
    }

    [HttpGet("shifts/{classNo}")]
    [RequirePermission("attendance:shift:view", "attendance:shift:create", "attendance:shift:update", "attendance:shift:delete", "attendance:shift:preview")]
    public IActionResult ShiftDetail(string classNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Detail(classNo));
    }

    [HttpPost("shifts")]
    [RequirePermission("attendance:shift:create")]
    public IActionResult CreateShift([FromBody] AttShiftSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Create(request, CurrentUser));
    }

    [HttpPut("shifts/{classNo}")]
    [RequirePermission("attendance:shift:update")]
    public IActionResult UpdateShift(string classNo, [FromBody] AttShiftSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Update(classNo, request, CurrentUser));
    }

    [HttpDelete("shifts/{classNo}")]
    [RequirePermission("attendance:shift:delete")]
    public IActionResult DeleteShift(string classNo, [FromBody] AttConfirmRequest? request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Delete(classNo, request, CurrentUser));
    }

    [HttpPost("shifts/{classNo}/sub")]
    [RequirePermission("attendance:shift:update")]
    public IActionResult AddShiftSubs(string classNo, [FromBody] AttShiftSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.AddSubs(classNo, request, CurrentUser));
    }

    [HttpPut("shifts/{classNo}/sub/{idKey:int}")]
    [RequirePermission("attendance:shift:update")]
    public IActionResult UpdateShiftSub(string classNo, int idKey, [FromBody] AttShiftSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.UpdateSub(classNo, idKey, request, CurrentUser));
    }

    [HttpDelete("shifts/{classNo}/sub/{idKey:int}")]
    [RequirePermission("attendance:shift:update")]
    public IActionResult DeleteShiftSub(string classNo, int idKey)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.DeleteSub(classNo, idKey, CurrentUser));
    }

    /* ==================== 8. 安排班次（8） ==================== */

    [HttpGet("schedules")]
    [RequirePermission("attendance:schedule:view", "attendance:schedule:assign", "attendance:schedule:batch", "attendance:schedule:cancel")]
    public IActionResult Schedules([FromQuery] string? classNo = null, [FromQuery] string? keyword = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.ListAssigned(classNo ?? string.Empty, page, pageSize, keyword, CurrentUser));
    }

    [HttpPost("schedules/assign/preview")]
    [RequirePermission("attendance:schedule:assign", "attendance:schedule:view")]
    public IActionResult AssignPreview([FromBody] AttAssignRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.AssignPreview(request, CurrentUser));
    }

    [HttpPost("schedules/assign")]
    [RequirePermission("attendance:schedule:assign")]
    public IActionResult Assign([FromBody] AttAssignRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.Assign(request, ctx.AccountCode, CurrentUser));
    }

    [HttpGet("schedules/calendar")]
    [RequirePermission("attendance:schedule:view", "attendance:schedule:assign", "attendance:schedule:batch", "attendance:schedule:cancel")]
    public IActionResult Calendar([FromQuery] string? classNo = null, [FromQuery] string? startDate = null)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.Calendar(classNo ?? string.Empty, startDate));
    }

    [HttpPost("schedules/calendar/preview")]
    [RequirePermission("attendance:schedule:batch", "attendance:schedule:view", "attendance:schedule:assign")]
    public IActionResult CalendarPreview([FromBody] AttCalendarRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.CalendarPreview(request, ctx.AccountCode, CurrentUser));
    }

    [HttpPost("schedules/calendar")]
    [RequirePermission("attendance:schedule:batch")]
    public IActionResult SaveCalendar([FromBody] AttCalendarRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.SaveCalendar(request, ctx.AccountCode, CurrentUser));
    }

    [HttpGet("schedules/jobs/{jobId:long}")]
    [RequirePermission("attendance:schedule:view", "attendance:schedule:assign", "attendance:schedule:batch", "attendance:schedule:cancel")]
    public IActionResult ScheduleJob(long jobId)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.GetJob(jobId, ctx.AccountCode));
    }

    [HttpPost("schedules/jobs/{jobId:long}/cancel")]
    [RequirePermission("attendance:schedule:cancel")]
    public IActionResult CancelScheduleJob(long jobId)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.CancelJob(jobId, ctx.AccountCode, CurrentUser));
    }
}
