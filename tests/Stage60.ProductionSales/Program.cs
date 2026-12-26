using Microsoft.Data.Sqlite;
using TiyaPos.Models;
using TiyaPos.Services;

// Payment amount parser: execute the exact production parser without WPF interaction.
void Amount(string? input, bool expectedValid, long expectedValue, string name)
{
    var valid = PaymentAmountParser.TryParse(input, out var value);
    Check(valid == expectedValid && (!valid || value == expectedValue), name);
}
Amount("۱۲۳۴۵", true, 12345, "Persian digits parsed");
Amount("١٢٣٤٥", true, 12345, "Arabic-Indic digits parsed");
Amount("12,345", true, 12345, "Western grouped amount parsed");
Amount("۱۲٬۳۴۵", true, 12345, "Persian grouped amount parsed");
Amount("  ۱۲ ۳۴۵  ", true, 12345, "whitespace ignored");
Amount("", true, 0, "empty amount defaults to zero");
Amount(null, true, 0, "null amount defaults to zero");
Amount("-1", false, 0, "negative amount rejected");
Amount("12.5", false, 0, "decimal amount rejected");
Amount("۱۲x", false, 0, "alphabetic amount rejected");
Amount("9223372036854775808", false, 0, "long overflow rejected");

var folder = Path.Combine(Path.GetTempPath(), "tiya-stage60-" + Guid.NewGuid());
Directory.CreateDirectory(folder);
Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(folder, "test.db"));
var db = new PosDatabase();
db.Initialize();
long Scalar(string sql) { using var c=db.OpenConnection(); using var q=c.CreateCommand(); q.CommandText=sql; return Convert.ToInt64(q.ExecuteScalar()); }
void Exec(string sql) { using var c=db.OpenConnection(); using var q=c.CreateCommand(); q.CommandText=sql; q.ExecuteNonQuery(); }
void Check(bool ok,string name) { if(!ok) throw new Exception("FAIL: "+name); Console.WriteLine("PASS | "+name); }
void Reject(Action a,string name) { try { a(); } catch(InvalidOperationException) { Check(true,name); return; } throw new Exception("FAIL: "+name); }
void RejectType<T>(Action a,string name) where T:Exception { try { a(); } catch(T) { Check(true,name); return; } throw new Exception("FAIL: "+name); }

// Recovery line normalization: duplicate variants must be combined before stock validation.
var normalizedRecoveryLines = SalesRecoveryLinePolicy.Normalize(new[] { (VariantId: 7L, Quantity: 2), (VariantId: 7L, Quantity: 3), (VariantId: 8L, Quantity: 1) });
Check(normalizedRecoveryLines.Count == 2 && normalizedRecoveryLines[0] == (7L, 5) && normalizedRecoveryLines[1] == (8L, 1), "duplicate recovery variants are aggregated");
Reject(() => SalesRecoveryLinePolicy.Normalize(new[] { (VariantId: 0L, Quantity: 1) }), "recovery rejects invalid variant ID");
Reject(() => SalesRecoveryLinePolicy.Normalize(new[] { (VariantId: 7L, Quantity: 0) }), "recovery rejects zero quantity");
Reject(() => SalesRecoveryLinePolicy.Normalize(new[] { (VariantId: 7L, Quantity: -1) }), "recovery rejects negative quantity");
Reject(() => SalesRecoveryLinePolicy.Normalize(new[] { (VariantId: 7L, Quantity: int.MaxValue), (VariantId: 7L, Quantity: 1) }), "recovery rejects aggregate quantity overflow");

