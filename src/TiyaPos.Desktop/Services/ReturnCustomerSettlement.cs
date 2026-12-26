using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using TiyaPos.Models;

namespace TiyaPos.Services;

/// <summary>
/// Writes the customer-side effects of a credit-invoice return.
/// Must be called with the same open SQLite transaction used by ReturnsService.Commit.
/// </summary>
internal static class ReturnCustomerSettlement
{
    public const string CreditMethod = "اعتبار مشتری";
    public const string CashMethod = "بازپرداخت نقدی";
    public const string CustomerCreditMethodId = "customer_credit";
    public const string CashMethodId = "cash";

    public static long GetOutstandingDebt(SqliteConnection db, SqliteTransaction tx, long customerId)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COALESCE(SUM(CASE
                WHEN entry_type='debt' THEN amount_toman
                WHEN entry_type='payment' THEN -amount_toman
                ELSE 0 END),0)
            FROM customer_ledger WHERE customer_id=$customer
            """;
        cmd.Parameters.AddWithValue("$customer", customerId);
        var balance = Convert.ToInt64(cmd.ExecuteScalar());
        if (balance < 0)
            throw new InvalidOperationException("مانده دفتر بدهی مشتری منفی است؛ ابتدا مغایرت حساب باید بررسی شود.");
        return balance;
    }

    public static string Apply(
        SqliteConnection db, SqliteTransaction tx, long returnId, long saleId, long customerId,
        ReturnDebtAllocation allocation, string? excessMethodId, string? excessMethodTitle, string? reference, string operationKey, UserSession actor)
    {
        var settlementStatus = "ثبت_شده";
        if (allocation.ExcessToman > 0)
        {
            if (string.IsNullOrWhiteSpace(excessMethodId) || string.IsNullOrWhiteSpace(excessMethodTitle))
                throw new InvalidOperationException("روش تسویه مازاد مرجوعی انتخاب نشده است.");
            if (excessMethodId == CustomerCreditMethodId) excessMethodTitle = CreditMethod;
            else
            {
                using var method = db.CreateCommand();
                method.Transaction = tx;
                method.CommandText = "SELECT method_group,is_active FROM payment_methods WHERE method_id=$id";
                method.Parameters.AddWithValue("$id", excessMethodId);
                using var methodReader = method.ExecuteReader();
                if (!methodReader.Read() || methodReader.GetInt32(1) != 1 || methodReader.GetString(0) == "store_credit")
                    throw new InvalidOperationException("روش بازپرداخت انتخاب‌شده فعال یا قابل استفاده برای بازپرداخت نیست.");
                settlementStatus = methodReader.GetString(0) == "provider_credit" ? "در انتظار تأیید ارائه‌دهنده" : "ثبت_دستی";
            }
        }
        else if (excessMethodId is not null || excessMethodTitle is not null || reference is not null)
            throw new InvalidOperationException("برای مرجوعی بدون مازاد، اطلاعات تسویه مازاد نباید ارسال شود.");

        if (actor is null || actor.UserId <= 0 || string.IsNullOrWhiteSpace(actor.Username))
            throw new UnauthorizedAccessException("نشست کاربر معتبر نیست.");

        using (var user = db.CreateCommand())
        {
            user.Transaction = tx;
            user.CommandText = "SELECT username,role,is_active FROM app_users WHERE id=$id";
            user.Parameters.AddWithValue("$id", actor.UserId);
            using var reader = user.ExecuteReader();
            if (!reader.Read() || reader.GetInt32(2) != 1 ||
                !string.Equals(reader.GetString(0), actor.Username, StringComparison.OrdinalIgnoreCase) ||
                (reader.GetString(1) != "manager" && reader.GetString(1) != "seller") ||
                !string.Equals(reader.GetString(1), actor.Role, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("نشست کاربر فعال یا نقش کاربر معتبر نیست.");
        }

        if (allocation.DebtAppliedToman > 0)
        {
            using var payment = db.CreateCommand();
            payment.Transaction = tx;
            payment.CommandText = """
                INSERT INTO customer_ledger(customer_id,sale_id,entry_type,amount_toman,note)
                VALUES($customer,$sale,'payment',$amount,$note)
                """;
            payment.Parameters.AddWithValue("$customer", customerId);
            payment.Parameters.AddWithValue("$sale", saleId);
            payment.Parameters.AddWithValue("$amount", allocation.DebtAppliedToman);
            payment.Parameters.AddWithValue("$note", $"تهاتر بدهی با مرجوعی شماره {returnId} | عملیات {operationKey}");
            payment.ExecuteNonQuery();
        }

        if (allocation.ExcessToman > 0 && excessMethod is not (CreditMethod or CashMethod))
            throw new InvalidOperationException("برای مازاد مرجوعی باید اعتبار مشتری یا بازپرداخت نقدی را انتخاب کنید.");
        if (allocation.ExcessToman == 0 && !string.IsNullOrEmpty(excessMethod))
            throw new InvalidOperationException("برای مرجوعی بدون مازاد، روش تسویه مازاد نباید انتخاب شود.");

        if (allocation.ExcessToman > 0 && excessMethodId == CustomerCreditMethodId)
        {
            using (var update = db.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE customers
                    SET deposit_balance_toman=deposit_balance_toman+$amount
                    WHERE id=$customer AND is_active=1
                      AND deposit_balance_toman <= 9223372036854775807-$amount
                    """;
                update.Parameters.AddWithValue("$amount", allocation.ExcessToman);
                update.Parameters.AddWithValue("$customer", customerId);
                if (update.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("افزودن اعتبار مشتری ممکن نشد؛ حساب غیرفعال یا سقف مانده تکمیل است.");
            }

