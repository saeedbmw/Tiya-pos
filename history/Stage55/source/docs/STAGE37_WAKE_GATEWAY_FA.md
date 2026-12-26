# مرحله ۳۷ — درگاه امن Wake-on-LAN

## خروجی این مرحله

پروژه مستقل `src/TiyaPos.WakeGateway` برای اجرا روی یک دستگاه همیشه‌روشن داخل شبکه فروشگاه اضافه شد. این دستگاه می‌تواند NAS، مینی‌کامپیوتر، Raspberry Pi یا میزبان لینوکسی/ویندوزی دیگری باشد. کامپیوتر صندوق پس از خاموش‌شدن دیگر نمی‌تواند خودش Magic Packet را ارسال کند؛ بنابراین وجود میزبان همیشه‌روشن در همان LAN ضروری است.

## امنیت و محدودیت

- فقط روی IP خصوصی/Loopback صریح bind می‌شود؛ wildcard و IP عمومی رد می‌شود.
- مبدأ درخواست باید داخل CIDRهای خصوصی مجاز با prefix بین `/16` تا `/32` باشد؛ CIDR عمومی یا بسیار باز پذیرفته نمی‌شود.
- هدف‌ها با شناسه ثابت و MAC/Broadcast از تنظیمات محیطی allowlist می‌شوند؛ MAC یا broadcast از درخواست دریافت نمی‌شود.
- `POST /wol/send` با HMAC-SHA256، کلید ۲۵۶ بیتی، timestamp با پنجره ۶۰ ثانیه و nonce یک‌بارمصرف اعتبارسنجی و در فایل پایدار ثبت می‌شود تا restart سرویس پنجره replay را دوباره باز نکند.
- مقایسه امضا constant-time است؛ replay رد می‌شود.
- برای هر هدف حداقل ۶۰ ثانیه فاصله ارسال اعمال می‌شود.
- فقط Magic Packet استاندارد ۱۰۲ بایتی به broadcast خصوصی IPv4 و UDP port پیکربندی‌شده (پیش‌فرض ۹) ارسال می‌شود.
- رویدادهای موفق/ناموفق بدون ثبت MAC، کلید یا امضا در JSONL ثبت می‌شوند.
- HTTPS برای درخواست‌های غیر-loopback اجباری است؛ TLS باید روی خود سرویس یا reverse proxy مورداعتماد terminate شود.

## تنظیمات اجباری

- `TIYA_WOL_BIND_URL`: نمونه `https://192.168.1.10:8443`؛ IP باید صریح و خصوصی باشد.
- `TIYA_WOL_HMAC_SECRET`: دقیقاً ۶۴ رقم hex تصادفی (۳۲ بایت).
- `TIYA_WOL_ALLOWED_CIDRS`: یک یا چند CIDR IPv4 جداشده با `;`، مانند `192.168.1.0/24`.
- `TIYA_WOL_TARGETS`: قالب `cashier=AA:BB:CC:DD:EE:FF@192.168.1.255:9`؛ چند هدف با `;`.
- `TIYA_WOL_AUDIT_PATH`: مسیر مطلق فایل لاگ، مانند `C:\ProgramData\TIYA\WakeGateway\audit.jsonl`.
- `TIYA_WOL_NONCE_PATH`: مسیر مطلق فایل nonceهای مصرف‌شده؛ برای جلوگیری از replay پس از restart نیز استفاده می‌شود.

هیچ secret پیش‌فرض یا credential نمونه در مخزن قرار داده نشده است.

## درخواست امضاشده

Canonical string دقیق:

```text
POST
/wol/send
{unix_timestamp}
{nonce}
{target_id}
```

هدرها: `X-TIYA-Timestamp`, `X-TIYA-Nonce`, `X-TIYA-Signature` (hex HMAC-SHA256). بدنه فقط `{"targetId":"cashier"}` است. کلید فقط در سرویس مورداعتماد LAN نگهداری می‌شود و نباید به PWA یا مرورگر برسد.

## موارد باز

- این پروژه هنوز از Relay Server فرمان دریافت نمی‌کند؛ اتصال outbound WSS و صدور درخواست WOL از Relay در مرحله بعد باید پیاده شود. اکنون endpoint فقط در LAN قابل دسترسی است.
- به‌روزرسانی BIOS/UEFI، فعال‌سازی Wake on PCI-E، ErP، تنظیمات NIC/درایور، برق و پشتیبانی مادربرد لازم است.
- برای broadcast بین VLANها/شبکه‌های جدا، تنظیمات روتر و relay اختصاصی لازم است؛ port forwarding عمومی به این سرویس ممنوع است.
- ارسال موفق Magic Packet تضمین نمی‌کند کامپیوتر روشن شود؛ نتیجه باید با heartbeat Agent پس از بوت تأیید شود.
- پروژه در محیط حاضر با .NET SDK کامپایل یا روی سخت‌افزار تست نشده است.
