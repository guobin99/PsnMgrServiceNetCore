using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace PsnMgrService.Services;

/// <summary>
/// 卡务中心「日志与维护」的门禁支撑。
/// 五个模块（日志/备份/清理/黑名单/结算）与系统管理入口共用同一套接口，
/// 因此门禁放在服务层，两处入口一视同仁：前端提示不作为门禁依据。
/// 错误码沿用文档 40900 段（40911–40922）。
/// </summary>
public static class MaintGate
{
    /// <summary>预演结果的有效期：超时后必须重新预演。</summary>
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(10);

    /// <summary>备份有效期：清理要求 24 小时内有一次成功备份。</summary>
    public const int BackupValidHours = 24;

    /// <summary>结算日必须早于今天的天数（CS uFinancialSettle 的界面约束，不放松）。</summary>
    public const int SettleMinDays = 5;

    private static readonly ConcurrentDictionary<string, PreviewEntry> Previews = new();

    /// <summary>预演凭据：绑定截止日、表集合与总行数，防止「预演 100 行、执行 100 万行」。</summary>
    public sealed class PreviewEntry
    {
        public string Token { get; set; } = "";
        public string CutoffDate { get; set; } = "";
        public string TableKey { get; set; } = "";
        public int TotalRows { get; set; }
        public DateTime ExpireTime { get; set; }
        public string UserNo { get; set; } = "";
    }

    /// <summary>门禁失败：由控制器直接转成对应错误码响应。</summary>
    public sealed class GateFault
    {
        public GateFault(string code, string message, int http = 409)
        {
            Code = code;
            Message = message;
            Http = http;
        }

        public string Code { get; }
        public string Message { get; }
        public int Http { get; }
    }

    /* ---------------- 预演凭据 ---------------- */

    public static PreviewEntry IssuePreview(string cutoffDate, string tableKey, int totalRows, string userNo)
    {
        Purge();
        var entry = new PreviewEntry
        {
            Token = Guid.NewGuid().ToString("N"),
            CutoffDate = cutoffDate,
            TableKey = tableKey,
            TotalRows = totalRows,
            ExpireTime = DateTime.Now.Add(PreviewLifetime),
            UserNo = userNo,
        };
        Previews[entry.Token] = entry;
        return entry;
    }

    /// <summary>校验凭据：不存在/过期/截止日或表集合不符都视为「未预演」，要求重新预演。</summary>
    public static PreviewEntry? MatchPreview(string? token, string cutoffDate, string tableKey)
    {
        Purge();
        if (string.IsNullOrWhiteSpace(token)) return null;
        if (!Previews.TryGetValue(token.Trim(), out var entry)) return null;
        if (entry.ExpireTime < DateTime.Now) return null;
        if (!string.Equals(entry.CutoffDate, cutoffDate, StringComparison.Ordinal)) return null;
        if (!string.Equals(entry.TableKey, tableKey, StringComparison.OrdinalIgnoreCase)) return null;
        return entry;
    }

    private static void Purge()
    {
        if (Previews.IsEmpty) return;
        var now = DateTime.Now;
        foreach (var pair in Previews)
        {
            if (pair.Value.ExpireTime < now) Previews.TryRemove(pair.Key, out _);
        }
    }

    /* ---------------- 环境事实 ---------------- */

    /// <summary>最近结算日：CS 结算后写 ST_SysParam.SETTLEDATE，BS 沿用同一参数作为清理上限。</summary>
    public static DateTime? LatestSettleDate(SqlSession db)
    {
        var value = db.Scalar(
            "SELECT TOP 1 Param_Value FROM dbo.ST_SysParam WHERE UPPER(Param_Code) = 'SETTLEDATE'");
        var text = value?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTime.TryParse(text, out var date) ? date.Date : null;
    }

