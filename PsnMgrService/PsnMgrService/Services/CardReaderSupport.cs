using System.Globalization;
using System.Text.Json;

namespace PsnMgrService.Services;

/// <summary>
/// 读卡器参数。硬件操作在浏览器端完成，服务端只负责「告诉前端怎么读、写完记账」。
/// 默认值与 CS 的出厂配置一致：VID 0x0483 / PID 0x5790、舒特一卡通模式、写姓名、用小账户。
/// </summary>
public sealed class CardReaderOptions
{
    public bool enabled { get; set; } = true;
    public int vendorId { get; set; } = 0x0483;
    public int productId { get; set; } = 0x5790;
    public int compCode { get; set; }
    public bool writePersonName { get; set; } = true;
    public bool useSmallAccount { get; set; } = true;
    public bool syncCardPassword { get; set; } = true;
    public bool requireCardWritten { get; set; } = true;
    public bool requireChecksum { get; set; } = true;
    public int ackTimeoutMs { get; set; } = 1500;
    public int cardTimeoutMs { get; set; } = 4000;
    /// <summary>账户信息设置的卡类型（ST_CardInfo.Card_Type）</summary>
    public string cardType { get; set; } = "IC卡";
    /// <summary>是否 IC 卡：false 时前端只读序列号当卡号，且不提供写卡</summary>
    public bool isIcCard { get; set; } = true;
    /// <summary>ID 卡号长度（CS 的 IDCardLen：6/8/10），ID 卡序列号换算卡号用</summary>
    public int idCardLen { get; set; } = 10;
}

/// <summary>写卡前校验结果，前端据此决定能否写、写多少。</summary>
public sealed class CardReaderVerifyResult
{
    public string cardNo { get; set; } = string.Empty;
    public int? personId { get; set; }
    public string? personNo { get; set; }
    public string? personName { get; set; }
    public int? cardState { get; set; }
    public string cardStateText { get; set; } = string.Empty;
    public bool isIcCard { get; set; }
    public decimal balance { get; set; }
    public decimal smallBalance { get; set; }
    public decimal icBalance { get; set; }
    /// <summary>未结清挂账合计：卡内 + 挂账 == 库内 时前端不再告警。</summary>
    public decimal arrearsFund { get; set; }
    public bool canWrite { get; set; }
    public string? reason { get; set; }
}

/// <summary>写卡审计请求体（前端写卡结束后回传）。</summary>
public sealed class CardReaderAuditRequest
{
    public string? CardNo { get; set; }
    public int? PersonId { get; set; }
    public string? Uid { get; set; }
    public string? Scene { get; set; }
    public bool Success { get; set; }
    public List<CardReaderAuditStep>? Steps { get; set; }
    public JsonElement? Card { get; set; }
    public string? RequestNo { get; set; }
    public string? Remark { get; set; }
    public DateTime? ClientTime { get; set; }
}

public sealed class CardReaderAuditStep
{
    public string? step { get; set; }
    public bool ok { get; set; }
    public string? detail { get; set; }
}

/// <summary>读卡器业务支撑：参数、卡号校验、写卡审计。</summary>
public static class CardReaderBiz
{
    private const string DefaultCompanyCode = "0";