// Recovery discount policy: preserve the exact paid invoice amount; fail closed on corrupt values.
Check(SalesRecoveryDiscountPolicy.Restore(250,1000,true)==250,"paid recovery restores exact saved discount");
Check(SalesRecoveryDiscountPolicy.Restore(0,1000,true)==0,"paid recovery accepts zero discount");
Check(SalesRecoveryDiscountPolicy.Restore(1000,1000,true)==1000,"paid recovery accepts discount equal to subtotal");
Reject(()=>SalesRecoveryDiscountPolicy.Restore(-1,1000,true),"paid recovery rejects negative saved discount");
Reject(()=>SalesRecoveryDiscountPolicy.Restore(1001,1000,true),"paid recovery rejects discount above subtotal");
Check(SalesRecoveryDiscountPolicy.Restore(1500,1000,false)==1000,"unpaid recovery clamps excessive discount");
Check(SalesRecoveryDiscountPolicy.Restore(-5,1000,false)==0,"unpaid recovery clamps negative discount to zero");
Reject(()=>SalesRecoveryDiscountPolicy.Restore(0,-1,true),"recovery rejects negative subtotal");
Check(SalesRecoverySnapshotPolicy.MustPreserveWhenCartIsEmpty(true, false, false), "empty cart preserves pending manual reference");
Check(SalesRecoverySnapshotPolicy.MustPreserveWhenCartIsEmpty(false, true, false), "empty cart preserves amount-only partial manual payment marker");
Check(SalesRecoverySnapshotPolicy.MustPreserveWhenCartIsEmpty(false, false, true), "empty cart preserves manual recovery review marker");
Check(!SalesRecoverySnapshotPolicy.MustPreserveWhenCartIsEmpty(false, false, false), "empty cart clears ordinary recovery without manual payment evidence");
Exec("INSERT INTO app_users(username,display_name,role) VALUES('qa','QA','seller'); INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) SELECT id,'qa',0 FROM app_users WHERE username='qa';");
var shift=Scalar("SELECT id FROM shift_sessions WHERE opened_by='qa'");
var id=Scalar("SELECT id FROM variants WHERE barcode='TIYA-DEMO-001'");
var stock=(int)Scalar($"SELECT stock_quantity FROM variants WHERE id={id}");
var line=new CartLine { Variant=new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,stock) };
var service=new SalesService(db);
var card=new[] { new TiyaPos.PaymentAllocation("کارتخوان",100) };
var cash=new[] { new TiyaPos.PaymentAllocation("نقدی",100) };
var wrongAmount=new[] { new TiyaPos.PaymentAllocation("کارتخوان",99) };
Reject(()=>service.CommitSale(new[]{line},0,wrongAmount,"bad-total",null,shift,"qa"),"wrong total rejected");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='bad-total'")==0,"rejection leaves no sale");
Reject(()=>service.CommitSale(new[]{line},0,card,"public-card",null,shift,"qa"),"public card path fails closed");
Reject(()=>service.CommitSale(new[]{line},0,card,"public-card"),"short overload also fails closed");
Reject(()=>service.CommitSale(new[]{line},0,new[]{new TiyaPos.PaymentAllocation("نقدی",50),new TiyaPos.PaymentAllocation("کارتخوان",50)},"public-mixed",null,shift,"qa"),"mixed payment cannot bypass approval");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key IN ('public-card','public-mixed')")==0 && Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==stock,"unverified card attempts leave sales and stock unchanged");
// Reject malformed and overflowing line values before any database write.
var negativePriceLine = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,-1,stock) };
Reject(()=>service.CommitSale(new[]{negativePriceLine},0,new[]{new TiyaPos.PaymentAllocation("نقدی",0)},"negative-price-line",null,shift,"qa"),"negative unit price rejected");
var overflowPriceLine = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,long.MaxValue,stock) };
overflowPriceLine.Quantity = 2;
Reject(()=>service.CommitSale(new[]{overflowPriceLine},0,new[]{new TiyaPos.PaymentAllocation("نقدی",0)},"overflow-line-total",null,shift,"qa"),"overflowing line total rejected");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key IN ('negative-price-line','overflow-line-total')")==0 && Scalar("SELECT stock_quantity FROM variants WHERE id="+id)==stock,"invalid line values leave database unchanged");
var invoice=service.CommitSale(new[]{line},0,cash,"cash-1",null,shift,"qa");
Check(service.CommitSale(new[]{line},0,cash,"cash-1",null,shift,"qa")==invoice,"identical retry returns same invoice");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='cash-1'")==1,"one persisted sale");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==stock-1,"stock decremented once");
Reject(()=>service.CommitSale(new[]{line},0,card,"cash-1",null,shift,"qa"),"changed retry rejected");
Check(Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='cash-1'")==1,"one payment row");
// Exercise the non-public production entry point without exposing it to UI or changing production visibility.
var assembly=typeof(SalesService).Assembly;
var approvalType=assembly.GetType("TiyaPos.Services.VerifiedCardApproval",throwOnError:true)!;
var verifiedMethod=typeof(SalesService).GetMethod("CommitVerifiedCardSale",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
object Approval(string key,long amount,string providerId) => Activator.CreateInstance(approvalType,key,amount,providerId)!;
string Verified(string key,object? approval,IReadOnlyList<TiyaPos.PaymentAllocation>? allocations=null) {
 try { return (string)verifiedMethod.Invoke(service,new object?[]{new[]{line},0L,allocations??card,key,approval,null,shift,"qa"})!; }
 catch(System.Reflection.TargetInvocationException e) when(e.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
}
void AssertUnchanged(string key,int expectedStock,string label) {
 Check(Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{key}'")==0 && Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==expectedStock,label);
}
Reject(()=>Verified("card-missing",null),"missing approval rejected");
AssertUnchanged("card-missing",stock-1,"missing approval leaves database unchanged");
Reject(()=>Verified("card-amount",Approval("card-amount",99,"sim-amount")),"wrong approved amount rejected");
AssertUnchanged("card-amount",stock-1,"wrong amount leaves database unchanged");
Reject(()=>Verified("card-operation",Approval("other-operation",100,"sim-operation")),"wrong approval operation rejected");
AssertUnchanged("card-operation",stock-1,"wrong operation leaves database unchanged");
Reject(()=>Verified("card-provider",Approval("card-provider",100," ")),"blank provider transaction rejected");
AssertUnchanged("card-provider",stock-1,"blank provider ID leaves database unchanged");
foreach (var invalidProviderId in new[]{" SIM-SPACE","SIM-SPACE ","SIM\nCONTROL","SIM-یونیکد",new string('A',129)}) {
 Reject(()=>Verified("card-invalid-id",Approval("card-invalid-id",100,invalidProviderId)),"ambiguous provider identifier rejected");
}
AssertUnchanged("card-invalid-id",stock-1,"ambiguous provider identifiers leave database unchanged");
Reject(()=>Verified("card-allocation",Approval("card-allocation",100,"sim-allocation"),cash),"non-card allocation rejected");
AssertUnchanged("card-allocation",stock-1,"non-card allocation leaves database unchanged");
Reject(()=>Verified("card-total",Approval("card-total",99,"sim-total"),wrongAmount),"approval cannot bypass invoice total");
AssertUnchanged("card-total",stock-1,"invoice mismatch leaves database unchanged");
var approved=Approval("card-ok",100,"sim-provider-001");
var cardInvoice=Verified("card-ok",approved);
Check(!string.IsNullOrWhiteSpace(cardInvoice),"matching simulated approval commits sale");
Check(Verified("card-ok",approved)==cardInvoice,"identical approved retry returns same invoice");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='card-ok'")==1,"one approved sale persisted");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==stock-2,"approved retries decrement stock once");
Check(Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='card-ok'")==1,"one approved card payment persisted");
Check(Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='card-ok' AND p.status='تأیید_الکترونیکی_کارتخوان'")==1,"verified card payment has electronic status");
Check(Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='card-ok'")==0,"verified card payment has no manual evidence");
Reject(()=>Verified("card-ok",Approval("card-ok",101,"sim-provider-001")),"changed approval amount rejected on retry");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='card-ok'")==1 && Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==stock-2,"changed retry leaves committed sale unchanged");
Check(Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key='card-ok' AND provider_transaction_id='sim-provider-001' AND amount_toman=100")==1,"one durable evidence row");
Reject(()=>Verified("card-ok",Approval("card-ok",100,"sim-provider-changed")),"changed provider ID rejected on identical sale retry");
Check(Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key='card-ok'")==1,"changed provider retry leaves original evidence intact");
Reject(()=>Verified("card-replay",Approval("card-replay",100,"sim-provider-001")),"provider transaction replay across operations rejected");
AssertUnchanged("card-replay",stock-2,"provider replay leaves sales and stock unchanged");
Reject(()=>Verified("card-replay-case",Approval("card-replay-case",100,"SIM-PROVIDER-001")),"provider transaction replay is rejected regardless of identifier casing");
AssertUnchanged("card-replay-case",stock-2,"case-insensitive provider replay leaves sales and stock unchanged");
Check(Verified("card-ok",Approval("card-ok",100,"SIM-PROVIDER-001"))==cardInvoice,"identical approved retry accepts provider identifier casing differences");
var secondApproval=Approval("card-second",100,"sim-provider-002");
var secondInvoice=Verified("card-second",secondApproval);
Check(!string.IsNullOrWhiteSpace(secondInvoice) && secondInvoice!=cardInvoice,"distinct provider transaction commits distinct sale");
Check(Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence")==2,"distinct approvals persist exactly two evidence rows");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==stock-3,"second distinct sale decrements stock once");
Check(Verified("card-second",secondApproval)==secondInvoice && Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence")==2,"second identical retry does not duplicate evidence");
// A failed stock update occurs after header/payment insertion; the transaction must roll all of them back.
Exec($"UPDATE variants SET stock_quantity=0 WHERE id={id}");
Reject(()=>Verified("card-rollback",Approval("card-rollback",100,"sim-provider-rollback")),"stock failure rejects approved sale");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='card-rollback'")==0 && Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key='card-rollback'")==0,"failed sale rolls back header and evidence");
Exec($"UPDATE variants SET stock_quantity={stock-3} WHERE id={id}");
Check(!string.IsNullOrWhiteSpace(Verified("card-rollback",Approval("card-rollback",100,"sim-provider-rollback"))),"rolled-back evidence can be retried after stock recovery");
// Exercise the actual post-commit receipt seam with a recording callback, never a physical printer.
var receiptMethod=typeof(SalesService).GetMethod("CommitVerifiedCardSaleWithReceipt",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
string WithReceipt(string key, object approval, Action<string> callback)
{
    try { return (string)receiptMethod.Invoke(service,new object?[]{new[]{line},0,card,key,approval,null,shift,"qa",callback})!; }
    catch(System.Reflection.TargetInvocationException ex) { throw ex.InnerException!; }
}
var issued=new List<string>();
RejectType<ArgumentNullException>(()=>WithReceipt("receipt-null",Approval("receipt-null",100,"sim-receipt-null"),null!),"null receipt callback rejected before commit");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='receipt-null'")==0 && Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key='receipt-null'")==0,"missing receipt callback creates neither sale nor evidence");
Reject(()=>WithReceipt("receipt-decline",Approval("receipt-decline",99,"sim-receipt-decline"),issued.Add),"invalid approval cannot issue receipt");
Check(issued.Count==0 && Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='receipt-decline'")==0,"rejected sale has no receipt callback or sale");
var receiptInvoice=WithReceipt("receipt-ok",Approval("receipt-ok",100,"sim-receipt-ok"),i=>{
    Check(Scalar($"SELECT COUNT(*) FROM sales WHERE invoice_number='{i}'")==1 && Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key='receipt-ok'")==1,"receipt callback observes committed sale and evidence");
    issued.Add(i);
});
Check(issued.Count==1 && issued[0]==receiptInvoice,"successful receipt receives committed invoice");
Reject(()=>WithReceipt("receipt-ok",Approval("receipt-ok",100,"sim-receipt-changed"),issued.Add),"changed retry cannot issue receipt");
Check(issued.Count==1,"rejected retry does not invoke receipt");
var retriedReceipt=WithReceipt("receipt-ok",Approval("receipt-ok",100,"sim-receipt-ok"),issued.Add);
Check(retriedReceipt==receiptInvoice && issued.Count==2 && issued[1]==receiptInvoice,"identical retry reissues same invoice to callback");
var caseReceipt=WithReceipt("receipt-ok",Approval("receipt-ok",100,"SIM-RECEIPT-OK"),issued.Add);
Check(caseReceipt==receiptInvoice && issued.Count==3 && issued[2]==receiptInvoice,"case-insensitive evidence retry reissues the same invoice");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='receipt-ok'")==1,"case-insensitive receipt retry creates no duplicate sale");
Reject(()=>WithReceipt("receipt-failure",Approval("receipt-failure",100,"sim-receipt-failure"),_=>throw new InvalidOperationException("simulated printer failure")),"receipt callback failure reported");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='receipt-failure'")==1,"receipt failure does not roll back committed sale");
var recovered=new List<string>();
WithReceipt("receipt-failure",Approval("receipt-failure",100,"sim-receipt-failure"),recovered.Add);
Check(recovered.Count==1 && Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='receipt-failure'")==1,"receipt retry recovers without duplicate sale");
// Manual terminal fallback: operator attestation, not provider authentication.
// Seed independent stock capacity after the preceding receipt scenarios consumed inventory.
Exec($"UPDATE variants SET stock_quantity=10 WHERE id={id}");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==10,"manual scenarios start with sufficient stock");
string Manual(string key,string reference,IReadOnlyList<TiyaPos.PaymentAllocation>? allocations=null) =>
 service.CommitManualCardSale(new[]{line},0,allocations??card,key,reference,null,shift,"qa");
Reject(()=>Manual("manual-blank","  "),"manual blank reference rejected");
Reject(()=>Manual("manual-short","12"),"manual short reference rejected");
Reject(()=>Manual("manual-invalid","ABC/123"),"manual invalid characters rejected");
Reject(()=>Manual("manual-zero","ABC123",new[]{new TiyaPos.PaymentAllocation("کارتخوان",0)}),"manual zero amount rejected");
Reject(()=>Manual("manual-wrong-total","ABC123",wrongAmount),"manual wrong invoice total rejected");
Reject(()=>service.CommitManualCardSale(new[]{line},0,card,"manual-no-shift","ABC123",null,null,"qa"),"manual missing shift rejected before persistence");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key LIKE 'manual-%'")==0,"invalid manual attempts leave no sales");
var manualInvoice=Manual("manual-ok"," ab12-3456 ");
Check(!string.IsNullOrWhiteSpace(manualInvoice),"manual operator attestation commits invoice");
Check(Manual("manual-ok","AB12-3456")==manualInvoice,"normalized identical manual retry returns same invoice");
Check(Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='manual-ok' AND bank_reference='AB12-3456' AND amount_toman=100")==1,"manual reference persisted with manual evidence table");
Check(Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='manual-ok' AND p.status='ثبت_دستی_بدون_تأیید_دستگاه'")==1,"manual payment remains operator attested");
Check(Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key='manual-ok'")==0,"manual sale never creates verified provider evidence");
Check(Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='manual-ok' AND recorded_by='qa'")==1,"manual evidence records operator");
Reject(()=>Verified("card-cross-manual-reference",Approval("card-cross-manual-reference",100,"AB12-3456")),"provider transaction cannot reuse a manual bank reference");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='card-cross-manual-reference'")==0,"cross-mode provider reference replay creates no sale");
Reject(()=>Manual("manual-ok","DIFFERENT99"),"changed manual reference rejected on retry");
Reject(()=>service.CommitSale(new[]{line},0,card,"manual-ok",null,shift,"qa"),"public card path cannot bypass manual evidence");
Reject(()=>Verified("manual-ok",Approval("manual-ok",100,"sim-manual-cross-mode")),"manual operation cannot be replayed as verified");
Reject(()=>Manual("receipt-failure","CROSSMODE123"),"verified operation cannot be replayed as manual");
Check(Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key='manual-ok'")==0 && Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='receipt-failure'")==0,"cross-mode retries leave evidence unchanged");
Reject(()=>Manual("manual-replay","ab12-3456"),"manual reference replay across operations rejected");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='manual-replay'")==0,"manual replay creates no sale");
Reject(()=>Manual("manual-cross-provider","sim-provider-001"),"manual reference cannot reuse a verified provider transaction ID");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='manual-cross-provider'")==0,"cross-mode manual reference replay creates no sale");
var mixed=new[]{new TiyaPos.PaymentAllocation("نقدی",40),new TiyaPos.PaymentAllocation("کارتخوان",60)};
var mixedInvoice=Manual("manual-mixed","MIXED12345",mixed);
Check(!string.IsNullOrWhiteSpace(mixedInvoice),"mixed cash and manual card sale commits");
Check(Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='manual-mixed'")==2,"mixed manual sale persists two payment allocations");
Check(Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='manual-mixed' AND p.method='نقدی' AND p.status='ثبت_شده'")==1,"mixed cash allocation keeps normal status");
Check(Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='manual-mixed' AND p.status='ثبت_دستی_بدون_تأیید_دستگاه'")==1,"mixed card allocation keeps manual status");
Check(Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='manual-mixed' AND amount_toman=60")==1,"manual evidence records card portion only");
var stockBeforeManualFailure=Scalar($"SELECT stock_quantity FROM variants WHERE id={id}");
Exec($"UPDATE variants SET stock_quantity=0 WHERE id={id}");
Reject(()=>Manual("manual-stock-failure","STOCK12345"),"manual stock failure rejects sale");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='manual-stock-failure'")==0 && Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='manual-stock-failure'")==0,"manual stock failure rolls back sale and evidence");
Exec($"UPDATE variants SET stock_quantity={stockBeforeManualFailure} WHERE id={id}");
Check(!string.IsNullOrWhiteSpace(Manual("manual-stock-failure","STOCK12345")),"manual sale recovers after stock restoration");
// Recovered invoice audit: seller and manager recovery are tagged and searchable.
Exec("UPDATE variants SET stock_quantity=10 WHERE id="+id);
Exec("INSERT INTO app_users(username,display_name,role) VALUES('qa-manager','QA Manager','manager'); INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) SELECT id,'qa-manager',0 FROM app_users WHERE username='qa-manager';");
var sellerUserId=Scalar("SELECT id FROM app_users WHERE username='qa'");
var managerUserId=Scalar("SELECT id FROM app_users WHERE username='qa-manager'");
var managerShift=Scalar("SELECT id FROM shift_sessions WHERE opened_by='qa-manager'");
var sellerRecovery=new SaleRecoveryContext(sellerUserId,"qa","seller","saved_cart","open-cart-seller-1","مشتری پس از بستن برنامه درخواست ادامه فاکتور را داد");
Reject(()=>service.CommitSale(new[]{line},0,cash,"recovery-empty-reason",null,shift,"qa",sellerRecovery with { Reason = " " }),"recovery reason is mandatory");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='recovery-empty-reason'")==0,"invalid recovery reason creates no sale");
var sellerRecoveredInvoice=service.CommitSale(new[]{line},0,cash,"recovery-seller-1",null,shift,"qa",sellerRecovery);
Check(Scalar("SELECT COUNT(*) FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id WHERE s.operation_key='recovery-seller-1' AND a.tag='بازیابی' AND a.actor_username='qa' AND a.actor_role='seller' AND a.reason='مشتری پس از بستن برنامه درخواست ادامه فاکتور را داد'")==1,"seller recovery stores permanent tag and authenticated actor metadata");
var sellerRecoveryStock=Scalar("SELECT stock_quantity FROM variants WHERE id="+id);
Check(service.CommitSale(new[]{line},0,cash,"recovery-seller-1",null,shift,"qa",sellerRecovery)==sellerRecoveredInvoice,"seller recovery retry returns original invoice");
Check(Scalar("SELECT COUNT(*) FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id WHERE s.operation_key='recovery-seller-1'")==1 && Scalar("SELECT stock_quantity FROM variants WHERE id="+id)==sellerRecoveryStock,"seller recovery retry neither duplicates audit nor decrements stock");
Reject(()=>service.CommitSale(new[]{line},0,cash,"recovery-seller-1",null,shift,"qa",sellerRecovery with { Reason = "دلیل متفاوت" }),"recovery retry cannot rewrite original reason");
Reject(()=>service.CommitSale(new[]{line},0,cash,"recovery-seller-1",null,shift,"qa"),"recovery retry cannot omit original recovery metadata");
var managerRecovery=new SaleRecoveryContext(managerUserId,"qa-manager","manager","crash_snapshot","sales-cart-user-manager","برنامه هنگام ثبت فاکتور بسته شد و سبد از نسخه امن بازگردانی شد");
var managerRecoveredInvoice=service.CommitSale(new[]{line},0,cash,"recovery-manager-1",null,managerShift,"qa-manager",managerRecovery);
Check(Scalar("SELECT COUNT(*) FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id WHERE s.operation_key='recovery-manager-1' AND a.tag='بازیابی' AND a.actor_role='manager'")==1,"manager recovery stores manager role");
var crossSessionRecovery=service.CommitSale(new[]{line},0,cash,"recovery-cross-session-1",null,shift,"qa",managerRecovery with { SourceId = "cross-session-source" });
Check(Scalar("SELECT COUNT(*) FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id WHERE s.operation_key='recovery-cross-session-1' AND s.created_by='qa' AND a.actor_username='qa-manager' AND a.actor_role='manager'")==1,"recovery actor remains the original authenticated user when another signed-in operator completes checkout");

var recoveryAudit=new RecoveryAuditService(db);
var managerAuditSession = new UserSession(managerUserId, "qa-manager", "QA Manager", "manager");
var foundRecovery=recoveryAudit.Search(managerAuditSession, "qa-manager");
Check(foundRecovery.Count==2 && foundRecovery.Any(x=>x.InvoiceNumber==managerRecoveredInvoice && x.Reason==managerRecovery.Reason) && foundRecovery.Any(x=>x.InvoiceNumber==crossSessionRecovery),"recovered invoice history is searchable by actor and exposes reason");
var foundByTag=recoveryAudit.Search(managerAuditSession, "بازیابی");
Check(foundByTag.Count==3 && foundByTag.Any(x=>x.InvoiceNumber==sellerRecoveredInvoice),"recovered invoices are searchable by permanent tag");
var sellerRecoveredSaleId=Scalar("SELECT id FROM sales WHERE operation_key='recovery-seller-1'");
RejectType<SqliteException>(()=>Exec("UPDATE sale_recovery_audit SET reason='تغییر غیرمجاز' WHERE sale_id="+sellerRecoveredSaleId),"recovery audit reason is immutable");
RejectType<SqliteException>(()=>Exec("DELETE FROM sale_recovery_audit WHERE sale_id="+sellerRecoveredSaleId),"permanent recovery tag cannot be deleted");
var persistedStockBeforeRestartRetry=Scalar("SELECT stock_quantity FROM variants WHERE id="+id);
var restartedDb=new PosDatabase();
restartedDb.Initialize();
var restartedAudit=new RecoveryAuditService(restartedDb);
Check(restartedAudit.Search(managerAuditSession, "qa").Any(x=>x.InvoiceNumber==sellerRecoveredInvoice),"recovery tag, actor, reason, and invoice survive database reinitialization");
var restartedSales=new SalesService(restartedDb);
Check(restartedSales.CommitSale(new[]{line},0,cash,"recovery-seller-1",null,shift,"qa",sellerRecovery)==sellerRecoveredInvoice,"recovered invoice idempotency survives service/database restart");
Check(Scalar("SELECT COUNT(*) FROM sale_recovery_audit WHERE sale_id="+sellerRecoveredSaleId)==1 && Scalar("SELECT stock_quantity FROM variants WHERE id="+id)==persistedStockBeforeRestartRetry,"post-restart retry does not duplicate audit or change stock");

var financialStateBeforeRead=Scalar("SELECT COUNT(*) FROM sales")*1000000+Scalar("SELECT COUNT(*) FROM sale_payments")*1000+Scalar("SELECT stock_quantity FROM variants WHERE id="+id);
_ = recoveryAudit.Search(managerAuditSession, "فاکتور");
var sellerAuditDenied = false;
try { _ = recoveryAudit.Search(new UserSession(sellerUserId, "qa", "QA", "seller"), "فاکتور"); }
catch (UnauthorizedAccessException) { sellerAuditDenied = true; }
Check(sellerAuditDenied, "seller cannot search recovered invoice audit");
var financialStateAfterRead=Scalar("SELECT COUNT(*) FROM sales")*1000000+Scalar("SELECT COUNT(*) FROM sale_payments")*1000+Scalar("SELECT stock_quantity FROM variants WHERE id="+id);
Check(financialStateBeforeRead==financialStateAfterRead,"searching recovery history does not mutate sales, payments, or stock");
Exec("UPDATE variants SET stock_quantity=0 WHERE id="+id);
var beforeRecoveryRollbackAudit=Scalar("SELECT COUNT(*) FROM sale_recovery_audit");
Reject(()=>service.CommitSale(new[]{line},0,cash,"recovery-rollback",null,shift,"qa",sellerRecovery with { SourceId = "rollback-source" }),"recovered sale stock failure is rejected");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='recovery-rollback'")==0 && Scalar("SELECT COUNT(*) FROM sale_recovery_audit")==beforeRecoveryRollbackAudit,"failed recovered sale rolls back tag and audit atomically");
Exec("UPDATE variants SET stock_quantity=10 WHERE id="+id);

// Force a failure after the recovery audit insert to prove the audit rolls back with all sale rows.
Exec("UPDATE variants SET stock_quantity=10 WHERE id="+id);
var recoveryAtomicStock=Scalar("SELECT stock_quantity FROM variants WHERE id="+id);
Exec("CREATE TRIGGER test_fail_manual_evidence_after_recovery BEFORE INSERT ON manual_card_sale_evidence WHEN NEW.operation_key='recovery-audit-rollback' BEGIN SELECT RAISE(ABORT,'injected evidence failure'); END;");
RejectType<SqliteException>(()=>service.CommitManualCardSale(new[]{line},0,card,"recovery-audit-rollback","ROLLBACK123",null,shift,"qa",sellerRecovery with { SourceId = "atomic-rollback-source" }),"injected post-audit evidence failure aborts recovered invoice transaction");
Exec("DROP TRIGGER test_fail_manual_evidence_after_recovery");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='recovery-audit-rollback'")==0
    && Scalar("SELECT COUNT(*) FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id WHERE s.operation_key='recovery-audit-rollback'")==0
    && Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='recovery-audit-rollback'")==0
    && Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='recovery-audit-rollback'")==0
    && Scalar("SELECT stock_quantity FROM variants WHERE id="+id)==recoveryAtomicStock,
    "post-audit rollback removes invoice, payments, recovery tag, and stock effects together");

// Durable unfinished-cart recovery: persist, reload, reserve safely, and clear explicitly.
var recovery = new RecoveryCacheService(db);
var firstReservationPayload = new { Marker = "first-reservation" };
var competingReservationPayload = new { Marker = "must-not-overwrite" };
Check(recovery.TryReserve("qa-first-reservation", "sales-cart", firstReservationPayload), "empty recovery slot can be reserved once");
Check(!recovery.TryReserve("qa-first-reservation", "sales-cart", competingReservationPayload), "second recovery reservation cannot replace the first reservation");
Check(recovery.Get("qa-first-reservation")?.PayloadJson == System.Text.Json.JsonSerializer.Serialize(firstReservationPayload), "first recovery reservation payload remains unchanged after collision");
recovery.Clear("qa-first-reservation");
RejectType<ArgumentException>(() => recovery.TryReserve("   ", "sales-cart", new { Value = 1 }), "recovery reservation rejects blank cache key");
RejectType<ArgumentException>(() => recovery.TryReserve("qa-invalid-reserve-type", "   ", new { Value = 1 }), "recovery reservation rejects blank operation type");
Check(recovery.Get("qa-invalid-reserve-type") is null, "invalid recovery reservation creates no durable row");
var recoveryPayload = new RecoveryTestPayload(new[] { new RecoveryTestLine(id, 2), new RecoveryTestLine(id + 1, 1) }, 50, "recover-operation-001", 42, "AB12-3456", 100);
recovery.Save("qa-sales-cart", "sales-cart", recoveryPayload);
var savedRecovery = recovery.Get("qa-sales-cart");
Check(savedRecovery is not null && savedRecovery.OperationType == "sales-cart", "unfinished sales cart snapshot is persisted");
var reviewService = new RecoveryReviewService(db);
var sellerSession = new UserSession(1, "qa", "QA", "seller");
var managerSession = new UserSession(2, "manager-qa", "مدیر آزمون", "manager");
RejectType<UnauthorizedAccessException>(() => reviewService.RecordReviewNote(sellerSession, recovery.Get("qa-sales-cart")!, "بررسی اولیه توسط فروشنده"), "seller cannot append manager recovery review note");
RejectType<UnauthorizedAccessException>(() => reviewService.RecordReviewNote(null!, recovery.Get("qa-sales-cart")!, "یادداشت مدیر برای آزمون دسترسی"), "missing actor cannot append manager recovery review note");
RejectType<UnauthorizedAccessException>(() => reviewService.RecordReviewNote(new UserSession(3, "   ", "مدیر آزمون", "manager"), recovery.Get("qa-sales-cart")!, "مدیر بدون شناسه معتبر"), "manager session with blank username cannot create anonymous audit entry");
RejectType<ArgumentException>(() => reviewService.RecordReviewNote(managerSession, new RecoverySnapshot("   ", "sales-cart", "{}", DateTime.MinValue), "شناسه عملیات بازیابی نامعتبر است"), "blank recovery cache key rejected before audit write");
RejectType<ArgumentException>(() => reviewService.RecordReviewNote(managerSession, recovery.Get("qa-sales-cart")!, "   "), "blank manager review note rejected");
RejectType<ArgumentException>(() => reviewService.RecordReviewNote(managerSession, recovery.Get("qa-sales-cart")!, "کوتاه"), "manager review note rejects fewer than ten characters");
RejectType<ArgumentException>(() => reviewService.RecordReviewNote(managerSession, recovery.Get("qa-sales-cart")!, new string('ن', 1001)), "manager review note rejects more than one thousand characters");
Reject(() => reviewService.RecordReviewNote(managerSession, new RecoverySnapshot("missing-recovery", "sales-cart", "{}", DateTime.MinValue), "این عملیات دیگر وجود ندارد"), "review note rejects missing recovery snapshot");
recovery.Save("qa-non-sales-operation", "backup", recoveryPayload);
Reject(() => reviewService.RecordReviewNote(managerSession, recovery.Get("qa-non-sales-operation")!, "این مورد مربوط به فروش نیست"), "manager recovery review rejects non-sales snapshots");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE entity_id='qa-non-sales-operation' AND action='recovery_review_note'")==0, "non-sales snapshot creates no recovery review audit entry");
recovery.Save("qa-stale-review", "sales-cart", recoveryPayload);
var staleReviewSnapshot = recovery.Get("qa-stale-review")!;
recovery.Save("qa-stale-review", "sales-cart", recoveryPayload with { OperationKey = "replaced-operation-002" });
Reject(() => reviewService.RecordReviewNote(managerSession, staleReviewSnapshot, "یادداشت روی نسخه قدیمی عملیات"), "manager review rejects a snapshot changed after it was selected");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE entity_id='qa-stale-review' AND action='recovery_review_note'")==0, "stale manager review creates no audit entry");

// Replacing only the recovery operation type under the same key must also
// invalidate the selected snapshot, even when the JSON payload is identical.
recovery.Save("qa-stale-review-type", "sales-cart", recoveryPayload);
var staleTypeSnapshot = recovery.Get("qa-stale-review-type")!;
recovery.Save("qa-stale-review-type", "backup", recoveryPayload);
Reject(() => reviewService.RecordReviewNote(managerSession, staleTypeSnapshot, "نوع عملیات پس از انتخاب تغییر کرده است"),
    "manager review rejects snapshot whose operation type changed");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE entity_id='qa-stale-review-type' AND action='recovery_review_note'")==0,
    "changed operation type creates no manager review audit entry");
recovery.Clear("qa-stale-review-type");

// A timestamp-only change is stale even when both the key and payload remain identical.
recovery.Save("qa-stale-review-time", "sales-cart", recoveryPayload);
var staleTimeSnapshot = recovery.Get("qa-stale-review-time")!;
Exec("UPDATE recovery_cache SET updated_at='2099-01-01 00:00:00' WHERE cache_key='qa-stale-review-time'");
Reject(() => reviewService.RecordReviewNote(managerSession, staleTimeSnapshot, "زمان ذخیره پس از انتخاب تغییر کرده است"),
    "manager review rejects snapshot whose timestamp changed");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE entity_id='qa-stale-review-time' AND action='recovery_review_note'")==0,
    "changed timestamp creates no manager review audit entry");
recovery.Clear("qa-stale-review-time");


// A failed audit insert must roll back the review transaction and leave the
// selected recovery snapshot intact (no partial audit evidence).
recovery.Save("qa-rollback-review", "sales-cart", recoveryPayload);
var rollbackReviewSnapshot = recovery.Get("qa-rollback-review")!;
Exec("""
    CREATE TRIGGER qa_abort_recovery_review
    BEFORE INSERT ON audit_log
    WHEN NEW.action='recovery_review_note' AND NEW.entity_id='qa-rollback-review'
    BEGIN
        SELECT RAISE(ABORT, 'qa forced audit insert failure');
    END;
    """);
RejectType<Microsoft.Data.Sqlite.SqliteException>(
    () => reviewService.RecordReviewNote(managerSession, rollbackReviewSnapshot, "آزمون بازگشت تراکنش حسابرسی"),
    "failed audit insert aborts manager review transaction");
Exec("DROP TRIGGER qa_abort_recovery_review");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE action='recovery_review_note' AND entity_id='qa-rollback-review'")==0,
    "failed manager review leaves no partial audit entry");
Check(recovery.Get("qa-rollback-review")?.PayloadJson == rollbackReviewSnapshot.PayloadJson
    && recovery.Get("qa-rollback-review")?.UpdatedAt == rollbackReviewSnapshot.UpdatedAt,
    "failed manager review preserves the original recovery snapshot");
recovery.Clear("qa-rollback-review");
recovery.Save("qa-verify-rollback-review", "sales-cart", recoveryPayload);
var verifyRollbackSnapshot = recovery.Get("qa-verify-rollback-review")!;
Exec("""
    CREATE TRIGGER qa_remove_snapshot_after_review
    AFTER INSERT ON audit_log
    WHEN NEW.action='recovery_review_note' AND NEW.entity_id='qa-verify-rollback-review'
    BEGIN
        DELETE FROM recovery_cache WHERE cache_key='qa-verify-rollback-review';
    END;
    """);
RejectType<InvalidOperationException>(
    () => reviewService.RecordReviewNote(managerSession, verifyRollbackSnapshot, "آزمون بازگشت پس از بررسی نهایی"),
    "snapshot verification failure aborts manager review transaction");
Exec("DROP TRIGGER qa_remove_snapshot_after_review");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE action='recovery_review_note' AND entity_id='qa-verify-rollback-review'")==0,
    "post-insert verification failure rolls back the audit entry");
Check(recovery.Get("qa-verify-rollback-review")?.PayloadJson == verifyRollbackSnapshot.PayloadJson
    && recovery.Get("qa-verify-rollback-review")?.UpdatedAt == verifyRollbackSnapshot.UpdatedAt,
    "post-insert verification failure restores the original recovery snapshot");
recovery.Clear("qa-verify-rollback-review");




// Exercise both inclusive note-length boundaries on an isolated sales recovery snapshot.
recovery.Save("qa-boundary-note", "sales-cart", recoveryPayload);
var boundarySnapshot = recovery.Get("qa-boundary-note")!;
reviewService.RecordReviewNote(managerSession, recovery.Get("qa-boundary-note")!, new string('ن', 10));
Check(ReadReviewNote("manager-qa", "qa-boundary-note").Length == 10, "manager note accepts exactly ten characters");
reviewService.RecordReviewNote(managerSession, recovery.Get("qa-boundary-note")!, new string('ن', 1000));
Check(ReadReviewNote("manager-qa", "qa-boundary-note").Length == 1000, "manager note accepts exactly one thousand characters");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE actor='manager-qa' AND action='recovery_review_note' AND entity_id='qa-boundary-note'")==2, "both valid boundary notes are retained independently");
Check(recovery.Get("qa-boundary-note")?.PayloadJson == boundarySnapshot.PayloadJson, "boundary note writes do not mutate recovery payload");

reviewService.RecordReviewNote(managerSession, recovery.Get("qa-sales-cart")!, "  رسید بررسی شد؛ نیازمند تطبیق نهایی مدیر است.  ");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE actor='manager-qa' AND action='recovery_review_note' AND entity_type='recovery_snapshot' AND entity_id='qa-sales-cart'")==1, "manager recovery note is appended to audit log with manager identity");
string ReadReviewNote(string actor, string cacheKey = "qa-sales-cart")
{
    using var connection = db.OpenConnection();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT details_json FROM audit_log WHERE actor=$actor AND action='recovery_review_note' AND entity_id=$entity ORDER BY id DESC LIMIT 1";
    command.Parameters.AddWithValue("$actor", actor);
    command.Parameters.AddWithValue("$entity", cacheKey);
    var json = (string)command.ExecuteScalar()!;
    using var document = System.Text.Json.JsonDocument.Parse(json);
    return document.RootElement.GetProperty("note").GetString()!;
}
Check(ReadReviewNote("manager-qa") == "رسید بررسی شد؛ نیازمند تطبیق نهایی مدیر است.", "manager review note is trimmed and persisted in audit details");
string ReadReviewDetails(string cacheKey)
{
    using var connection = db.OpenConnection();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT details_json FROM audit_log WHERE actor='manager-qa' AND action='recovery_review_note' AND entity_id=$entity ORDER BY id DESC LIMIT 1";
    command.Parameters.AddWithValue("$entity", cacheKey);
    return (string)command.ExecuteScalar()!;
}
using (var details = System.Text.Json.JsonDocument.Parse(ReadReviewDetails("qa-sales-cart")))
{
    var root = details.RootElement;
    Check(root.GetProperty("cacheKey").GetString() == "qa-sales-cart", "audit details identify the exact recovery cache key");
    Check(root.GetProperty("operationType").GetString() == "sales-cart", "audit details preserve recovery operation type");
    Check(root.GetProperty("snapshotUpdatedAt").GetString() == savedRecovery!.UpdatedAtStorage, "audit details capture original snapshot timestamp");
    Check(root.GetProperty("effect").GetString() == "note_only_snapshot_unchanged", "audit details explicitly declare non-mutating review effect");
}
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE actor='qa' AND action='recovery_review_note'")==0, "unauthorized seller creates no recovery review audit entry");
reviewService.RecordReviewNote(managerSession, recovery.Get("qa-sales-cart")!, "تطبیق دوم انجام شد؛ تصمیم نهایی هنوز ثبت نشده است.");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE actor='manager-qa' AND action='recovery_review_note' AND entity_id='qa-sales-cart'")==2, "subsequent manager reviews append without overwriting earlier audit notes");
Check(ReadReviewNote("manager-qa") == "تطبیق دوم انجام شد؛ تصمیم نهایی هنوز ثبت نشده است.", "latest manager review note is independently readable");
Check(recovery.Get("qa-sales-cart")?.PayloadJson == savedRecovery!.PayloadJson, "audit-only manager notes leave recovery snapshot payload unchanged");
Check(recovery.Get("qa-sales-cart")?.UpdatedAt == savedRecovery!.UpdatedAt, "audit-only manager notes leave recovery snapshot timestamp unchanged");
Check(Scalar("SELECT COUNT(*) FROM audit_log WHERE entity_id='qa-sales-cart' AND details_json LIKE '%note_only_snapshot_unchanged%'")==2, "each audit record explicitly states that note did not change recovery snapshot");

var restoredRecovery = recovery.Deserialize<RecoveryTestPayload>(savedRecovery!);
Check(restoredRecovery is not null && restoredRecovery.Lines.Length == 2 && restoredRecovery.Lines[0].Quantity == 2 && restoredRecovery.DiscountToman == 50 && restoredRecovery.OperationKey == "recover-operation-001" && restoredRecovery.CustomerId == 42 && restoredRecovery.PendingManualReference == "AB12-3456" && restoredRecovery.PendingManualAmount == 100, "unfinished sales cart snapshot deserializes with pending manual card reference and amount");

// Simulate a crash after the amount-only in-flight marker was persisted but before
// the seller could enter a receipt reference. Recovery must retain the cart and marker.
var amountOnlyPayload = new RecoveryTestPayload(new[] { new RecoveryTestLine(id, 1) }, 0, "recover-amount-only-001", null, null, 100);
recovery.Save("qa-amount-only-cart", "sales-cart", amountOnlyPayload);
var amountOnlySnapshot = recovery.Get("qa-amount-only-cart");
var restoredAmountOnly = recovery.Deserialize<RecoveryTestPayload>(amountOnlySnapshot!);
Check(restoredAmountOnly is not null && restoredAmountOnly.Lines.Length == 1 && restoredAmountOnly.OperationKey == "recover-amount-only-001" && restoredAmountOnly.PendingManualReference is null && restoredAmountOnly.PendingManualAmount == 100, "amount-only in-flight card marker survives durable save and restart deserialization");
Check(SalesRecoverySnapshotPolicy.MustPreserveWhenCartIsEmpty(restoredAmountOnly?.PendingManualReference is not null, restoredAmountOnly?.PendingManualAmount is not null, false), "recovered amount-only marker cannot be cleared by empty-cart cleanup");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(100, null), "amount-only manual attempt requires manager review");
Check(!SalesRecoveryManualPaymentPolicy.RequiresManagerReviewAfterRecovery(true), "manager approval is not a prerequisite for seller-attested manual-payment recovery");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(100, "   "), "blank manual reference requires manager review");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(null, "AB12-3456"), "manual reference without a durable amount requires manager review");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(0, "AB12-3456"), "zero manual recovery amount requires manager review");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(-1, "AB12-3456"), "negative manual recovery amount requires manager review");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(100, "AB/123"), "manual recovery rejects forbidden reference characters");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(100, new string('A', 65)), "manual recovery rejects oversized reference");
Check(SalesRecoveryManualPaymentPolicy.IsValid(100, " ab12-3456 "), "manual recovery accepts trimmed valid reference");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(100, "ABC"), "manual recovery rejects references shorter than four characters");
Check(SalesRecoveryManualPaymentPolicy.IsValid(100, new string('A', 64)), "manual recovery accepts the maximum 64-character reference");
Check(!SalesRecoveryManualPaymentPolicy.IsValid(100, "AB۱۲-3456"), "manual recovery rejects non-ASCII numerals in terminal references");
// Manager-approved recovered manual payment: exact snapshot, amount, item prices and payment split.
var manualApprovalService = new ManualPaymentRecoveryService(db);
var approvalCacheKey = "qa-manual-payment-recovery-approval";
var approvalOperationKey = "qa-manual-payment-recovery-operation";
var approvalPrice = line.UnitPrice;
// Seller-attested recovered manual payment: same original operation, exact snapshot, no manager approval.
var sellerManualRecoveryKey = "qa-seller-manual-recovery";
var sellerManualRecoveryOperation = "qa-seller-manual-recovery-operation";
var sellerManualRecoveryContext = new SaleRecoveryContext(sellerUserId, "qa", "seller", "crash_snapshot", sellerManualRecoveryKey,
    "رسید فیزیکی و اقلام فاکتور توسط فروشنده بررسی شد.");
var sellerManualRecoveryPayments = new[] { new TiyaPos.PaymentAllocation("کارتخوان", approvalPrice) };
var sellerManualRecoveryPayload = new
{
    Lines = new[] { new { VariantId = id, Quantity = 1, UnitPriceToman = approvalPrice } },
    DiscountToman = 0L, OperationKey = sellerManualRecoveryOperation, CustomerId = (long?)null,
    PendingManualReference = "SELLER-7788", PendingManualAmount = approvalPrice,
    Recovery = sellerManualRecoveryContext, PendingManualPayments = sellerManualRecoveryPayments
};
recovery.Save(sellerManualRecoveryKey, "sales-cart", sellerManualRecoveryPayload);
var sellerManualRecoveryInvoice = service.CommitManualCardSale(new[] { line }, 0, sellerManualRecoveryPayments,
    sellerManualRecoveryOperation, "SELLER-7788", null, shift, "qa", sellerManualRecoveryContext);
Check(Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{sellerManualRecoveryOperation}' AND invoice_number='{sellerManualRecoveryInvoice}'") == 1,
    "seller can finalize the original recovered manual card sale without manager approval");
Check(Scalar($"SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='{sellerManualRecoveryOperation}' AND p.status='ثبت_دستی_بدون_تأیید_دستگاه'") == 1,
    "seller-attested recovered card remains explicitly unverified by the terminal");
Check(Scalar($"SELECT COUNT(*) FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id WHERE s.operation_key='{sellerManualRecoveryOperation}' AND a.tag='بازیابی' AND a.actor_username='qa' AND a.actor_role='seller'") == 1,
    "seller-attested recovered payment is permanently tagged and attributed to the seller");
Check(service.CommitManualCardSale(new[] { line }, 0, sellerManualRecoveryPayments, sellerManualRecoveryOperation,
    "SELLER-7788", null, shift, "qa", sellerManualRecoveryContext) == sellerManualRecoveryInvoice,
    "seller-attested recovered payment retry returns the original invoice without a second sale");

// Crash after the amount-only marker is durable but before a receipt reference is entered.
// The original seller must be able to enter the reference from the physical receipt.
var amountOnlySellerKey = "qa-seller-amount-only-recovery";
var amountOnlySellerOperation = "qa-seller-amount-only-recovery-operation";
var amountOnlySellerContext = new SaleRecoveryContext(sellerUserId, "qa", "seller", "crash_snapshot", amountOnlySellerKey,
    "رسید فیزیکی، مبلغ و اقلام فاکتور بررسی شد و شماره پیگیری از روی رسید وارد شد.");
recovery.Save(amountOnlySellerKey, "sales-cart", new
{
    Lines = new[] { new { VariantId = id, Quantity = 1, UnitPriceToman = approvalPrice } },
    DiscountToman = 0L, OperationKey = amountOnlySellerOperation, CustomerId = (long?)null,
    PendingManualAmount = approvalPrice, Recovery = amountOnlySellerContext,
    PendingManualPayments = sellerManualRecoveryPayments
});
var amountOnlySellerInvoice = service.CommitManualCardSale(new[] { line }, 0, sellerManualRecoveryPayments,
    amountOnlySellerOperation, "SELLER-8899", null, shift, "qa", amountOnlySellerContext);
Check(Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{amountOnlySellerOperation}' AND invoice_number='{amountOnlySellerInvoice}'") == 1,
    "seller can enter a physical receipt reference when the amount-only recovery snapshot has no saved reference");
Check(Scalar($"SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='{amountOnlySellerOperation}' AND bank_reference='SELLER-8899'") == 1,
    "seller-entered receipt reference is durably recorded as manual unverified evidence");
var otherSellerCannotRetry = false;
try { _ = service.CommitManualCardSale(new[] { line }, 0, sellerManualRecoveryPayments, sellerManualRecoveryOperation,
    "SELLER-7788", null, managerShift, "qa-manager", sellerManualRecoveryContext); }
catch (UnauthorizedAccessException) { otherSellerCannotRetry = true; }
Check(otherSellerCannotRetry, "another seller cannot retry the original seller's recovered manual-card invoice");

// Transaction-level negative cases: receipt, amount, payment split, discount and original unit price
// must all remain bound to the exact durable snapshot, even when the invoice total could match.
void SaveSellerManualSnapshot(string cacheKey, string operationKey, string reference, long cardAmount,
    long discount, IReadOnlyList<TiyaPos.PaymentAllocation> payments, long unitPrice = 100)
{
    var context = new SaleRecoveryContext(sellerUserId, "qa", "seller", "crash_snapshot", cacheKey,
        "رسید فیزیکی و اقلام فاکتور توسط فروشنده بررسی شد.");
    recovery.Save(cacheKey, "sales-cart", new
    {
        Lines = new[] { new { VariantId = id, Quantity = 1, UnitPriceToman = unitPrice } },
        DiscountToman = discount, OperationKey = operationKey, CustomerId = (long?)null,
        PendingManualReference = reference, PendingManualAmount = cardAmount,
        Recovery = context, PendingManualPayments = payments
    });
}
var invalidSellerManual = new[]
{
    (Key: "qa-seller-recovery-ref", Op: "qa-seller-recovery-ref-op", Ref: "SELLER-7789",
        Amount: approvalPrice, Discount: 0L, Payments: sellerManualRecoveryPayments, Price: approvalPrice,
        CallRef: "SELLER-CHANGED", CallAmount: approvalPrice, CallDiscount: 0L,
        CallPayments: sellerManualRecoveryPayments, CallPrice: approvalPrice, Name: "changed receipt reference"),
    (Key: "qa-seller-recovery-split", Op: "qa-seller-recovery-split-op", Ref: "SELLER-7790",
        Amount: approvalPrice, Discount: 0L, Payments: sellerManualRecoveryPayments, Price: approvalPrice,
        CallRef: "SELLER-7790", CallAmount: approvalPrice, CallDiscount: 0L,
        CallPayments: new[] { new TiyaPos.PaymentAllocation("نقدی", 1), new TiyaPos.PaymentAllocation("کارتخوان", approvalPrice - 1) },
        CallPrice: approvalPrice, Name: "changed payment allocation"),
    (Key: "qa-seller-recovery-discount", Op: "qa-seller-recovery-discount-op", Ref: "SELLER-7791",
        Amount: approvalPrice, Discount: 0L, Payments: sellerManualRecoveryPayments, Price: approvalPrice,
        CallRef: "SELLER-7791", CallAmount: approvalPrice, CallDiscount: 1L,
        CallPayments: sellerManualRecoveryPayments,
        CallPrice: approvalPrice + 1, Name: "changed recovery discount"),
    (Key: "qa-seller-recovery-price", Op: "qa-seller-recovery-price-op", Ref: "SELLER-7792",
        Amount: approvalPrice, Discount: 0L, Payments: sellerManualRecoveryPayments, Price: approvalPrice,
        CallRef: "SELLER-7792", CallAmount: approvalPrice + 1, CallDiscount: 0L,
        CallPayments: new[] { new TiyaPos.PaymentAllocation("کارتخوان", approvalPrice + 1) },
        CallPrice: approvalPrice + 1, Name: "changed original unit price")
};
foreach (var test in invalidSellerManual)
{
    SaveSellerManualSnapshot(test.Key, test.Op, test.Ref, test.Amount, test.Discount, test.Payments, test.Price);
    var changedLine = new CartLine
    {
        Variant = line.Variant with { SalePriceToman = test.CallPrice },
        Quantity = 1
    };
    Reject(() => service.CommitManualCardSale(new[] { changedLine }, test.CallDiscount,
        test.CallPayments, test.Op, test.CallRef, null, shift, "qa", new SaleRecoveryContext(
            sellerUserId, "qa", "seller", "crash_snapshot", test.Key,
            "رسید فیزیکی و اقلام فاکتور توسط فروشنده بررسی شد.")),
        "seller recovery rejects " + test.Name);
    Check(Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{test.Op}'") == 0,
        "rejected seller recovery creates no invoice: " + test.Name);
}

// A second active seller with a valid own login still cannot take ownership of the first seller's snapshot.
Exec("INSERT INTO app_users(username,display_name,role) VALUES('qa-second-seller','QA Second Seller','seller'); INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) SELECT id,'qa-second-seller',0 FROM app_users WHERE username='qa-second-seller';");
var secondSellerId = Scalar("SELECT id FROM app_users WHERE username='qa-second-seller'");
var secondSellerShift = Scalar("SELECT id FROM shift_sessions WHERE opened_by='qa-second-seller'");
var secondSellerCannotTakeRecovery = false;
try
{
    _ = service.CommitManualCardSale(new[] { line }, 0, sellerManualRecoveryPayments,
        sellerManualRecoveryOperation, "SELLER-7788", null, secondSellerShift, "qa-second-seller",
        new SaleRecoveryContext(secondSellerId, "qa-second-seller", "seller", "crash_snapshot",
            sellerManualRecoveryKey, "بازیابی توسط فروشنده دوم"));
}
catch (InvalidOperationException) { secondSellerCannotTakeRecovery = true; }
catch (UnauthorizedAccessException) { secondSellerCannotTakeRecovery = true; }
Check(secondSellerCannotTakeRecovery,
    "a different active seller cannot take ownership of the original seller's recovered manual-card sale");

// Preserve the total and payment amount while changing two original unit prices in opposite directions.
// This isolates the per-line price binding from simple total/amount validation.
var sellerPriceCacheKey = "qa-seller-recovery-price-lines";
var sellerPriceOperationKey = "qa-seller-recovery-price-lines-op";
var sellerPriceContext = new SaleRecoveryContext(sellerUserId, "qa", "seller", "crash_snapshot",
    sellerPriceCacheKey, "تطبیق قیمت اصلی اقلام");
var sellerPriceTotal = checked(approvalPrice + approvalPrice / 2);
var sellerPricePayments = new[] { new TiyaPos.PaymentAllocation("کارتخوان", sellerPriceTotal) };
recovery.Save(sellerPriceCacheKey, "sales-cart", new
{
    Lines = new[]
    {
        new { VariantId = id, Quantity = 1, UnitPriceToman = approvalPrice },
        new { VariantId = id, Quantity = 1, UnitPriceToman = approvalPrice / 2 }
    },
    DiscountToman = 0L, OperationKey = sellerPriceOperationKey, CustomerId = (long?)null,
    PendingManualReference = "SELLER-PRICE-1", PendingManualAmount = sellerPriceTotal,
    Recovery = sellerPriceContext, PendingManualPayments = sellerPricePayments
});
var changedPriceLines = new[]
{
    new CartLine { Variant = line.Variant with { SalePriceToman = approvalPrice + 1 }, Quantity = 1 },
    new CartLine { Variant = line.Variant with { SalePriceToman = approvalPrice / 2 - 1 }, Quantity = 1 }
};
Reject(() => service.CommitManualCardSale(changedPriceLines, 0, sellerPricePayments,
    sellerPriceOperationKey, "SELLER-PRICE-1", null, shift, "qa", sellerPriceContext),
    "seller recovery rejects changed original unit prices even when invoice total and card amount are unchanged");
Check(Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{sellerPriceOperationKey}'") == 0,
    "changed seller recovery prices create no invoice");
var reportsService = new ReportsService(db);
var todayReport = DateOnly.FromDateTime(DateTime.UtcNow);
Check(reportsService.GetRecoveredInvoices(todayReport, todayReport, managerAuditSession).Any(x => x.InvoiceNumber == sellerManualRecoveryInvoice),
    "manager daily report can inspect seller-attested recovered invoices");
var weekStartReport = todayReport.AddDays(-(((int)DateTime.UtcNow.DayOfWeek + 6) % 7));
Check(reportsService.GetRecoveredInvoices(weekStartReport, todayReport, managerAuditSession).Any(x => x.InvoiceNumber == sellerManualRecoveryInvoice),
    "manager weekly report can inspect recovered invoices");
var monthStartReport = new DateOnly(todayReport.Year, todayReport.Month, 1);
Check(reportsService.GetRecoveredInvoices(monthStartReport, todayReport, managerAuditSession).Any(x => x.InvoiceNumber == sellerManualRecoveryInvoice),
    "manager monthly report can inspect recovered invoices");
var sellerReportDenied = false;
try { _ = reportsService.GetRecoveredInvoices(todayReport, todayReport, new UserSession(sellerUserId, "qa", "QA", "seller")); }
catch (UnauthorizedAccessException) { sellerReportDenied = true; }
Check(sellerReportDenied, "seller cannot inspect recovered invoices through daily weekly or monthly reports");
var sellerSummaryDenied = false;
try { _ = reportsService.GetSummary(todayReport, todayReport, new UserSession(sellerUserId, "qa", "QA", "seller")); }
catch (UnauthorizedAccessException) { sellerSummaryDenied = true; }
Check(sellerSummaryDenied, "seller cannot inspect financial summary reports");
var dailySummary = reportsService.GetSummary(todayReport, todayReport, managerAuditSession);
var dailySalesCount = Scalar($"SELECT COUNT(*) FROM sales WHERE date(created_at)>=date('{todayReport:yyyy-MM-dd}') AND date(created_at)<date('{todayReport:yyyy-MM-dd}','+1 day')");
Check(dailySummary.SalesCount == dailySalesCount,
    "recovered invoice audit entries do not duplicate sales in manager daily financial totals");

var approvalStockBefore = Scalar($"SELECT stock_quantity FROM variants WHERE id={id}");
var approvalPayload = new
{
    Lines = new[] { new { VariantId = id, Quantity = 1, UnitPriceToman = approvalPrice } },
    DiscountToman = 0L,
    OperationKey = approvalOperationKey,
    CustomerId = (long?)null,
    PendingManualReference = "SELLER-1234",
    PendingManualAmount = approvalPrice - 20,
    Recovery = (SaleRecoveryContext?)null,
    PendingManualPayments = new[]
    {
        new TiyaPos.PaymentAllocation("نقدی", 20),
        new TiyaPos.PaymentAllocation("کارتخوان", approvalPrice - 20)
    }
};
recovery.Save(approvalCacheKey, "sales-cart", approvalPayload);
var approvalSnapshot = recovery.Get(approvalCacheKey)!;
var sellerDeniedManualApproval = false;
try { manualApprovalService.Approve(new UserSession(sellerUserId, "qa", "QA", "seller"), approvalSnapshot, "SELLER-1234", "رسید فیزیکی و مبلغ پرداخت بررسی شد."); }
catch (UnauthorizedAccessException) { sellerDeniedManualApproval = true; }
Check(sellerDeniedManualApproval, "seller cannot approve recovered manual-card payment");
var managerApprovedPayment = manualApprovalService.Approve(
    new UserSession(managerUserId, "qa-manager", "QA Manager", "manager"),
    approvalSnapshot, "BANK-1234", "رسید فیزیکی و مبلغ پرداخت بررسی شد.");
Check(managerApprovedPayment.BankReference == "BANK-1234" && managerApprovedPayment.CardAmountToman == approvalPrice - 20,
    "manager approval stores verified receipt reference and original card amount");
Check(managerApprovedPayment.Payments.Count == 2
    && managerApprovedPayment.Payments.Single(p => p.Method == "نقدی").AmountToman == 20
    && managerApprovedPayment.Payments.Single(p => p.Method == "کارتخوان").AmountToman == approvalPrice - 20,
    "manager approval preserves the exact mixed cash/card payment split");
Check(manualApprovalService.GetApproval(approvalSnapshot)?.ManagerUserId == managerUserId,
    "manager approval survives durable reload");
Check(Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{approvalOperationKey}'") == 0
    && Scalar($"SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='{approvalOperationKey}'") == 0
    && Scalar($"SELECT stock_quantity FROM variants WHERE id={id}") == approvalStockBefore,
    "manager approval itself creates no sale/payment and does not change stock");
Check(Scalar($"SELECT COUNT(*) FROM audit_log WHERE action='manual_payment_recovery_approved' AND entity_id='{approvalCacheKey}'") == 1,
    "manager approval writes a durable audit record");
RejectType<SqliteException>(() => Exec($"UPDATE manual_payment_recovery_approvals SET review_note='tampered' WHERE cache_key='{approvalCacheKey}'"),
    "manager payment approval record is immutable");
recovery.Save(approvalCacheKey, "sales-cart", approvalPayload);
Reject(() => manualApprovalService.Approve(
    new UserSession(managerUserId, "qa-manager", "QA Manager", "manager"),
    approvalSnapshot, "BANK-1234", "رسید فیزیکی و مبلغ پرداخت بررسی شد."),
    "manager approval rejects stale snapshot version");

var insufficientStockKey = "qa-manual-payment-insufficient-stock";
var impossibleQuantity = (int)approvalStockBefore + 1;
var impossibleTotal = checked(approvalPrice * impossibleQuantity);
recovery.Save(insufficientStockKey, "sales-cart", new
{
    Lines = new[] { new { VariantId = id, Quantity = impossibleQuantity, UnitPriceToman = approvalPrice } },
    DiscountToman = 0L,
    OperationKey = "qa-manual-payment-insufficient-stock-op",
    CustomerId = (long?)null,
    PendingManualReference = "SELLER-5678",
    PendingManualAmount = impossibleTotal,
    Recovery = (SaleRecoveryContext?)null,
    PendingManualPayments = new[] { new TiyaPos.PaymentAllocation("کارتخوان", impossibleTotal) }
});
Reject(() => manualApprovalService.Approve(
    new UserSession(managerUserId, "qa-manager", "QA Manager", "manager"),
    recovery.Get(insufficientStockKey)!, "BANK-5678", "رسید فیزیکی و اقلام پرداخت بررسی شدند."),
    "manager approval rejects insufficient current stock");
Check(Scalar($"SELECT COUNT(*) FROM manual_payment_recovery_approvals WHERE cache_key='{insufficientStockKey}'") == 0,
    "insufficient stock creates no manager approval");
var mismatchedPaymentKey = "qa-manual-payment-mismatch";
recovery.Save(mismatchedPaymentKey, "sales-cart", new
{
    Lines = new[] { new { VariantId = id, Quantity = 1, UnitPriceToman = approvalPrice } },
    DiscountToman = 0L,
    OperationKey = "qa-manual-payment-mismatch-op",
    CustomerId = (long?)null,
    PendingManualReference = "SELLER-9012",
    PendingManualAmount = approvalPrice,
    Recovery = (SaleRecoveryContext?)null,
    PendingManualPayments = new[] { new TiyaPos.PaymentAllocation("کارتخوان", approvalPrice - 1) }
});
Reject(() => manualApprovalService.Approve(
    new UserSession(managerUserId, "qa-manager", "QA Manager", "manager"),
    recovery.Get(mismatchedPaymentKey)!, "BANK-9012", "رسید فیزیکی و اقلام پرداخت بررسی شدند."),
    "manager approval rejects card amount/payment split mismatch");
Check(Scalar($"SELECT COUNT(*) FROM manual_payment_recovery_approvals WHERE cache_key='{mismatchedPaymentKey}'") == 0,
    "payment mismatch creates no manager approval");
var legacyPriceMissingKey = "qa-manual-payment-missing-price";
recovery.Save(legacyPriceMissingKey, "sales-cart", new
{
    Lines = new[] { new { VariantId = id, Quantity = 1 } },
    DiscountToman = 0L,
    OperationKey = "qa-manual-payment-missing-price-op",
    CustomerId = (long?)null,
    PendingManualReference = "SELLER-3456",
    PendingManualAmount = approvalPrice,
    Recovery = (SaleRecoveryContext?)null,
    PendingManualPayments = new[] { new TiyaPos.PaymentAllocation("کارتخوان", approvalPrice) }
});
Reject(() => manualApprovalService.Approve(
    new UserSession(managerUserId, "qa-manager", "QA Manager", "manager"),
    recovery.Get(legacyPriceMissingKey)!, "BANK-3456", "رسید فیزیکی و اقلام پرداخت بررسی شدند."),
    "legacy recovery without original unit price is not approved by guessing current price");
Check(Scalar($"SELECT COUNT(*) FROM manual_payment_recovery_approvals WHERE cache_key='{legacyPriceMissingKey}'") == 0,
    "legacy snapshot without price creates no manager approval");
RejectType<SqliteException>(() => Exec($"DELETE FROM manual_payment_recovery_approvals WHERE cache_key='{approvalCacheKey}'"),
    "manager payment approval cannot be deleted");


var competingReferenceRejected = false;
try
{
    service.CommitManualCardSale(new[] { line }, 0, card, "qa-competing-payment-operation",
        "BANK-1234", null, shift, "qa");
}
catch (InvalidOperationException) { competingReferenceRejected = true; }
Check(competingReferenceRejected && Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='qa-competing-payment-operation'") == 0,
    "manager-approved receipt reference is reserved against competing sales");

recovery.Save(approvalCacheKey, "sales-cart", new
{
    Lines = new[] { new { VariantId = id, Quantity = 2, UnitPriceToman = approvalPrice / 2 } },
    DiscountToman = 0L,
    OperationKey = approvalOperationKey,
    CustomerId = (long?)null,
    PendingManualReference = "SELLER-1234",
    PendingManualAmount = approvalPrice - 20,
    Recovery = (SaleRecoveryContext?)null,
    PendingManualPayments = new[]
    {
        new TiyaPos.PaymentAllocation("نقدی", 20),
        new TiyaPos.PaymentAllocation("کارتخوان", approvalPrice - 20)
    }
});
var changedSnapshotRejected = false;
try
{
    service.CommitManualCardSale(new[] { line }, 0, managerApprovedPayment.Payments,
        managerApprovedPayment.OperationKey, managerApprovedPayment.BankReference, null, shift, "qa",
        managerApprovedPayment.RecoveryContext);
}
catch (InvalidOperationException) { changedSnapshotRejected = true; }
Check(changedSnapshotRejected && Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{approvalOperationKey}'") == 0,
    "sale transaction rejects a recovery snapshot changed after manager approval");
recovery.Save(approvalCacheKey, "sales-cart", approvalPayload);

var alteredApprovedLinesRejected = false;
var alteredPriceLine = new CartLine { Variant = line.Variant with { SalePriceToman = approvalPrice / 2 }, Quantity = 2 };
try
{
    service.CommitManualCardSale(new[] { alteredPriceLine }, 0, managerApprovedPayment.Payments,
        managerApprovedPayment.OperationKey, managerApprovedPayment.BankReference, null, shift, "qa",
        managerApprovedPayment.RecoveryContext);
}
catch (InvalidOperationException) { alteredApprovedLinesRejected = true; }
Check(alteredApprovedLinesRejected && Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{approvalOperationKey}'") == 0,
    "sale transaction rejects changed item prices or quantities even when the invoice total is unchanged");

var forgedApprovalRejected = false;
try
{
    service.CommitManualCardSale(new[] { line }, 0, managerApprovedPayment.Payments,
        "qa-forged-manager-approval-operation", "FORGED1234", null, shift, "qa",
        managerApprovedPayment.RecoveryContext with { SourceId = "missing-manager-approval" });
}
catch (InvalidOperationException) { forgedApprovalRejected = true; }
Check(forgedApprovalRejected && Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='qa-forged-manager-approval-operation'") == 0,
    "sale transaction rejects forged manager context without matching immutable approval row");

var finalizedRecoveredManualInvoice = service.CommitManualCardSale(
    new[] { line }, 0, managerApprovedPayment.Payments, managerApprovedPayment.OperationKey,
    managerApprovedPayment.BankReference, null, shift, "qa", managerApprovedPayment.RecoveryContext);
Check(Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='{approvalOperationKey}' AND invoice_number='{finalizedRecoveredManualInvoice}'") == 1,
    "manager-approved recovery finalizes the original sale operation");
Check(Scalar($"SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='{approvalOperationKey}' AND p.method='کارتخوان' AND p.amount_toman={approvalPrice - 20} AND p.status='ثبت_دستی_بدون_تأیید_دستگاه'") == 1,
    "finalized recovery preserves the original manual payment without provider approval");
Check(Scalar($"SELECT COUNT(*) FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id WHERE s.operation_key='{approvalOperationKey}' AND a.tag='بازیابی' AND a.actor_user_id={managerUserId}") == 1,
    "finalized recovery retains manager approval attribution and recovery tag");
var stockAfterApprovedFinalization = Scalar($"SELECT stock_quantity FROM variants WHERE id={id}");
Check(stockAfterApprovedFinalization == approvalStockBefore - 1,
    "manager-approved recovery decrements stock exactly once");
var approvedRetryInvoice = service.CommitManualCardSale(
    new[] { line }, 0, managerApprovedPayment.Payments, managerApprovedPayment.OperationKey,
    managerApprovedPayment.BankReference, null, shift, "qa", managerApprovedPayment.RecoveryContext);
Check(approvedRetryInvoice == finalizedRecoveredManualInvoice
    && Scalar($"SELECT stock_quantity FROM variants WHERE id={id}") == stockAfterApprovedFinalization
    && Scalar($"SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='{approvalOperationKey}'") == 1,
    "manager-approved recovery retry is idempotent and does not repeat payment evidence or stock decrement");
var ordinaryCrashRecoveryContext = new SaleRecoveryContext(
    sellerUserId, "qa", "seller", "crash_snapshot", "qa-ordinary-crash-manual",
    "سبد بدون پرداخت قبلی پس از قطع برنامه بازیابی شد");
var ordinaryCrashManualInvoice = service.CommitManualCardSale(
    new[] { line }, 0, card, "qa-ordinary-crash-manual-operation",
    "FRESH12345", null, shift, "qa", ordinaryCrashRecoveryContext);
Check(Scalar($"SELECT COUNT(*) FROM sales WHERE operation_key='qa-ordinary-crash-manual-operation' AND invoice_number='{ordinaryCrashManualInvoice}'") == 1,
    "ordinary unpaid crash recovery can still complete a new manual card payment without manager recovery approval");


recovery.Clear("qa-amount-only-cart");
Check(!recovery.TryReserve("qa-sales-cart", "sales-cart", new RecoveryTestPayload(Array.Empty<RecoveryTestLine>(), 0, "other-operation")), "reservation cannot overwrite an existing unfinished cart");
Check(recovery.Get("qa-sales-cart")?.PayloadJson == savedRecovery!.PayloadJson, "failed reservation preserves existing recovery snapshot");
var changedRecovery = new RecoveryTestPayload(new[] { new RecoveryTestLine(id, 3) }, 25, "recover-operation-002");
recovery.Save("qa-sales-cart", "sales-cart", changedRecovery);
var staleCleanupSnapshot = savedRecovery!;
Check(recovery.ClearIfMatches(staleCleanupSnapshot) == false, "stale cleanup cannot erase a newer cart snapshot");
Check(recovery.Get("qa-sales-cart")?.PayloadJson == System.Text.Json.JsonSerializer.Serialize(changedRecovery), "newer cart snapshot survives stale cleanup");

// Two immediate saves of an identical payload must still produce distinct snapshot versions.
// This protects stale cleanup even when both saves happen within the same clock second/millisecond.
recovery.Save("qa-same-tick-save", "sales-cart", recoveryPayload);
var firstSameTickSnapshot = recovery.Get("qa-same-tick-save")!;
recovery.Save("qa-same-tick-save", "sales-cart", recoveryPayload);
var secondSameTickSnapshot = recovery.Get("qa-same-tick-save")!;
Check(firstSameTickSnapshot.PayloadJson == secondSameTickSnapshot.PayloadJson, "same-tick recovery scenario uses an identical payload");
Check(firstSameTickSnapshot.UpdatedAtStorage != secondSameTickSnapshot.UpdatedAtStorage, "repeated recovery save receives a distinct monotonic timestamp");
Check(!recovery.ClearIfMatches(firstSameTickSnapshot), "stale same-payload snapshot cannot clear a same-tick newer save");
Check(recovery.Get("qa-same-tick-save")?.UpdatedAtStorage == secondSameTickSnapshot.UpdatedAtStorage, "same-tick newer recovery snapshot remains durable");
Check(recovery.ClearIfMatches(secondSameTickSnapshot), "current same-tick recovery snapshot can be cleared");

// Corrupt recovery timestamps must fail closed instead of being silently exposed as DateTime.MinValue.
recovery.Save("qa-corrupt-timestamp", "sales-cart", recoveryPayload);
Exec("UPDATE recovery_cache SET updated_at='not-a-timestamp' WHERE cache_key='qa-corrupt-timestamp'");
RejectType<System.IO.InvalidDataException>(() => recovery.Get("qa-corrupt-timestamp"),
    "recovery Get rejects malformed persisted timestamp");
RejectType<InvalidDataException>(() => recovery.ListPending(),
    "manager pending list rejects malformed persisted timestamp");
Exec("UPDATE recovery_cache SET updated_at=CURRENT_TIMESTAMP WHERE cache_key='qa-corrupt-timestamp'");
Check(recovery.Get("qa-corrupt-timestamp") is not null,
    "recovery timestamp can be read after data repair");
recovery.Clear("qa-corrupt-timestamp");

// A legacy second-precision timestamp must safely advance to the new millisecond format.
recovery.Save("qa-legacy-timestamp-upgrade", "sales-cart", recoveryPayload);
Exec("UPDATE recovery_cache SET updated_at=strftime('%Y-%m-%d %H:%M:%S','now') WHERE cache_key='qa-legacy-timestamp-upgrade'");
var legacyTimestamp = recovery.Get("qa-legacy-timestamp-upgrade")!;
Check(legacyTimestamp.UpdatedAtStorage == legacyTimestamp.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
    "legacy second-precision recovery timestamp remains readable");
recovery.Save("qa-legacy-timestamp-upgrade", "sales-cart", recoveryPayload);
var upgradedTimestamp = recovery.Get("qa-legacy-timestamp-upgrade")!;
Check(upgradedTimestamp.UpdatedAtStorage != legacyTimestamp.UpdatedAtStorage && upgradedTimestamp.UpdatedAtStorage!.Length == 23,
    "saving a legacy recovery row upgrades it to a distinct millisecond timestamp");
Check(upgradedTimestamp.UpdatedAt >= legacyTimestamp.UpdatedAt,
    "legacy recovery timestamp never moves backwards during upgrade");
recovery.Clear("qa-legacy-timestamp-upgrade");

// A wall-clock rollback must not make a new save older than its durable predecessor.
recovery.Save("qa-clock-rollback", "sales-cart", recoveryPayload);
Exec("UPDATE recovery_cache SET updated_at='2099-01-01 00:00:00.000' WHERE cache_key='qa-clock-rollback'");
var futureSnapshot = recovery.Get("qa-clock-rollback")!;
recovery.Save("qa-clock-rollback", "sales-cart", recoveryPayload);
var afterClockRollback = recovery.Get("qa-clock-rollback")!;
Check(afterClockRollback.UpdatedAtStorage != futureSnapshot.UpdatedAtStorage,
    "clock rollback cannot reuse a previous recovery timestamp");
Check(afterClockRollback.UpdatedAt > futureSnapshot.UpdatedAt,
    "recovery timestamp remains monotonic when system clock moves backwards");
Check(!recovery.ClearIfMatches(futureSnapshot),
    "stale pre-rollback snapshot cannot clear the newer recovery save");
Check(recovery.ClearIfMatches(afterClockRollback),
    "current post-rollback recovery snapshot can be cleared");

// Even an identical payload and operation type is stale if a later durable save
// updated the snapshot timestamp after the UI selected its earlier version.
recovery.Save("qa-timestamp-cleanup", "sales-cart", recoveryPayload);
var timestampCleanupSnapshot = recovery.Get("qa-timestamp-cleanup")!;
Exec("UPDATE recovery_cache SET updated_at='2099-01-01 00:00:00' WHERE cache_key='qa-timestamp-cleanup'");
Check(!recovery.ClearIfMatches(timestampCleanupSnapshot), "stale cleanup rejects timestamp-only snapshot changes");
Check(recovery.Get("qa-timestamp-cleanup")?.PayloadJson == timestampCleanupSnapshot.PayloadJson, "timestamp-only stale cleanup preserves the newer snapshot");
recovery.Clear("qa-timestamp-cleanup");

var completedCartSnapshot = recovery.Get("qa-sales-cart")!;
Check(recovery.ClearIfMatches(completedCartSnapshot), "matching completed cart snapshot can be cleared");
Check(recovery.Get("qa-sales-cart") is null, "completed cart snapshot is removed");

// Simulate process loss after a committed sale but before clearing the cart recovery snapshot.
Exec($"UPDATE variants SET stock_quantity=10 WHERE id={id}");
var recoverySaleLine = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,10) };
var recoverySaleKey = "recovery-committed-sale";
var recoverySaleInvoice = service.CommitSale(new[] { recoverySaleLine }, 0, cash, recoverySaleKey, null, shift, "qa");
recovery.Save("qa-crash-cart", "sales-cart", new RecoveryTestPayload(new[] { new RecoveryTestLine(id, 1) }, 0, recoverySaleKey));
var crashSnapshot = recovery.Get("qa-crash-cart")!;
var crashPayload = recovery.Deserialize<RecoveryTestPayload>(crashSnapshot)!;
var retryInvoice = service.CommitSale(new[] { recoverySaleLine }, 0, cash, crashPayload.OperationKey!, null, shift, "qa");
Check(retryInvoice == recoverySaleInvoice, "recovered operation key returns original committed invoice after simulated crash");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='recovery-committed-sale'") == 1, "crash recovery retry cannot duplicate committed sale");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}") == 9, "crash recovery retry cannot decrement stock twice");
recovery.Clear("qa-crash-cart");

