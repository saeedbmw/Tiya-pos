// Stage60 B3: isolated sales orchestration model; no production payment integration.
var failures = new List<string>();
void Check(string name, bool ok) { Console.WriteLine((ok ? "PASS" : "FAIL") + " | " + name); if (!ok) failures.Add(name); }
var catalog = new Dictionary<string,long> { ["00123"] = 1000, ["456"] = 2500 };
var terminal = new FakeTerminal(); var printer = new FakePrinter(); var sales = new SaleFlow(catalog, terminal, printer);
Check("unknown barcode rejected", !sales.Scan("unknown"));
Check("barcode leading zero preserved", sales.Scan("00123"));
Check("second product scanned", sales.Scan("456"));
Check("total calculated", sales.Total == 3500);
terminal.Next = PaymentResult.Declined;
Check("decline blocks sale", sales.Pay("declined") == PaymentResult.Declined && sales.SaleCount == 0 && printer.Count == 0);
terminal.Next = PaymentResult.Unknown;
Check("disconnect blocks sale", sales.Pay("timeout") == PaymentResult.Unknown && sales.SaleCount == 0 && printer.Count == 0);
terminal.Next = PaymentResult.Approved;
Check("unknown retry stays unresolved", sales.Pay("timeout") == PaymentResult.Unknown && sales.SaleCount == 0);
Check("new approved operation settles once", sales.Pay("approved") == PaymentResult.Approved && sales.SaleCount == 1 && printer.Count == 1);
Check("duplicate approval does not duplicate sale or receipt", sales.Pay("approved") == PaymentResult.Approved && sales.SaleCount == 1 && printer.Count == 1);
Check("changed amount rejected", sales.Scan("456") && sales.Pay("approved") == PaymentResult.Conflict && sales.SaleCount == 1);
Check("empty cart rejected", new SaleFlow(catalog, terminal, printer).Pay("empty") == PaymentResult.Invalid);

var calls = 0;
string Commit() { calls++; return "invoice"; }
bool Blocked(TiyaPos.Services.VerifiedCardApproval? a, long amount=3500) { try { TiyaPos.Services.VerifiedCardSaleGate.Commit("gate-1",amount,a,Commit); return false; } catch (InvalidOperationException) { return true; } }
Check("gate blocks missing approval", Blocked(null) && calls == 0);
Check("gate blocks wrong operation", Blocked(new("other",3500,"provider-1")) && calls == 0);
Check("gate blocks wrong amount", Blocked(new("gate-1",1,"provider-1")) && calls == 0);
Check("gate blocks blank provider id", Blocked(new("gate-1",3500," ")) && calls == 0);
Check("gate blocks zero amount", Blocked(new("gate-1",0,"provider-1"),0) && calls == 0);
Check("gate invokes commit only after matching approval", TiyaPos.Services.VerifiedCardSaleGate.Commit("gate-1",3500,new("gate-1",3500,"provider-1"),Commit) == "invoice" && calls == 1);

Environment.ExitCode = failures.Count == 0 ? 0 : 1;
enum PaymentResult { Approved, Declined, Unknown, Conflict, Invalid }
sealed class FakeTerminal {
 public PaymentResult Next { get; set; }
 readonly Dictionary<string,(long amount,PaymentResult result)> attempts = new();
 public PaymentResult Pay(string id,long amount) {
  if (amount <= 0 || string.IsNullOrWhiteSpace(id)) return PaymentResult.Invalid;
  if (attempts.TryGetValue(id,out var prior)) return prior.amount == amount ? prior.result : PaymentResult.Conflict;
  attempts[id]=(amount,Next); return Next;
 }
}
sealed class FakePrinter { readonly HashSet<string> printed = new(); public int Count => printed.Count; public bool Print(string id) => printed.Add(id); }
sealed class SaleFlow(Dictionary<string,long> catalog,FakeTerminal terminal,FakePrinter printer) {
 readonly List<long> cart = new(); readonly Dictionary<string,long> committed = new();
 public long Total => cart.Sum(); public int SaleCount => committed.Count;
 public bool Scan(string code) { if (!catalog.TryGetValue(code.Trim(),out var price)) return false; cart.Add(price); return true; }
 public PaymentResult Pay(string id) {
  var amount = Total;
  if (amount <= 0) return PaymentResult.Invalid;
  var result = terminal.Pay(id,amount);
  if (result != PaymentResult.Approved) return result;
  if (committed.TryGetValue(id,out var prior)) return prior == amount ? result : PaymentResult.Conflict;
  committed.Add(id,amount); printer.Print(id); return result;
 }
}
