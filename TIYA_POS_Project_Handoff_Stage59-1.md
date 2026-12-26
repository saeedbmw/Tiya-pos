# TIYA POS — تحویل انتقال Stage59
تاریخ: 2026-12-26
نسخه مبنا: TIYA_POS_Stage59_Verified_Candidate.zip
SHA256: ab33ebe80366037c26111eef3ace0cbc2cefe5f5ae7ddd5db9ca64a6065b9365

## وضعیت
Stage59: پنج لایه توسعه و تست‌های مدل/ساختار موفق؛ نهایی‌سازی اجرایی باز.
مرحله بعدی: Stage60 (آماده‌سازی Build و تست اجرایی، مطابق آخرین تصمیم گفتگو).
Stage60 در این بسته وارد نشده است.

## محتوا و تغییرات Stage59
بر اساس مستندات داخل سورس و گفتگو:
- WIP1: بازیابی تسویه بدهی با همان actor/customer/key/payload.
- WIP2–3: مسیرهای دریافت و مصرف بیعانه (جزئیات دقیق باید با diff نسخه‌ها بررسی شود).
- WIP4: انتخاب روش پرداخت، وضعیت عملیات ناتمام و رزرو اتمیک.
- WIP5: حذف شرطی Cache با تطابق کلید، نوع و JSON؛ جلوگیری از حذف عملیات جدید توسط درخواست قدیمی.
- مستندات موجود: docs/STAGE59_FA.md، docs/STAGE59_WIP4_FA.md، docs/STAGE59_WIP5_FA.md.
- اسکریپت: scripts/verify_stage59.py.
- فایل‌های UI موجود: CustomerWindow.xaml/.cs و AmountEntryWindow.xaml/.cs؛ سرویس RecoveryCacheService.cs.
فهرست دقیق فایل‌های افزوده/تغییریافته نسبت به Stage58 در این تحویل مستقل بازسازی نشده؛ ادعای فهرست کامل نمی‌شود.

## تست‌های بازاجراشده در تهیه بسته
Stage57: 31/31
Stage58: 15/15
Stage59: 8/8
مجموع: 54/54؛ خروجی کامل در TEST_REPORT.txt.
XML/XAML و csproj: 19 فایل بررسی شد، 0 خطا.
CRC ZIP اصلی: سالم.
این تست‌ها اجرای مستقیم C#/WPF نیستند.

## ساختار
آرشیو اصلی بدون تغییر در SOURCE/ نگهداری شده است. ریشه داخلی:
work/src/stage48_work/tiya_29_work/
- src/TiyaPos.Desktop (WPF)
- src/TiyaPos.ManagerApi, ManagerPwa, RelayAgent, RelayServer, SecureGateway
- config/
- docs/
- scripts/
- README.md و اسناد تحویل مراحل پیشین

## Build روی Windows
Windows 11 توصیه‌شده، .NET 10 SDK و اتصال NuGet.
PowerShell:
Expand-Archive .\SOURCE\TIYA_POS_Stage59_Verified_Candidate.zip .\extracted
cd .\extracted\work\src\stage48_work\tiya_29_work\src\TiyaPos.Desktop
dotnet --list-sdks
dotnet restore .\TiyaPos.Desktop.csproj
dotnet build .\TiyaPos.Desktop.csproj -c Release
dotnet run --project .\TiyaPos.Desktop.csproj
در صورت نیاز Runtime دسکتاپ .NET 10 نصب شود. ابتدا روی داده آزمایشی کار کنید.

## محدودیت‌ها
- dotnet در محیط تهیه بسته در دسترس نبود؛ Build و اجرای WPF تأیید نشده.
- تست سخت‌افزار، کارت‌خوان، چاپگر، قطع برق واقعی و همزمانی چندپردازه‌ای انجام نشده.
- تست‌های Python/SQLite جایگزین تست سرویس C# نیستند.
- پرداخت دستی، تأیید بانکی/سخت‌افزاری نیست.
- برای بهره‌برداری عملیاتی تأیید نشده.
- لینک عمومی ایجاد نشده؛ اشتراک باید با گیرنده و سطح دسترسی مشخص شود.

## دستور ادامه برای حساب جدید
ابتدا SHA256 و ZIP را بررسی کن. روی Windows با .NET 10 کامپایل و تست کن، خطاها را ثبت و رفع کن؛ سپس Stage60 را از نسخه معتبر ادامه بده. از Stage60 WIP1 جداگانه فقط پس از تطبیق با این مبنا استفاده کن. هیچ نتیجه تست یا Build اجرا نشده را موفق اعلام نکن.