            var creditOperationKey = "return-credit:" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(operationKey)));

            using (var operation = db.CreateCommand())
            {
                operation.Transaction = tx;
                operation.CommandText = """
                    INSERT INTO customer_operations(operation_key,customer_id,operation_type,amount_toman,method,note,actor)
                    VALUES($key,$customer,'deposit',$amount,$method,$note,$actor)
                    """;
                operation.Parameters.AddWithValue("$key", creditOperationKey);
                operation.Parameters.AddWithValue("$customer", customerId);
                operation.Parameters.AddWithValue("$amount", allocation.ExcessToman);
                operation.Parameters.AddWithValue("$method", CreditMethod);
                operation.Parameters.AddWithValue("$note", $"اعتبار حاصل از مرجوعی شماره {returnId}");
                operation.Parameters.AddWithValue("$actor", actor.Username);
                operation.ExecuteNonQuery();
            }

            using (var ledger = db.CreateCommand())
            {
                ledger.Transaction = tx;
                ledger.CommandText = """
                    INSERT INTO customer_ledger(customer_id,sale_id,entry_type,amount_toman,note)
                    VALUES($customer,$sale,'deposit',$amount,$note)
                    """;
                ledger.Parameters.AddWithValue("$customer", customerId);
                ledger.Parameters.AddWithValue("$sale", saleId);
                ledger.Parameters.AddWithValue("$amount", allocation.ExcessToman);
                ledger.Parameters.AddWithValue("$note", $"اعتبار مرجوعی شماره {returnId}");
                ledger.ExecuteNonQuery();
            }
        }

        if (allocation.ExcessToman > 0 && excessMethodId == CashMethodId)
        {
            long shiftId;
            using (var shift = db.CreateCommand())
            {
                shift.Transaction = tx;
                shift.CommandText = "SELECT id FROM shift_sessions WHERE user_id=$user AND status='open' ORDER BY id DESC LIMIT 1";
                shift.Parameters.AddWithValue("$user", actor.UserId);
                var value = shift.ExecuteScalar();
                if (value is null || value is DBNull)
                    throw new InvalidOperationException("برای بازپرداخت نقدی باید شیفت باز کاربر جاری وجود داشته باشد.");
                shiftId = Convert.ToInt64(value);
            }

            using var cashOut = db.CreateCommand();
            cashOut.Transaction = tx;
            cashOut.CommandText = """
                INSERT INTO shift_cash_movements(shift_id,movement_type,amount_toman,reason,created_by)
                VALUES($shift,'cash_out',$amount,$reason,$actor)
                """;
            cashOut.Parameters.AddWithValue("$shift", shiftId);
            cashOut.Parameters.AddWithValue("$amount", allocation.ExcessToman);
            cashOut.Parameters.AddWithValue("$reason", $"بازپرداخت مازاد مرجوعی شماره {returnId} به مشتری {customerId}");
            cashOut.Parameters.AddWithValue("$actor", actor.Username);
            cashOut.ExecuteNonQuery();
        }

        using (var allocationRow = db.CreateCommand())
        {
            allocationRow.Transaction = tx;
            allocationRow.CommandText = """
                INSERT INTO return_customer_allocations
                (return_id,customer_id,debt_before_toman,debt_applied_toman,excess_method,excess_method_id,excess_method_title,excess_amount_toman,settlement_status,reference,actor_user_id,actor_username)
                VALUES($return,$customer,$before,$applied,$method,$methodId,$methodTitle,$excess,$status,$reference,$user,$username)
                """;
            allocationRow.Parameters.AddWithValue("$return", returnId);
            allocationRow.Parameters.AddWithValue("$customer", customerId);
            allocationRow.Parameters.AddWithValue("$before", allocation.DebtBeforeToman);
            allocationRow.Parameters.AddWithValue("$applied", allocation.DebtAppliedToman);
            allocationRow.Parameters.AddWithValue("$method", (object?)excessMethodTitle ?? DBNull.Value);
            allocationRow.Parameters.AddWithValue("$methodId", (object?)excessMethodId ?? DBNull.Value);
            allocationRow.Parameters.AddWithValue("$methodTitle", (object?)excessMethodTitle ?? DBNull.Value);
            allocationRow.Parameters.AddWithValue("$excess", allocation.ExcessToman);
            allocationRow.Parameters.AddWithValue("$status", settlementStatus);
            allocationRow.Parameters.AddWithValue("$reference", (object?)reference ?? DBNull.Value);
            allocationRow.Parameters.AddWithValue("$user", actor.UserId);
            allocationRow.Parameters.AddWithValue("$username", actor.Username);
            allocationRow.ExecuteNonQuery();
        }

        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = """
                INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json)
                VALUES($actor,'return.customer_settlement','sales_return',$return,$details)
                """;
            audit.Parameters.AddWithValue("$actor", actor.Username);
            audit.Parameters.AddWithValue("$return", returnId.ToString());
            audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new
            {
                customerId,
                allocation.DebtBeforeToman,
                allocation.DebtAppliedToman,
                allocation.ExcessToman,
                excessMethodId,
                excessMethodTitle,
                settlementStatus,
                reference,
                operationKey,
                actorUserId = actor.UserId,
                actorRole = actor.Role
            }));
            audit.ExecuteNonQuery();
        }
        return settlementStatus;
    }
}
