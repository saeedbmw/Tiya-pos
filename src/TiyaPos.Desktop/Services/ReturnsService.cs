using Microsoft.Data.Sqlite;
using TiyaPos.Models;

namespace TiyaPos.Services;

public sealed class ReturnsService(PosDatabase database)
{
    public ReturnableSale? FindSale(string invoiceNumber)
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT s.id,s.invoice_number,COALESCE(s.customer_id,0),COALESCE(c.full_name,''),s.total_toman,s.created_at,
                   EXISTS(SELECT 1 FROM sale_payments sp WHERE sp.sale_id=s.id AND sp.amount_toman>0 AND (sp.method_id='store_credit' OR (sp.method_id IS NULL AND sp.method='نسیه'))),
                   COALESCE((SELECT SUM(CASE WHEN cl.entry_type='debt' THEN cl.amount_toman
                                             WHEN cl.entry_type='payment' THEN -cl.amount_toman
                                             ELSE 0 END)
                             FROM customer_ledger cl WHERE cl.customer_id=s.customer_id),0)
            FROM sales s LEFT JOIN customers c ON c.id=s.customer_id
            WHERE s.invoice_number=$invoice
            """;
        cmd.Parameters.AddWithValue("$invoice", invoiceNumber.Trim());
        using var r = cmd.ExecuteReader();
        return r.Read() ? new ReturnableSale(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetInt64(4), DateTime.TryParse(r.GetString(5), out var dt) ? dt : DateTime.MinValue, r.GetInt32(6) == 1, Math.Max(0, r.GetInt64(7))) : null;
    }

    public IReadOnlyList<ReturnableLine> GetLines(long saleId)
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = """
        SELECT sl.id,sl.variant_id,sl.product_name_snapshot,sl.barcode_snapshot,sl.size_snapshot,sl.color_snapshot,
               sl.quantity,COALESCE((SELECT SUM(rl.quantity) FROM sales_return_lines rl WHERE rl.original_sale_line_id=sl.id),0),
               sl.line_total_toman,s.subtotal_toman,s.total_toman
        FROM sale_lines sl JOIN sales s ON s.id=sl.sale_id WHERE sl.sale_id=$sale ORDER BY sl.id
        """;
        cmd.Parameters.AddWithValue("$sale", saleId); using var r = cmd.ExecuteReader(); var list = new List<ReturnableLine>();
        while (r.Read())
        {
            var sold = r.GetInt32(6); var lineTotal = r.GetInt64(8); var subtotal = r.GetInt64(9); var total = r.GetInt64(10);
            var unitValue = sold <= 0 || subtotal == 0 ? 0 : checked((long)decimal.Floor((decimal)lineTotal * total / subtotal / sold));
            list.Add(new ReturnableLine { SaleLineId=r.GetInt64(0), VariantId=r.GetInt64(1), ProductName=r.GetString(2), Barcode=r.GetString(3), Size=r.IsDBNull(4)?null:r.GetString(4), Color=r.IsDBNull(5)?null:r.GetString(5), SoldQuantity=sold, AlreadyReturned=r.GetInt32(7), UnitValueToman=unitValue });
        }
        return list;
    }

    public IReadOnlyList<ExchangeLine> FindVariants(string query, int quantity)
    {
        if (quantity < 1) return [];
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT v.id,p.name,v.barcode,v.size,v.color,v.sale_price_toman FROM variants v JOIN products p ON p.id=v.product_id WHERE v.is_active=1 AND p.is_active=1 AND v.stock_quantity>0 AND ($q='' OR p.name LIKE $like OR v.barcode LIKE $like OR COALESCE(v.color,'') LIKE $like OR COALESCE(v.size,'') LIKE $like) ORDER BY p.name LIMIT 100";
        cmd.Parameters.AddWithValue("$q", query.Trim()); cmd.Parameters.AddWithValue("$like", $"%{query.Trim()}%"); using var r=cmd.ExecuteReader(); var result=new List<ExchangeLine>();
        while(r.Read()) result.Add(new ExchangeLine(r.GetInt64(0),r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),quantity,r.GetInt64(5)));
        return result;
    }

    public ReturnResult Commit(long saleId, IReadOnlyCollection<(long SaleLineId,int Quantity,bool Restock)> returned,
        IReadOnlyCollection<(long VariantId,int Quantity)> exchange, string settlementMethod, string operationKey, UserSession actor, string? excessMethodId = null, string? excessMethodTitle = null, string? excessReference = null)
    {
        if (saleId <= 0) throw new InvalidOperationException("شناسه فاکتور اصلی معتبر نیست.");
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128)
            throw new InvalidOperationException("شناسه یکتای عملیات مرجوعی الزامی است و نباید بیشتر از ۱۲۸ نویسه باشد.");
        if (actor is null || actor.UserId <= 0 || string.IsNullOrWhiteSpace(actor.Username) || actor.Username.Length > 128)
            throw new InvalidOperationException("نشست کاربر ثبت‌کننده معتبر نیست.");
        if(returned.Count==0) throw new InvalidOperationException("حداقل یک قلم برای مرجوعی انتخاب کنید.");
        if(settlementMethod is not ("نقدی" or "کارت‌به‌کارت" or "تعویض")) throw new InvalidOperationException("روش تسویه مرجوعی معتبر نیست.");
        if(returned.Any(x=>x.SaleLineId <= 0 || x.Quantity<1) || exchange.Any(x=>x.VariantId <= 0 || x.Quantity<1)) throw new InvalidOperationException("شناسه یا تعداد کالا معتبر نیست.");
        if(returned.GroupBy(x=>x.SaleLineId).Any(g=>g.Count()>1)) throw new InvalidOperationException("هر ردیف فاکتور فقط یک‌بار در عملیات مرجوعی انتخاب شود.");
        if(exchange.GroupBy(x=>x.VariantId).Any(g=>g.Count()>1)) throw new InvalidOperationException("تنوع کالای جایگزین تکراری است؛ تعدادها را ادغام کنید.");
        using var db=database.OpenConnection(); using var tx=db.BeginTransaction();
        // Idempotent replay: an identical retry returns the committed result; key reuse with a changed payload is rejected.
        using (var duplicate = db.CreateCommand())
        {
            duplicate.Transaction = tx;
            duplicate.CommandText = "SELECT id,original_sale_id,returned_value_toman,exchange_value_toman,difference_toman,settlement_method FROM sales_returns WHERE operation_key=$key";
            duplicate.Parameters.AddWithValue("$key", operationKey);
            using var prior = duplicate.ExecuteReader();
            if (prior.Read())
            {
                var priorId = prior.GetInt64(0); var priorSale = prior.GetInt64(1);
                var priorReturned = prior.GetInt64(2); var priorExchange = prior.GetInt64(3);
                var priorDifference = prior.GetInt64(4); var priorMethod = prior.GetString(5);
                prior.Close();
                string? priorExcessMethodId = null, priorExcessMethodTitle = null, priorExcessReference = null;
                using (var priorAllocation = db.CreateCommand())
                {
                    priorAllocation.Transaction = tx;
                    priorAllocation.CommandText = "SELECT excess_method_id,excess_method_title,reference FROM return_customer_allocations WHERE return_id=$id";
                    priorAllocation.Parameters.AddWithValue("$id", priorId);
                    using var allocationReader = priorAllocation.ExecuteReader();
                    if (allocationReader.Read())
                    {
                        priorExcessMethodId = allocationReader.IsDBNull(0) ? null : allocationReader.GetString(0);
                        priorExcessMethodTitle = allocationReader.IsDBNull(1) ? null : allocationReader.GetString(1);
                        priorExcessReference = allocationReader.IsDBNull(2) ? null : allocationReader.GetString(2);
                    }
                }
                var oldReturns = new List<(long LineId, int Quantity, bool Restock)>();
                using (var old = db.CreateCommand())
                {
                    old.Transaction = tx; old.CommandText = "SELECT original_sale_line_id,quantity,restocked FROM sales_return_lines WHERE return_id=$id ORDER BY original_sale_line_id";
                    old.Parameters.AddWithValue("$id", priorId); using var reader = old.ExecuteReader();
                    while (reader.Read()) oldReturns.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2) == 1));
                }
                var oldExchange = new List<(long VariantId, int Quantity)>();
                using (var old = db.CreateCommand())
                {
                    old.Transaction = tx; old.CommandText = "SELECT variant_id,quantity FROM sales_exchange_lines WHERE return_id=$id ORDER BY variant_id";
                    old.Parameters.AddWithValue("$id", priorId); using var reader = old.ExecuteReader();
                    while (reader.Read()) oldExchange.Add((reader.GetInt64(0), reader.GetInt32(1)));
                }
                var requestedReturns = returned.Select(x => (x.SaleLineId, x.Quantity, x.Restock)).OrderBy(x => x.SaleLineId).ToArray();
                var requestedExchange = exchange.Select(x => (x.VariantId, x.Quantity)).OrderBy(x => x.VariantId).ToArray();
                if (priorSale != saleId || priorMethod != settlementMethod || priorExcessMethodId != excessMethodId || priorExcessMethodTitle != excessMethodTitle || priorExcessReference != excessReference || !oldReturns.SequenceEqual(requestedReturns) || !oldExchange.SequenceEqual(requestedExchange))
                    throw new InvalidOperationException("شناسه عملیات مرجوعی قبلاً با اطلاعات متفاوت استفاده شده است.");
                long priorDebtApplied = 0, priorExcess = 0;
                using (var priorAmounts = db.CreateCommand())
                {
                    priorAmounts.Transaction = tx;
                    priorAmounts.CommandText = "SELECT debt_applied_toman,excess_amount_toman FROM return_customer_allocations WHERE return_id=$id";
                    priorAmounts.Parameters.AddWithValue("$id", priorId);
                    using var amountsReader = priorAmounts.ExecuteReader();
                    if (amountsReader.Read()) { priorDebtApplied = amountsReader.GetInt64(0); priorExcess = amountsReader.GetInt64(1); }
                }
                tx.Commit();
                return new ReturnResult(priorId, priorReturned, priorExchange, priorDifference,
                    priorDifference > 0 ? "collect" : priorDifference < 0 ? "refund" : "balanced",
                    priorDebtApplied, priorExcess, priorExcessMethodTitle);
            }
        }
        long customerId = 0; bool isCreditInvoice = false;
        using(var saleInfo=db.CreateCommand()) { saleInfo.Transaction=tx; saleInfo.CommandText="SELECT COALESCE(s.customer_id,0),EXISTS(SELECT 1 FROM sale_payments WHERE sale_id=s.id AND amount_toman>0 AND (method_id='store_credit' OR (method_id IS NULL AND method='نسیه'))) FROM sales s WHERE s.id=$id"; saleInfo.Parameters.AddWithValue("$id",saleId); using var reader=saleInfo.ExecuteReader(); if(!reader.Read()) throw new InvalidOperationException("فاکتور اصلی پیدا نشد."); customerId=reader.GetInt64(0); isCreditInvoice=reader.GetInt32(1)==1; }
        long returnedValue=0, exchangeValue=0;
        var lineDetails=new List<(long LineId,long VariantId,int Qty,bool Restock,long Unit)>();
        foreach(var item in returned)
        {
            using var q=db.CreateCommand(); q.Transaction=tx; q.CommandText="SELECT sl.variant_id,sl.quantity,sl.line_total_toman,s.subtotal_toman,s.total_toman FROM sale_lines sl JOIN sales s ON s.id=sl.sale_id WHERE sl.id=$line AND sl.sale_id=$sale"; q.Parameters.AddWithValue("$line",item.SaleLineId); q.Parameters.AddWithValue("$sale",saleId); using var r=q.ExecuteReader();
            if(!r.Read()) throw new InvalidOperationException("ردیف فاکتور اصلی معتبر نیست.");
            var variant=r.GetInt64(0); var sold=r.GetInt32(1); var lineTotal=r.GetInt64(2); var subtotal=r.GetInt64(3); var total=r.GetInt64(4); r.Close();
            using var returnedCount=db.CreateCommand(); returnedCount.Transaction=tx; returnedCount.CommandText="SELECT COALESCE(SUM(quantity),0) FROM sales_return_lines WHERE original_sale_line_id=$line"; returnedCount.Parameters.AddWithValue("$line",item.SaleLineId); var already=Convert.ToInt32(returnedCount.ExecuteScalar());
            if(item.Quantity>sold-already) throw new InvalidOperationException("تعداد مرجوعی از تعداد باقی‌مانده این فاکتور بیشتر است.");
            var unit = subtotal == 0 ? 0 : checked((long)decimal.Floor((decimal)lineTotal * total / subtotal / sold));
            returnedValue=checked(returnedValue+unit*item.Quantity); lineDetails.Add((item.SaleLineId,variant,item.Quantity,item.Restock,unit));
        }
        foreach(var item in exchange)
        {
            using var q=db.CreateCommand(); q.Transaction=tx; q.CommandText="SELECT sale_price_toman,stock_quantity,is_active FROM variants WHERE id=$id"; q.Parameters.AddWithValue("$id",item.VariantId); using var r=q.ExecuteReader();
            if(!r.Read() || r.GetInt32(2)!=1 || r.GetInt32(1)<item.Quantity) throw new InvalidOperationException("موجودی کالای جایگزین کافی نیست.");
            exchangeValue=checked(exchangeValue+r.GetInt64(0)*item.Quantity);
        }
        if(exchange.Count==0 && settlementMethod=="تعویض") throw new InvalidOperationException("برای تسویه از نوع تعویض، کالای جایگزین انتخاب کنید.");
        var difference=exchangeValue-returnedValue; var direction=difference>0?"collect":difference<0?"refund":"balanced";
        ReturnDebtAllocation? debtAllocation = null;
        string? selectedExcessMethod = null;
        if (difference < 0 && customerId > 0 && isCreditInvoice)
        {
            var debtBefore = ReturnCustomerSettlement.GetOutstandingDebt(db, tx, customerId);
            debtAllocation = ReturnDebtAllocation.Calculate(checked(-difference), debtBefore);
            if (debtAllocation.ExcessToman > 0)
            {
                if (string.IsNullOrWhiteSpace(excessMethodId) || string.IsNullOrWhiteSpace(excessMethodTitle))
                    throw new InvalidOperationException("برای مازاد مرجوعی باید روش تسویه را انتخاب کنید.");
                selectedExcessMethod = excessMethodTitle;
            }
        }
        if(settlementMethod=="تعویض" && difference!=0) throw new InvalidOperationException("مابه‌التفاوت وجود دارد؛ برای تسویه آن نقدی یا کارت‌به‌کارت را انتخاب کنید.");
        long returnId;
        using(var head=db.CreateCommand()) { head.Transaction=tx; head.CommandText="INSERT INTO sales_returns(operation_key,original_sale_id,returned_value_toman,exchange_value_toman,difference_toman,settlement_method,note,created_by) VALUES($key,$sale,$ret,$ex,$diff,$method,'مرجوعی/تعویض حضوری',$actor); SELECT last_insert_rowid();"; head.Parameters.AddWithValue("$key",operationKey); head.Parameters.AddWithValue("$sale",saleId); head.Parameters.AddWithValue("$ret",returnedValue); head.Parameters.AddWithValue("$ex",exchangeValue); head.Parameters.AddWithValue("$diff",difference); head.Parameters.AddWithValue("$method",settlementMethod); head.Parameters.AddWithValue("$actor",actor.Username); returnId = Convert.ToInt64(head.ExecuteScalar()); }
        var settlementStatus = "ثبت_دستی";
        if (debtAllocation is not null)
            settlementStatus = ReturnCustomerSettlement.Apply(db, tx, returnId, saleId, customerId, debtAllocation,
                excessMethodId, selectedExcessMethod, excessReference, operationKey, actor);
        
        foreach(var item in lineDetails)
        {
            using var line=db.CreateCommand(); line.Transaction=tx; line.CommandText="INSERT INTO sales_return_lines(return_id,original_sale_line_id,variant_id,quantity,unit_value_toman,restocked) VALUES($ret,$line,$variant,$qty,$unit,$restock)"; line.Parameters.AddWithValue("$ret",returnId); line.Parameters.AddWithValue("$line",item.LineId); line.Parameters.AddWithValue("$variant",item.VariantId); line.Parameters.AddWithValue("$qty",item.Qty); line.Parameters.AddWithValue("$unit",item.Unit); line.Parameters.AddWithValue("$restock",item.Restock?1:0); line.ExecuteNonQuery();
            if(item.Restock) { using var stock=db.CreateCommand(); stock.Transaction=tx; stock.CommandText="UPDATE variants SET stock_quantity=stock_quantity+$qty WHERE id=$id"; stock.Parameters.AddWithValue("$qty",item.Qty); stock.Parameters.AddWithValue("$id",item.VariantId); stock.ExecuteNonQuery(); using var movement=db.CreateCommand(); movement.Transaction=tx; movement.CommandText="INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,reference_id,note) VALUES($id,'return',$qty,'return',$ret,'بازگشت کالای قابل فروش')"; movement.Parameters.AddWithValue("$id",item.VariantId); movement.Parameters.AddWithValue("$qty",item.Qty); movement.Parameters.AddWithValue("$ret",returnId); movement.ExecuteNonQuery(); }
        }
        foreach(var item in exchange)
        {
            using var stock=db.CreateCommand(); stock.Transaction=tx; stock.CommandText="UPDATE variants SET stock_quantity=stock_quantity-$qty WHERE id=$id AND stock_quantity >= $qty"; stock.Parameters.AddWithValue("$qty",item.Quantity); stock.Parameters.AddWithValue("$id",item.VariantId); if(stock.ExecuteNonQuery()!=1) throw new InvalidOperationException("موجودی کالای جایگزین در حین عملیات تغییر کرد؛ دوباره تلاش کنید.");
            using var price=db.CreateCommand(); price.Transaction=tx; price.CommandText="SELECT sale_price_toman FROM variants WHERE id=$id"; price.Parameters.AddWithValue("$id",item.VariantId); var unit=(long)price.ExecuteScalar()!;
            using var ex=db.CreateCommand(); ex.Transaction=tx; ex.CommandText="INSERT INTO sales_exchange_lines(return_id,variant_id,quantity,unit_price_toman) VALUES($ret,$id,$qty,$price)"; ex.Parameters.AddWithValue("$ret",returnId); ex.Parameters.AddWithValue("$id",item.VariantId); ex.Parameters.AddWithValue("$qty",item.Quantity); ex.Parameters.AddWithValue("$price",unit); ex.ExecuteNonQuery();
            using var movement=db.CreateCommand(); movement.Transaction=tx; movement.CommandText="INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,reference_id,note) VALUES($id,'exchange_out',$delta,'return',$ret,'تحویل کالای جایگزین')"; movement.Parameters.AddWithValue("$id",item.VariantId); movement.Parameters.AddWithValue("$delta",-item.Quantity); movement.Parameters.AddWithValue("$ret",returnId); movement.ExecuteNonQuery();
        }
        using(var settle=db.CreateCommand())
        {
            settle.Transaction=tx;
            settle.CommandText="INSERT INTO return_settlements(return_id,direction,method_id,method,amount_toman,status,reference) VALUES($ret,$direction,$methodId,$method,$amount,$status,$reference)";
            settle.Parameters.AddWithValue("$ret",returnId);
            settle.Parameters.AddWithValue("$direction",direction);
            var methodId = debtAllocation is not null && debtAllocation.ExcessToman > 0
                ? excessMethodId
                : settlementMethod == "نقدی" ? "cash" : settlementMethod == "کارت‌به‌کارت" ? "card" : null;
            var methodTitle = debtAllocation is not null && debtAllocation.ExcessToman > 0 ? selectedExcessMethod! : settlementMethod;
            settle.Parameters.AddWithValue("$methodId",(object?)methodId ?? DBNull.Value);
            settle.Parameters.AddWithValue("$method",methodTitle);
            var settledAmount = debtAllocation is null ? Math.Abs(difference) : debtAllocation.ExcessToman;
            settle.Parameters.AddWithValue("$amount",settledAmount);
            settle.Parameters.AddWithValue("$status",settlementStatus);
            settle.Parameters.AddWithValue("$reference",(object?)excessReference ?? DBNull.Value);
            settle.ExecuteNonQuery();
        }
        using(var audit=db.CreateCommand()) { audit.Transaction=tx; audit.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'sale.return_or_exchange','sales_return',$id,$details)"; audit.Parameters.AddWithValue("$actor",actor.Username); audit.Parameters.AddWithValue("$id",returnId.ToString()); audit.Parameters.AddWithValue("$details",System.Text.Json.JsonSerializer.Serialize(new{saleId,returnedValue,exchangeValue,difference,settlementMethod})); audit.ExecuteNonQuery(); }
        tx.Commit(); return new ReturnResult(returnId,returnedValue,exchangeValue,difference,direction,debtAllocation?.DebtAppliedToman ?? 0,debtAllocation?.ExcessToman ?? 0,selectedExcessMethod);
    }
}
