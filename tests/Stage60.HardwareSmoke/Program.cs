// Stage60 hardware simulation only; no physical device or live payment.
var failures = new List<string>();
void Check(string name, bool condition) { Console.WriteLine((condition ? "PASS" : "FAIL") + " | " + name); if (!condition) failures.Add(name); }
var scanner = new Scanner(); var printer = new Printer(); var drawer = new Drawer(); var terminal = new Terminal();
Check("scanner accepts barcode", scanner.Scan("1234567890123") == "1234567890123");
Check("scanner rejects blank input", scanner.Scan(" ") is null);
Check("printer records receipt once", printer.Print("receipt-1") && !printer.Print("receipt-1"));
Check("printer offline rejects printing", !printer.Print("receipt-2", false));
Check("drawer opens for cash sale", drawer.Open("cash", "sale-1"));
Check("drawer rejects card sale", !drawer.Open("card", "sale-2"));
Check("terminal approves simulated payment", terminal.Pay("sale-1", 23500000, "approved") == "approved");
Check("terminal declines simulated payment", terminal.Pay("sale-2", 100, "declined") == "declined");
Check("terminal timeout remains unknown on retry", terminal.Pay("sale-3", 100, "timeout") == "unknown" && terminal.Pay("sale-3", 100, "approved") == "unknown");
Check("terminal rejects invalid amount", terminal.Pay("sale-4", 0, "approved") == "invalid");
Environment.ExitCode = failures.Count == 0 ? 0 : 1;
sealed class Scanner { public string? Scan(string value) => string.IsNullOrWhiteSpace(value) ? null : value; }
sealed class Printer { readonly HashSet<string> printed = new(); public bool Print(string id, bool online = true) => online && printed.Add(id); }
sealed class Drawer { readonly HashSet<string> opened = new(); public bool Open(string method, string id) => method == "cash" && opened.Add(id); }
sealed class Terminal { readonly Dictionary<string,(long amount,string result)> transactions = new(); public string Pay(string id,long amount,string response) { if (amount <= 0) return "invalid"; if (transactions.TryGetValue(id,out var prior)) return prior.amount == amount ? prior.result : "conflict"; var result = response switch { "approved" => "approved", "declined" => "declined", _ => "unknown" }; transactions[id]=(amount,result); return result; } }
