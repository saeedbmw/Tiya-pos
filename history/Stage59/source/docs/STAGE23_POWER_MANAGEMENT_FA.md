# مرحله ۲۳ — مدیریت توان و راه‌اندازی مجدد

## قابلیت‌های عامل
- خاموش‌کردن و Restart فقط با `TIYA_REMOTE_POWER_SECRET` مستقل و ۳۲ بایت تصادفی (۶۴ رقم hex) فعال می‌شود؛ پیش‌فرض خاموش است.
- هر فرمان با HMAC-SHA256، شناسه درخواست، زمان UTC و action امضا می‌شود؛ پنجره زمانی ±۳۰ ثانیه است.
- فقط `shutdown` و `restart` مجازند. تأخیر اجباری ۶۰ تا ۹۰۰ ثانیه است تا مدیر فرصت لغو داشته باشد.
- فرمان تکراری، فرمان خارج از زمان، امضای نامعتبر و درخواست‌های پرتکرار رد و در `C:\ProgramData\TIYA\Audit\remote-power.jsonl` ثبت می‌شوند.
- لغو خاموشی/راه‌اندازی مجدد با فرمان مستقل و امضاشده `power.cancel` انجام می‌شود.
- اجرای فرمان فقط روی Windows و در نشست تعاملی کاربر مجاز است؛ از shell عمومی یا آرگومان دلخواه استفاده نمی‌شود.

## قرارداد پیام Relay

درخواست زمان‌بندی:
```json
{"type":"power.request","seq":101,"sentAt":1798110000,"requestId":"req-unique-001","action":"restart","issuedAt":1798110000,"delaySeconds":60,"signature":"<HMAC-SHA256-hex>"}
```

رشته canonical امضا دقیقاً:
`power|{agentId}|{requestId}|{action}|{issuedAt}|{delaySeconds}`

لغو:
```json
{"type":"power.cancel","seq":102,"sentAt":1798110001,"requestId":"req-unique-001","issuedAt":1798110001,"signature":"<HMAC-SHA256-hex>"}
```

رشته canonical لغو:
`power-cancel|{agentId}|{requestId}|{issuedAt}`

پاسخ عامل `agent.power.scheduled`، `agent.power.denied`، `agent.power.cancelled` یا `agent.power.cancel.denied` است. Broker باید نشست مدیر احراز‌شده، دستگاه مجاز، مجوز مستقل مدیریت توان و ثبت ممیزی سمت سرور را پیش از forward بررسی کند. Secret هرگز نباید به PWA فرستاده شود.

## راه‌اندازی خودکار پس از ورود ویندوز

اسکریپت `scripts/Install-TIYA-Autostart.ps1` دو Task زمان‌بندی‌شده برای اجرای POS و Relay Agent هنگام ورود کاربر فروشگاه ثبت می‌کند. PowerShell را با همان حساب ویندوز فروشگاه اجرا کنید:

```powershell
.\scripts\Install-TIYA-Autostart.ps1 -DesktopExe 'C:\Program Files\TIYA POS\TiyaPos.Desktop.exe' -RelayAgentExe 'C:\Program Files\TIYA POS\TiyaPos.RelayAgent.exe'
```

این روش پس از ورود کاربر اجرا می‌شود، نه پیش از ورود به ویندوز؛ برای قابلیت capture/کنترل صفحه نیز نشست تعاملی لازم است. نصب‌کننده نهایی باید مسیرهای واقعی و امضای فایل‌ها را تثبیت کند.

## روشن‌کردن از حالت خاموش (Wake-on-LAN)

عامل روی کامپیوتر خاموش اجرا نمی‌شود و نمی‌تواند خودش بسته WOL را ارسال کند. برای روشن‌کردن از راه دور لازم است BIOS/UEFI، کارت شبکه، درایور و تنظیمات برق ویندوز از WOL پشتیبانی کنند و یک فرستنده همیشه‌روشن داخل LAN (روتر با قابلیت WOL، mini gateway یا دستگاه دوم) بسته magic packet را ارسال کند. ارسال WOL از Relay اینترنتی به broadcast شبکه فروشگاه بدون gateway امن، پشتیبانی نمی‌شود. پس از تأیید سخت‌افزار، MAC سیمی و تنظیمات BIOS باید در مرحله نصب ثبت شوند.

## ذخیره‌سازی و بازیابی

عامل برای خاموشی/Restart از مسیر استاندارد `shutdown.exe` با مهلت ۶۰ ثانیه استفاده می‌کند؛ Windows به برنامه‌های تعاملی فرصت دریافت اعلان پایان نشست می‌دهد. داده‌های عملیاتی TIYA باید همچنان با ذخیره فوری و Recovery Cache موجود محافظت شوند؛ این فرمان جایگزین ذخیره‌سازی تراکنشی نیست. پس از Restart، Taskهای ورود ویندوز POS و عامل را دوباره اجرا می‌کنند و Recovery Cache/فاکتورهای باز در شروع POS قابل بازیابی خواهند بود.

## محدودیت‌های صریح
- سرور Relay/Broker و رابط PWA صدور/لغو فرمان مدیریت توان هنوز provision نشده‌اند؛ بنابراین فرمان از موبایل end-to-end عملیاتی نیست.
- WOL واقعی بدون gateway همیشه‌روشن و پیکربندی BIOS/UEFI قابل تضمین نیست.
- نصب Taskها و اجرای `shutdown.exe` روی رایانه واقعی این مرحله آزمون نشده‌اند.
- کامپایل .NET و آزمون ویندوز در محیط فعلی انجام نشده است.
