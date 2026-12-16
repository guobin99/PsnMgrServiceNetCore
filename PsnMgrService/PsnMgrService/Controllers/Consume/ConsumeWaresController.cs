using System.Data;
using Microsoft.Data.SqlClient;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using PsnMgrService.Services;

namespace PsnMgrService.Controllers.Consume;

/// <summary>
/// 菜谱信息与商品档案：同一张 XF_WareInfo，用 systemNo 区分（SF 菜谱 / XF 商品），
/// Ware_ID 沿用 CS 的“全表最大值加一”口径（不按子系统过滤），否则会与 CS 产生同 ID 冲突。
/// 权限在控制器内按 systemNo 二次判定：SF 走 consume:menu:*，XF 走 consume:ware:*。
/// </summary>
[Route("api/consume/wares")]
[ApiController]
public class ConsumeWaresController : ControllerBase
{
    private readonly AuditService _audit;
    private readonly PermissionService _permission;

    public ConsumeWaresController(AuditService audit, PermissionService permission)
    {
        _audit = audit;
        _permission = permission;
    }

    private string CurrentUser => HttpContext?.User.GetUserNo() ?? string.Empty;
    private string? ClientIp => HttpContext?.Connection.RemoteIpAddress?.ToString();

    private static string NormSystem(string? systemNo) =>
        string.Equals(ConsumeRules.Trim(systemNo), "XF", StringComparison.OrdinalIgnoreCase) ? "XF" : "SF";

    private static string Prefix(string systemNo) => systemNo == "SF" ? "consume:menu" : "consume:ware";

    private bool Check(string systemNo, string action, out IActionResult? denied)
    {
        denied = null;
        var code = Prefix(systemNo) + ":" + action;
        if (_permission.HasPermissionAsync(CurrentUser, code).GetAwaiter().GetResult()) return true;
        denied = Api.Forbidden($"缺少权限：{code}");
        return false;
    }

    /// <summary>GET api/consume/wares：列表，支持类别、关键字与启停筛选。</summary>
    [HttpGet]
    [RequirePermission("consume:menu:view", "consume:ware:view")]
    public IActionResult List([FromQuery] string? systemNo, [FromQuery] string? typeNo, [FromQuery] string? keyword,
        [FromQuery] bool? enabled, [FromQuery] string? barcode, [FromQuery] bool unclassified = false,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        var system = NormSystem(systemNo);
        if (!Check(system, "view", out var denied)) return denied!;
        page = ConsumeRules.ClampPage(page);
        pageSize = ConsumeRules.ClampPageSize(pageSize);

        using var db = SqlAccess.Open();
        var where = " WHERE w.System_No = @sys";
        var parameters = new List<SqlParameter> { SqlSession.P("@sys", system) };
        if (!string.IsNullOrWhiteSpace(typeNo))
        {
            where += " AND w.Ware_Type = @type";
            parameters.Add(SqlSession.P("@type", ConsumeRules.Trim(typeNo)));
        }
        else if (unclassified)
        {
            where += " AND (w.Ware_Type IS NULL OR w.Ware_Type = '')";
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            where += " AND (w.Ware_No LIKE @key OR w.Ware_Name LIKE @key OR w.Ware_PY LIKE @key OR w.Ware_Bar_Code LIKE @key)";
            parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
        }
        if (!string.IsNullOrWhiteSpace(barcode))
        {
            where += " AND w.Ware_Bar_Code = @bar";
            parameters.Add(SqlSession.P("@bar", ConsumeRules.Trim(barcode)));
        }
        if (enabled.HasValue)
        {
            where += " AND ISNULL(w.BS_Is_Enable, 1) = @enabled";
            parameters.Add(SqlSession.P("@enabled", enabled.Value ? 1 : 0));
        }

        var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInfo w" + where, parameters.ToArray());
        var items = db.Query<ConsumeWareRow>(@"
SELECT w.Ware_ID AS wareId, w.System_No AS systemNo, w.Ware_No AS wareNo, w.Ware_Name AS wareName,
       w.Ware_Price AS warePrice, w.Ware_Discount AS wareDiscount, w.Ware_Unit AS wareUnit,
       w.Ware_Type AS wareType, t.Type_Name AS typeName, w.Ware_PY AS warePy, w.Ware_Bar_Code AS barCode,
       w.Remark AS remark, ISNULL(w.BS_Is_Enable, 1) AS enabled, ISNULL(w.BS_Sort_No, 0) AS sortNo,
       w.BS_Update_Time AS updateTime, w.BS_Photo_Time AS photoTime,
       CASE WHEN DATALENGTH(p.Photo) > 0 THEN 1 ELSE 0 END AS hasPhoto,
       ISNULL(e.Is_Py_Locked, 0) AS pyLocked, e.Alias_Name AS aliasName, e.Pack_Size AS packSize
  FROM dbo.XF_WareInfo w
  LEFT JOIN dbo.XF_WareType t ON t.Type_No = w.Ware_Type
  LEFT JOIN dbo.XF_WareInfoPhoto p ON p.Ware_ID = w.Ware_ID
  LEFT JOIN dbo.BS_WareExt e ON e.Ware_ID = w.Ware_ID AND e.System_No = w.System_No"
            + where + @"
 ORDER BY ISNULL(w.BS_Sort_No, 0), w.Ware_No", parameters.ToArray());

        return Api.Ok(new
        {
            total,
            items = items.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            systemNo = system,
            permissionPrefix = Prefix(system),
        });
    }

    /// <summary>GET api/consume/wares/{wareId}：详情，含图片与扩展信息。</summary>
    [HttpGet("{wareId:int}")]
    [RequirePermission("consume:menu:view", "consume:ware:view")]
    public IActionResult Detail(int wareId, [FromQuery] string? systemNo)
    {
        var system = NormSystem(systemNo);
        if (!Check(system, "view", out var denied)) return denied!;

        using var db = SqlAccess.Open();
        var row = LoadWare(db, wareId, system);
        if (row == null) return Api.Fail(404, "40404", $"{(system == "SF" ? "菜品" : "商品")}不存在，可能已被他人删除");

        row.dishRefCount = ConsumeRef.DishRefs(db, wareId);
        row.consumeRefs = ConsumeRef.WareRefs(db, wareId, system);
        return Api.Ok(row);
    }

    /// <summary>POST api/consume/wares：新增菜品/商品。</summary>
    [HttpPost]
    [RequirePermission("consume:menu:create", "consume:ware:create")]
    public IActionResult Create([FromBody] ConsumeWareRequest request)
    {
        if (request == null) return Api.BadRequest("请求内容不能为空");
        var system = NormSystem(request.SystemNo);
        if (!Check(system, "create", out var denied)) return denied!;

        using var db = SqlAccess.Open();
        var error = Validate(db, request, system, out var payload);
        if (error != null) return error;
        var data = payload!;

        db.Begin();
        try
        {
            var wareNo = data.wareNo;
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInfo WHERE System_No = @sys AND Ware_No = @no",
                SqlSession.P("@sys", system), SqlSession.P("@no", wareNo));
            if (exists > 0)
            {
                db.Rollback();
                return Api.Fail(400, "40402", $"{(system == "SF" ? "菜谱" : "商品")}编号 {wareNo} 已存在，请使用其它编号");
            }

            var wareId = db.ScalarInt("SELECT ISNULL(MAX(Ware_ID), 0) + 1 FROM dbo.XF_WareInfo WITH (UPDLOCK, HOLDLOCK)");
            var pyExpr = ConsumePy.Expression(db, "@pyName");

            db.Exec($@"
INSERT INTO dbo.XF_WareInfo (Ware_ID, System_No, Ware_No, Ware_Name, Ware_Price, Ware_Discount, Ware_Unit, Remark,
                             Ware_Type, Ware_PY, Ware_Bar_Code, BS_Is_Enable, BS_Sort_No, BS_Update_Time)
VALUES (@id, @sys, @no, @name, @price, @discount, @unit, @remark, @type, {pyExpr}, @bar, @enabled, @sort, GETDATE())",
                SqlSession.P("@id", wareId),
                SqlSession.P("@sys", system),
                SqlSession.P("@no", wareNo),
                SqlSession.P("@name", data.wareName),
                SqlSession.P("@pyName", data.wareName),
                SqlSession.P("@price", data.warePrice),
                SqlSession.P("@discount", data.wareDiscount),
                SqlSession.P("@unit", data.wareUnit),
                SqlSession.P("@remark", data.remark),
                SqlSession.P("@type", data.wareType),
                SqlSession.P("@bar", data.barCode),
                SqlSession.P("@enabled", request.Enabled == false ? 0 : 1),
                SqlSession.P("@sort", request.SortNo ?? 0));

            SaveExt(db, wareId, system, request, CurrentUser);
            ConsumeLog.Write(db, "XF_WareInfo", wareId.ToString(CultureInfo.InvariantCulture), "CREATE", null, null,
                $"新增{(system == "SF" ? "菜品" : "商品")} {wareNo} {data.wareName}，单价 {data.warePrice.ToString("0.00", CultureInfo.InvariantCulture)}",
                CurrentUser, ClientIp);
            db.Commit();

            // 菜品价格参与终端计价，需下发到该子系统终端
            var taskNo = ConsumeSync.CreateTask(db, ConsumeSync.TypeWare, "XF_WareInfo",
                wareId.ToString(CultureInfo.InvariantCulture), ConsumeSync.TargetMocs(db, null, system),
                CurrentUser, "新增菜品，需下发终端");

            _audit.Log(HttpContext, Prefix(system), "create", "ware", wareId.ToString(CultureInfo.InvariantCulture), null, request);
            return Api.Ok(new { wareId, wareNo, systemNo = system, syncTaskNo = taskNo });
        }
        catch
        {
            db.Rollback();
            throw;
        }
    }