    private static string Config(SqlSession db, string key, string fallback)
    {
        var value = SysConfigStore.Get(db, key);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static bool Flag(SqlSession db, string key, bool fallback)
    {
        var text = Config(db, key, fallback ? "1" : "0");
        return text == "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static int Int(SqlSession db, string key, int fallback)
    {
        var text = Config(db, key, fallback.ToString(CultureInfo.InvariantCulture));
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }

    public static CardReaderOptions Options(SqlSession db)
    {
        // 卡类型是全局单记录（ST_CardInfo.Card_Type），决定前端读卡口径与是否允许写卡
        var cardType = CardBiz.CardInfoCardType(db);
        return new CardReaderOptions
        {
            enabled = Flag(db, "Card.Reader.Enabled", true),
            vendorId = Int(db, "Card.Reader.VendorId", 0x0483),
            productId = Int(db, "Card.Reader.ProductId", 0x5790),
            compCode = Int(db, "Card.Reader.CompCode", 0),
            writePersonName = Flag(db, "Card.Reader.WritePersonName", true),
            useSmallAccount = Flag(db, "Card.Reader.UseSmallAccount", true),
            syncCardPassword = CardBiz.ConfigInt(db, "Card.Pwd.SyncCard", 1) == 1,
            requireCardWritten = CardBiz.ConfigInt(db, "Card.Fund.RequireCardWritten", 1) == 1,
            requireChecksum = Flag(db, "Card.Reader.RequireChecksum", true),
            ackTimeoutMs = Int(db, "Card.Reader.AckTimeoutMs", 1500),
            cardTimeoutMs = Int(db, "Card.Reader.CardTimeoutMs", 4000),
            cardType = cardType.Length == 0 ? "IC卡" : cardType,
            isIcCard = CardBiz.IsIcCardType(cardType),
            idCardLen = CardBiz.ConfigInt(db, "IDCardLen", 10),
        };
    }

    /// <summary>
    /// 写卡前校验：卡号必须对应在册且未挂失/冻结的 IC 卡账户，返回库内余额供前端比对卡内余额。
    /// </summary>
    public static CardReaderVerifyResult Verify(SqlSession db, string? cardNo)
    {
        var result = new CardReaderVerifyResult { cardNo = (cardNo ?? string.Empty).Trim() };
        if (result.cardNo.Length == 0)
        {
            result.reason = "卡号不能为空";
            return result;
        }

        // 卡号权威列在 ST_Person.Card_No（IC 卡逻辑卡号 / ID 卡序列号），序列号在 ST_Person.Card_SN。
        // ST_Card 主键是 Person_ID，没有 Card_No 列；ST_CardInfo 是全局单记录、没有 Type_No 列，
        // 卡类型必须用 OUTER APPLY 取 TOP 1 Card_Type，否则会拼出无效列名或恒判非 IC 卡。
        var row = db.QuerySingle<ReaderCardRow>(@"
SELECT TOP 1 p.Person_ID              AS personId,
       p.Person_No                AS personNo,
       p.Person_Name              AS personName,
       ISNULL(p.Is_Del, 0)        AS personIsDel,
       c.Card_State               AS cardState,
       c.Card_Balance             AS balance,
       c.Card_SmallBalance        AS smallBalance,
       c.IC_Balance               AS icBalance,
       RTRIM(ISNULL(c.Type_No, '')) AS typeNo,
       ISNULL(ci.Card_Type, '')   AS infoCardType
  FROM dbo.ST_Person p
  LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
  OUTER APPLY (SELECT TOP 1 RTRIM(Card_Type) AS Card_Type FROM dbo.ST_CardInfo ORDER BY Card_Type) ci
 WHERE RTRIM(ISNULL(p.Card_No, '')) = @cardNo
    OR RTRIM(ISNULL(p.Card_SN, '')) = @cardNo
 ORDER BY CASE WHEN RTRIM(ISNULL(p.Card_No, '')) = @cardNo THEN 0 ELSE 1 END, p.Person_ID",
            SqlSession.P("@cardNo", result.cardNo));

        if (row == null)
        {
            result.reason = "卡号未在系统登记，可能是一张空白卡";
            return result;
        }

        result.personId = row.personId;
        result.personNo = row.personNo;
        result.personName = row.personName;
        result.cardState = row.cardState;
        result.balance = row.balance ?? 0m;
        result.smallBalance = row.smallBalance ?? 0m;
        result.icBalance = row.icBalance ?? 0m;
        result.arrearsFund = row.personId > 0 ? BalanceArrearsBiz.ActiveSum(db, row.personId) : 0m;
        result.isIcCard = CardBiz.IsIcCardType(row.typeNo) || CardBiz.IsIcCardType(row.infoCardType);
        result.cardStateText = CardState.Text(row.cardState);

        if (row.personIsDel == 1) result.reason = "人员已注销，不能写卡";
        else if (!result.isIcCard) result.reason = "该卡不是 IC 卡，无需写卡";
        else if ((row.cardState ?? 0) != 0) result.reason = $"卡状态为{result.cardStateText}，不能写卡";
        result.canWrite = result.reason == null;
        return result;
    }

    /// <summary>写卡审计：硬件已成功/失败都留痕，便于事后追溯「谁把余额写进了哪张卡」。</summary>
    public static long Audit(SqlSession db, CardReaderAuditRequest request, string userNo, string clientIp)
    {
        var scene = (request.Scene ?? string.Empty).Trim().ToUpperInvariant();
        if (scene.Length == 0) scene = "UNKNOWN";
        if (scene.Length > 20) scene = scene.Substring(0, 20);

        var steps = request.Steps ?? new List<CardReaderAuditStep>();
        var stepsJson = JsonSerializer.Serialize(steps);
        var snapshotJson = request.Card.HasValue ? request.Card.Value.GetRawText() : null;
        var uid = (request.Uid ?? string.Empty).Trim();
        if (uid.Length > 20) uid = uid.Substring(0, 20);

        var id = db.Scalar(@"
INSERT INTO dbo.BS_CardReaderOp
      (Scene, Card_No, Person_ID, Card_SN, Success, Step_Count, Steps, Card_Snapshot, Request_No, Client_Time, Op_User, Client_IP, Remark)
VALUES(@scene, @cardNo, @personId, @uid, @success, @stepCount, @steps, @snapshot, @requestNo, @clientTime, @userNo, @ip, @remark);
SELECT CAST(SCOPE_IDENTITY() AS BIGINT);",
            SqlSession.P("@scene", scene),
            SqlSession.P("@cardNo", Trim(request.CardNo, 12)),
            SqlSession.P("@personId", request.PersonId),
            SqlSession.P("@uid", uid.Length == 0 ? null : uid),
            SqlSession.P("@success", request.Success),
            SqlSession.P("@stepCount", steps.Count),
            SqlSession.P("@steps", stepsJson.Length > 4000 ? stepsJson.Substring(0, 4000) : stepsJson),
            SqlSession.P("@snapshot", snapshotJson),
            SqlSession.P("@requestNo", Trim(request.RequestNo, 40)),
            SqlSession.P("@clientTime", (object?)request.ClientTime ?? DBNull.Value),
            SqlSession.P("@userNo", userNo),
            SqlSession.P("@ip", Trim(clientIp, 50)),
            SqlSession.P("@remark", Trim(request.Remark, 200)));
        return id == null || id == DBNull.Value ? 0L : Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    private static string? Trim(string? value, int max)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        return text.Length > max ? text.Substring(0, max) : text;
    }

    private sealed class ReaderCardRow
    {
        public int personId { get; set; }
        public string? personNo { get; set; }
        public string? personName { get; set; }
        public int personIsDel { get; set; }
        public int? cardState { get; set; }
        public decimal? balance { get; set; }
        public decimal? smallBalance { get; set; }
        public decimal? icBalance { get; set; }
        public string? typeNo { get; set; }
        public string? infoCardType { get; set; }
    }
}
