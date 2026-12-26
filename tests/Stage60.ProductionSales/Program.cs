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
Console.WriteLine("Production SQLite baseline passed. Verified-card internal path is not yet exercised.");
