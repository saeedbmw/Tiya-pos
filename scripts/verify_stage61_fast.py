#!/usr/bin/env python3
"""Fast Stage61 source-contract checks. Static only; never replaces .NET tests."""
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
checks = []

def check(name: str, passed: bool) -> None:
    checks.append((name, bool(passed)))
    print(f"{'PASS' if passed else 'FAIL'} | {name}")

def read(relative: str) -> str:
    path = ROOT / relative
    if not path.is_file():
        check(f"source exists: {relative}", False)
        return ""
    return path.read_text(encoding="utf-8-sig")

backup = read("src/TiyaPos.Desktop/Services/BackupService.cs")
backup_tests = read("tests/TiyaPos.Stage61.Tests/BackupServiceTests.cs")
recovery_tests = read("tests/TiyaPos.Stage61.Tests/RecoveryCacheServiceTests.cs")
auth_tests = read("tests/TiyaPos.Stage61.Tests/AuthServiceTests.cs")
inventory_tests = read("tests/TiyaPos.Stage61.Tests/InventoryServiceAuthorizationTests.cs")
purchase_tests = read("tests/TiyaPos.Stage61.Tests/InventoryPurchaseRecoveryTests.cs")
integration_tests = read("tests/TiyaPos.Stage61.Tests/Stage61DatabaseIntegrationTests.cs")
shift_tests = read("tests/TiyaPos.Stage61.Tests/ShiftServiceAuthorizationTests.cs")
reports = read("src/TiyaPos.Desktop/Services/ReportsService.cs")
recovery_cache = read("src/TiyaPos.Desktop/Services/RecoveryCacheService.cs")
manager_api = read("src/TiyaPos.ManagerApi/Program.cs")
manager_push = read("src/TiyaPos.ManagerApi/Services/PushDeliveryWorker.cs")
manager_pwa = read("src/TiyaPos.ManagerPwa/app.js")
relay_server = read("src/TiyaPos.RelayServer/Program.cs")
relay_agent = read("src/TiyaPos.RelayAgent/Program.cs")
sales_service = read("src/TiyaPos.Desktop/Services/SalesService.cs")
shift_service = read("src/TiyaPos.Desktop/Services/ShiftService.cs")
customer_service = read("src/TiyaPos.Desktop/Services/CustomerService.cs")
inventory_service = read("src/TiyaPos.Desktop/Services/InventoryService.cs")
inventory_tests = read("tests/TiyaPos.Stage61.Tests/InventoryServiceAuthorizationTests.cs")
feature_profile = read("src/TiyaPos.Desktop/Configuration/FeatureProfile.cs")
v1_profile = read("config/v1.profile.json")
manager_api_html = read("src/TiyaPos.ManagerApi/wwwroot/index.html")
manager_api_js = read("src/TiyaPos.ManagerApi/wwwroot/app.js")
manager_api_project = read("src/TiyaPos.ManagerApi/TiyaPos.ManagerApi.csproj")
relay_server_project = read("src/TiyaPos.RelayServer/TiyaPos.RelayServer.csproj")