// Duplicate variant lines must consume stock cumulatively inside the same transaction.
Exec($"UPDATE variants SET stock_quantity=1 WHERE id={id}");
var duplicateLineA = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,1) };
var duplicateLineB = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,1) };
var duplicatePayments = new[] { new TiyaPos.PaymentAllocation("نقدی",200) };
Reject(()=>service.CommitSale(new[]{duplicateLineA,duplicateLineB},0,duplicatePayments,"duplicate-variant-overdraw",null,shift,"qa"),"duplicate variant lines cannot overdraw stock");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='duplicate-variant-overdraw'")==0,"duplicate variant overdraw rolls back sale header");
Check(Scalar("SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='duplicate-variant-overdraw'")==0,"duplicate variant overdraw rolls back payment rows");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==1,"duplicate variant overdraw rolls back first stock decrement");

// A valid repeated variant must also consume the combined quantity exactly once.
Exec($"UPDATE variants SET stock_quantity=2 WHERE id={id}");
var duplicateExactInvoice = service.CommitSale(new[]{duplicateLineA,duplicateLineB},0,duplicatePayments,"duplicate-variant-exact",null,shift,"qa");
Check(!string.IsNullOrWhiteSpace(duplicateExactInvoice), "duplicate variant exact-stock sale returns an invoice");
Check(Scalar("SELECT COUNT(*) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-variant-exact'")==1, "identical duplicate rows are consolidated into one invoice line");
Check(Scalar("SELECT SUM(l.quantity) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-variant-exact'")==2, "consolidated invoice line contains combined quantity");
Check(Scalar("SELECT SUM(l.line_total_toman) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-variant-exact'")==200, "consolidated invoice line preserves combined amount");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='duplicate-variant-exact'")==1, "duplicate variant exact-stock sale commits one header");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==0, "duplicate variant exact-stock sale consumes the full combined quantity");