    /// <summary>PUT api/consume/wares/{wareId}：修改菜品/商品。</summary>
    [HttpPut("{wareId:int}")]
    [RequirePermission("consume:menu:update", "consume:ware:update")]
    public IActionResult Update(int wareId, [FromBody] ConsumeWareRequest request)
    {
        if (request == null) return Api.BadRequest("请求内容不能为空");
        var system = NormSystem(request.SystemNo);
        if (!Check(system, "update", out var denied)) return denied!;

        using var db = SqlAccess.Open();
        var current = LoadWare(db, wareId, system);
        if (current == null) return Api.Fail(404, "40404", $"{(system == "SF" ? "菜品" : "商品")}不存在，可能已被他人删除");

        var error = Validate(db, request, system, out var payload);
        if (error != null) return error;
        var data = payload!;

        // 乐观锁：提交时间与库中不一致说明已被人改过
        if (!string.IsNullOrWhiteSpace(request.UpdateTime) && current.updateTime.HasValue)
        {
            var submitted = ParseTime(request.UpdateTime);
            if (submitted.HasValue && Math.Abs((current.updateTime.Value - submitted.Value).TotalSeconds) > 2)
                return Api.Fail(409, "40405",
                    $"该记录已被他人修改（最近修改 {current.updateTime:yyyy-MM-dd HH:mm:ss}），请刷新后重试");
        }

        db.Begin();
        try
        {
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInfo WHERE System_No = @sys AND Ware_No = @no AND Ware_ID <> @id",
                SqlSession.P("@sys", system), SqlSession.P("@no", data.wareNo), SqlSession.P("@id", wareId));
            if (exists > 0)
            {
                db.Rollback();
                return Api.Fail(400, "40402", $"{(system == "SF" ? "菜谱" : "商品")}编号 {data.wareNo} 已存在，请使用其它编号");
            }

            var nameChanged = !string.Equals(current.wareName, data.wareName, StringComparison.Ordinal);
            var pyExpr = ConsumePy.Expression(db, "@pyName");
            var pyClause = nameChanged && !current.pyLocked ? ", Ware_PY = " + pyExpr : string.Empty;

            db.Exec($@"
UPDATE dbo.XF_WareInfo
   SET Ware_No = @no, Ware_Name = @name, Ware_Price = @price, Ware_Discount = @discount, Ware_Unit = @unit,
       Remark = @remark, Ware_Type = @type, Ware_Bar_Code = @bar, BS_Sort_No = @sort, BS_Update_Time = GETDATE(){pyClause}
 WHERE Ware_ID = @id AND System_No = @sys",
                SqlSession.P("@no", data.wareNo),
                SqlSession.P("@name", data.wareName),
                SqlSession.P("@pyName", data.wareName),
                SqlSession.P("@price", data.warePrice),
                SqlSession.P("@discount", data.wareDiscount),
                SqlSession.P("@unit", data.wareUnit),
                SqlSession.P("@remark", data.remark),
                SqlSession.P("@type", data.wareType),
                SqlSession.P("@bar", data.barCode),
                SqlSession.P("@sort", request.SortNo ?? current.sortNo),
                SqlSession.P("@id", wareId),
                SqlSession.P("@sys", system));

            SaveExt(db, wareId, system, request, CurrentUser);

            var key = wareId.ToString(CultureInfo.InvariantCulture);
            if (nameChanged)
                ConsumeLog.Write(db, "XF_WareInfo", key, "UPDATE", "Ware_Name", current.wareName, data.wareName, CurrentUser, ClientIp);
            if (current.warePrice != data.warePrice)
                ConsumeLog.Write(db, "XF_WareInfo", key, "UPDATE", "Ware_Price",
                    current.warePrice.ToString("0.00", CultureInfo.InvariantCulture),
                    data.warePrice.ToString("0.00", CultureInfo.InvariantCulture), CurrentUser, ClientIp);
            if (current.wareDiscount != data.wareDiscount)
                ConsumeLog.Write(db, "XF_WareInfo", key, "UPDATE", "Ware_Discount",
                    current.wareDiscount.ToString(CultureInfo.InvariantCulture),
                    data.wareDiscount.ToString(CultureInfo.InvariantCulture), CurrentUser, ClientIp);
            if (!string.Equals(ConsumeRules.Trim(current.wareType), ConsumeRules.Trim(data.wareType), StringComparison.Ordinal))
                ConsumeLog.Write(db, "XF_WareInfo", key, "UPDATE", "Ware_Type", current.wareType, data.wareType, CurrentUser, ClientIp);
            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        var syncTaskNo = ConsumeSync.CreateTask(db, ConsumeSync.TypeWare, "XF_WareInfo",
            wareId.ToString(CultureInfo.InvariantCulture), ConsumeSync.TargetMocs(db, null, system),
            CurrentUser, "菜品变更，需下发终端");

        _audit.Log(HttpContext, Prefix(system), "update", "ware", wareId.ToString(CultureInfo.InvariantCulture), current, request);
        return Api.Ok(new { wareId, systemNo = system, syncTaskNo });
    }

