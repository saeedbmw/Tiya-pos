// Stage60 hardware simulation only; no physical device or live payment.
var failures = new List<string>();
void Check(string name, bool condition) { Console.WriteLine((condition ? "PASS" : "FAIL") + " | " + name); if (!condition) failures.Add(name); }
var scanner = new Scanner(); var printer = new Printer(); var terminal = new Terminal();
Check("scanner accepts barcode", scanner.Scan("1234567890123") == "1234567890123");
Check("scanner rejects blank input", scanner.Scan(" ") is null);
Check("scanner preserves leading zero", scanner.Scan("00123") == "00123");
Check("scanner rejects oversized input", scanner.Scan(new string('1',129)) is null);
Check("scanner trims whitespace", scanner.Scan(" 123 ") == "123");
Check("printer records receipt once", printer.Print("receipt-1") && !printer.Print("receipt-1"));
Check("printer offline rejects printing", !printer.Print("receipt-2", false));
Check("printer recovers after offline", printer.Print("receipt-2"));
Check("printer rejects blank receipt", !printer.Print(" "));
Check("printer keeps receipt identities separate", printer.Print("receipt-3"));
Check("terminal approves simulated payment", terminal.Pay("sale-1", 23500000, "approved") == "approved");
Check("terminal declines simulated payment", terminal.Pay("sale-2", 100, "declined") == "declined");
Check("terminal timeout remains unknown on retry", terminal.Pay("sale-3", 100, "timeout") == "unknown" && terminal.Pay("sale-3", 100, "approved") == "unknown");
Check("terminal rejects invalid amount", terminal.Pay("sale-4", 0, "approved") == "invalid");
Check("terminal rejects changed retry amount", terminal.Pay("sale-1", 200, "approved") == "conflict");
Check("terminal repeats approval idempotently", terminal.Pay("sale-1", 23500000, "approved") == "approved");
Check("terminal decline stays final", terminal.Pay("sale-2", 100, "approved") == "declined");
Check("terminal rejects negative amount", terminal.Pay("sale-5", -1, "approved") == "invalid");
Check("terminal independent transaction", terminal.Pay("sale-6", 100, "approved") == "approved");
Environment.ExitCode = failures.Count == 0 ? 0 : 1;
sealed class Scanner { public string? Scan(string value) { var s=value.Trim(); return s.Length is > 0 and <= 128 ? s : null; } }
sealed class Printer { readonly HashSet<string> printed = new(); public bool Print(string id, bool online = true) => !string.IsNullOrWhiteSpace(id) && online && printed.Add(id); }
sealed class Terminal { readonly Dictionary<string,(long amount,string result)> transactions = new(); public string Pay(string id,long amount,string response) { if (amount <= 0) return "invalid"; if (transactions.TryGetValue(id,out var prior)) return prior.amount == amount ? prior.result : "conflict"; var result = response switch { "approved" => "approved", "declined" => "declined", _ => "unknown" }; transactions[id]=(amount,result); return result; } }
