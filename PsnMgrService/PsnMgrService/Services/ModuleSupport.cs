using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using PsnMgrService.Models;

namespace PsnMgrService.Services;

/// <summary>
/// 业务模块开关服务。缓存键为“模块版本”，保存开关时版本自增后自然失效，
/// 与 PermissionService 的版本缓存模式保持一致。
/// </summary>
public class ModuleService
{
    public const string VersionKey = "Module.Version";

    /// <summary>脚本未执行或读取异常时的兜底清单：全部启用，避免把用户锁在系统外。</summary>
    private static readonly string[] FallbackKeys =
    {
        "card", "consume", "attendance", "access", "meal", "visitor", "utility", "report", "system",
    };

    private readonly AppDbContext _context;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ModuleService> _logger;

    public ModuleService(AppDbContext context, IMemoryCache cache, ILogger<ModuleService> logger)
    {
        _context = context;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>管理页列表：按 Sort_No 排序的全部模块。</summary>
    public async Task<List<BS_Module>> GetModulesAsync()
    {
        try
        {
            return await _context.BS_Modules.AsNoTracking()
                .OrderBy(m => m.Sort_No)
                .ThenBy(m => m.Module_Key)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取 BS_Module 失败，按全部启用处理");
            return FallbackKeys.Select((key, index) => new BS_Module
            {
                Module_Key = key,
                Module_Name = key,
                Enabled = true,
                Is_Core = key is "card" or "system",
                Sort_No = (index + 1) * 10,
                Update_Time = DateTime.Now,
            }).ToList();
        }
    }

    /// <summary>已启用模块键；供菜单过滤与接口拦截共用。</summary>
    public async Task<string[]> GetEnabledAsync()
    {
        var version = await GetVersionAsync();
        var cacheKey = $"modules:{version}";
        if (_cache.TryGetValue(cacheKey, out string[]? cached) && cached != null) return cached;

        string[] result;
        try
        {
            result = await _context.BS_Modules.AsNoTracking()
                .Where(m => m.Enabled)
                .OrderBy(m => m.Sort_No)
                .Select(m => m.Module_Key)
                .ToArrayAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取 BS_Module 启用清单失败，按全部启用处理");
            result = FallbackKeys;
        }

        _cache.Set(cacheKey, result, TimeSpan.FromMinutes(5));
        return result;
    }

    /// <summary>接口过滤器使用的同步判断；未声明模块的请求一律放行。</summary>
    public bool IsEnabled(string? moduleKey)
    {
        if (string.IsNullOrWhiteSpace(moduleKey)) return true;
        var enabled = GetEnabledAsync().GetAwaiter().GetResult();
        return enabled.Contains(moduleKey, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<int> GetVersionAsync()
    {
        try
        {
            var row = await _context.BS_SysConfigs.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Config_Key == VersionKey);
            if (row == null || !int.TryParse(row.Config_Value, out var version)) return 1;
            return version <= 0 ? 1 : version;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取模块版本失败，按版本 1 处理");
            return 1;
        }
    }

    /// <summary>保存开关后自增版本，使启用清单缓存失效。</summary>
    public async Task<int> BumpVersionAsync()
    {
        var row = await _context.BS_SysConfigs.FirstOrDefaultAsync(c => c.Config_Key == VersionKey);
        if (row == null)
        {
            row = new BS_SysConfig
            {
                Config_Key = VersionKey,
                Config_Value = "2",
                Remark = "模块开关版本",
                Update_Time = DateTime.Now,
            };
            _context.BS_SysConfigs.Add(row);
            return 2;
        }

        if (!int.TryParse(row.Config_Value, out var current) || current <= 0) current = 1;
        current++;
        row.Config_Value = current.ToStringInvariant();
        row.Update_Time = DateTime.Now;
        return current;
    }
}

/// <summary>
/// 模块开关过滤器：声明在控制器或 Action 上，模块停用时返回 40303。
/// 只用于业务模块控制器；登录、模块管理、系统管理等基础链路不得标注。
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequireModuleAttribute : Attribute, IAuthorizationFilter
{
    private readonly string _moduleKey;
    private readonly string? _moduleName;

    public RequireModuleAttribute(string moduleKey, string? moduleName = null)
    {
        _moduleKey = moduleKey;
        _moduleName = moduleName;
    }

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var modules = context.HttpContext.RequestServices.GetRequiredService<ModuleService>();
        if (modules.IsEnabled(_moduleKey)) return;

        var label = string.IsNullOrWhiteSpace(_moduleName) ? _moduleKey : _moduleName;
        context.Result = Api.Fail(403, "40303", $"模块未启用：{label}");
    }
}
