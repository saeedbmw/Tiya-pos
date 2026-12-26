using TiyaPos.Models;
using TiyaPos.Services;

var folder = Path.Combine(Path.GetTempPath(), "tiya-stage60-" + Guid.NewGuid());
Directory.CreateDirectory(folder);
Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(folder, "test.db"));
var db = new PosDatabase();
db.Initialize();
long Scalar(string sql) { using var c=db.OpenConnection(); using var q=c.CreateCommand(); q.CommandText=sql; return Convert.ToInt64(q.ExecuteScalar()); }
void Exec(string sql) { using var c=db.OpenConnection(); using var q=c.CreateCommand(); q.CommandText=sql; q.ExecuteNonQuery(); }
void Check(bool ok,string name) { if(!ok) throw new Exception("FAIL: "+name); Console.WriteLine("PASS | "+name); }
void Reject(Action a,string name) { try { a(); } catch(InvalidOperationException) { Check(true,name); return; } throw new Exception("FAIL: "+name); }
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
Reject(()=>Verified("card-ok",Approval("card-ok",101,"sim-provider-001")),"changed approval amount rejected on retry");
Check(Scalar("SELECT COUNT(*) FROM sales WHERE operation_key='card-ok'")==1 && Scalar($"SELECT stock_quantity FROM variants WHERE id={id}")==stock-2,"changed retry leaves committed sale unchanged");
Console.WriteLine("Production SQLite verified-card gate integration passed with simulated evidence only. No provider authentication or receipt printing tested.");
