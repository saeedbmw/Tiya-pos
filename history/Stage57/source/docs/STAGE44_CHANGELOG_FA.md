# گزارش تغییرات مرحله ۴۴

- فعال‌سازی مسیرهای ثبت Passkey و ورود با Passkey با Fido2 4.3.3.
- افزودن کلاینت WebAuthn به Manager PWA و همگام‌سازی فایل‌های PWA با نسخه میزبانی‌شده در Manager API.
- الزام User Verification و Resident Key برای credentialهای قابل همگام‌سازی.
- مصرف اتمیک challengeهای کوتاه‌عمر، ذخیره hash و کنترل مجدد آن با مقایسه زمان‌ثابت.
- بررسی مالکیت credential و userHandle، ذخیره public key و به‌روزرسانی شمارنده.
- ثبت رویدادهای Passkey در audit log و افزایش نسخه cache به v11.
- اجرای همه اسکریپت‌های verify موجود از Stage 20 و Stage 22 تا Stage 44؛ مرحله 21 اسکریپت مستقل نداشت.

## محدودیت تأیید
در محیط ساخت، .NET SDK در دسترس نبود. بنابراین build/restore C#، اجرای API و آزمون واقعی Authenticator در Android/Windows Hello انجام نشده‌اند. تست‌های اجراشده شامل بررسی‌های ایستا، اعتبارسنجی XML/JSON، syntax check جاوااسکریپت، تست‌های SQLite و تست‌های مرحله‌ای پروژه هستند.
