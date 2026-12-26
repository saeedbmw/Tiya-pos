# مرحله ۴۳ — زیرساخت Passkey/WebAuthn مرکزی

## هدف
آماده‌سازی لایه مرکزی برای ثبت و احراز هویت Passkey با کتابخانه Fido2 .NET؛ مرحله ۴۳ فقط زیرساخت و schema را آماده کرد؛ مرحله ۴۴ مسیر ثبت و احراز هویت را با کتابخانه Fido2 تکمیل می‌کند.

## تغییرات
- افزودن وابستگی پایدار `Fido2` نسخه `4.3.3` به Manager API.
- افزودن تنظیمات سخت‌گیرانه `TIYA_WEBAUTHN_RP_ID` و `TIYA_WEBAUTHN_ORIGINS` و کلید فعال‌سازی `TIYA_WEBAUTHN_ENABLED`.
- در حالت فعال، RP ID باید DNS name باشد؛ همه Originها باید HTTPS دقیق باشند و host آن‌ها RP ID یا زیردامنه آن باشد. `TIYA_REQUIRE_HTTPS=1` نیز اجباری است.
- افزودن ذخیره‌ساز پایدار credential شامل credential ID، کلید عمومی، user handle، شمارنده، transports، نام نمایشی و وضعیت لغو.
- افزودن جدول challenge با نوع ceremony، hash چالش، options، زمان انقضا و زمان مصرف برای پشتیبانی از مصرف یک‌باره.
- افزودن endpoint وضعیت مدیر بدون افشای کلید عمومی/شناسه credential یا challenge.

## تصمیم امنیتی
در مرحله ۴۳ ceremony فعال نبود. در مرحله ۴۴ ثبت و assertion به API افزوده شده‌اند؛ فعال‌سازی همچنان opt-in و وابسته به HTTPS و دامنه واقعی است. کلید خصوصی authenticator هرگز در سرور ذخیره نمی‌شود؛ فقط public key ثبت خواهد شد.

## تنظیمات استقرار
نمونه: `TIYA_WEBAUTHN_ENABLED=1`, `TIYA_WEBAUTHN_RP_ID=manager.example.com`, `TIYA_WEBAUTHN_ORIGINS=https://manager.example.com`, `TIYA_REQUIRE_HTTPS=1`. دامنه باید دامنه واقعی PWA باشد؛ مقادیر نمونه را عیناً استفاده نکنید.

## آزمون و محدودیت
اسکریپت‌های ساختاری و SQLite بررسی می‌شوند. در محیط ساخت فعلی .NET 10 SDK وجود ندارد؛ بنابراین restore/build و تست ceremony واقعی انجام نشده است. برای استقرار، ابتدا دامنه واقعی PWA را در RP ID/Origin قرار دهید. API فعلی هنوز روی Manager API محلی اجرا می‌شود و به همین دلیل ورود در زمان خاموش بودن کامپیوتر فروشگاه مستقل نخواهد بود؛ انتقال به سرویس هویت ابری در مرحله بعد لازم است.
