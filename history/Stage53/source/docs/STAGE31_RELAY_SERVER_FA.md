# مرحله ۳۱ — Relay Server و Session Broker

## تحویل
- پروژه مستقل `src/TiyaPos.RelayServer` مبتنی بر ASP.NET Core و WebSocket.
- endpoint سلامت `/health` و کانال‌های `/ws/agent` و `/ws/manager/{agentId}`.
- احراز هویت جداگانه عامل و مدیر با Bearer credentials بارگذاری‌شده از محیط؛ توکن‌ها در کد یا پاسخ سلامت ظاهر نمی‌شوند.
- ثبت عامل با `agent.hello`، جلوگیری از اتصال تکراری، محدودیت دو مدیر هم‌زمان و مسیریابی فقط به عامل موردنظر.
- allowlist پیام‌ها، کنترل sequence، اعتبارسنجی timestamp، محدودیت اندازه و رد فریم‌های باینری.
- بازتولید sequence سمت سرور برای فرمان‌های مدیر جهت جلوگیری از تداخل با heartbeat/ping عامل.
- audit JSONL با metadata کمینه و بدون payload/توکن/تصویر.

## قرارداد فعلی
عامل همان قرارداد `tiya-relay.v1` مرحله ۲۰ را حفظ می‌کند. مدیر باید envelope دارای `type`, `seq`, `sentAt` و payload موردنیاز فرمان را بفرستد. فهرست فرمان‌های مجاز در `RelayProtocol.ManagerMessages` و پاسخ‌های مجاز عامل در `RelayProtocol.AgentMessages` قرار دارد.

## امنیت و موانع انتشار
این نسخه credential مدیر را مستقیماً از محیط می‌خواند تا Broker server-side قابل آزمون باشد؛ این credential هرگز نباید به PWA یا گوشی منتقل شود. برای اتصال واقعی PWA باید Manager API در مرحله بعد ticket کوتاه‌عمر و یک‌بارمصرف صادر کند که به مدیر، دستگاه جفت‌شده و agent مشخص محدود باشد. پس از آن ticket باید به هویت داخلی تبدیل و از حافظه کوتاه‌عمر حذف شود.

همچنین هنوز TLS و دامنه عمومی، ذخیره‌سازی توزیع‌شده برای چند replica، rate limiting لایه شبکه، secret vault و آزمون نفوذ مستقل provision نشده‌اند. تا تکمیل این موارد و آزمون end-to-end، سرویس را در اینترنت عمومی منتشر نکنید.

## تست‌ها
اسکریپت `scripts/verify_stage31.py` کنترل‌های ساختاری و امنیتی متن سورس را بررسی می‌کند. چون dotnet SDK در محیط توسعه حاضر نیست، restore/build/run و تست واقعی WebSocket اجرا نشده‌اند.
