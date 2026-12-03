using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PsnMgrService.Models;
using PsnMgrService.Services;

namespace PsnMgrService.Controllers.SystemAdmin;

/// <summary>
/// 模块启用管理：控制考勤、门禁、消费、订餐、访客等业务域是否在 BS 端可用。
/// 只读写 BS_Module，不修改 CS 的 ST_SubSystem / ST_SubSysRight。
/// </summary>
[Route("api/system/modules")]
[ApiController]
[Authorize]
public class ModulesController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ModuleService _modules;
    private readonly AuditService _audit;

    public ModulesController(AppDbContext context, ModuleService modules, AuditService audit)
    {
        _context = context;
        _modules = modules;
        _audit = audit;
    }

    /// <summary>GET api/system/modules：管理页列表，含版本号与启用清单。</summary>
    [HttpGet]
    [RequirePermission("system:module:view")]
    public async Task<IActionResult> List()
    {
        var items = await _modules.GetModulesAsync();
        var version = await _modules.GetVersionAsync();
        return Api.Ok(new
        {
            version,
            modules = items.Where(m => m.Enabled).Select(m => m.Module_Key).ToArray(),
            items = items.Select(m => new
            {
                moduleKey = m.Module_Key,
                moduleName = m.Module_Name,
                csSystemNo = m.Cs_System_No,
                enabled = m.Enabled,
                isCore = m.Is_Core,
                sortNo = m.Sort_No,
                remark = m.Remark,
                updateUser = m.Update_User,
                updateTime = m.Update_Time == default ? null : m.Update_Time.ToString("yyyy-MM-dd HH:mm:ss"),
            }),
        });
    }

    /// <summary>GET api/system/modules/enabled：任意已登录用户可用，供前端启动与刷新时过滤导航。</summary>
    [HttpGet("enabled")]
    public async Task<IActionResult> Enabled()
    {
        return Api.Ok(new
        {
            version = await _modules.GetVersionAsync(),
            modules = await _modules.GetEnabledAsync(),
        });
    }

    /// <summary>PUT api/system/modules：批量保存开关；核心模块不可关闭，保存后版本自增。</summary>
    [HttpPut]
    [RequirePermission("system:module:update")]
    public async Task<IActionResult> Save([FromBody] ModuleSaveRequest request)
    {
        if (request?.Items == null || request.Items.Count == 0)
        {
            return Api.BadRequest("模块开关不能为空");
        }

        var userNo = User.GetUserNo();
        if (string.IsNullOrWhiteSpace(userNo)) return Api.Unauthorized();

        var rows = await _context.BS_Modules.ToListAsync();
        var lookup = rows.ToDictionary(m => m.Module_Key, StringComparer.OrdinalIgnoreCase);
        var changes = new List<(BS_Module Row, bool Before, bool After)>();

        foreach (var item in request.Items)
        {
            var key = (item.ModuleKey ?? string.Empty).Trim();
            if (key.Length == 0) return Api.BadRequest("模块键不能为空");
            if (!lookup.TryGetValue(key, out var row)) return Api.BadRequest($"未知模块：{key}");
            if (row.Is_Core && !item.Enabled)
            {
                return Api.BadRequest($"核心模块「{row.Module_Name}」不允许关闭");
            }
            if (row.Enabled == item.Enabled) continue;
            changes.Add((row, row.Enabled, item.Enabled));
        }

        if (changes.Count == 0)
        {
            return Api.Ok(new
            {
                version = await _modules.GetVersionAsync(),
                modules = await _modules.GetEnabledAsync(),
            }, "模块状态没有变化");
        }

        var now = DateTime.Now;
        foreach (var change in changes)
        {
            change.Row.Enabled = change.After;
            change.Row.Update_User = userNo.Length > 20 ? userNo[..20] : userNo;
            change.Row.Update_Time = now;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        _audit.Log(
            HttpContext,
            "module",
            "saveModules",
            "module",
            null,
            changes.Select(c => new { moduleKey = c.Row.Module_Key, enabled = c.Before }),
            changes.Select(c => new { moduleKey = c.Row.Module_Key, enabled = c.After }));
        var version = await _modules.BumpVersionAsync();
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        return Api.Ok(new
        {
            version,
            modules = await _modules.GetEnabledAsync(),
        }, "模块开关已保存");
    }
}

public class ModuleSaveRequest
{
    public List<ModuleSaveItem> Items { get; set; } = new();
}

public class ModuleSaveItem
{
    [JsonPropertyName("moduleKey")]
    public string? ModuleKey { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }
}
