from pathlib import Path
import sqlite3

root = Path(__file__).resolve().parents[1]
api = (root / "src/TiyaPos.ManagerApi/Program.cs").read_text(encoding="utf-8")
js = (root / "src/TiyaPos.ManagerPwa/app.js").read_text(encoding="utf-8")
html = (root / "src/TiyaPos.ManagerPwa/index.html").read_text(encoding="utf-8")
sw = (root / "src/TiyaPos.ManagerPwa/sw.js").read_text(encoding="utf-8")
gateway = (root / "src/TiyaPos.SecureGateway/Program.cs").read_text(encoding="utf-8")
relay = (root / "src/TiyaPos.RelayServer/Program.cs").read_text(encoding="utf-8")
served_js = (root / "src/TiyaPos.ManagerApi/wwwroot/app.js").read_text(encoding="utf-8")
checks = {
    "report endpoint manager-only": "/api/manager/report" in api and 'RequireRole("manager")' in api[api.index("/api/manager/report"):api.index("/api/manager/low-stock")],
    "low-stock endpoint manager-only": "/api/manager/low-stock" in api and 'RequireRole("manager")' in api[api.index("/api/manager/low-stock"):api.index("/api/manager/notifications")],
    "activity endpoint manager-only": "/api/manager/notifications" in api and 'RequireRole("manager")' in api[api.index("/api/manager/notifications"):api.index("var apiUrl")],
    "date range capped at 93 days": "end.DayNumber - start.DayNumber > 92" in api,
    "parameterized report SQL": "$f" in api and "$t" in api and 'AddWithValue("$f"' in api,
    "PWA report UI controls present": all(x in html for x in ["reportFrom", "reportTo", "reportSales", "dailyReport", "topProducts"]),
    "PWA low-stock and activity UI present": all(x in html for x in ["lowStockList", "activityList", "enableNotifications"]),
    "browser notification requires explicit permission": "Notification.requestPermission()" in js and "notificationPermission==='granted'" in js,
    "polling interval bounded to 60 seconds": "},60000)" in js,
    "service worker never caches API": "if(url.pathname.startsWith('/api/')){event.respondWith(fetch(request));return;}" in sw,
    "service worker cache version bumped": "tiya-manager-pwa-v16" in sw,
    "served API wwwroot assets match PWA": all((root / "src/TiyaPos.ManagerPwa" / n).read_bytes() == (root / "src/TiyaPos.ManagerApi/wwwroot" / n).read_bytes() for n in ["app.js", "index.html", "styles.css", "sw.js", "manifest.webmanifest"]),
}

checks.update({
    "PWA uses same-origin API for local and gateway hosting": "const API = location.origin;" in js and "location.hostname}:5187" not in js,
    "served PWA script matches reference": js == served_js,
    "remote access requires complete Relay configuration": "if (v1RemoteAccessEnabled &&" in api and "relayDeviceSyncSecret is null || relayAgentAllowlist.Count == 0" in api,
    "pairing sync requires both Relay origin and device-sync secret": "var relayConfigured = !string.IsNullOrWhiteSpace(relayOriginText) && relayDeviceSyncSecret is not null;" in api,
    "remote ticket endpoint requires manager role": 'app.MapPost("/api/manager/relay/ticket"' in api and 'RequireRole("manager")' in api[api.index('app.MapPost("/api/manager/relay/ticket"'):api.index('app.MapGet("/api/manager/summary"')],
    "gateway proxies HTTPS HTTP only, not WebSocket": "WEBSOCKET_NOT_SUPPORTED_ON_MANAGER_GATEWAY" in gateway and "if (!context.Request.IsHttps)" in gateway,
    "relay requires explicit HTTPS manager WebSocket origins": "TIYA_MANAGER_PWA_ORIGINS" in relay and 'parsedOrigin.Scheme != "https"' in relay and "managerOrigins.Contains(parsedOrigin.GetLeftPart(UriPartial.Authority))" in relay,
    "relay validates device-bound one-time tickets": "TryValidateTicket(ticketProtocol[12..], agentId, ticketSecret" in relay and "replayStore.TryConsumeAsync" in relay,
    "PWA opens direct WSS relay with issued ticket": "new WebSocket(issued.websocketUrl,[issued.subprotocol,'tiya-ticket.'+issued.ticket])" in js,
})

