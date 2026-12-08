using System.Globalization;
using Microsoft.Data.SqlClient;

namespace PsnMgrService.Services;

/// <summary>
/// 财务结算引擎：按 CS uFinancialSettle 的 9 段口径把流水累加进 ST_PersonAccount，
/// 最后把结算日写回 ST_SysParam(SettleDate)，该日期同时是数据清理的截止日上限。
///
/// 与 CS 的差异（有意为之，写在此处避免后续被当成缺陷）：
/// 1) CS 把「结转历史表 + 删除在线表」放在结算事务内；BS 拆到「数据清理」页，
///    因为清理需要独立预演与四道门禁，混在结算里会让不可逆动作绕过门禁。
/// 2) CS 的 EM 段条件是 System_No = 'SF'（售饭子系统），列名 EM_ConsumeFund 是历史命名，
///    这里沿用 SF，不按列名取 EM。
/// 3) 第 9 段为覆盖写（Account_Balance = ST_Card.Card_Balance），并回传对齐差额供财务判断。
/// </summary>
public static class CardSettleEngine
{
    /// <summary>一段结算的结果：人数、金额合计与说明。</summary>
    public sealed class Segment
    {
        public string code { get; set; } = "";
        public string name { get; set; } = "";
        public string sourceTable { get; set; } = "";
        public string targetColumn { get; set; } = "";
        public int persons { get; set; }
        public decimal amount { get; set; }
        public string? note { get; set; }
    }

    /// <summary>九段定义：段名与来源表，供预演与执行共用，避免两处口径漂移。</summary>
    public sealed class SegmentDef
    {
        public string code { get; set; } = "";
        public string name { get; set; } = "";
        public string table { get; set; } = "";
        public string dateField { get; set; } = "";
        public string amountExpr { get; set; } = "";
        public string target { get; set; } = "";
        public string note { get; set; } = "";
    }

    public static List<SegmentDef> Definitions()
    {
        return new List<SegmentDef>
        {
            new()
            {
                code = "S1", name = "售饭消费", table = "dbo.XF_Consume", dateField = "Consume_Time",
                amountExpr = "Consume_Fund", target = "EM_ConsumeFund",
                note = "System_No = 'SF'；列名 EM_ConsumeFund 为历史命名",
            },
            new()
            {
                code = "S2", name = "其它子系统消费", table = "dbo.XF_Consume", dateField = "Consume_Time",
                amountExpr = "Consume_Fund", target = "XF_ConsumeFund",
                note = "System_No <> 'SF'",
            },
            new()
            {
                code = "S3", name = "充值存款", table = "dbo.ST_SupplyFund", dateField = "Supply_Date",
                amountExpr = "Supply_Fund", target = "Supply_Fund", note = "",
            },
            new()
            {
                code = "S4", name = "个人取款", table = "dbo.ST_TakeFund", dateField = "Take_Date",
                amountExpr = "Take_Fund", target = "Take_Fund", note = "",
            },
            new()
            {
                code = "S5", name = "销户退款", table = "dbo.ST_DeleteCard", dateField = "Del_Date",
                amountExpr = "Back_Fund", target = "Back_Fund",
                note = "同时累加 Back_SmallFund 与 Back_Foregift",
            },
            new()
            {
                code = "S6", name = "补贴发放", table = "dbo.ST_Subsidy", dateField = "Subsidy_Date",
                amountExpr = "Subsidy_Fund", target = "Subsidy_Fund", note = "",
            },
            new()
            {
                code = "S7", name = "换卡补卡工费", table = "dbo.ST_AlterCard", dateField = "Alter_Date",
                amountExpr = "Alter_Fee", target = "AlterCard_Fund", note = "",
            },
            new()
            {
                code = "S8", name = "小金额转账", table = "dbo.ST_TransferAccount", dateField = "Transfer_Date",
                amountExpr = "Transfer_Fund", target = "Transfer_Fund", note = "",
            },
            new()
            {
                code = "S9", name = "账户余额对齐", table = "dbo.ST_Card", dateField = "",
                amountExpr = "Card_Balance", target = "Account_Balance",
                note = "覆盖写，非累加；差额非 0 说明期间存在未纳入的流水类型",
            },
        };
    }

    /// <summary>结算日边界：CS 用「结算日 23:59:59」作为闭区间上限。</summary>
    public static DateTime EndOfDay(DateTime settleDate)
    {
        return settleDate.Date.AddDays(1).AddSeconds(-1);
    }

