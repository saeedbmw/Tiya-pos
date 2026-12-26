using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record ReportSummary(long SalesCount, long GrossSales, long Discounts, long Returns,
    long NetSales, long Cash, long Card, long Credit, long EstimatedCost, long EstimatedGrossProfit,
    long Expenses, long EstimatedNetProfit, long InventoryValue, long CustomerDebt, long SupplierDebt);
public sealed record RankedProduct(string Name, string Variant, long Quantity, long NetRevenue);
public sealed record LowStockItem(string Name, string Size, string Color, int Stock, int Minimum);
public sealed record ExpenseRow(long Id, string Category, long Amount, string PaymentMethod, string Description, DateTime CreatedAt);
public sealed record RecoveredInvoiceReportRow(string InvoiceNumber, long TotalToman, string Tag, string SourceType, string SourceId, string ActorUsername, string ActorRole, string Reason, DateTime RecoveredAt);

public sealed class ReportsService(PosDatabase database)
{
    public ReportSummary GetSummary(DateOnly from, DateOnly to, UserSession actor)
    {
        RequireManager(actor);
        if (to < from) throw new ArgumentException("تاریخ پایان نمی‌تواند قبل از تاریخ شروع باشد.");
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
        WITH period_sales AS (
          SELECT s.id,s.subtotal_toman,s.discount_toman,s.total_toman
          FROM sales s WHERE date(s.created_at)>=date($from) AND date(s.created_at)<date($to,'+1 day')
        ), period_returns AS (
          SELECT r.id,r.returned_value_toman FROM sales_returns r
          WHERE date(r.created_at)>=date($from) AND date(r.created_at)<date($to,'+1 day')
        ), cost_rows AS (
          SELECT sl.quantity-COALESCE((SELECT SUM(rl.quantity) FROM sales_return_lines rl
            JOIN sales_returns rr ON rr.id=rl.return_id WHERE rl.original_sale_line_id=sl.id
            AND date(rr.created_at)>=date($from) AND date(rr.created_at)<date($to,'+1 day')),0) AS net_qty,
            COALESCE(v.purchase_price_toman,0) AS unit_cost
          FROM sale_lines sl JOIN sales s ON s.id=sl.sale_id
          JOIN variants v ON v.id=sl.variant_id
          WHERE date(s.created_at)>=date($from) AND date(s.created_at)<date($to,'+1 day')
        )
        SELECT
          (SELECT COUNT(*) FROM period_sales),
          COALESCE((SELECT SUM(subtotal_toman) FROM period_sales),0),
          COALESCE((SELECT SUM(discount_toman) FROM period_sales),0),
          COALESCE((SELECT SUM(returned_value_toman) FROM period_returns),0),
          COALESCE((SELECT SUM(total_toman) FROM period_sales),0)-COALESCE((SELECT SUM(returned_value_toman) FROM period_returns),0),
          COALESCE((SELECT SUM(p.amount_toman) FROM sale_payments p JOIN period_sales s ON s.id=p.sale_id WHERE p.method='نقدی'),0),
          COALESCE((SELECT SUM(p.amount_toman) FROM sale_payments p JOIN period_sales s ON s.id=p.sale_id WHERE p.method='کارتخوان'),0),
          COALESCE((SELECT SUM(p.amount_toman) FROM sale_payments p JOIN period_sales s ON s.id=p.sale_id WHERE p.method='نسیه'),0),
          COALESCE((SELECT SUM(CASE WHEN net_qty>0 THEN net_qty*unit_cost ELSE 0 END) FROM cost_rows),0),
          COALESCE((SELECT SUM(CASE WHEN net_qty>0 THEN net_qty*(unit_cost*-1) ELSE 0 END) FROM cost_rows),0),
          COALESCE((SELECT SUM(amount_toman) FROM expenses WHERE date(created_at)>=date($from) AND date(created_at)<date($to,'+1 day')),0),
          0,
          COALESCE((SELECT SUM(stock_quantity*COALESCE(purchase_price_toman,0)) FROM variants WHERE is_active=1),0),
          COALESCE((SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger),0),
          COALESCE((SELECT SUM(CASE WHEN entry_type='purchase' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM supplier_ledger),0)
        """;
        cmd.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd"));
        using var r = cmd.ExecuteReader(); r.Read();
        var salesCount=r.GetInt64(0); var gross=r.GetInt64(1); var discounts=r.GetInt64(2); var returns=r.GetInt64(3);
        var net=r.GetInt64(4); var cash=r.GetInt64(5); var card=r.GetInt64(6); var credit=r.GetInt64(7);
        var cost=r.GetInt64(8); var expenses=r.GetInt64(10);
        var estimatedGross=net-cost; var estimatedNet=estimatedGross-expenses;
        return new ReportSummary(salesCount,gross,discounts,returns,net,cash,card,credit,cost,estimatedGross,expenses,estimatedNet,
            r.GetInt64(12),r.GetInt64(13),r.GetInt64(14));
    }

    public IReadOnlyList<RankedProduct> GetTopProducts(DateOnly from, DateOnly to, UserSession actor, int limit=10)
    {
        RequireManager(actor); using var db=database.OpenConnection(); using var cmd=db.CreateCommand();
        cmd.CommandText="""
        SELECT sl.product_name_snapshot,COALESCE(sl.color_snapshot,'') || ' / ' || COALESCE(sl.size_snapshot,''),
          SUM(sl.quantity-COALESCE((SELECT SUM(rl.quantity) FROM sales_return_lines rl JOIN sales_returns rr ON rr.id=rl.return_id WHERE rl.original_sale_line_id=sl.id AND date((SELECT created_at FROM sales_returns WHERE id=rl.return_id))>=date($from) AND date((SELECT created_at FROM sales_returns WHERE id=rl.return_id))<date($to,'+1 day')),0)),
          SUM(sl.line_total_toman-COALESCE((SELECT SUM(rl.quantity*rl.unit_value_toman) FROM sales_return_lines rl WHERE rl.original_sale_line_id=sl.id AND date((SELECT created_at FROM sales_returns WHERE id=rl.return_id))>=date($from) AND date((SELECT created_at FROM sales_returns WHERE id=rl.return_id))<date($to,'+1 day')),0))
        FROM sale_lines sl JOIN sales s ON s.id=sl.sale_id
        WHERE date(s.created_at)>=date($from) AND date(s.created_at)<date($to,'+1 day')
        GROUP BY sl.variant_id,sl.product_name_snapshot,sl.color_snapshot,sl.size_snapshot
        ORDER BY 3 DESC,4 DESC LIMIT $limit
        """;
        cmd.Parameters.AddWithValue("$from",from.ToString("yyyy-MM-dd"));cmd.Parameters.AddWithValue("$to",to.ToString("yyyy-MM-dd"));cmd.Parameters.AddWithValue("$limit",Math.Clamp(limit,1,100));
        using var r=cmd.ExecuteReader();var rows=new List<RankedProduct>();while(r.Read())rows.Add(new(r.GetString(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3)));return rows;
    }

    public IReadOnlyList<RecoveredInvoiceReportRow> GetRecoveredInvoices(DateOnly from, DateOnly to, UserSession actor)
    {
        RequireManager(actor);
        if (to < from) throw new ArgumentException("تاریخ پایان نمی‌تواند قبل از تاریخ شروع باشد.");
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT s.invoice_number,s.total_toman,a.tag,a.source_type,a.source_id,
                   a.actor_username,a.actor_role,a.reason,a.recovered_at
            FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id
            WHERE date(a.recovered_at)>=date($from) AND date(a.recovered_at)<date($to,'+1 day')
            ORDER BY a.recovered_at DESC,a.sale_id DESC LIMIT 2000
            """;
        cmd.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd"));
        using var reader = cmd.ExecuteReader(); var rows = new List<RecoveredInvoiceReportRow>();
        while (reader.Read())
        {
            if (!DateTime.TryParse(reader.GetString(8), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var recoveredAt))
                throw new System.IO.InvalidDataException("زمان ثبت بازیابی نامعتبر است؛ سوابق را حذف یا اصلاح نکنید.");
            rows.Add(new RecoveredInvoiceReportRow(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), recoveredAt));
        }
        return rows;
    }

