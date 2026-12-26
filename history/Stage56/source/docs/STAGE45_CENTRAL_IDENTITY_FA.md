# مرحله ۴۵ — هویت مرکزی مدیر و صدور بلیت Wake مستقل از کامپیوتر فروشگاه

## هدف
مرحله ۴۴ Passkey را در Manager API محلی اجرا می‌کرد؛ خاموش بودن PC باعث می‌شد صدور Ticket از مسیر محلی در دسترس نباشد. این مرحله یک مرجع مرکزی Passkey در Relay Server ایجاد می‌کند تا پس از همگام‌سازی اعتبارنامه و دستگاه مدیر، احراز هویت و صدور Ticket کوتاه‌عمر Wake در سرویس همیشه‌روشن Relay انجام شود.

## تغییرات
- افزودن Fido2 4.3.3 به Relay Server و پیکربندی RP ID و HTTPS Originهای دقیق.
- ایجاد جداول مرکزی Passkey، challengeهای یک‌بارمصرف، nonceهای همگام‌سازی و Audit مرکزی در `relay-security.db`.
- مسیر داخلی `POST /internal/passkeys/sync` برای انتقال فقط Credential ID، کلید عمومی، User Handle و شمارنده از Manager API به Relay؛ کلید خصوصی Authenticator هرگز منتقل نمی‌شود.
- احراز اصالت همگام‌سازی با HMAC-SHA256، پنجره زمانی ۱۲۰ ثانیه، nonce یکتا و مقایسه زمان‌ثابت.
- مسیرهای عمومی `POST /api/identity/passkeys/auth/options` و `/auth/complete` برای احراز هویت مرکزی با User Verification اجباری.
- Challenge ورود دو دقیقه‌ای، مقید به ManagerId و DeviceId و AgentId، ذخیره hash، مصرف اتمیک یک‌باره و اعتبارسنجی assertion با Fido2.
- صدور Ticket امضاشده ۶۰ ثانیه‌ای فقط برای DeviceId فعال و AgentId مجاز؛ کلید Ticket همان کلید مستقل موجود Relay است.
- محدودسازی endpointهای احراز هویت مرکزی به حداکثر ۵ درخواست در دقیقه با Fixed Window limiter.
- ثبت رویداد صدور Ticket در Audit مرکزی.
- پس از ثبت Passkey در Manager API، تلاش برای همگام‌سازی Credential به Relay انجام می‌شود و نتیجه `centralSynced` به PWA بازگردانده می‌شود.

## تنظیمات جدید
در Relay Server و Manager API، مقدار یکسان و مستقل ۳۲ بایتی hex تنظیم شود:
- `TIYA_RELAY_PASSKEY_SYNC_SECRET`

فقط در Relay Server:
- `TIYA_CENTRAL_IDENTITY_ENABLED=1`
- `TIYA_WEBAUTHN_RP_ID=<دامنه واقعی هویت مرکزی>`
- `TIYA_WEBAUTHN_ORIGINS=https://<دامنه دقیق PWA>`
- `TIYA_MANAGER_RELAY_AGENT_IDS=<AgentIdهای مجاز با جداکننده ;>`

همچنین تنظیمات قبلی `TIYA_RELAY_TICKET_SECRET`، `TIYA_RELAY_DEVICE_SYNC_SECRET`، `TIYA_RELAY_ORIGIN` و allowlist دستگاه باید صحیح باشند. `TIYA_RELAY_PASSKEY_SYNC_SECRET` با کلید Ticket و کلید Device Sync یکی نباشد.

## جریان پیشنهادی
1. مدیر از نشست امن محلی Passkey ثبت می‌کند.
2. Manager API کلید عمومی و داده‌های لازم را با HMAC به Relay همگام می‌کند؛ PWA نتیجه همگام‌سازی را نمایش می‌دهد.
3. هنگام خاموش بودن PC فروشگاه، PWA می‌تواند به سرویس مرکزی درخواست options بدهد، Passkey را با `navigator.credentials.get()` تأیید کند و assertion را به مسیر complete بفرستد.
4. Relay پس از بررسی مالکیت Credential و فعال بودن DeviceId، Ticket یک‌بارمصرف ۶۰ ثانیه‌ای Wake را برمی‌گرداند.
5. PWA Ticket را در subprotocol اتصال `/ws/wake-manager/{agentId}` استفاده می‌کند. Gateway فروشگاه باید روشن و متصل به Relay باشد.

## محدودیت‌های صریح
- این مرحله API مرکزی و همگام‌سازی ثبت Credential را فراهم می‌کند؛ اتصال کامل دکمه Wake در PWA به این API در مرحله بعد انجام می‌شود.
- همگام‌سازی خودکار لغو Credential در UI فعلی هنوز وجود ندارد؛ تا تکمیل آن، لغو Passkey باید از سمت مدیریت مرکزی/دیتابیس عملیاتی و با فرایند کنترل‌شده انجام شود. لغو Device همچنان از مرجع مرکزی DeviceAuthorizationStore اعمال می‌شود.
- سرور مرکزی باید روی دامنه HTTPS عمومی و همیشه‌روشن مستقر باشد. Relay محلی یا کامپیوتری که خاموش می‌شود جایگزین سرویس مرکزی نیست.
- SQLite این پیاده‌سازی برای یک نمونه Relay پایدار در نظر گرفته شده است؛ چند replica نیازمند دیتابیس مشترک اتمیک است.
- در محیط ساخت فعلی .NET SDK موجود نیست؛ بنابراین Build، Restore و آزمون واقعی FIDO2/Wake با گوشی و Gateway انجام نشده است. اسکریپت‌های این مرحله آزمون ایستا و شبیه‌سازی SQLite هستند، نه گواهی اجرای عملیاتی.
