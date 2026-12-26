# مرحله ۴۴ — ثبت و احراز هویت Passkey

## خروجی
- ثبت Passkey فقط برای مدیر دارای نشست معتبر و نقش manager مجاز است.
- ثبت با `RequestNewCredential` و اعتبارسنجی attestation با `MakeNewCredentialAsync` در Fido2 4.3.3 انجام می‌شود.
- ورود با نام کاربری آغاز می‌شود؛ فقط credentialهای فعال همان مدیر در `allowCredentials` قرار می‌گیرند.
- assertion با `MakeAssertionAsync`، کلید عمومی ذخیره‌شده و callback مالکیت userHandle/credentialId اعتبارسنجی می‌شود.
- رابط PWA از WebAuthn API مرورگر برای `navigator.credentials.create/get` استفاده می‌کند.

## امنیت challenge
- Challenge توسط Fido2 تولید می‌شود و از JSON options استخراج و SHA-256 آن ذخیره می‌شود.
- عمر ثبت پنج دقیقه و عمر ورود دو دقیقه است.
- قبل از اعتبارسنجی رمزنگاری، challenge در تراکنش SQLite و با شرط `consumed_at IS NULL` مصرف می‌شود؛ در نتیجه درخواست تکراری حتی در صورت هم‌زمانی پذیرفته نمی‌شود.
- hash challenge با مقدار داخل options به‌صورت constant-time مقایسه می‌شود.
- options فقط در سرور ذخیره می‌شوند؛ کلید خصوصی Authenticator هرگز به سرور ارسال یا ذخیره نمی‌شود.
- public key، user handle و sign counter نگهداری می‌شوند؛ پاسخ عمومی status مواد credential را افشا نمی‌کند.
- UV برای ثبت و ورود Required است.

## مسیرهای API
- `GET /api/security/passkeys/status`
- `POST /api/security/passkeys/register/options` (مدیر واردشده)
- `POST /api/security/passkeys/register/complete` (مدیر واردشده)
- `POST /api/security/passkeys/auth/options` (نام کاربری، rate limited)
- `POST /api/security/passkeys/auth/complete` (rate limited)

## راه‌اندازی
متغیرهای `TIYA_WEBAUTHN_ENABLED=1`, `TIYA_WEBAUTHN_RP_ID`, `TIYA_WEBAUTHN_ORIGINS` و `TIYA_REQUIRE_HTTPS=1` را با دامنه واقعی PWA تنظیم کنید. Originها باید HTTPS دقیق باشند و host آن‌ها RP ID یا زیردامنه آن باشد.

## محدودیت‌های مهم
این پیاده‌سازی در Manager API فعلی قرار دارد که روی کامپیوتر فروشگاه اجرا می‌شود؛ بنابراین هنوز احراز هویت مستقل از روشن بودن کامپیوتر فروشگاه یا صدور Wake ticket از هویت ابری را فراهم نمی‌کند. این بخش باید در مرحله بعد به سرویس Identity همیشه‌روشن منتقل شود. همچنین در این محیط .NET SDK نصب نیست؛ build، restore و ceremony واقعی با گوشی/Windows Hello اجرا نشده‌اند. تا انجام این تست‌ها، قابلیت را آماده بهره‌برداری قطعی تلقی نکنید.
