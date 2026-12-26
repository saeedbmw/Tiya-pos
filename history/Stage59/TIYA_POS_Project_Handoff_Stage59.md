# TIYA POS — تحویل انتقال Stage59

تاریخ: 2026-12-26  
نسخه مبنا: `TIYA_POS_Stage59_Verified_Candidate.zip`  
SHA-256: `ab33ebe80366037c26111eef3ace0cbc2cefe5f5ae7ddd5db9ca64a6065b9365`

## وضعیت
Stage59 شامل پنج لایه توسعه و تست‌های مدل/ساختار است؛ نهایی‌سازی اجرایی باز است. مرحله بعدی Stage60 برای Build و تست اجرایی است. Stage60 در این بسته نیست.

## تغییرات گزارش‌شده
- WIP1: بازیابی تسویه بدهی با همان actor/customer/key/payload.
- WIP2–3: مسیرهای دریافت و مصرف بیعانه.
- WIP4: انتخاب روش پرداخت، وضعیت عملیات ناتمام و رزرو اتمیک.
- WIP5: حذف شرطی Cache با تطابق کلید، نوع و JSON؛ جلوگیری از حذف عملیات جدید توسط درخواست قدیمی.
- اسکریپت: `scripts/verify_stage59.py`.
- فایل‌های UI: `CustomerWindow.xaml/.cs` و `AmountEntryWindow.xaml/.cs`.
- سرویس: `RecoveryCacheService.cs`.

## مقایسه واقعی Stage57 و Stage59
در مقایسه ZIPهای موجود:
- Stage57: 165 فایل غیرپوشه‌ای در درخت سورس نرمال‌شده.
- Stage59: 173 فایل.
- 8 فایل جدید و 8 فایل تغییرکرده؛ هیچ فایلی از Stage57 حذف نشده است.
- فایل‌های تغییرکرده:
  - `src/TiyaPos.Desktop/AmountEntryWindow.xaml`
  - `src/TiyaPos.Desktop/AmountEntryWindow.xaml.cs`
  - `src/TiyaPos.Desktop/CustomerWindow.xaml`
  - `src/TiyaPos.Desktop/CustomerWindow.xaml.cs`
  - `src/TiyaPos.Desktop/Services/CustomerService.cs`
  - `src/TiyaPos.Desktop/Services/PosDatabase.cs`
  - `src/TiyaPos.Desktop/Services/RecoveryCacheService.cs`
  - `src/TiyaPos.Desktop/ViewModels/SalesViewModel.cs`
- فایل‌های جدید:
  - `STAGE59_VERIFICATION_FA.txt`
  - `TIYA_POS_Project_Handoff_Stage58.md`
  - `docs/STAGE58_CUSTOMER_DEBT_FA.md`
  - `docs/STAGE59_FA.md`
  - `docs/STAGE59_WIP4_FA.md`
  - `docs/STAGE59_WIP5_FA.md`
  - `scripts/verify_stage58.py`
  - `scripts/verify_stage59.py`
- `App.xaml.cs` در Stage57 و Stage59 از نظر بایت‌ها یکسان است؛ SHA-256 هر دو:
  `40d7f05c63a995c0e42e8a1cbfb6c038c17fb6b567a718657526adcfae93d4eb`.

## تست‌های گزارش‌شده در بسته
- Stage57: 31/31
- Stage58: 15/15
- Stage59: 8/8
- مجموع: 54/54 اسکریپت‌تست.
- 19 فایل XML/XAML/csproj بررسی ساختاری شده‌اند؛ 0 خطا گزارش شده.
- CRC آرشیو بیرونی و ZIP داخلی سالم است.

**محدودیت:** این تست‌ها Build مستقیم C#/WPF نیستند. گزارش چند پیام خطای Spreadsheet runtime warmup هنگام راه‌اندازی Python را نیز ثبت کرده، با این حال اسکریپت‌های هر مرحله exit=0 و شمار PASS اعلام کرده‌اند. این پیام‌ها را نباید به‌عنوان موفقیت تست‌های WPF یا Build تعبیر کرد.

## Build پیشنهادی روی Windows
پس از استخراج ZIP داخلی و رفتن به مسیر واقعی پروژه:
```powershell
dotnet --list-sdks
dotnet restore .\TiyaPos.Desktop.csproj
dotnet build .\TiyaPos.Desktop.csproj -c Release
dotnet run --project .\TiyaPos.Desktop.csproj
```
ابتدا روی دیتابیس آزمایشی اجرا شود. Build و اجرای WPF در زمان تهیه این بسته تأیید نشده‌اند.

## تست‌های انجام‌نشده
- Build واقعی و اجرای WPF
- SQLite integration واقعی در برنامه
- تست سخت‌افزار، کارت‌خوان و چاپگر
- قطع برق واقعی و بازیابی
- همزمانی چندپردازه‌ای
- تست عملیاتی فروشگاه

این بسته به‌تنهایی مجوز بهره‌برداری عملیاتی نیست.
