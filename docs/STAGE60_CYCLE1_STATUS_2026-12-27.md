# TIYA POS – گزارش چرخه ۱ از ۷

تاریخ بررسی: 2026-12-27  
مخزن: `saeedbmw/Tiya-pos`  
شاخه: `qa/stage60-b3-sales-simulation`

## وضعیت شاخه

HEAD در زمان بررسی: `00799b8c44fa32df35833a36d4ca79e5cb47857f`  
پیام: `Bound Stage60 WPF UI automation runtime`

## GitHub Actions روی همین SHA

| کنترل | Run | نتیجه |
|---|---:|---|
| WPF Windows Smoke | [52030744544](https://github.com/saeedbmw/Tiya-pos/actions/runs/52030744544) | failure |
| Production Build + SQLite integration | [52030744539](https://github.com/saeedbmw/Tiya-pos/actions/runs/52030744539) | success |
| Stage60 B3 Sales Simulation + Hardware Smoke Simulation | [52030744509](https://github.com/saeedbmw/Tiya-pos/actions/runs/52030744509) | success |

Production و Sales jobها کامل و موفق شدند. نتیجه Hardware Smoke صرفاً شبیه‌سازی است.

## تشخیص شکست WPF

Job ویندوز با شناسه `160877291400` روی Windows Server 2025 اجرا شد. Restore و Build هر دو موفق بودند و UI Automation این پیام را ثبت کرد:

`PASS | FlaUI located WPF controls and submitted the initial-manager form through Windows UI Automation.`

اما step با timeout سه‌دقیقه‌ای متوقف شد. بنابراین این PASS فقط یافتن کنترل‌ها و ارسال فرم را اثبات می‌کند؛ چون اجرای کامل برنامه و پایان موفق harness تأیید نشد، آزمون WPF را موفق محسوب نمی‌کنیم. فایل workflow در حال حاضر برای job پنج دقیقه و برای step سه دقیقه محدودیت دارد.

## اقدام این چرخه

این گزارش مستقل به مخزن افزوده شد تا SHA، سه اجرای CI، تشخیص timeout و مرز شواهد در یک سند قابل پیگیری ثبت شوند. هیچ تغییری در کد اجرایی یا ادعای رفع timeout در این چرخه انجام نشده است.

## موارد باز Stage 60

- [ ] رفع علت توقف harness پس از ارسال فرم و اجرای مجدد WPF smoke تا خروج موفق process.
- [ ] اجرای تعاملی روی Windows واقعی و پذیرش فروشنده/مدیر.
- [ ] کارتخوان/provider واقعی: approval، rejection، timeout و retry امن.
- [ ] چاپگر فیزیکی و بررسی رسید فارسی، مبالغ و retry چاپ بدون ثبت فروش مجدد.
- [ ] ثبت مدل دستگاه، نسخه درایور، تاریخ و شواهد آزمون.

Stage 60 باز می‌ماند. هیچ CI یا شبیه‌سازی جایگزین آزمون فیزیکی نیست. Stage 61 در این چرخه شروع نشد؛ پیش از آن باید محدوده و معیارهای فنی آن از اسناد معتبر پروژه استخراج شود.