    public IReadOnlyList<LowStockItem> GetLowStock(UserSession actor)
    {
        RequireManager(actor);
        var threshold = new StoreSettingsService(database).Load().LowStockThreshold;
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT p.name,COALESCE(v.size,''),COALESCE(v.color,''),v.stock_quantity,MAX(v.min_stock_quantity,$threshold) FROM variants v JOIN products p ON p.id=v.product_id WHERE v.is_active=1 AND v.stock_quantity<=MAX(v.min_stock_quantity,$threshold) ORDER BY v.stock_quantity,p.name LIMIT 200";
        cmd.Parameters.AddWithValue("$threshold", threshold);
        using var r=cmd.ExecuteReader();var rows=new List<LowStockItem>();while(r.Read())rows.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetInt32(3),r.GetInt32(4)));return rows;
    }

    public IReadOnlyList<ExpenseRow> GetExpenses(DateOnly from,DateOnly to,UserSession actor)
    {
        RequireManager(actor);using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT id,category,amount_toman,payment_method,description,created_at FROM expenses WHERE date(created_at)>=date($f) AND date(created_at)<date($t,'+1 day') ORDER BY id DESC LIMIT 500";
        cmd.Parameters.AddWithValue("$f",from.ToString("yyyy-MM-dd"));cmd.Parameters.AddWithValue("$t",to.ToString("yyyy-MM-dd"));
        using var r=cmd.ExecuteReader();var rows=new List<ExpenseRow>();while(r.Read())rows.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetString(3),r.IsDBNull(4)?"":r.GetString(4),DateTime.TryParse(r.GetString(5),out var d)?d:DateTime.MinValue));return rows;
    }

    public void AddExpense(UserSession actor,string category,long amount,string paymentMethod,string description)
    {
        RequireManager(actor);if(string.IsNullOrWhiteSpace(category)||amount<=0)throw new InvalidOperationException("دسته‌بندی و مبلغ معتبر الزامی است.");
        if(paymentMethod is not ("نقدی" or "کارتخوان" or "کارت‌به‌کارت" or "چک"))throw new InvalidOperationException("روش پرداخت هزینه معتبر نیست.");
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        long expenseId;
        using(var cmd=db.CreateCommand()){cmd.Transaction=tx;cmd.CommandText="INSERT INTO expenses(category,amount_toman,payment_method,description,created_by) VALUES($c,$a,$m,$d,$u); SELECT last_insert_rowid();";cmd.Parameters.AddWithValue("$c",category.Trim());cmd.Parameters.AddWithValue("$a",amount);cmd.Parameters.AddWithValue("$m",paymentMethod);cmd.Parameters.AddWithValue("$d",(object?)description??DBNull.Value);cmd.Parameters.AddWithValue("$u",actor.Username);expenseId = Convert.ToInt64(cmd.ExecuteScalar());}
        using(var log=db.CreateCommand()){log.Transaction=tx;log.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($u,'expense.created','expense',$id,$d)";log.Parameters.AddWithValue("$u",actor.Username);log.Parameters.AddWithValue("$id",expenseId.ToString());log.Parameters.AddWithValue("$d",System.Text.Json.JsonSerializer.Serialize(new{category,amount,paymentMethod,description}));log.ExecuteNonQuery();}tx.Commit();
    }

    private static void RequireManager(UserSession actor){if(!actor.IsManager)throw new UnauthorizedAccessException("گزارش‌ها و اطلاعات مالی فقط برای مدیر مجاز است.");}
}