    /// <summary>BS 侧最近一次结算作业的结算日（BS_MaintJob.Params_Json 里的 settleDate）。</summary>
    public static DateTime? LatestSettleJobDate(SqlSession db)
    {
        var value = db.Scalar(
            @"SELECT TOP 1 Params_Json FROM dbo.BS_MaintJob
               WHERE Job_Type = 'settle' AND Status = 2 ORDER BY Job_ID DESC");
        return ExtractJsonDate(value?.ToString(), "settleDate");
    }

    /// <summary>统一取「清理截止日允许的上限」：CS 参数与 BS 作业两者中较晚的一个。</summary>
    public static DateTime? CleanupCeiling(SqlSession db)
    {
        var cs = LatestSettleDate(db);
        var bs = LatestSettleJobDate(db);
        if (cs == null) return bs;
        if (bs == null) return cs;
        return cs > bs ? cs : bs;
    }

    /// <summary>最近一次成功的备份（含开始时间与文件名）。</summary>
    public static (DateTime? time, string? name) LatestBackup(SqlSession db)
    {
        var row = db.QuerySingleRow(
            @"SELECT TOP 1 Finish_Time, Create_Time, Job_Name FROM dbo.BS_MaintJob
               WHERE Job_Type = 'backup' AND Status = 2
               ORDER BY ISNULL(Finish_Time, Create_Time) DESC");
        if (row == null) return (null, null);
        var time = MaintValue.Date(row, "Finish_Time") ?? MaintValue.Date(row, "Create_Time");
        return (time, MaintValue.Text(row, "Job_Name"));
    }

    /// <summary>数据库当前大小（MB），用于备份空间估算。</summary>
    public static long DatabaseSizeMb(SqlSession db)
    {
        var value = db.Scalar(
            "SELECT SUM(CAST(size AS BIGINT)) * 8 / 1024 FROM sys.database_files WHERE type = 0");
        return value == null ? 0 : Convert.ToInt64(value);
    }

    /// <summary>目标目录所在磁盘剩余空间（字节）。目录不存在时回溯到最近的已存在父目录。</summary>
    public static long FreeDiskBytes(string? path)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                dir = Path.GetDirectoryName(dir);
            }
            if (string.IsNullOrEmpty(dir)) return 0;
            var root = Path.GetPathRoot(dir);
            if (string.IsNullOrEmpty(root)) return 0;
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                if (string.Equals(drive.Name, root, StringComparison.OrdinalIgnoreCase))
                {
                    return drive.AvailableFreeSpace;
                }
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    public static int RunningJobs(SqlSession db)
    {
        return db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");
    }

    /// <summary>备份/清理/结算/归档四类互斥：同一时刻只允许一个作业执行中。</summary>
    public static GateFault? CheckIdle(SqlSession db)
    {
        var running = RunningJobs(db);
        if (running <= 0) return null;
        var current = db.Scalar(
            "SELECT TOP 1 CAST(Job_ID AS VARCHAR(20)) + ' ' + ISNULL(Job_Name, '') FROM dbo.BS_MaintJob WHERE Status = 1 ORDER BY Job_ID");
        return new GateFault("40913", $"有作业正在执行（{current}），请等待完成后再提交");
    }

    /// <summary>清理上限：Maintenance.Cleanup.MaxRows，默认 200 万。</summary>
    public static int CleanupMaxRows(SqlSession db)
    {
        var text = SysConfigStore.Get(db, "Maintenance.Cleanup.MaxRows");
        return int.TryParse(text, out var value) && value > 0 ? value : 2_000_000;
    }

    /* ---------------- 通用门禁 ---------------- */

    /// <summary>备份门禁：路径白名单（40911）→ 磁盘空间（40912）→ 作业互斥（40913）。</summary>
    public static GateFault? CheckBackup(SqlSession db, string dbPath)
    {

        var whitelist = Whitelist(db);
        if (whitelist.Count == 0)
        {
            return new GateFault("40911", "尚未配置备份路径白名单，请先在系统参数 Backup.Path.Whitelist 中配置允许的目录", 400);
        }
        if (dbPath.Length == 0 || !whitelist.Any(prefix => dbPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return new GateFault("40911", "备份路径不在白名单内，请先在系统参数 Backup.Path.Whitelist 中配置允许的目录", 400);
        }

        var busy = CheckIdle(db);
        if (busy != null) return busy;

        // 空间校验：剩余 ≥ 库大小 × 1.5；前端已拦一次，这里复核防止判断过期
        var sizeMb = DatabaseSizeMb(db);
        var needBytes = (long)(sizeMb * 1.5 * 1024 * 1024);
        var freeBytes = FreeDiskBytes(dbPath);
        if (freeBytes > 0 && freeBytes < needBytes)
        {
            return new GateFault("40912",
                $"磁盘空间不足：剩余 {MaintValue.Mb(freeBytes)}，预计需要 {MaintValue.Mb(needBytes)}");
        }
        return null;
    }

    public static List<string> Whitelist(SqlSession db)
    {
        return (SysConfigStore.Get(db, "Backup.Path.Whitelist") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();
    }

    /// <summary>清理门禁：预演（40914）→ 上限（40915）→ 备份（40916）→ CS 退出（40917）。</summary>
    public static GateFault? CheckCleanup(SqlSession db, DateTime cutoff, string tableKey, string? previewToken,
        bool backupDone, bool csExited)
    {
        var ceiling = CleanupCeiling(db);
        if (ceiling == null)
        {
            return new GateFault("40918", "尚无结算记录，无法确定可清理范围，请先完成财务结算", 400);
        }
        if (cutoff.Date > ceiling.Value.Date)
        {
            return new GateFault("40918",
                $"截止日期 {cutoff:yyyy-MM-dd} 晚于最近结算日 {ceiling:yyyy-MM-dd}，会删除未结算数据", 400);
        }

        var preview = MatchPreview(previewToken, cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), tableKey);
        if (preview == null)
        {
            return new GateFault("40914", "未完成预演或预演已过期，请先重新预演查看影响行数", 400);
        }

        var maxRows = CleanupMaxRows(db);
        if (preview.TotalRows > maxRows)
        {
            return new GateFault("40915",
                $"预演影响 {preview.TotalRows:N0} 行，超过上限 {maxRows:N0} 行，请缩小截止日期或分批执行", 400);
        }

        if (!backupDone)
        {
            return new GateFault("40916", "执行清理前必须完成数据库备份", 400);
        }
        var (backupTime, backupName) = LatestBackup(db);
        if (backupTime == null)
        {
            return new GateFault("40916", "未找到成功的备份记录，请先在「数据备份」页执行一次备份", 400);
        }
        if (backupTime.Value < DateTime.Now.AddHours(-BackupValidHours))
        {
            return new GateFault("40916",
                $"最近备份为 {backupTime:yyyy-MM-dd HH:mm}（{backupName}），已超过 {BackupValidHours} 小时，请重新备份", 400);
        }

        if (!csExited)
        {
            return new GateFault("40917", "请确认 CS 客户端已全部退出后再执行清理", 400);
        }
        return null;
    }

    /// <summary>结算门禁：5 天规则（40918）→ 未重复结算（40919）→ 作业互斥（40913）→ 确认码（40920）。</summary>
    public static GateFault? CheckSettle(SqlSession db, DateTime settleDate, string? confirmCode)
    {
        if (settleDate.Date > DateTime.Today.AddDays(-SettleMinDays))
        {
            var earliest = DateTime.Today.AddDays(-SettleMinDays);
            return new GateFault("40918",
                $"结算日必须早于 {earliest:yyyy-MM-dd}（今天往前 {SettleMinDays} 天），以便财务核对流水", 400);
        }

        if (SettleAlreadyDone(db, settleDate))
        {
            return new GateFault("40919", $"结算日 {settleDate:yyyy-MM-dd} 已结算过，不能重复结算（会二次累加）", 400);
        }

        var busy = CheckIdle(db);
        if (busy != null) return busy;

        var expect = settleDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (!string.Equals((confirmCode ?? "").Trim(), expect, StringComparison.Ordinal))
        {
            return new GateFault("40920", $"确认码不正确，请输入结算日 {expect}", 400);
        }
        return null;
    }

    /// <summary>同一结算日是否已结算：BS 作业记录 + 结算日参数双检。</summary>
    public static bool SettleAlreadyDone(SqlSession db, DateTime settleDate)
    {
        var text = settleDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var done = db.ScalarInt(
            @"SELECT COUNT(1) FROM dbo.BS_MaintJob
               WHERE Job_Type = 'settle' AND Status = 2 AND Params_Json LIKE @like",
            SqlSession.P("@like", "%" + text + "%"));
        if (done > 0) return true;
        var last = LatestSettleDate(db);
        return last != null && last.Value.Date == settleDate.Date;
    }

    /* ---------------- 辅助 ---------------- */

    internal static DateTime? ExtractJsonDate(string? json, string key)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase)) continue;
                if (property.Value.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                return DateTime.TryParse(property.Value.GetString(), out var date) ? date.Date : null;
            }
        }
        catch
        {
            // 参数体非合法 JSON 时按「未结算」处理，交给 40919 之外的校验兜底
        }
        return null;
    }
}