    /// <summary>PATCH api/consume/wares/{wareId}/status：启停菜品/商品。</summary>
    [HttpPatch("{wareId:int}/status")]
    [RequirePermission("consume:menu:update", "consume:ware:update")]
    public IActionResult SetStatus(int wareId, [FromQuery] string? systemNo = null, [FromBody] ConsumeStatusRequest request = null)
    {
        if (request == null) return Api.BadRequest("请求内容不能为空");
        var system = NormSystem(systemNo);
        if (!Check(system, "update", out var denied)) return denied!;

        using var db = SqlAccess.Open();
        var current = LoadWare(db, wareId, system);
        if (current == null) return Api.Fail(404, "40404", $"{(system == "SF" ? "菜品" : "商品")}不存在，可能已被他人删除");

        db.Begin();
        try
        {
            db.Exec("UPDATE dbo.XF_WareInfo SET BS_Is_Enable = @enabled, BS_Update_Time = GETDATE() WHERE Ware_ID = @id AND System_No = @sys",
                SqlSession.P("@enabled", request.Enabled ? 1 : 0), SqlSession.P("@id", wareId), SqlSession.P("@sys", system));
            ConsumeLog.Write(db, "XF_WareInfo", wareId.ToString(CultureInfo.InvariantCulture), "STATUS", "BS_Is_Enable",
                request.Enabled ? "0" : "1", request.Enabled ? "1" : "0", CurrentUser, ClientIp, request.Reason);
            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        _audit.Log(HttpContext, Prefix(system), request.Enabled ? "enable" : "disable", "ware",
            wareId.ToString(CultureInfo.InvariantCulture));
        return Api.Ok(new { wareId, enabled = request.Enabled });
    }

    /// <summary>DELETE api/consume/wares/{wareId}：删除菜品/商品，带引用检查。</summary>
    [HttpDelete("{wareId:int}")]
    [RequirePermission("consume:menu:delete", "consume:ware:delete")]
    public IActionResult Delete(int wareId, [FromQuery] string? systemNo = null, [FromQuery] bool confirmDish = false)
    {
        var system = NormSystem(systemNo);
        if (!Check(system, "delete", out var denied)) return denied!;

        using var db = SqlAccess.Open();
        db.Begin();
        try
        {
            var current = db.QuerySingle<ConsumeWareRow>(
                "SELECT Ware_ID AS wareId, Ware_No AS wareNo, Ware_Name AS wareName FROM dbo.XF_WareInfo WITH (UPDLOCK) WHERE Ware_ID = @id AND System_No = @sys",
                SqlSession.P("@id", wareId), SqlSession.P("@sys", system));
            if (current == null)
            {
                db.Rollback();
                return Api.Fail(404, "40404", $"{(system == "SF" ? "菜品" : "商品")}不存在，可能已被他人删除");
            }

            var refs = ConsumeRef.WareRefs(db, wareId, system);
            if (refs.Count > 0)
            {
                db.Rollback();
                return Api.Fail(409, "40403",
                    $"该菜品已被{string.Join("、", refs)}引用，不能删除；如需下线请改为停用");
            }

            var dishRefs = ConsumeRef.DishRefs(db, wareId);
            if (dishRefs > 0 && !confirmDish)
            {
                db.Rollback();
                return Api.Fail(409, "40406", $"该菜品被 {dishRefs} 条每日菜品排布引用，删除将同时移除这些排布记录，确认删除请再次提交");
            }

            db.Exec("DELETE FROM dbo.XF_WareInWeek WHERE Ware_ID = @id", SqlSession.P("@id", wareId));
            db.Exec("DELETE FROM dbo.XF_WareInfoPhoto WHERE Ware_ID = @id", SqlSession.P("@id", wareId));
            db.Exec("DELETE FROM dbo.BS_WareExt WHERE Ware_ID = @id AND System_No = @sys",
                SqlSession.P("@id", wareId), SqlSession.P("@sys", system));
            db.Exec("DELETE FROM dbo.XF_WareInfo WHERE Ware_ID = @id AND System_No = @sys",
                SqlSession.P("@id", wareId), SqlSession.P("@sys", system));

            ConsumeLog.Write(db, "XF_WareInfo", wareId.ToString(CultureInfo.InvariantCulture), "DELETE", null,
                current.wareNo + " " + current.wareName, null, CurrentUser, ClientIp,
                dishRefs > 0 ? $"同时移除每日菜品排布 {dishRefs} 条" : null);
            db.Commit();

            _audit.Log(HttpContext, Prefix(system), "delete", "ware", wareId.ToString(CultureInfo.InvariantCulture));
            return Api.Ok(new { wareId, removedDishRows = dishRefs });
        }
        catch
        {
            db.Rollback();
            throw;
        }
    }

    /// <summary>GET api/consume/wares/bar-code/check：条码重复检查（重复只提示，不阻断保存）。</summary>
    [HttpGet("bar-code/check")]
    [RequirePermission("consume:ware:view", "consume:menu:view")]
    public IActionResult CheckBarCode([FromQuery] string? barCode, [FromQuery] string? systemNo, [FromQuery] int? excludeWareId)
    {
        var code = ConsumeRules.Trim(barCode);
        if (code.Length == 0) return Api.BadRequest("请提供条码");
        var system = NormSystem(systemNo);

        using var db = SqlAccess.Open();
        var rows = db.Query<ConsumeWareRow>(@"
SELECT Ware_ID AS wareId, Ware_No AS wareNo, Ware_Name AS wareName, System_No AS systemNo
  FROM dbo.XF_WareInfo
 WHERE System_No = @sys AND Ware_Bar_Code = @bar AND (@exclude IS NULL OR Ware_ID <> @exclude)",
            SqlSession.P("@sys", system), SqlSession.P("@bar", code),
            SqlSession.P("@exclude", excludeWareId.HasValue ? excludeWareId.Value : DBNull.Value));

        return Api.Ok(new
        {
            barCode = code,
            duplicated = rows.Count > 0,
            items = rows,
            message = rows.Count == 0 ? null : $"条码 {code} 已被 {rows[0].wareNo} {rows[0].wareName} 使用",
        });
    }

    /* ---------------- 图片 ---------------- */

    /// <summary>POST api/consume/wares/{wareId}/photo：上传或替换图片，最大 2MB。</summary>
    [HttpPost("{wareId:int}/photo")]
    [RequirePermission("consume:menu:update", "consume:ware:update")]
    [RequestFormLimits(MemoryBufferThreshold = 4 * 1024 * 1024, MultipartBodyLengthLimit = 4 * 1024 * 1024)]
    public async Task<IActionResult> UploadPhoto(int wareId, [FromQuery] string? systemNo, IFormFile? file)
    {
        var system = NormSystem(systemNo);
        if (!Check(system, "update", out var denied)) return denied!;
        if (file == null || file.Length == 0) return Api.BadRequest("请选择需要上传的图片");
        if (file.Length > ConsumeImage.MaxBytes) return Api.Fail(413, "40401", "图片不得超过 2MB，请压缩后再上传");

        byte[] bytes;
        using (var stream = new MemoryStream())
        {
            await file.CopyToAsync(stream);
            bytes = stream.ToArray();
        }
        if (!CardImage.IsSupported(bytes)) return Api.Fail(422, "40401", "仅支持 JPG、PNG、BMP 格式的图片");

        using var db = SqlAccess.Open();
        var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInfo WHERE Ware_ID = @id AND System_No = @sys",
            SqlSession.P("@id", wareId), SqlSession.P("@sys", system)) > 0;
        if (!exists) return Api.Fail(404, "40404", $"{(system == "SF" ? "菜品" : "商品")}不存在，可能已被他人删除");

        db.Begin();
        try
        {
            // 先写图片再更新图片时间，两步同事务，避免“图片在、时间未更新”
            db.Exec(@"IF EXISTS (SELECT 1 FROM dbo.XF_WareInfoPhoto WHERE Ware_ID = @id)
    UPDATE dbo.XF_WareInfoPhoto SET Photo = @photo WHERE Ware_ID = @id
ELSE
    INSERT INTO dbo.XF_WareInfoPhoto (Ware_ID, Photo) VALUES (@id, @photo)",
                new SqlParameter("@id", wareId) { SqlDbType = SqlDbType.Int },
                new SqlParameter("@photo", SqlDbType.VarBinary, -1) { Value = bytes });

            db.Exec("UPDATE dbo.XF_WareInfo SET BS_Photo_Time = GETDATE() WHERE Ware_ID = @id AND System_No = @sys",
                SqlSession.P("@id", wareId), SqlSession.P("@sys", system));

            ConsumeLog.Write(db, "XF_WareInfo", wareId.ToString(CultureInfo.InvariantCulture), "UPDATE", "Photo",
                null, bytes.Length + " 字节", CurrentUser, ClientIp);
            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        return Api.Ok(new { wareId, bytes = bytes.Length, contentType = ConsumeImage.ContentType(bytes) });
    }

    /// <summary>GET api/consume/wares/{wareId}/photo：取图片流。</summary>
    [HttpGet("{wareId:int}/photo")]
    [RequirePermission("consume:menu:view", "consume:ware:view")]
    public IActionResult GetPhoto(int wareId)
    {
        using var db = SqlAccess.Open();
        var row = db.QuerySingle<ConsumePhotoBlob>(
            "SELECT TOP 1 Photo AS photo FROM dbo.XF_WareInfoPhoto WHERE Ware_ID = @id", SqlSession.P("@id", wareId));
        var bytes = row?.photo;
        if (bytes == null || bytes.Length == 0) return Api.Fail(404, "40404", "该菜品暂无图片");

        Response.Headers["Cache-Control"] = "private, max-age=300";
        return File(bytes, ConsumeImage.ContentType(bytes));
    }

    /// <summary>DELETE api/consume/wares/{wareId}/photo：删除图片，保留菜品/商品本体。</summary>
    [HttpDelete("{wareId:int}/photo")]
    [RequirePermission("consume:menu:update", "consume:ware:update")]
    public IActionResult DeletePhoto(int wareId, [FromQuery] string? systemNo)
    {
        var system = NormSystem(systemNo);
        if (!Check(system, "update", out var denied)) return denied!;

        using var db = SqlAccess.Open();
        var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareInfo WHERE Ware_ID = @id AND System_No = @sys",
            SqlSession.P("@id", wareId), SqlSession.P("@sys", system)) > 0;
        if (!exists) return Api.Fail(404, "40404", $"{(system == "SF" ? "菜品" : "商品")}不存在，可能已被他人删除");

        db.Begin();
        try
        {
            db.Exec("DELETE FROM dbo.XF_WareInfoPhoto WHERE Ware_ID = @id", SqlSession.P("@id", wareId));
            db.Exec("UPDATE dbo.XF_WareInfo SET BS_Photo_Time = NULL WHERE Ware_ID = @id AND System_No = @sys",
                SqlSession.P("@id", wareId), SqlSession.P("@sys", system));
            ConsumeLog.Write(db, "XF_WareInfo", wareId.ToString(CultureInfo.InvariantCulture), "UPDATE", "Photo",
                "已上传", null, CurrentUser, ClientIp);
            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        _audit.Log(HttpContext, Prefix(system), "delete-photo", "ware", wareId.ToString(CultureInfo.InvariantCulture));
        return Api.Ok(new { wareId, hasPhoto = 0 });
    }

    /* ---------------- 批量调价 ---------------- */

    /// <summary>POST api/consume/wares/batch-price：按比例或统一金额调价，先预演再提交。</summary>
    [HttpPost("batch-price")]
    [RequirePermission("consume:menu:update", "consume:ware:update")]
    public IActionResult BatchPrice([FromBody] ConsumeBatchPriceRequest request)
    {
        if (request == null) return Api.BadRequest("请求内容不能为空");
        var system = NormSystem(request.SystemNo);
        if (!Check(system, "update", out var denied)) return denied!;
        if (request.WareIds == null || request.WareIds.Count == 0) return Api.BadRequest("请先选择需要调价的菜品");
        if (request.WareIds.Count > 500) return Api.BadRequest("单次最多调整 500 行，请分批提交");

        var mode = ConsumeRules.Trim(request.Mode).ToLowerInvariant();
        if (mode != "percent" && mode != "amount")
            return Api.BadRequest("调价方式只能是 percent（按比例）或 amount（统一金额）");

        using var db = SqlAccess.Open();
        var ids = string.Join(",", request.WareIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        var rows = db.Query<ConsumeWareRow>($@"
SELECT Ware_ID AS wareId, Ware_No AS wareNo, Ware_Name AS wareName, Ware_Price AS warePrice
  FROM dbo.XF_WareInfo WHERE System_No = @sys AND Ware_ID IN ({ids}) ORDER BY Ware_No",
            SqlSession.P("@sys", system));
        if (rows.Count == 0) return Api.Fail(404, "40404", "所选菜品不存在，请刷新后重试");

        const decimal limit = 99999m;
        var changes = new List<object>();
        var rejected = new List<object>();
        var newPrices = new Dictionary<int, decimal>();

        foreach (var row in rows)
        {
            var target = mode == "percent"
                ? Math.Round(row.warePrice * (1 + (request.Value ?? 0m) / 100m), 2, MidpointRounding.AwayFromZero)
                : Math.Round((request.Value ?? 0m), 2, MidpointRounding.AwayFromZero);
            if (target < 0m || target > limit)
            {
                rejected.Add(new { row.wareNo, row.wareName, before = row.warePrice, after = target, reason = "超出 0–99999 区间" });
                continue;
            }
            newPrices[row.wareId] = target;
            changes.Add(new { wareId = row.wareId, wareNo = row.wareNo, wareName = row.wareName, before = row.warePrice, after = target });
        }

        if (!request.Preview)
        {
            if (newPrices.Count == 0) return Api.Fail(400, "40401", "没有可调整的行，请检查调价参数");
            db.Begin();
            try
            {
                foreach (var pair in newPrices)
                {
                    db.Exec("UPDATE dbo.XF_WareInfo SET Ware_Price = @price, BS_Update_Time = GETDATE() WHERE Ware_ID = @id AND System_No = @sys",
                        SqlSession.P("@price", pair.Value), SqlSession.P("@id", pair.Key), SqlSession.P("@sys", system));
                }
                ConsumeLog.WriteSummary(db, "XF_WareInfo", "batch", "UPDATE",
                    $"批量调价 {(mode == "percent" ? request.Value + "%" : request.Value + " 元")}：成功 {newPrices.Count} 行、跳过 {rejected.Count} 行",
                    CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            var taskNo = ConsumeSync.CreateTask(db, ConsumeSync.TypeWare, "XF_WareInfo", "batch",
                ConsumeSync.TargetMocs(db, null, system), CurrentUser, "批量调价，需下发终端");

            _audit.Log(HttpContext, Prefix(system), "batch-price", "ware", "batch", null,
                new { mode, value = request.Value, affected = newPrices.Count });
            return Api.Ok(new { affected = newPrices.Count, skipped = rejected.Count, changes, rejected, syncTaskNo = taskNo });
        }

        return Api.Ok(new { affected = newPrices.Count, skipped = rejected.Count, changes, rejected, preview = true });
    }

    /* ---------------- 导入导出 ---------------- */

    /// <summary>POST api/consume/wares/import/preview：导入预演，返回可导入行与错误行。</summary>
    [HttpPost("import/preview")]
    [RequirePermission("consume:menu:import", "consume:ware:import")]
    [RequestFormLimits(MemoryBufferThreshold = 8 * 1024 * 1024, MultipartBodyLengthLimit = 8 * 1024 * 1024)]
    public async Task<IActionResult> ImportPreview([FromForm] string? systemNo, [FromForm] IFormFile? file)
    {
        var system = NormSystem(systemNo);
        if (!Check(system, "import", out var denied)) return denied!;
        if (file == null || file.Length == 0) return Api.BadRequest("请上传导入文件，支持 xlsx 或 csv");

        List<string[]> rows;
        try
        {
            rows = CardXlsx.Read(await ReadAll(file), file.FileName);
        }
        catch (Exception ex)
        {
            return Api.Fail(422, "40408", "导入文件格式错误：" + ex.Message);
        }
        if (rows.Count <= 1) return Api.Fail(422, "40408", "文件没有可导入的数据行");

        using var db = SqlAccess.Open();
        var result = BuildImportPlan(db, rows, system, 100);
        return Api.Ok(new
        {
            total = result.total,
            valid = result.valid,
            invalid = result.invalid,
            createCount = result.createCount,
            updateCount = result.updateCount,
            errors = result.errors,
            truncated = result.errorsTruncated,
            systemNo = system,
            templateHint = "模板列：编号、名称、类别编号、单价、折扣、单位、备注、启用" + (system == "XF" ? "、条码" : string.Empty),
        });
    }

    /// <summary>POST api/consume/wares/import/commit：导入提交（增量 Upsert，不删表）。</summary>
    [HttpPost("import/commit")]
    [RequirePermission("consume:menu:import", "consume:ware:import")]
    [RequestFormLimits(MemoryBufferThreshold = 8 * 1024 * 1024, MultipartBodyLengthLimit = 8 * 1024 * 1024)]
    public async Task<IActionResult> ImportCommit([FromForm] string? systemNo, [FromForm] IFormFile? file)
    {
        var system = NormSystem(systemNo);
        if (!Check(system, "import", out var denied)) return denied!;
        if (file == null || file.Length == 0) return Api.BadRequest("请上传导入文件，支持 xlsx 或 csv");

        List<string[]> rows;
        try
        {
            rows = CardXlsx.Read(await ReadAll(file), file.FileName);
        }
        catch (Exception ex)
        {
            return Api.Fail(422, "40408", "导入文件格式错误：" + ex.Message);
        }
        if (rows.Count <= 1) return Api.Fail(422, "40408", "文件没有可导入的数据行");

        using var db = SqlAccess.Open();
        var plan = BuildImportPlan(db, rows, system, 0);
        if (plan.invalid > 0)
            return Api.Fail(422, "40408", $"存在 {plan.invalid} 行校验不通过，已取消本次导入；请先修正后重新预演");

        var created = 0;
        var updated = 0;
        db.Begin();
        try
        {
            var pyExpr = ConsumePy.Expression(db, "@pyName");
            foreach (var row in plan.rows)
            {
                if (row.exists)
                {
                    db.Exec($@"
UPDATE dbo.XF_WareInfo
   SET Ware_Name = @name, Ware_Price = @price, Ware_Discount = @discount, Ware_Unit = @unit, Remark = @remark,
       Ware_Type = @type, Ware_Bar_Code = @bar, BS_Update_Time = GETDATE(), Ware_PY = {pyExpr}
 WHERE Ware_ID = @id AND System_No = @sys",
                        SqlSession.P("@name", row.wareName),
                        SqlSession.P("@pyName", row.wareName),
                        SqlSession.P("@price", row.warePrice),
                        SqlSession.P("@discount", row.wareDiscount),
                        SqlSession.P("@unit", row.wareUnit),
                        SqlSession.P("@remark", row.remark),
                        SqlSession.P("@type", row.wareType),
                        SqlSession.P("@bar", row.barCode),
                        SqlSession.P("@id", row.wareId),
                        SqlSession.P("@sys", system));
                    updated++;
                }
                else
                {
                    var wareId = db.ScalarInt("SELECT ISNULL(MAX(Ware_ID), 0) + 1 FROM dbo.XF_WareInfo WITH (UPDLOCK, HOLDLOCK)");
                    db.Exec($@"
INSERT INTO dbo.XF_WareInfo (Ware_ID, System_No, Ware_No, Ware_Name, Ware_Price, Ware_Discount, Ware_Unit, Remark,
                             Ware_Type, Ware_PY, Ware_Bar_Code, BS_Is_Enable, BS_Sort_No, BS_Update_Time)
VALUES (@id, @sys, @no, @name, @price, @discount, @unit, @remark, @type, {pyExpr}, @bar, 1, 0, GETDATE())",
                        SqlSession.P("@id", wareId),
                        SqlSession.P("@sys", system),
                        SqlSession.P("@no", row.wareNo),
                        SqlSession.P("@name", row.wareName),
                        SqlSession.P("@pyName", row.wareName),
                        SqlSession.P("@price", row.warePrice),
                        SqlSession.P("@discount", row.wareDiscount),
                        SqlSession.P("@unit", row.wareUnit),
                        SqlSession.P("@remark", row.remark),
                        SqlSession.P("@type", row.wareType),
                        SqlSession.P("@bar", row.barCode));
                    created++;
                }
            }

            ConsumeLog.WriteSummary(db, "XF_WareInfo", "import", "IMPORT",
                $"新增 {created}、更新 {updated}、失败 0", CurrentUser, ClientIp);
            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        var taskNo = ConsumeSync.CreateTask(db, ConsumeSync.TypeWare, "XF_WareInfo", "import",
            ConsumeSync.TargetMocs(db, null, system), CurrentUser, "批量导入，需下发终端");

        _audit.Log(HttpContext, Prefix(system), "import", "ware", "import", null, new { created, updated });
        return Api.Ok(new { created, updated, fail = 0, syncTaskNo = taskNo });
    }

    /// <summary>GET api/consume/wares/import/template：下载导入模板。</summary>
    [HttpGet("import/template")]
    [RequirePermission("consume:menu:import", "consume:ware:import")]
    public IActionResult ImportTemplate([FromQuery] string? systemNo)
    {
        var system = NormSystem(systemNo);
        var header = system == "XF"
            ? new[] { "编号", "名称", "类别编号", "单价", "折扣", "单位", "条码", "备注", "启用" }
            : new[] { "编号", "名称", "类别编号", "单价", "折扣", "单位", "备注", "启用" };
        var sample = system == "XF"
            ? new[] { "XF0001", "矿泉水", "1", "2.00", "100", "瓶", "6901234567890", "示例行", "是" }
            : new[] { "SF0001", "红烧肉", "1", "8.00", "100", "份", "示例行", "是" };
        var bytes = CardXlsx.Build(system == "XF" ? "商品导入" : "菜谱导入", new List<string[]> { header, sample });
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            (system == "XF" ? "商品导入模板" : "菜谱导入模板") + $"_{DateTime.Now:yyyyMMddHHmmss}.xlsx");
    }

    /// <summary>GET api/consume/wares/export：导出当前筛选结果。</summary>
    [HttpGet("export")]
    [RequirePermission("consume:menu:export", "consume:ware:export")]
    public IActionResult Export([FromQuery] string? systemNo, [FromQuery] string? typeNo, [FromQuery] string? keyword,
        [FromQuery] bool? enabled)
    {
        var system = NormSystem(systemNo);
        if (!Check(system, "export", out var denied)) return denied!;

        using var db = SqlAccess.Open();
        var where = " WHERE w.System_No = @sys";
        var parameters = new List<SqlParameter> { SqlSession.P("@sys", system) };
        if (!string.IsNullOrWhiteSpace(typeNo))
        {
            where += " AND w.Ware_Type = @type";
            parameters.Add(SqlSession.P("@type", ConsumeRules.Trim(typeNo)));
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            where += " AND (w.Ware_No LIKE @key OR w.Ware_Name LIKE @key OR w.Ware_PY LIKE @key OR w.Ware_Bar_Code LIKE @key)";
            parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
        }
        if (enabled.HasValue)
        {
            where += " AND ISNULL(w.BS_Is_Enable, 1) = @enabled";
            parameters.Add(SqlSession.P("@enabled", enabled.Value ? 1 : 0));
        }

        var items = db.Query<ConsumeWareRow>(@"
SELECT w.Ware_ID AS wareId, w.Ware_No AS wareNo, w.Ware_Name AS wareName, w.Ware_Type AS wareType,
       t.Type_Name AS typeName, w.Ware_Price AS warePrice, w.Ware_Discount AS wareDiscount, w.Ware_Unit AS wareUnit,
       w.Ware_PY AS warePy, w.Ware_Bar_Code AS barCode, w.Remark AS remark, ISNULL(w.BS_Is_Enable, 1) AS enabled
  FROM dbo.XF_WareInfo w
  LEFT JOIN dbo.XF_WareType t ON t.Type_No = w.Ware_Type"
            + where + " ORDER BY w.Ware_No", parameters.ToArray());

        var barcodeDup = items.Where(item => !string.IsNullOrWhiteSpace(item.barCode))
            .GroupBy(item => item.barCode!)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        var rows = new List<string[]>();
        if (system == "XF")
        {
            var hasDup = barcodeDup.Count > 0;
            rows.Add(hasDup
                ? new[] { "编号", "名称", "类别编号", "类别名称", "单价", "折扣", "单位", "条码", "条码重复", "拼音码", "状态", "备注" }
                : new[] { "编号", "名称", "类别编号", "类别名称", "单价", "折扣", "单位", "条码", "拼音码", "状态", "备注" });
            foreach (var item in items)
            {
                var baseRow = new List<string>
                {
                    item.wareNo ?? string.Empty,
                    item.wareName ?? string.Empty,
                    item.wareType ?? string.Empty,
                    item.typeName ?? string.Empty,
                    item.warePrice.ToString("0.00", CultureInfo.InvariantCulture),
                    item.wareDiscount.ToString(CultureInfo.InvariantCulture),
                    item.wareUnit ?? string.Empty,
                    item.barCode ?? string.Empty,
                };
                if (hasDup) baseRow.Add(barcodeDup.Contains(item.barCode ?? string.Empty) ? "是" : string.Empty);
                baseRow.Add(item.warePy ?? string.Empty);
                baseRow.Add(item.enabled ? "启用" : "停用");
                baseRow.Add(item.remark ?? string.Empty);
                rows.Add(baseRow.ToArray());
            }
        }
        else
        {
            rows.Add(new[] { "编号", "名称", "类别编号", "类别名称", "单价", "折扣", "单位", "拼音码", "状态", "备注" });
            rows.AddRange(items.Select(item => new[]
            {
                item.wareNo ?? string.Empty,
                item.wareName ?? string.Empty,
                item.wareType ?? string.Empty,
                item.typeName ?? string.Empty,
                item.warePrice.ToString("0.00", CultureInfo.InvariantCulture),
                item.wareDiscount.ToString(CultureInfo.InvariantCulture),
                item.wareUnit ?? string.Empty,
                item.warePy ?? string.Empty,
                item.enabled ? "启用" : "停用",
                item.remark ?? string.Empty,
            }));
        }

        var bytes = CardXlsx.Build(system == "XF" ? "商品档案" : "菜谱信息", rows);
        _audit.Log(HttpContext, Prefix(system), "export", "ware", system, null, new { count = items.Count });
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            (system == "XF" ? "商品档案" : "菜谱信息") + $"_{DateTime.Now:yyyyMMddHHmmss}.xlsx");
    }

    /* ---------------- 内部实现 ---------------- */

    private static ConsumeWareRow? LoadWare(SqlSession db, int wareId, string system)
    {
        return db.QuerySingle<ConsumeWareRow>(@"
SELECT w.Ware_ID AS wareId, w.System_No AS systemNo, w.Ware_No AS wareNo, w.Ware_Name AS wareName,
       w.Ware_Price AS warePrice, w.Ware_Discount AS wareDiscount, w.Ware_Unit AS wareUnit,
       w.Ware_Type AS wareType, t.Type_Name AS typeName, w.Ware_PY AS warePy, w.Ware_Bar_Code AS barCode,
       w.Remark AS remark, ISNULL(w.BS_Is_Enable, 1) AS enabled, ISNULL(w.BS_Sort_No, 0) AS sortNo,
       w.BS_Update_Time AS updateTime, w.BS_Photo_Time AS photoTime,
       CASE WHEN DATALENGTH(p.Photo) > 0 THEN 1 ELSE 0 END AS hasPhoto,
       ISNULL(e.Is_Py_Locked, 0) AS pyLocked, e.Alias_Name AS aliasName, e.Pack_Size AS packSize
  FROM dbo.XF_WareInfo w
  LEFT JOIN dbo.XF_WareType t ON t.Type_No = w.Ware_Type
  LEFT JOIN dbo.XF_WareInfoPhoto p ON p.Ware_ID = w.Ware_ID
  LEFT JOIN dbo.BS_WareExt e ON e.Ware_ID = w.Ware_ID AND e.System_No = w.System_No
 WHERE w.Ware_ID = @id AND w.System_No = @sys",
            SqlSession.P("@id", wareId), SqlSession.P("@sys", system));
    }

    private static void SaveExt(SqlSession db, int wareId, string system, ConsumeWareRequest request, string? userNo)
    {
        db.Exec(@"IF EXISTS (SELECT 1 FROM dbo.BS_WareExt WHERE Ware_ID = @id AND System_No = @sys)
    UPDATE dbo.BS_WareExt SET Is_Py_Locked = @locked, Alias_Name = @alias, Pack_Size = @pack, Update_User = @user, Update_Time = GETDATE()
     WHERE Ware_ID = @id AND System_No = @sys
ELSE
    INSERT INTO dbo.BS_WareExt (Ware_ID, System_No, Is_Py_Locked, Alias_Name, Pack_Size, Update_User, Update_Time)
    VALUES (@id, @sys, @locked, @alias, @pack, @user, GETDATE())",
            SqlSession.P("@id", wareId),
            SqlSession.P("@sys", system),
            SqlSession.P("@locked", request.PyLocked ? 1 : 0),
            SqlSession.P("@alias", ConsumeRules.Cut(request.AliasName, 50)),
            SqlSession.P("@pack", request.PackSize),
            SqlSession.P("@user", ConsumeRules.Cut(userNo, 20)));
    }

    /// <summary>单条校验，顺序为“必填 → 格式 → 存在性 → 唯一性”，与文档 4.3 一致。</summary>
    private static IActionResult? Validate(SqlSession? db, ConsumeWareRequest request, string system,
        out ConsumeWarePayload? payload)
    {
        payload = null;
        var wareNo = ConsumeRules.Trim(request.WareNo);
        if (!ConsumeRules.IsValidWareNo(wareNo)) return Api.BadRequest("编号必填，且不超过 20 位，不能包含空格");

        var name = ConsumeRules.TrimName(request.WareName);
        if (name.Length == 0) return Api.BadRequest("名称不能为空");
        if (name.Length > 50) return Api.BadRequest("名称不得超过 50 个字符");

        var typeNo = ConsumeRules.Trim(request.WareType);
        if (typeNo.Length == 0) return Api.BadRequest("请选择类别");

        var price = request.WarePrice ?? 0m;
        if (!ConsumeRules.IsValidMoney(price, 0m, 99999m)) return Api.BadRequest("单价必须在 0 到 99999 之间");

        var discount = request.WareDiscount ?? 100;
        if (discount < 1 || discount > 100) return Api.BadRequest("折扣率必须是 1 到 100 的整数（100 表示不打折）");

        var unit = ConsumeRules.Cut(request.WareUnit, 8);
        var barCode = ConsumeRules.Cut(request.BarCode, 100);
        if (barCode.Length > 0 && !ConsumeRules.IsValidBarCode(barCode))
            return Api.BadRequest("条码只允许数字与字母，且不超过 100 位");

        if (db != null)
        {
            var typeExists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareType WHERE Type_No = @no AND ISNULL(BS_Is_Enable, 1) = 1",
                SqlSession.P("@no", typeNo)) > 0;
            if (!typeExists) return Api.BadRequest($"类别 {typeNo} 不存在或已停用，请重新选择");

            if (unit.Length > 0)
            {
                var unitExists = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_WAREUNIT' AND (Dict_Id = @unit OR Dict_Value = @unit)",
                    SqlSession.P("@unit", unit)) > 0;
                // 字典表未维护时放行，避免历史数据无法保存
                if (!unitExists)
                {
                    var hasDict = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_WAREUNIT'") > 0;
                    if (hasDict) return Api.BadRequest($"单位“{unit}”不在字典 BM_WAREUNIT 中，请先在编码管理中维护");
                }
            }
        }

        payload = new ConsumeWarePayload
        {
            wareNo = wareNo,
            wareName = name,
            wareType = typeNo,
            warePrice = price,
            wareDiscount = (byte)discount,
            wareUnit = unit,
            barCode = barCode,
            remark = ConsumeRules.Cut(request.Remark, 30),
        };
        return null;
    }

    /// <summary>导入校验：一次算出可导入、需更新与错误行，提交时按同一份结果执行。</summary>
    private static ConsumeImportPlan BuildImportPlan(SqlSession db, List<string[]> rows, string system, int maxErrors)
    {
        var plan = new ConsumeImportPlan();
        var hasBarCode = system == "XF";

        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            plan.total++;

            string Cell(int index) => index < row.Length ? ConsumeRules.Trim(row[index]) : string.Empty;
            var wareNo = Cell(0);
            var name = Cell(1);
            var typeNo = Cell(2);
            var priceText = Cell(3);
            var discountText = Cell(4);
            var unit = Cell(5);
            var barCode = hasBarCode ? Cell(6) : string.Empty;
            var remark = hasBarCode ? Cell(7) : Cell(6);
            var enabledText = hasBarCode ? Cell(8) : Cell(7);

            void Fail(string column, string message)
            {
                plan.invalid++;
                if (maxErrors <= 0 || plan.errors.Count < maxErrors)
                    plan.errors.Add(new { row = i + 1, column, message });
                else
                    plan.errorsTruncated = true;
            }

            if (!ConsumeRules.IsValidWareNo(wareNo)) { Fail("编号", "编号必填，且不超过 20 位"); continue; }
            if (name.Length == 0) { Fail("名称", "名称不能为空"); continue; }
            if (name.Length > 50) { Fail("名称", "名称不得超过 50 个字符"); continue; }
            if (typeNo.Length == 0) { Fail("类别编号", "请填写类别编号"); continue; }

            var typeExists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareType WHERE Type_No = @no", SqlSession.P("@no", typeNo)) > 0;
            if (!typeExists) { Fail("类别编号", $"类别 {typeNo} 不存在"); continue; }

            if (!decimal.TryParse(priceText, NumberStyles.Any, CultureInfo.InvariantCulture, out var price) || price < 0m || price > 99999m)
            {
                Fail("单价", "单价必须是 0 到 99999 之间的数字");
                continue;
            }
            var discount = 100;
            if (discountText.Length > 0
                && (!int.TryParse(discountText, NumberStyles.Integer, CultureInfo.InvariantCulture, out discount) || discount < 1 || discount > 100))
            {
                Fail("折扣", "折扣必须是 1 到 100 的整数");
                continue;
            }
            if (barCode.Length > 0 && !ConsumeRules.IsValidBarCode(barCode)) { Fail("条码", "条码只允许数字与字母"); continue; }

            var existing = db.QuerySingle<ConsumeWareRow>(
                "SELECT Ware_ID AS wareId FROM dbo.XF_WareInfo WHERE System_No = @sys AND Ware_No = @no",
                SqlSession.P("@sys", system), SqlSession.P("@no", wareNo));

            plan.valid++;
            if (existing != null) plan.updateCount++; else plan.createCount++;
            plan.rows.Add(new ConsumeImportRow
            {
                wareId = existing?.wareId ?? 0,
                exists = existing != null,
                wareNo = wareNo,
                wareName = name,
                wareType = typeNo,
                warePrice = price,
                wareDiscount = (byte)discount,
                wareUnit = ConsumeRules.Cut(unit, 8),
                barCode = barCode,
                remark = ConsumeRules.Cut(remark, 30),
                enabled = !(enabledText == "否" || enabledText == "0" || enabledText.Equals("false", StringComparison.OrdinalIgnoreCase)),
            });
        }

        return plan;
    }