    /// <summary>
    /// 预演：只统计不写库。返回九段的受影响人数与金额合计，以及账户余额对齐差额。
    /// </summary>
    public static List<Segment> Preview(SqlSession db, DateTime settleDate, out decimal balanceGap, out int missingAccounts)
    {
        var end = EndOfDay(settleDate);
        var defs = Definitions();
        var list = new List<Segment>();

        foreach (var def in defs)
        {
            var segment = new Segment
            {
                code = def.code,
                name = def.name,
                sourceTable = def.table,
                targetColumn = def.target,
                note = def.note,
            };

            if (def.code == "S9")
            {
                var row = db.QuerySingleRow(
                    "SELECT COUNT(1) AS Persons, ISNULL(SUM(Card_Balance), 0) AS Amount FROM dbo.ST_Card WHERE Person_ID > 0");
                segment.persons = MaintValue.Int(row == null ? null : MaintValue.Text(row, "Persons"));
                segment.amount = MaintValue.Money(row == null ? null : MaintValue.Text(row, "Amount"));
            }
            else
            {
                var where = " WHERE [" + def.dateField + "] <= @end";
                if (def.code == "S1") where += " AND System_No = N'SF'";
                else if (def.code == "S2") where += " AND System_No <> N'SF'";

                var sql = $@"SELECT COUNT(DISTINCT Person_ID) AS Persons, ISNULL(SUM({def.amountExpr}), 0) AS Amount
                               FROM {def.table}{where}";
                var row = db.QuerySingleRow(sql, SqlSession.P("@end", end));
                segment.persons = MaintValue.Int(row == null ? null : MaintValue.Text(row, "Persons"));
                segment.amount = MaintValue.Money(row == null ? null : MaintValue.Text(row, "Amount"));
            }
            list.Add(segment);
        }

        // 对齐差额：卡片余额合计 - 已记账余额合计
        var cardSum = MaintValue.Money(db.Scalar("SELECT ISNULL(SUM(Card_Balance), 0) FROM dbo.ST_Card WHERE Person_ID > 0"));
        var accountSum = MaintValue.Money(db.Scalar("SELECT ISNULL(SUM(Account_Balance), 0) FROM dbo.ST_PersonAccount"));
        balanceGap = cardSum - accountSum;

        // 待建档人数：结算前必须先补齐，否则后续 UPDATE 会漏人
        missingAccounts = db.ScalarInt(
            "SELECT COUNT(1) FROM dbo.ST_Person WHERE Person_ID NOT IN (SELECT Person_ID FROM dbo.ST_PersonAccount)");

        return list;
    }