// Stale UI stock snapshots must neither clamp aggregate quantity nor override actual database stock.
Exec($"UPDATE variants SET stock_quantity=2 WHERE id={id}");
var staleZeroA = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,0) };
var staleZeroB = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,0) };
var staleInvoice = service.CommitSale(new[]{staleZeroA,staleZeroB},0,duplicatePayments,"duplicate-stale-stock",null,shift,"qa");
Check(!string.IsNullOrWhiteSpace(staleInvoice), "database stock permits aggregated sale despite stale zero UI snapshot");
Check(Scalar("SELECT COUNT(*) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-stale-stock'")==1, "stale snapshot aggregate produces one line");
Check(Scalar("SELECT SUM(l.quantity) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-stale-stock'")==2, "stale snapshot does not clamp aggregate quantity");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==0, "stale snapshot sale decrements authoritative database stock");
var staleRetry = service.CommitSale(new[]{staleZeroA,staleZeroB},0,duplicatePayments,"duplicate-stale-stock",null,shift,"qa");
Check(staleRetry==staleInvoice, "aggregated stale-snapshot retry returns original invoice");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==0, "aggregated retry does not decrement stock twice");

// Mixed stale and fresh snapshots of the same item must still consolidate by actual sale identity.
Exec($"UPDATE variants SET stock_quantity=2 WHERE id={id}");
var mixedSnapshotA = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,0) };
var mixedSnapshotB = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,2) };
var mixedSnapshotInvoice = service.CommitSale(new[]{mixedSnapshotA,mixedSnapshotB},0,duplicatePayments,"duplicate-mixed-stock",null,shift,"qa");
Check(!string.IsNullOrWhiteSpace(mixedSnapshotInvoice), "mixed stock snapshots commit against database stock");
Check(Scalar("SELECT COUNT(*) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-mixed-stock'")==1, "mixed snapshots produce one invoice line");
Check(Scalar("SELECT SUM(l.quantity) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-mixed-stock'")==2, "mixed snapshots preserve combined quantity");
Check(Scalar("SELECT SUM(l.line_total_toman) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-mixed-stock'")==200, "mixed snapshots preserve combined amount");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==0, "mixed snapshots consume authoritative stock once");
Check(service.CommitSale(new[]{mixedSnapshotB,mixedSnapshotA},0,duplicatePayments,"duplicate-mixed-stock",null,shift,"qa")==mixedSnapshotInvoice, "reordered mixed snapshots retry original invoice");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='duplicate-mixed-stock'")==1, "mixed snapshot retry cannot duplicate sale");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==0, "mixed snapshot retry cannot decrement stock again");