db = sqlite3.connect(":memory:")
db.executescript("""
CREATE TABLE sales(id INTEGER, created_at TEXT, total_toman INTEGER);
CREATE TABLE expenses(id INTEGER, created_at TEXT, amount_toman INTEGER);
CREATE TABLE sale_lines(id INTEGER, sale_id INTEGER, product_name_snapshot TEXT, color_snapshot TEXT, size_snapshot TEXT, quantity INTEGER, line_total_toman INTEGER);
CREATE TABLE audit_log(id INTEGER, actor TEXT, action TEXT, entity_type TEXT, entity_id TEXT, created_at TEXT);
CREATE TABLE products(id INTEGER, name TEXT);
CREATE TABLE variants(id INTEGER, product_id INTEGER, size TEXT, color TEXT, stock_quantity INTEGER, min_stock_quantity INTEGER, is_active INTEGER);
INSERT INTO sales VALUES(1,'2026-12-24 10:00:00',1000),(2,'2026-12-23 10:00:00',500);
INSERT INTO expenses VALUES(1,'2026-12-24 12:00:00',50);
INSERT INTO sale_lines VALUES(1,1,'پیراهن','آبی','۴۰',2,1000),(2,2,'شلوار','مشکی','۳۸',1,500);
INSERT INTO audit_log VALUES(1,'manager','sale.created','sale','1','2026-12-24 10:00:00');
INSERT INTO products VALUES(1,'پیراهن');
INSERT INTO variants VALUES(1,1,'۴۰','آبی',1,2,1);
""")
start, end = "2026-12-23", "2026-12-24"
query = """WITH s AS (SELECT id,total_toman FROM sales WHERE date(created_at)>=date(?) AND date(created_at)<date(?,'+1 day'))
SELECT (SELECT COUNT(*) FROM s), COALESCE((SELECT SUM(total_toman) FROM s),0),
COALESCE((SELECT SUM(amount_toman) FROM expenses WHERE date(created_at)>=date(?) AND date(created_at)<date(?,'+1 day')),0)"""
values = db.execute(query, (start, end, start, end)).fetchone()
checks["report totals SQL executes against sales and expenses only"] = values == (2, 1500, 50)
daily = db.execute("SELECT date(s.created_at),COUNT(*),COALESCE(SUM(s.total_toman),0) FROM sales s WHERE date(s.created_at)>=date(?) AND date(s.created_at)<date(?,'+1 day') GROUP BY date(s.created_at) ORDER BY date(s.created_at)", (start, end)).fetchall()
checks["daily sales aggregation SQL executes"] = len(daily) == 2 and daily[1][2] == 1000
top = db.execute("SELECT product_name_snapshot,COALESCE(color_snapshot,''),COALESCE(size_snapshot,''),SUM(quantity),SUM(line_total_toman) FROM sale_lines sl JOIN sales s ON s.id=sl.sale_id WHERE date(s.created_at)>=date(?) AND date(s.created_at)<date(?,'+1 day') GROUP BY product_name_snapshot,color_snapshot,size_snapshot ORDER BY 4 DESC,5 DESC LIMIT 10", (start, end)).fetchall()
checks["top products SQL executes"] = len(top) == 2 and top[0][0] == "پیراهن"
low = db.execute("SELECT p.name,COALESCE(v.size,''),COALESCE(v.color,''),v.stock_quantity,v.min_stock_quantity FROM variants v JOIN products p ON p.id=v.product_id WHERE v.is_active=1 AND v.stock_quantity<=v.min_stock_quantity ORDER BY v.stock_quantity,p.name LIMIT 100").fetchall()
checks["low stock SQL executes"] = len(low) == 1 and low[0][0] == "پیراهن"
for name, ok in checks.items():
    print(("PASS" if ok else "FAIL") + " | " + name)
if not all(checks.values()):
    raise SystemExit(1)
print(f"PASS | total {len(checks)} checks")
