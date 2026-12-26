# TIYA POS — Stage58
مبنای توسعه: TIYA_POS_Source_Stage57.zip (SHA256 f12b1ef95febddacf21e60fed6cbf99e87164d458af1e2cf7b618eda58747b21).

## تغییرات
جدول customer_operations، ثبت اتمیک و idempotent دریافت بدهی/بیعانه/مصرف بیعانه، کنترل مانده و ظرفیت، ثبت کاربر مدیر در audit، محدودیت مالی در UI و سرویس. مشتری و فروش نسیه قبلی حفظ شده‌اند. مستندات docs/STAGE58_CUSTOMER_DEBT_FA.md و scripts/verify_stage58.py.

## محدودیت
Build واقعی .NET/WPF در محیط بدون SDK انجام نشده؛ تست‌های پایتون مدل SQLite و بررسی ساختاری هستند. کارتخوان و قطع برق واقعی تست نشده؛ کلید عملیات پس از بسته‌شدن پنجره بازیابی نمی‌شود. قبل از استفاده عملیاتی روی Windows تست شود.