    private static DateTime? ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTime.TryParse(value.Replace('T', ' '), CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)
            ? result
            : null;
    }

    private static async Task<byte[]> ReadAll(IFormFile file)
    {
        using var stream = new MemoryStream();
        await file.CopyToAsync(stream);
        return stream.ToArray();
    }
}

public class ConsumeWareRow
{
    public int wareId { get; set; }
    public string? systemNo { get; set; }
    public string? wareNo { get; set; }
    public string? wareName { get; set; }
    public decimal warePrice { get; set; }
    public byte wareDiscount { get; set; }
    public string? wareUnit { get; set; }
    public string? wareType { get; set; }
    public string? typeName { get; set; }
    public string? warePy { get; set; }
    public string? barCode { get; set; }
    public string? remark { get; set; }
    public bool enabled { get; set; }
    public int sortNo { get; set; }
    public DateTime? updateTime { get; set; }
    public DateTime? photoTime { get; set; }
    public int hasPhoto { get; set; }
    public bool pyLocked { get; set; }
    public string? aliasName { get; set; }
    public decimal? packSize { get; set; }
    public int dishRefCount { get; set; }
    public List<string>? consumeRefs { get; set; }
}

public class ConsumePhotoBlob
{
    public byte[]? photo { get; set; }
}

public class ConsumeWareRequest
{
    public string? SystemNo { get; set; }
    public string? WareNo { get; set; }
    public string? WareName { get; set; }
    public string? WareType { get; set; }
    public decimal? WarePrice { get; set; }
    public int? WareDiscount { get; set; }
    public string? WareUnit { get; set; }
    public string? BarCode { get; set; }
    public string? Remark { get; set; }
    public int? SortNo { get; set; }
    public bool? Enabled { get; set; }
    public bool PyLocked { get; set; }
    public string? AliasName { get; set; }
    public decimal? PackSize { get; set; }
    public string? UpdateTime { get; set; }
}

