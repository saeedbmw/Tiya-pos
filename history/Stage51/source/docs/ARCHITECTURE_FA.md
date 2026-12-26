# معماری پایه TIYA POS

## اصول
1. Local-first: عملیات فروش و انبار در شبکه محلی و بدون اینترنت قابل انجام باشد.
2. یک منبع حقیقت برای موجودی: هر تنوع سایز/رنگ یک رکورد مستقل با بارکد یکتا است.
3. تمام مبالغ ذخیره‌شده عدد صحیح تومان هستند؛ تبدیل به ریال فقط در آداپتور کارتخوان انجام می‌شود.
4. ثبت فاکتور، ردیف‌های آن، کاهش موجودی و گردش انبار باید در یک تراکنش اتمیک انجام شوند.
5. داده‌های مالی و سوابق ممیزی حذف یا ویرایش خاموش نمی‌شوند؛ اصلاح با عملیات معکوس و لاگ انجام خواهد شد.
6. عملیات شبکه/سایت باید صف‌دار و قابل تکرار امن باشد؛ کلید idempotency برای درخواست‌های تغییردهنده الزامی است.

## ماژول‌های هدف
- Desktop Shell: WPF، پوسته و ناوبری فروشنده/مدیر
- Sales: سبد، تخفیف، پرداخت، فاکتور، مرجوعی و تعویض
- Catalog & Inventory: کالا، Variant، بارکد، خرید، انبارگردانی و گردش موجودی
- Customers & Suppliers: پرونده، مانده، بیعانه، تأمین‌کننده و اسناد خرید
- Workforce: کاربران، شیفت، حقوق، مساعده و مرخصی
- Reporting: فروش، خرید، موجودی، هزینه و سود/زیان با محدودیت نقش
- Device & Printing: اسکنر، چاپگر، نمایشگر دوم و کارتخوان
- Backup & Recovery: WAL، Recovery Cache، نسخه پشتیبان و بازیابی
- Local API + PWA: کانال امن مدیریت از راه دور؛ در قطع اینترنت عملیات محلی ادامه دارد
- Integrations: WooCommerce و سرویس پیامک با صف، retry و گزارش خطا

## امنیت و تراکنش
- نقش مدیر/فروشنده با مجوزهای server-side/domain-side؛ مخفی‌کردن کنترل UI به‌تنهایی امنیت محسوب نمی‌شود.
- رمز عبور با الگوریتم password hashing استاندارد و salt اختصاصی؛ هرگز متن ساده ذخیره نشود.
- ثبت عملیات حساس در audit_log غیرقابل‌ویرایش از رابط برنامه.
- تراکنش فروش باید پیش از commit همه Variantها را با شرط `stock_quantity >= quantity` کاهش دهد؛ هر شکست، کل تراکنش را rollback می‌کند.
- وضعیت نامشخص کارتخوان نباید خودکار دوباره ارسال شود؛ ابتدا استعلام/تطبیق لازم است.

## وضعیت پیاده‌سازی
در این تحویل، اسکلت WPF و vertical slice اولیه فروش ایجاد شده است. احراز هویت واقعی، مجوزها، مدیریت کامل Variant، فاکتورهای باز، پرداخت ترکیبی، کارتخوان فیزیکی، چاپ، بکاپ زمان‌بندی‌شده و سرویس PWA هنوز پیاده‌سازی نشده‌اند. تا تکمیل این موارد و آزمون روی سخت‌افزار فروشگاه، این نسخه برای فروش واقعی مناسب نیست.


## پنل مدیر و دستگاه‌های مجاز
- سرویس Manager API در فاز فعلی فقط روی loopback اجرا می‌شود و از شبکه محلی/اینترنت درخواست نمی‌پذیرد.
- جفت‌سازی دستگاه با کد تصادفی یک‌بارمصرف هشت‌رقمی و اعتبار پنج‌دقیقه‌ای انجام می‌شود؛ دیتابیس فقط SHA-256 کد را نگه می‌دارد.
- نشست دستگاه به شناسه ثبت‌شده متصل است و وضعیت فعال‌بودن دستگاه در هر درخواست بررسی می‌شود؛ لغو دسترسی در درخواست بعدی اثر می‌کند.
- اطلاعات مالی و پاسخ‌های `/api/` هرگز توسط Service Worker cache نمی‌شوند.
- برای دسترسی بیرونی، Relay/Tunnel امن با TLS و آزمون امنیتی مستقل لازم است؛ بازکردن مستقیم پورت API ممنوع است.

## Relay ticket authorization (Stage 32)
ManagerApi issues a 60-second HMAC-SHA256 ticket only to an authenticated manager session carrying an active paired-device claim. The ticket is bound to manager user ID, paired device ID, allowlisted Relay Agent ID, expiry and a random 128-bit nonce. RelayServer validates the signature in constant time and consumes the nonce once before accepting the manager WebSocket. The browser transports the ticket in a dedicated WebSocket subprotocol, never in the URL. The current nonce replay cache is process-local; multi-replica deployment requires a shared atomic store.