    /// <summary>
    /// 执行结算：单一事务（与 CS 的 BeginTrans/CommitTrans 一致），任一段失败整体回滚。
    /// step 回调用于把每段的行数与金额写入 BS_MaintLog。
    /// </summary>
    public static List<Segment> Execute(SqlSession db, DateTime settleDate, string? deptNos,
        Action<string, int, string> step, out decimal balanceGap, out int missingAccounts, out int createdAccounts)
    {
        var end = EndOfDay(settleDate);
        var defs = Definitions();
        var list = new List<Segment>();
        balanceGap = 0m;
        createdAccounts = 0;

        // 部门范围：为空时结算全部人员；非空时先建 #Scope 收敛
        var scopeDeptNos = (deptNos ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(no => no.Trim())
            .Where(no => no.Length > 0)
            .ToList();
        var scoped = scopeDeptNos.Count > 0;

        missingAccounts = db.ScalarInt(
            "SELECT COUNT(1) FROM dbo.ST_Person WHERE Person_ID NOT IN (SELECT Person_ID FROM dbo.ST_PersonAccount)");

        db.Begin();
        try
        {
            if (scoped)
            {
                db.Exec("CREATE TABLE #Scope (Person_ID INT NOT NULL PRIMARY KEY)");
                foreach (var no in scopeDeptNos)
                {
                    db.Exec(
                        @"INSERT INTO #Scope (Person_ID)
                          SELECT p.Person_ID FROM dbo.ST_Person p
                            JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
                           WHERE d.Dept_No = @no OR d.Dept_No LIKE @like",
                        SqlSession.P("@no", no), SqlSession.P("@like", no + "%"));
                }
                var scopedCount = db.ScalarInt("SELECT COUNT(1) FROM #Scope");
                step("SCOPE", scopedCount, $"部门范围 {string.Join(",", scopeDeptNos)}，涉及 {scopedCount} 人");
            }

            // 第一步：补齐 ST_PersonAccount 缺失人员（CS：Insert ... Select Person_ID From ST_Person Where not in）
            var created = scoped
                ? db.Exec(@"INSERT INTO dbo.ST_PersonAccount (Person_ID)
                            SELECT p.Person_ID FROM dbo.ST_Person p
                             WHERE p.Person_ID NOT IN (SELECT Person_ID FROM dbo.ST_PersonAccount)
                               AND p.Person_ID IN (SELECT Person_ID FROM #Scope)")
                : db.Exec(@"INSERT INTO dbo.ST_PersonAccount (Person_ID)
                            SELECT p.Person_ID FROM dbo.ST_Person p
                             WHERE p.Person_ID NOT IN (SELECT Person_ID FROM dbo.ST_PersonAccount)");
            createdAccounts = created;
            if (created > 0) step("PREPARE", created, $"补齐 ST_PersonAccount {created} 人");

            foreach (var def in defs)
            {
                var segment = new Segment
                {
                    code = def.code,
                    name = def.name,
                    sourceTable = def.table,
                    targetColumn = def.target,
                    note = def.note,
                };

                if (def.code == "S9")
                {
                    var before = db.Scalar("SELECT ISNULL(SUM(Account_Balance), 0) FROM dbo.ST_PersonAccount");
                    var cardSumRow = db.QuerySingleRow(
                        "SELECT COUNT(1) AS Persons, ISNULL(SUM(Card_Balance), 0) AS Amount FROM dbo.ST_Card WHERE Person_ID > 0");
                    segment.persons = MaintValue.Int(cardSumRow == null ? null : MaintValue.Text(cardSumRow, "Persons"));
                    segment.amount = MaintValue.Money(cardSumRow == null ? null : MaintValue.Text(cardSumRow, "Amount"));

                    var affected = db.Exec(
                        @"UPDATE ST_PersonAccount SET Account_Balance = A.Card_Balance
                            FROM (SELECT Person_ID, Card_Balance FROM dbo.ST_Card WHERE Person_ID > 0) A
                           WHERE ST_PersonAccount.Person_ID = A.Person_ID");
                    var after = db.Scalar("SELECT ISNULL(SUM(Account_Balance), 0) FROM dbo.ST_PersonAccount");
                    balanceGap = MaintValue.Money(after) - MaintValue.Money(before);
                    step(def.code, affected, $"{def.name}：更新 {affected} 行，对齐差额 {balanceGap:N2}");
                    list.Add(segment);
                    continue;
                }

                var where = " WHERE [" + def.dateField + "] <= @end";
                if (def.code == "S1") where += " AND System_No = N'SF'";
                else if (def.code == "S2") where += " AND System_No <> N'SF'";
                if (scoped) where += " AND Person_ID IN (SELECT Person_ID FROM #Scope)";

                var statSql = $@"SELECT COUNT(DISTINCT Person_ID) AS Persons, ISNULL(SUM({def.amountExpr}), 0) AS Amount
                                   FROM {def.table}{where}";
                var stat = db.QuerySingleRow(statSql, SqlSession.P("@end", end));
                segment.persons = MaintValue.Int(stat == null ? null : MaintValue.Text(stat, "Persons"));
                segment.amount = MaintValue.Money(stat == null ? null : MaintValue.Text(stat, "Amount"));

                var affectedRows = def.code switch
                {
                    // 销户退款段一次写三列（现金、小账户、押金）
                    "S5" => db.Exec(
                        $@"UPDATE ST_PersonAccount
                              SET Back_Fund = Back_Fund + A.BackFund,
                                  Back_SmallFund = Back_SmallFund + A.BackSmallFund,
                                  Back_Foregift = Back_Foregift + A.BackForegift
                             FROM (SELECT Person_ID, SUM(Back_Fund) AS BackFund,
                                          SUM(Back_SmallFund) AS BackSmallFund,
                                          SUM(Back_Foregift) AS BackForegift
                                     FROM dbo.ST_DeleteCard{where} GROUP BY Person_ID) A
                            WHERE ST_PersonAccount.Person_ID = A.Person_ID", SqlSession.P("@end", end)),
                    _ => db.Exec(
                        $@"UPDATE ST_PersonAccount
                              SET {def.target} = {def.target} + A.Amount
                             FROM (SELECT Person_ID, SUM({def.amountExpr}) AS Amount
                                     FROM {def.table}{where} GROUP BY Person_ID) A
                            WHERE ST_PersonAccount.Person_ID = A.Person_ID", SqlSession.P("@end", end)),
                };

                step(def.code, affectedRows, $"{def.name}：{segment.persons} 人，金额 {segment.amount:N2}");
                list.Add(segment);
            }

            // 结算日固化：CS 写 ST_SysParam 的 SETTLEDATE，BS 沿用同一参数
            var settleText = settleDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_SysParam WHERE UPPER(Param_Code) = 'SETTLEDATE'");
            if (exists > 0)
            {
                db.Exec("UPDATE dbo.ST_SysParam SET Param_Value = @v WHERE UPPER(Param_Code) = 'SETTLEDATE'",
                    SqlSession.P("@v", settleText));
            }
            else
            {
                db.Exec(
                    "INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value) VALUES ('SettleDate', N'财务结算日期', @v)",
                    SqlSession.P("@v", settleText));
            }
            step("SETTLEDATE", 1, $"结算日固化为 {settleText}");

            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        return list;
    }
}