/// <summary>动态行/字典取值与格式化小工具（与报表模块的取值风格保持一致，避免两处口径不同）。</summary>
public static class MaintValue
{
    public static string? Text(Dictionary<string, object?> row, string key)
    {
        foreach (var pair in row)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value == null || pair.Value == DBNull.Value ? null : pair.Value.ToString();
            }
        }
        return null;
    }

    public static DateTime? Date(Dictionary<string, object?> row, string key)
    {
        foreach (var pair in row)
        {
            if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            if (pair.Value == null || pair.Value == DBNull.Value) return null;
            return Convert.ToDateTime(pair.Value);
        }
        return null;
    }

    public static decimal Money(object? value)
    {
        if (value == null || value == DBNull.Value) return 0m;
        return decimal.TryParse(value.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var money) ? money : 0m;
    }

    public static int Int(object? value)
    {
        if (value == null || value == DBNull.Value) return 0;
        return int.TryParse(value.ToString(), out var number) ? number : 0;
    }

    public static string Mb(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        var mb = bytes / 1024d / 1024d;
        return mb >= 1024 ? $"{mb / 1024:F1} GB" : $"{mb:F0} MB";
    }

    public static string Truncate(string? value, int max)
    {
        if (value == null) return "";
        return value.Length <= max ? value : value[..max];
    }
}
