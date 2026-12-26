# مرحله ۳۸ — اتصال Wake Gateway به Relay و پنل مدیر

## خروجی
- Wake Gateway می‌تواند اتصال خروجی WSS مستقل برقرار کند؛ بنابراین برای فرمان روشن‌کردن نیازی به بازکردن پورت ورودی روی روتر فروشگاه نیست.
- Relay Server مسیرهای مستقل `/ws/wake/{agentId}` و `/ws/wake-manager/{agentId}` دارد.
- مسیر Relay برای انتقال فرمان مستقل از اتصال Agent صندوق ساخته شده است؛ اما صدور Ticket فعلی از Manager API محلی انجام می‌شود و در زمان خاموش‌بودن خود PC در دسترس نیست. بنابراین مسیر انتقال آماده است، ولی سناریوی واقعی «PC خاموش و مدیر خارج از فروشگاه» هنوز کامل نشده است.
- Gateway فقط targetIdهای از پیش تعریف‌شده در `TIYA_WOL_TARGETS` را می‌پذیرد و MAC/Broadcast هرگز از مرورگر یا Relay دریافت نمی‌شود.
- PWA کنترل «ارسال فرمان روشن‌کردن» را اضافه کرده و نتیجه `packet_sent` را صریحاً از «کامپیوتر آنلاین شد» تفکیک می‌کند؛ در نسخه فعلی صدور Ticket برای این دکمه به در دسترس بودن Manager API محلی وابسته است.

## تنظیمات جدید Relay Server
- `TIYA_RELAY_WAKE_CREDENTIALS`: قالب `agent-id=token`؛ توکن تصادفی حداقل ۳۲ نویسه. شناسه باید همان AgentId کامپیوتر مقصد باشد.
- `TIYA_RELAY_TICKET_SECRET` و allowlist موجود برای صدور/اعتبارسنجی Ticket مدیر همچنان لازم‌اند.

## تنظیمات جدید Wake Gateway
- `TIYA_WOL_RELAY_URL`: آدرس دقیق `wss://relay-domain/ws/wake/{agentId}`؛ شناسه داخل مسیر باید با `TIYA_WOL_RELAY_AGENT_ID` برابر باشد و query/fragment مجاز نیست.
- `TIYA_WOL_RELAY_AGENT_ID`: همان شناسه Agent کامپیوتر مقصد.
- `TIYA_WOL_RELAY_TOKEN`: توکن متناظر با شناسه در `TIYA_RELAY_WAKE_CREDENTIALS`.
- سه متغیر Relay باید همگی تنظیم شوند یا هیچ‌کدام؛ در حالت بدون تنظیم، سرویس قبلی LAN-only باقی می‌ماند.

## جریان فرمان
1. PWA از Manager API یک Ticket یک‌بارمصرف ۶۰ ثانیه‌ای دریافت می‌کند.
2. PWA به `/ws/wake-manager/{agentId}` متصل می‌شود و `wake.request` می‌فرستد.
3. Relay مالکیت Ticket را بررسی و درخواست را فقط به Wake Gateway همان AgentId می‌فرستد.
4. Wake Gateway targetId را در allowlist محلی پیدا و Magic Packet استاندارد را به broadcast پیکربندی‌شده ارسال می‌کند.
5. نتیجه ارسال به مدیر بازمی‌گردد؛ `packet_sent` فقط ارسال بسته را اثبات می‌کند، نه روشن‌شدن PC را.

## محدودیت و امنیت
- مانع اصلی باقی‌مانده: وقتی PC خاموش است، Manager API محلی نمی‌تواند Ticket جدید صادر کند. برای عملیاتی‌شدن WOL از خارج فروشگاه باید احراز هویت مستقل و مرکزی مدیر/دستگاه (ترجیحاً Passkey/WebAuthn با کلید عمومی ثبت‌شده در Relay و امکان لغو مرکزی) ایجاد شود؛ ذخیره توکن بلندمدت در localStorage راه‌حل قابل قبول نیست.
- اتصال Gateway فقط outbound WSS است؛ هیچ port-forwarding ورودی برای Gateway لازم نیست.
- اعتبارنامه Wake Gateway از credential عامل صندوق جداست.
- Relay درخواست‌های Wake را برای هر AgentId حداقل ۶۰ ثانیه محدود می‌کند؛ Gateway نیز cooldown محلی مستقل دارد.
- nonce مربوط به Ticket در Relay هنوز در حافظه است؛ در استقرار چند replica باید به ذخیره‌ساز مشترک و اتمیک منتقل شود.
- نتیجه روشن‌شدن واقعی باید با اتصال مجدد Relay Agent پس از بوت تأیید شود؛ این مرحله فقط ارسال Magic Packet را گزارش می‌کند.
- Wake Gateway برای دریافت فرمان باید روشن، به شبکه LAN متصل و به Relay دسترسی اینترنتی داشته باشد.
- BIOS/UEFI، ErP، NIC، درایور، برق و broadcast شبکه باید روی سخت‌افزار واقعی تنظیم و آزمایش شوند.
- کامپایل و تست واقعی .NET/WSS در این محیط انجام نشده است.