check("manual and caller-requested automatic backups revalidate persisted manager identity", "return CreateBackupCore(destinationPath, actor, automatic, systemActor: false);" in backup and "var managerName = RequireManager(actor);" in backup)
check("backup destination cannot overwrite live database", 'string.Equals(fullPath, database.DatabasePath, StringComparison.OrdinalIgnoreCase)' in backup)
check("backup uses unique temporary sibling files", 'Guid.NewGuid().ToString("N") + ".tmp"' in backup)
check("SQLite backup is validated before publishing", "source.BackupDatabase(destination);" in backup and "ValidateDatabase(destination);" in backup)
check("backup database and manifest are published from staging files without overwriting existing artifacts", "File.Move(temp, fullPath);" in backup and "File.Move(manifestTemp, manifestPath);" in backup and "File.Exists(fullPath) || File.Exists(manifestPath)" in backup)
check("backup manifest is published before database commit marker", backup.find("File.Move(manifestTemp, manifestPath);") >= 0 and backup.find("File.Move(manifestTemp, manifestPath);") < backup.find("File.Move(temp, fullPath);"))
check("restore requires a persisted active manager identity", "var managerName = RequireManager(actor);" in backup and "role='manager' AND is_active=1" in backup)
check("restore validates source before emergency snapshot", backup.find("ValidateDatabase(source);") >= 0 and backup.find("ValidateDatabase(source);") < backup.find("var emergency ="))
check("restore creates a manager-authorized emergency backup before replacing live database", backup.find("CreateBackupCore(emergency, actor, automatic: true, systemActor: false);") >= 0 and backup.find("CreateBackupCore(emergency, actor, automatic: true, systemActor: false);") < backup.find("backup.BackupDatabase(live);"))
check("database integrity check is enforced", "PRAGMA integrity_check;" in backup and 'string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase)' in backup)
check("foreign-key violations are checked", "PRAGMA foreign_key_check;" in backup)
check("required TIYA core tables are validated", all(f'"{table}"' in backup for table in ("products", "variants", "sales", "sale_payments", "app_users", "audit_log", "store_settings", "recovery_cache")))
check("automatic backup reuse requires a valid automatic manifest", "if (!IsValidManifest(path) || !IsAutomaticBackup(path)) return false;" in backup)
check("automatic retention is capped at thirty", "private const int AutomaticRetention = 30;" in backup and "files.Skip(AutomaticRetention)" in backup)
check("automatic retention excludes manual snapshots", '.Where(IsAutomaticBackup)' in backup)
check("manual snapshots with automatic-looking names have regression coverage", "Automatic_backup_retention_preserves_multiple_manual_snapshots_with_automatic_prefix" in backup_tests)
check("manual snapshots are not reused as daily automatic backups", "Create_automatic_daily_backup_does_not_reuse_manual_snapshot_with_automatic_prefix" in backup_tests)
check("corrupt restore is rejected before live database mutation", "Restore_rejects_corrupt_backup_before_touching_live_database" in backup_tests)
check("missing or malformed manifests cannot be reused", "Create_automatic_backup_does_not_reuse_snapshot_when_manifest_is_missing" in backup_tests and "Create_automatic_backup_does_not_reuse_snapshot_when_manifest_is_malformed" in backup_tests)
check("recovery cache retains five-minute default checkpoint", "Checkpoint_interval_defaults_to_five_minutes" in recovery_tests)
check("concurrent recovery reservation has exactly one winner coverage", "Concurrent_reservations_for_same_key_allow_exactly_one_winner" in recovery_tests)
check("stale recovery cleanup preserves newer snapshot", "ClearIfMatches_preserves_newer_snapshot_when_stale_payload_is_supplied" in recovery_tests)
check("authentication lockout after five failures is covered", "Authenticate_locks_account_after_five_failed_attempts" in auth_tests)
check("inventory seller permissions are covered", "Seller_cannot_register_purchase_or_supplier_payment" in inventory_tests and "Seller_cannot_adjust_stock_or_complete_stocktake" in inventory_tests)
check("recovered purchase idempotency and rollback are covered", "Recovered_purchase_commits_once_and_clears_only_its_completed_draft" in purchase_tests and "Failed_recovered_purchase_keeps_draft_and_rolls_back_all_receipt_stock_and_ledger_writes" in purchase_tests)
check("sales recovery and atomic rollback are covered", "Sales_recovery_restart_restores_original_operation_and_commits_exactly_once" in integration_tests and "Insufficient_stock_rolls_back_sale_payment_stock_movement_and_audit" in integration_tests)
check("card-number data is explicitly excluded by contract tests", "Payment_allocation_contract_contains_no_cardholder_or_card_number_field" in integration_tests)
check("single-shift cash reconciliation is covered", "CloseShift_calculates_expected_cash_from_active_cash_sales_and_cash_movements_only" in shift_tests)
check("cash drawer cannot be overdrawn by cash-out", "if (expectedCash < 0 || amount > expectedCash)" in shift_service and "Cash_out_cannot_exceed_available_cash_and_rejected_attempt_writes_nothing" in shift_tests)
check("new sales validate current active product and price snapshots", "if (currentPrice != line.UnitPrice)" in sales_service and "Sales_rejects_stale_catalog_price_without_persisting_any_effects" in integration_tests and "Sales_rejects_inactive_parent_product_and_forged_product_identity_without_side_effects" in integration_tests)
check("customer mobile normalization rejects malformed numbers and normalizes Persian digits", r"'\u06F0'" in customer_service and "return string.Empty;" in customer_service and "Customer_save_normalizes_mobile" in integration_tests)
check("supplier check due dates are validated with PersianCalendar", "new PersianCalendar().ToDateTime" in inventory_service and "Supplier_check_due_date_rejects_invalid_persian_date_without_side_effects" in inventory_tests and "Supplier_check_due_date_normalizes_persian_digits_and_validates_calendar_date" in inventory_tests)
check("all report date ranges reject reversed dates", reports.count("if (to < from)") >= 5 and "Top_product_and_expense_reports_reject_reversed_date_ranges" in integration_tests)
check("remote power commands are removed from Relay and PWA", "power.request" not in relay_server and "power.request" not in relay_agent and "powerShutdown" not in manager_api_html and "powerShutdown" not in manager_api_js)
check("legacy returns module is absent and remote power-off is hard-disabled", "returnsAndExchanges" not in feature_profile and "returnsAndExchanges" not in v1_profile and '"remotePowerOff": true' in v1_profile)
check("desktop report date filters use invariant Gregorian formatting", 'ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)' in reports)
check("manager API date parameters use invariant Gregorian formatting", 'ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)' in manager_api)
check("manager push delivery uses invariant date keys", 'ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)' in manager_push)
check("recovery-cache timestamps parse independently of Windows culture", "CultureInfo.InvariantCulture, DateTimeStyles.None" in recovery_cache)
check("manager API report queries exclude cancelled invoices", "cancelled_at IS NULL" in manager_api)
check("manager API has no active legacy-return reporting", all(token not in manager_api for token in ("sales_returns", "returnsToman", "sales_return.created")))
check("manager PWA has no legacy-return metric or category", all(token not in manager_pwa for token in ("reportReturns", "returnsToman", "sales_return", "\u0645\u0631\u062c\u0648\u0639\u06cc")))
check("manager push notifications have no legacy-return event", "sales_return" not in manager_push)
check("relay device identifiers are parsed with invariant culture", "long.Parse(ticket.DeviceId, CultureInfo.InvariantCulture)" in relay_server)
check("manager API dependencies pin the current SQLite and Fido2 ASP.NET packages", 'Include="SQLitePCLRaw.bundle_e_sqlite3" Version="2.1.14"' in manager_api_project and 'Include="Fido2.AspNet" Version="4.3.3"' in manager_api_project and 'Include="Newtonsoft.Json" Version="13.0.3"' in manager_api_project)
check("relay dependencies pin the current SQLite and Fido2 ASP.NET packages", 'Include="SQLitePCLRaw.bundle_e_sqlite3" Version="2.1.14"' in relay_server_project and 'Include="Fido2.AspNet" Version="4.3.3"' in relay_server_project)

failed = [name for name, passed in checks if not passed]
print(f"SUMMARY {len(checks) - len(failed)}/{len(checks)} passed")
print("SCOPE: static source/test-contract checks only; no C# compilation, SQLite execution, WPF UI or hardware test.")
if failed:
    print("FAILED CHECKS: " + "; ".join(failed))
    sys.exit(1)