public class ConsumeWarePayload
{
    public string wareNo { get; set; } = string.Empty;
    public string wareName { get; set; } = string.Empty;
    public string wareType { get; set; } = string.Empty;
    public decimal warePrice { get; set; }
    public byte wareDiscount { get; set; }
    public string wareUnit { get; set; } = string.Empty;
    public string barCode { get; set; } = string.Empty;
    public string remark { get; set; } = string.Empty;
}

public class ConsumeImportRow
{
    public int wareId { get; set; }
    public bool exists { get; set; }
    public string wareNo { get; set; } = string.Empty;
    public string wareName { get; set; } = string.Empty;
    public string wareType { get; set; } = string.Empty;
    public decimal warePrice { get; set; }
    public byte wareDiscount { get; set; }
    public string wareUnit { get; set; } = string.Empty;
    public string barCode { get; set; } = string.Empty;
    public string remark { get; set; } = string.Empty;
    public bool enabled { get; set; }
}

public class ConsumeImportPlan
{
    public int total { get; set; }
    public int valid { get; set; }
    public int invalid { get; set; }
    public int createCount { get; set; }
    public int updateCount { get; set; }
    public bool errorsTruncated { get; set; }
    public List<object> errors { get; } = new();
    public List<ConsumeImportRow> rows { get; } = new();
}

public class ConsumeBatchPriceRequest
{
    public string? SystemNo { get; set; }
    public List<int>? WareIds { get; set; }
    /// <summary>percent = 按比例（5 表示 +5%），amount = 统一金额</summary>
    public string? Mode { get; set; }
    public decimal? Value { get; set; }
    public bool Preview { get; set; }
}
