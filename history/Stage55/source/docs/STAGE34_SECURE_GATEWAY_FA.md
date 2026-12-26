# مرحله ۳۴ — درگاه HTTPS امن برای Manager API

## خروجی این مرحله
- پروژه مستقل `src/TiyaPos.SecureGateway` به‌عنوان reverse proxy محدود و HTTPS-only اضافه شد.
- Gateway فقط به upstream ثابت `http://127.0.0.1:5187` متصل می‌شود؛ امکان تعیین مقصد شبکه‌ای/اینترنتی یا proxy دلخواه وجود ندارد.
- Gateway فقط hostnameهای دقیق موجود در `TIYA_GATEWAY_ALLOWED_HOSTS` را می‌پذیرد، درخواست‌های فاقد HTTPS را رد می‌کند و گواهی PFX را هنگام startup الزامی می‌داند.
- فقط متدهای GET/HEAD/POST/PUT/PATCH/DELETE/OPTIONS عبور می‌کنند؛ WebSocket و Upgrade روی Gateway رد می‌شوند. اتصال Relay همچنان مستقیماً با WSS به Relay Server انجام می‌شود.
- هدرهای hop-by-hop و Forwarded ورودی حذف می‌شوند. Gateway خودش فقط `X-Forwarded-Proto=https` و `X-Forwarded-Host` را تولید می‌کند؛ `X-Forwarded-For` عمداً ارسال نمی‌شود.
- سقف بدنه درخواست ۲٫۲ مگابایت، timeout هدر ۱۵ ثانیه و rate limit سراسری ۱۲۰ درخواست در دقیقه به‌ازای IP اعمال شده است.
- Manager API فقط Forwarded Proto/Host را از پراکسی loopback مورد اعتماد می‌پذیرد؛ `X-Forwarded-For` فعال نیست و کنترل loopback روی IP واقعی اتصال داخلی حفظ می‌شود.

## تنظیمات محیطی
### Secure Gateway
- `TIYA_GATEWAY_CERT_PATH`: مسیر فایل PFX گواهی معتبر دامنه.
- `TIYA_GATEWAY_CERT_PASSWORD`: رمز PFX؛ در secret store سیستم‌عامل نگهداری شود.
- `TIYA_GATEWAY_ALLOWED_HOSTS`: نام میزبان دقیق، یا چند نام با `;`، بدون scheme و path.
- `TIYA_GATEWAY_UPSTREAM`: اختیاری؛ فقط loopback HTTP، پیش‌فرض `http://127.0.0.1:5187`.
- `TIYA_GATEWAY_PORT`: اختیاری؛ پیش‌فرض `8443`.
- `TIYA_GATEWAY_BIND_IP`: اختیاری؛ پیش‌فرض `0.0.0.0`.

### Manager API
- `TIYA_REQUIRE_HTTPS=1`: اجباری در استقرار عمومی تا کوکی‌های نشست و CSRF فقط Secure باشند.
- `TIYA_TRUSTED_GATEWAY_HOSTS`: همان hostnameهای دقیق Gateway با جداکننده `;`.
- API باید فقط روی `127.0.0.1:5187` گوش کند؛ پورت آن نباید در Firewall/NAT منتشر شود.

## الگوی شبکه
1. DNS دامنه به IP عمومی gateway هدایت شود.
2. فقط پورت HTTPS انتخاب‌شده Gateway در Firewall/NAT مجاز شود.
3. Manager API فقط روی loopback اجرا شود.
4. Relay Server جداگانه با WSS و گواهی معتبر اجرا شود؛ Gateway این مرحله ترافیک WebSocket Relay را عبور نمی‌دهد.
5. PWA از همان origin HTTPS برای API استفاده می‌کند و برای Relay از `wss://` تنظیم‌شده استفاده می‌کند.

## محدودیت‌ها و موارد باز
- گواهی TLS، DNS، Firewall/NAT و سرویس‌های ویندوزی در این محیط provision نشده‌اند.
- Gateway به‌صورت کد و پیکربندی پیاده‌سازی شده اما هنوز روی ویندوز نصب/اجرا یا از اینترنت واقعی آزمایش نشده است.
- گواهی PFX و رمز آن باید با دسترسی محدود و خارج از سورس نگهداری شوند؛ نمونه secret واقعی در repository قرار نگیرد.
- برای استقرار چند Gateway، rate limit و مدیریت نشست‌ها نیازمند ذخیره‌ساز مشترک و مانیتورینگ عملیاتی است.
- endpoint سلامت `/gateway-health` فقط وضعیت محلی Gateway را نشان می‌دهد و سلامت upstream را اثبات نمی‌کند.
- کامپایل .NET و آزمون E2E گوشی/Relay/PC در محیط فعلی انجام نشده است؛ .NET SDK و زیرساخت TLS عمومی در دسترس نبود.
