using System.IO;
using System.Text.Json;

namespace TiyaPos.Configuration;

/// <summary>Loads the deployment feature profile. Unknown optional modules remain unavailable by default.</summary>
public sealed class FeatureProfile
{
    public int SchemaVersion { get; init; }
    public string ProfileId { get; init; } = "tiya-pos-single-store-v1";
    public string DisplayName { get; init; } = "نسخه شروع فروشگاه تک‌شعبه";
    public Dictionary<string, bool> CoreModules { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> IncludedV1Capabilities { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> OptionalModules { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> HardDisabledCapabilities { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> Extensibility { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsCoreEnabled(string key) => CoreModules.TryGetValue(key, out var enabled) && enabled;
    public bool IsIncludedInV1(string key) => IncludedV1Capabilities.TryGetValue(key, out var enabled) && enabled;
    public bool IsOptionalModuleEnabled(string key) => OptionalModules.TryGetValue(key, out var enabled) && enabled;
    public bool IsHardDisabled(string key) => HardDisabledCapabilities.TryGetValue(key, out var disabled) && disabled;

    public static FeatureProfile Load(string? path = null)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "config", "v1.profile.json");
        if (!File.Exists(path))
            throw new InvalidOperationException($"پروفایل نسخه اول پیدا نشد: {path}");

        var profile = JsonSerializer.Deserialize<FeatureProfile>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidDataException("محتوای پروفایل نسخه اول معتبر نیست.");

        Validate(profile);
        return profile;
    }

    private static void Validate(FeatureProfile profile)
    {
        if (profile.SchemaVersion != 1)
            throw new InvalidDataException("نسخه ساختار پروفایل پشتیبانی نمی‌شود.");

        string[] requiredCore = [
            "sales", "productsAndVariants", "barcodes",
            "purchasesAndBasicSupplier", "singleWarehouseInventory", "basicCustomersAndDebt",
            "basicFinancialReports", "backupAndRestore", "recoveryCache", "auditLog",
            "roleSeparation", "woocommerceCoreSync", "offlineSales"
        ];
        var missing = requiredCore.Where(key => !profile.IsCoreEnabled(key)).ToArray();
        if (missing.Length > 0)
            throw new InvalidDataException("قابلیت‌های ضروری نسخه اول غیرفعال یا تعریف‌نشده‌اند: " + string.Join(", ", missing));

        if (!profile.IsIncludedInV1("multiplePaymentMethods"))
            throw new InvalidDataException("پشتیبانی از روش‌های پرداخت متعدد باید در نسخه اول باقی بماند.");
        if (!profile.IsIncludedInV1("automaticMessengerReports"))
            throw new InvalidDataException("ارسال خودکار گزارش از پیام‌رسان باید در محدوده نسخه اول باقی بماند.");
        if (!profile.IsHardDisabled("wakeOnLan") || !profile.IsHardDisabled("remotePowerOn") || !profile.IsHardDisabled("remotePowerOff"))
            throw new InvalidDataException("قابلیت روشن‌کردن، خاموش‌کردن یا راه‌اندازی مجدد از راه دور در این پروژه مجاز نیست.");
    }
}
