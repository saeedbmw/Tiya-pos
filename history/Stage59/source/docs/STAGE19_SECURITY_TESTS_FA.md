# چک‌لیست آزمون امنیت مرحله نوزدهم

## آزمون‌های ایستای انجام‌شده
- [x] توکن ضد CSRF در endpoint مستقل تولید می‌شود و پاسخ آن cache نمی‌شود.
- [x] همه درخواست‌های تغییردهنده API به توکن هدر `X-TIYA-CSRF` نیاز دارند.
- [x] درخواست تغییردهنده بدون Origin رد می‌شود.
- [x] Origin غیرمجاز و `Sec-Fetch-Site: cross-site` رد می‌شوند.
- [x] CORS توسعه فقط در Development و برای originهای مشخص فعال است.
- [x] کوکی نشست HttpOnly و SameSite=Strict است؛ گزینه اجبار Secure وجود دارد.
- [x] تنظیم URL سرویس به loopback محدود شده و bind به IP شبکه/اینترنت در شروع برنامه رد می‌شود.
- [x] پاسخ API با Cache-Control no-store علامت‌گذاری می‌شود و Service Worker مسیر API را cache نمی‌کند.
- [x] هدرهای CSP، X-Content-Type-Options، X-Frame-Options، Referrer-Policy و Permissions-Policy افزوده شده‌اند.
- [x] JavaScript مربوط به PWA با `node --check` بررسی شده است.

## آزمون‌های لازم روی ویندوز قبل از فعال‌سازی واقعی
- [ ] اجرای `dotnet build` برای ManagerApi و Desktop با SDK/runtime مورد تأیید.
- [ ] دریافت CSRF token و موفقیت login با token صحیح.
- [ ] رد login، pairing، revoke و logout بدون token یا با token نادرست.
- [ ] رد درخواست با Origin خارجی و پذیرش same-origin.
- [ ] بررسی کوکی Secure روی HTTPS معتبر و عدم ارسال آن روی HTTP.
- [ ] بررسی عدم cache پاسخ‌های داشبورد و دستگاه‌ها در DevTools.
- [ ] آزمون منقضی‌شدن نشست، لغو دستگاه و ورود مجدد.
- [ ] آزمون نصب/اجرای PWA در Android و iOS.

**محدودیت:** این محیط .NET SDK ندارد؛ بنابراین آزمون‌های علامت‌نخورده نیازمند build و اجرای واقعی روی ویندوز هستند. این مرحله سرویس را روی loopback نگه می‌دارد و تونل اینترنتی را فعال نمی‌کند.
