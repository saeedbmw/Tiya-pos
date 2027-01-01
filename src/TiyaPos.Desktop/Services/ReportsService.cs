using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record ReportSummary(long SalesCount, long GrossSales, long Discounts,
    long NetSales, long Cash, long Card, long Credit, long ProviderCredit,
    long EstimatedCost, long EstimatedGrossProfit, long Expenses, long EstimatedNetProfit,
    long InventoryValue, long CustomerDebt, long SupplierDebt);
public sealed record PaymentBreakdownRow(string MethodId, string MethodGroup, string Title, long Amount);
public sealed record CardTransferSaleRow(string InvoiceNumber, string CreatedAt, string Seller, long AmountToman, string Status);
public sealed record RankedProduct(string Name, string Variant, long Quantity, long NetRevenue);
public sealed record LowStockItem(string Name, string Size, string Color, int Stock, int Minimum);
public sealed record ExpenseRow(long Id, string Category, long Amount, string PaymentMethod, string Description, DateTime CreatedAt);

public sealed class ReportsService(PosDatabase database)
{
    public ReportSummary GetSummary(DateOnly from, DateOnly to, UserSession actor)
    {
        if (to < from) throw new ArgumentException("تاریخ پایان نمی‌تواند قبل از تاریخ شروع باشد.");
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        RequireManager(db, tx, actor);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
        WITH period_sales AS (
          SELECT s.id,s.subtotal_toman,s.discount_toman,s.total_toman
          FROM sales s WHERE s.cancelled_at IS NULL AND date(s.created_at)>=date($from) AND date(s.created_at)<date($to,'+1 day')
        ), payment_rows AS (
          SELECT p.amount_toman,
            COALESCE(pm.method_group, CASE p.method
              WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
              WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END) AS method_group
          FROM sale_payments p
          JOIN period_sales s ON s.id=p.sale_id
          LEFT JOIN payment_methods pm ON pm.method_id=p.method_id
        ), cost_rows AS (
          SELECT sl.quantity AS net_qty,COALESCE(v.purchase_price_toman,0) AS unit_cost
          FROM sale_lines sl JOIN sales s ON s.id=sl.sale_id
          JOIN variants v ON v.id=sl.variant_id
          WHERE s.cancelled_at IS NULL AND date(s.created_at)>=date($from) AND date(s.created_at)<date($to,'+1 day')
        )
        SELECT
          (SELECT COUNT(*) FROM period_sales),
          COALESCE((SELECT SUM(subtotal_toman) FROM period_sales),0),
          COALESCE((SELECT SUM(discount_toman) FROM period_sales),0),
          COALESCE((SELECT SUM(total_toman) FROM period_sales),0),
          COALESCE((SELECT SUM(amount_toman) FROM payment_rows WHERE method_group='cash'),0),
          COALESCE((SELECT SUM(amount_toman) FROM payment_rows WHERE method_group='card'),0),
          COALESCE((SELECT SUM(amount_toman) FROM payment_rows WHERE method_group='store_credit'),0),
          COALESCE((SELECT SUM(amount_toman) FROM payment_rows WHERE method_group='provider_credit'),0),
          COALESCE((SELECT SUM(net_qty*unit_cost) FROM cost_rows WHERE net_qty>0),0),
          COALESCE((SELECT SUM(amount_toman) FROM expenses WHERE date(created_at)>=date($from) AND date(created_at)<date($to,'+1 day')),0),
          COALESCE((SELECT SUM(stock_quantity*COALESCE(purchase_price_toman,0)) FROM variants WHERE is_active=1),0),
          COALESCE((SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger),0),
          COALESCE((SELECT SUM(CASE WHEN entry_type='purchase' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM supplier_ledger),0),
          (SELECT COUNT(*) FROM cost_rows WHERE net_qty>0 AND unit_cost>0 AND net_qty>9223372036854775807/unit_cost),
          (SELECT COUNT(*) FROM variants WHERE is_active=1 AND stock_quantity>0 AND purchase_price_toman>0 AND stock_quantity>9223372036854775807/purchase_price_toman)
        """;
        cmd.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        try
        {
            using var r = cmd.ExecuteReader();
            if (!r.Read()) throw new InvalidOperationException("اطلاعات خلاصه گزارش در دسترس نیست.");
            if (r.GetInt64(13)>0 || r.GetInt64(14)>0)
                throw new InvalidOperationException("محاسبه بهای تمام‌شده یا ارزش موجودی از محدوده عددی قابل پشتیبانی بیشتر است.");
            var salesCount=r.GetInt64(0); var gross=r.GetInt64(1); var discounts=r.GetInt64(2);
            var net=r.GetInt64(3); var cash=r.GetInt64(4); var card=r.GetInt64(5);
            var credit=r.GetInt64(6); var providerCredit=r.GetInt64(7);
            var cost=r.GetInt64(8); var expenses=r.GetInt64(9);
            var estimatedGross=checked(net-cost); var estimatedNet=checked(estimatedGross-expenses);
            return new ReportSummary(salesCount,gross,discounts,net,cash,card,credit,providerCredit,cost,estimatedGross,expenses,estimatedNet,
                r.GetInt64(10),r.GetInt64(11),r.GetInt64(12));
        }
        catch (SqliteException ex) when (IsIntegerAggregateOverflow(ex))
        {
            throw new InvalidOperationException("مجموع مبالغ گزارش از محدوده عددی قابل پشتیبانی بیشتر است؛ بازه گزارش را محدودتر کنید.", ex);
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException("محاسبه سود و زیان گزارش از محدوده عددی قابل پشتیبانی بیشتر است.", ex);
        }
    }

    public IReadOnlyList<RankedProduct> GetTopProducts(DateOnly from, DateOnly to, UserSession actor, int limit=10)
    {
        if (to < from) throw new ArgumentException("تاریخ پایان نمی‌تواند قبل از تاریخ شروع باشد.");
        using var db=database.OpenConnection(); using var tx=db.BeginTransaction(); RequireManager(db,tx,actor); using var cmd=db.CreateCommand(); cmd.Transaction=tx;
        cmd.CommandText="""
        SELECT sl.product_name_snapshot,COALESCE(sl.color_snapshot,'') || ' / ' || COALESCE(sl.size_snapshot,''),
          SUM(sl.quantity),SUM(sl.line_total_toman)
        FROM sale_lines sl JOIN sales s ON s.id=sl.sale_id
        WHERE s.cancelled_at IS NULL AND date(s.created_at)>=date($from) AND date(s.created_at)<date($to,'+1 day')
        GROUP BY sl.variant_id,sl.product_name_snapshot,sl.color_snapshot,sl.size_snapshot
        ORDER BY 3 DESC,4 DESC LIMIT $limit
        """;
        cmd.Parameters.AddWithValue("$from",from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));cmd.Parameters.AddWithValue("$to",to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));cmd.Parameters.AddWithValue("$limit",Math.Clamp(limit,1,100));
        try
        {
            using var r=cmd.ExecuteReader();
            var rows=new List<RankedProduct>();
            while(r.Read()) rows.Add(new(r.GetString(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3)));
            return rows;
        }
        catch (SqliteException ex) when (IsIntegerAggregateOverflow(ex))
        {
            throw new InvalidOperationException("مجموع مقادیر محصولات در بازه گزارش از محدوده عددی قابل پشتیبانی بیشتر است؛ بازه گزارش را محدودتر کنید.", ex);
        }
    }

    public IReadOnlyList<PaymentBreakdownRow> GetPaymentBreakdown(DateOnly from, DateOnly to, UserSession actor)
    {
        if (to < from) throw new ArgumentException("تاریخ پایان نمی‌تواند قبل از تاریخ شروع باشد.");
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        RequireManager(db, tx, actor);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COALESCE(p.method_id,'legacy:' || p.method),
              COALESCE(pm.method_group, CASE p.method
                WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END),
              p.method,SUM(p.amount_toman)
            FROM sale_payments p
            JOIN sales s ON s.id=p.sale_id
            LEFT JOIN payment_methods pm ON pm.method_id=p.method_id
            WHERE s.cancelled_at IS NULL AND date(s.created_at)>=date($from) AND date(s.created_at)<date($to,'+1 day')
            GROUP BY COALESCE(p.method_id,'legacy:' || p.method),
              COALESCE(pm.method_group, CASE p.method
                WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END),p.method
            ORDER BY 2,1,3
            """;
        cmd.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        try
        {
            using var reader = cmd.ExecuteReader();
            var rows = new List<PaymentBreakdownRow>();
            while (reader.Read())
                rows.Add(new PaymentBreakdownRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
            return rows;
        }
        catch (SqliteException ex) when (IsIntegerAggregateOverflow(ex))
        {
            throw new InvalidOperationException("مجموع پرداخت‌ها در بازه گزارش از محدوده عددی قابل پشتیبانی بیشتر است؛ بازه گزارش را محدودتر کنید.", ex);
        }
    }

    public IReadOnlyList<CardTransferSaleRow> GetCardTransferSales(DateOnly from, DateOnly to, UserSession actor)
    {
        if (to < from) throw new ArgumentException("تاریخ پایان نمی‌تواند قبل از تاریخ شروع باشد.");
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        RequireManager(db, tx, actor);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT s.invoice_number,s.created_at,s.created_by,p.amount_toman,p.status
            FROM sale_payments p JOIN sales s ON s.id=p.sale_id
            WHERE s.cancelled_at IS NULL AND (p.method_id='card_transfer' OR (p.method_id IS NULL AND p.method='کارت‌به‌کارت'))
              AND date(s.created_at)>=date($from) AND date(s.created_at)<date($to,'+1 day')
            ORDER BY s.created_at DESC,s.id DESC,p.id
            """;
        cmd.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var reader = cmd.ExecuteReader();
        var rows = new List<CardTransferSaleRow>();
        while (reader.Read())
            rows.Add(new CardTransferSaleRow(reader.GetString(0), reader.GetString(1),
                reader.GetString(2), reader.GetInt64(3), reader.GetString(4)));
        return rows;
    }

    public IReadOnlyList<LowStockItem> GetLowStock(UserSession actor)
    {
        using var db=database.OpenConnection();using var tx=db.BeginTransaction(); RequireManager(db,tx,actor);
        var threshold = new StoreSettingsService(database).Load().LowStockThreshold;
        using var cmd=db.CreateCommand(); cmd.Transaction=tx;
        cmd.CommandText="SELECT p.name,COALESCE(v.size,''),COALESCE(v.color,''),v.stock_quantity,MAX(v.min_stock_quantity,$threshold) FROM variants v JOIN products p ON p.id=v.product_id WHERE v.is_active=1 AND v.stock_quantity<=MAX(v.min_stock_quantity,$threshold) ORDER BY v.stock_quantity,p.name LIMIT 200";
        cmd.Parameters.AddWithValue("$threshold", threshold);
        using var r=cmd.ExecuteReader();var rows=new List<LowStockItem>();while(r.Read())rows.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetInt32(3),r.GetInt32(4)));return rows;
    }

    public IReadOnlyList<ExpenseRow> GetExpenses(DateOnly from,DateOnly to,UserSession actor)
    {
        if (to < from) throw new ArgumentException("تاریخ پایان نمی‌تواند قبل از تاریخ شروع باشد.");
        using var db=database.OpenConnection();using var tx=db.BeginTransaction(); RequireManager(db,tx,actor); using var cmd=db.CreateCommand(); cmd.Transaction=tx;
        cmd.CommandText="SELECT id,category,amount_toman,payment_method,description,created_at FROM expenses WHERE date(created_at)>=date($f) AND date(created_at)<date($t,'+1 day') ORDER BY id DESC LIMIT 500";
        cmd.Parameters.AddWithValue("$f",from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));cmd.Parameters.AddWithValue("$t",to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var r=cmd.ExecuteReader();var rows=new List<ExpenseRow>();while(r.Read())rows.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetString(3),r.IsDBNull(4)?"":r.GetString(4),DateTime.TryParse(r.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)?d:DateTime.MinValue));return rows;
    }

    public void AddExpense(UserSession actor,string category,long amount,string paymentMethod,string description)
    {
        if(string.IsNullOrWhiteSpace(category)||amount<=0)throw new InvalidOperationException("دسته‌بندی و مبلغ معتبر الزامی است.");
        if(paymentMethod is not ("نقدی" or "کارتخوان" or "کارت‌به‌کارت" or "چک"))throw new InvalidOperationException("روش پرداخت هزینه معتبر نیست.");
        using var db=database.OpenConnection();using var tx=db.BeginTransaction(); RequireManager(db,tx,actor);
        long expenseId;
        using(var cmd=db.CreateCommand()){cmd.Transaction=tx;cmd.CommandText="INSERT INTO expenses(category,amount_toman,payment_method,description,created_by) VALUES($c,$a,$m,$d,$u); SELECT last_insert_rowid();";cmd.Parameters.AddWithValue("$c",category.Trim());cmd.Parameters.AddWithValue("$a",amount);cmd.Parameters.AddWithValue("$m",paymentMethod);cmd.Parameters.AddWithValue("$d",(object?)description??DBNull.Value);cmd.Parameters.AddWithValue("$u",actor.Username);expenseId = Convert.ToInt64(cmd.ExecuteScalar());}
        using(var log=db.CreateCommand()){log.Transaction=tx;log.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($u,'expense.created','expense',$id,$d)";log.Parameters.AddWithValue("$u",actor.Username);log.Parameters.AddWithValue("$id",expenseId.ToString());log.Parameters.AddWithValue("$d",System.Text.Json.JsonSerializer.Serialize(new{category,amount,paymentMethod,description}));log.ExecuteNonQuery();}tx.Commit();
    }

    private static bool IsIntegerAggregateOverflow(SqliteException exception) =>
        exception.SqliteErrorCode == 1 &&
        exception.Message.Contains("integer overflow", StringComparison.OrdinalIgnoreCase);

    private static void RequireManager(SqliteConnection db, SqliteTransaction tx, UserSession actor)
    {
        if (actor is null || !actor.IsManager || actor.UserId <= 0 || string.IsNullOrWhiteSpace(actor.Username))
            throw new UnauthorizedAccessException("گزارش‌ها و اطلاعات مالی فقط برای مدیر فعال مجاز است.");

        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role='manager' AND is_active=1";
        cmd.Parameters.AddWithValue("$id", actor.UserId);
        cmd.Parameters.AddWithValue("$username", actor.Username);
        if (cmd.ExecuteScalar() is null)
            throw new UnauthorizedAccessException("نشست مدیر معتبر یا فعال نیست.");
    }
}
