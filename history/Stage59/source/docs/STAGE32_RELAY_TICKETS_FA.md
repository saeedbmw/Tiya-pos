# مرحله ۳۲ — اتصال احراز هویت Manager API به Relay با ticket یک‌بارمصرف

## تغییرات
- Manager API فقط برای نشست دارای نقش manager، CSRF معتبر و دستگاه مرورگر جفت‌شده فعال ticket صادر می‌کند.
- دستگاه جفت‌شده در زمان login فقط از claim معتبر نشست قبلی حفظ می‌شود و در دیتابیس دوباره با وضعیت فعال و مالکیت مدیر تطبیق داده می‌شود.
- عامل مقصد باید در `TIYA_MANAGER_RELAY_AGENT_IDS` allowlist شده باشد.
- ticket شامل شناسه مدیر، شناسه دستگاه، شناسه عامل، انقضای ۶۰ ثانیه و nonce تصادفی ۱۲۸ بیتی است؛ امضا HMAC-SHA256 با کلید ۲۵۶ بیتی مشترک ساخته می‌شود.
- Relay Server credential ثابت مدیر را حذف کرده و ticket را از subprotocol وب‌سوکت دریافت می‌کند؛ URL و query string حاوی ticket نیستند.
- امضا با مقایسه ثابت‌زمان بررسی و nonce به‌صورت اتمیک در حافظه فقط یک بار پذیرفته می‌شود.
- صدور ticket در `audit_log` ثبت می‌شود؛ ticket و کلید هرگز در لاگ ذخیره نمی‌شوند.

## تنظیمات لازم
- `TIYA_RELAY_TICKET_SECRET`: دقیقاً ۶۴ رقم hex، مقدار یکسان در Manager API و Relay Server.
- `TIYA_MANAGER_RELAY_AGENT_IDS`: فهرست شناسه‌های عامل مجاز در Manager API با `;`.
- `TIYA_RELAY_ORIGIN`: آدرس WSS ریشه Relay در Manager API.
- `TIYA_RELAY_AGENT_CREDENTIALS`: اعتبارنامه‌های مستقل عامل در Relay Server.

## محدودیت‌ها
- PWA هنوز WebSocket را با ticket برقرار نمی‌کند؛ مرحله بعد باید UI اتصال را اضافه کند.
- برای دریافت ticket، مرورگر باید قبلاً با pairing code به‌عنوان دستگاه مدیر جفت شده باشد.
- nonce cache تک‌نمونه‌ای است؛ برای چند replica به Redis/ذخیره‌ساز اتمیک مشترک نیاز است.
- در محیط فعلی .NET SDK موجود نیست؛ build، restore و تست WebSocket واقعی اجرا نشده‌اند. انتشار عمومی ممنوع تا تست end-to-end و پیکربندی TLS و reverse proxy.
