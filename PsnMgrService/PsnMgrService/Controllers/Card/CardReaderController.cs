using Microsoft.AspNetCore.Mvc;
using PsnMgrService.Services;

namespace PsnMgrService.Controllers.Card;

/// <summary>
/// 读写卡支撑接口。硬件（USB HID 读卡器）由操作员电脑上的浏览器通过 WebHID 直接驱动，
/// 服务端不接触硬件，因此这里只有三件事：
///   1. GET  options —— 下发读卡器参数（VID/PID、公司代码、是否写姓名等）；
///   2. POST verify  —— 写卡前校验卡号与账户状态，返回库内余额供前端比对；
///   3. POST audit   —— 写卡结果留痕（BS_CardReaderOp）。
/// 该实现与 CS 的 MFRC500 读写卡完全兼容：卡内结构、扇区分布、金额格式均按 CS 口径。
/// </summary>
[Route("api/card/reader")]
[ApiController]
public class CardReaderController : ControllerBase
{
    private string CurrentUser => HttpContext?.User.GetUserNo() ?? string.Empty;
    private string ClientIp => HttpContext?.Connection.RemoteIpAddress?.ToString() ?? string.Empty;

    /// <summary>
    /// 登录校验。读卡器接口是卡务各页面的公共支撑，不绑定单一功能权限码，
    /// 因此只要求登录（各业务页面自身的权限已由对应接口把关）。
    /// </summary>
    private IActionResult? RequireLogin()
    {
        return string.IsNullOrWhiteSpace(CurrentUser) ? Api.Unauthorized() : null;
    }

    /// <summary>GET api/card/reader/options：读卡器参数，登录即可获取。</summary>
    [HttpGet("options")]
    public IActionResult Options()
    {
        var denied = RequireLogin();
        if (denied != null) return denied;
        using var db = SqlAccess.Open();
        return Api.Ok(CardReaderBiz.Options(db));
    }

    /// <summary>POST api/card/reader/verify：写卡前校验卡号。</summary>
    [HttpPost("verify")]
    public IActionResult Verify([FromBody] ReaderVerifyRequest? request)
    {
        var denied = RequireLogin();
        if (denied != null) return denied;
        if (request == null || string.IsNullOrWhiteSpace(request.cardNo))
            return Api.BadRequest("请提供卡号");

        using var db = SqlAccess.Open();
        return Api.Ok(CardReaderBiz.Verify(db, request.cardNo));
    }

    /// <summary>POST api/card/reader/audit：写卡审计。只记录、不回滚业务，避免因审计失败影响已写好的卡。</summary>
    [HttpPost("audit")]
    public IActionResult Audit([FromBody] CardReaderAuditRequest? request)
    {
        var denied = RequireLogin();
        if (denied != null) return denied;
        if (request == null) return Api.BadRequest("请求内容不能为空");

        using var db = SqlAccess.Open();
        var id = CardReaderBiz.Audit(db, request, CurrentUser, ClientIp);
        return Api.Ok(new { id }, request.Success ? "写卡记录已保存" : "写卡失败记录已保存");
    }

    /// <summary>GET api/card/reader/audits：写卡审计查询，默认最近 100 条。</summary>
    [HttpGet("audits")]
    public IActionResult Audits([FromQuery] string? cardNo, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        var denied = RequireLogin();
        if (denied != null) return denied;
        page = page < 1 ? 1 : page;
        pageSize = pageSize is < 1 or > 200 ? 20 : pageSize;

        using var db = SqlAccess.Open();
        var filter = string.IsNullOrWhiteSpace(cardNo) ? string.Empty : "WHERE RTRIM(Card_No) = @cardNo";
        var parameters = string.IsNullOrWhiteSpace(cardNo)
            ? new[] { SqlSession.P("@skip", (page - 1) * pageSize), SqlSession.P("@take", pageSize) }
            : new[] { SqlSession.P("@cardNo", cardNo.Trim()), SqlSession.P("@skip", (page - 1) * pageSize), SqlSession.P("@take", pageSize) };

        var total = string.IsNullOrWhiteSpace(cardNo)
            ? db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_CardReaderOp")
            : db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_CardReaderOp WHERE RTRIM(Card_No) = @cardNo", SqlSession.P("@cardNo", cardNo!.Trim()));

        // 分页用 ROW_NUMBER（SQL Server 2008 R2 不支持 OFFSET/FETCH）
        var items = db.Query<ReaderAuditRow>($@"
SELECT * FROM (
SELECT ID_KEY        AS idKey,
       Scene         AS scene,
       Card_No       AS cardNo,
       Person_ID     AS personId,
       Card_SN       AS uid,
       Success       AS success,
       Step_Count    AS stepCount,
       Steps         AS steps,
       Request_No    AS requestNo,
       Op_User       AS opUser,
       Op_Time       AS opTime,
       Client_IP     AS clientIp,
       Remark        AS remark,
       ROW_NUMBER() OVER (ORDER BY ID_KEY DESC) AS __rn
  FROM dbo.BS_CardReaderOp
  {filter}
) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take", parameters);

        return Api.Ok(new { total, page, pageSize, items });
    }
}

public sealed class ReaderVerifyRequest
{
    public string? cardNo { get; set; }
    public string? scene { get; set; }
}

public sealed class ReaderAuditRow
{
    public long idKey { get; set; }
    public string? scene { get; set; }
    public string? cardNo { get; set; }
    public int? personId { get; set; }
    public string? uid { get; set; }
    public bool success { get; set; }
    public int stepCount { get; set; }
    public string? steps { get; set; }
    public string? requestNo { get; set; }
    public string? opUser { get; set; }
    public DateTime? opTime { get; set; }
    public string? clientIp { get; set; }
    public string? remark { get; set; }
}