// Different prices must remain separate invoice lines while consuming shared stock atomically.
Exec($"UPDATE variants SET stock_quantity=2 WHERE id={id}");
var priceA = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,100,2) };
var priceB = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,150,2) };
var pricePayments = new[]{new TiyaPos.PaymentAllocation("نقدی",250)};
var priceInvoice = service.CommitSale(new[]{priceA,priceB},0,pricePayments,"duplicate-different-price",null,shift,"qa");
Check(!string.IsNullOrWhiteSpace(priceInvoice), "different prices commit one invoice");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='duplicate-different-price'")==1, "different prices create one sale header");
Check(Scalar("SELECT COUNT(*) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-different-price'")==2, "different prices remain two invoice lines");
Check(Scalar("SELECT SUM(l.quantity) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-different-price'")==2, "different prices preserve total quantity");
Check(Scalar("SELECT SUM(l.line_total_toman) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-different-price'")==250, "different prices preserve total amount");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==0, "different prices consume shared stock");
Check(service.CommitSale(new[]{priceB,priceA},0,pricePayments,"duplicate-different-price",null,shift,"qa")==priceInvoice, "different price retry returns original invoice");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==0, "different price retry preserves stock");
var changedPrice = new CartLine { Variant = new ProductVariant(id,1,"QA","TIYA-DEMO-001",null,null,140,2) };
Reject(()=>service.CommitSale(new[]{priceA,changedPrice},0,new[]{new TiyaPos.PaymentAllocation("نقدی",240)},"duplicate-different-price",null,shift,"qa"),"changed unit price retry is rejected");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='duplicate-different-price'")==1, "changed price retry leaves one original invoice");
Check(Scalar("SELECT SUM(l.line_total_toman) FROM sale_lines l JOIN sales s ON s.id=l.sale_id WHERE s.operation_key='duplicate-different-price'")==250, "changed price retry preserves original invoice amount");
Check(Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==0, "changed price retry preserves stock");


// Re-initialize the production database as a fresh application start would; durable manual and verified evidence must survive.
var manualEvidenceBeforeRestart=Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence");
var verifiedEvidenceBeforeRestart=Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence");
var salesBeforeRestart=Scalar("SELECT COUNT(*) FROM sales");
db.Initialize();
Check(Scalar("SELECT COUNT(*) FROM manual_card_sale_evidence")==manualEvidenceBeforeRestart,"database re-initialization preserves manual card evidence");
Check(Scalar("SELECT COUNT(*) FROM verified_card_sale_evidence")==verifiedEvidenceBeforeRestart,"database re-initialization preserves verified card evidence");
Check(Scalar("SELECT COUNT(*) FROM sales")==salesBeforeRestart,"database re-initialization preserves committed sales");
Console.WriteLine("Production SQLite sales, payment, amount parsing, and recovery-cache tests passed. WPF interaction and physical hardware are not exercised.");

sealed record RecoveryTestLine(long VariantId, int Quantity);
sealed record RecoveryTestPayload(RecoveryTestLine[] Lines, long DiscountToman, string? OperationKey = null, long? CustomerId = null, string? PendingManualReference = null, long? PendingManualAmount = null);
