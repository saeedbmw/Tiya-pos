# گزارش تطبیق فایل‌های Library با GitHub — TIYA POS

تاریخ بررسی: ۲۶ دسامبر ۲۰۲۶

## محدوده و محدودیت قطعی
این تطبیق فقط تا Stage60 را به‌عنوان مبنای فعلی در نظر می‌گیرد. هیچ فایل، کد، مستند یا تصمیمی از Stage61 به شاخه بازیابی اضافه نشده است؛ Stage61 همچنان شاخه آزمایشی مستقل و تأییدنشده است.

## وضعیت مخزن
- مخزن: https://github.com/saeedbmw/Tiya-pos
- شاخه بازیابی برای اسناد و تاریخچه: `import/account3-recovery`
- مبنای کد: شاخه `import/stage60-wip4` و QA Stage60؛ Stage60 WIP4 baseline است.
- شاخه `main` و PRهای موجود تغییر داده نشدند.
- فایل‌های اصلی کد، پروژه‌های Desktop/Manager API/PWA/Relay، اسکریپت‌ها و تنظیمات در درخت مخزن Stage60 موجودند.
- شاخه Stage61 عمداً از این انتقال مستثنا است.

## موجودی Library بررسی‌شده
هشت فایل موجود بود:
1. `TIYA_POS_Source_Stage51.zip` — 343,247 bytes — SHA-256 `de02d6bc505726343b5f585fb45b4a2f2e4222cfe2600ea59c3c16a07e76783a`
2. `TIYA_POS_Source_Stage52.zip` — 347,552 bytes — SHA-256 `88d26e2203e6bda620ac6bcaaf56b6fec11184d1e01cf8dfcf89f94ae21eb52e`
3. `TIYA_POS_Source_Stage53.zip` — 361,863 bytes — SHA-256 `35b7047888a959407a7f1cd590f35e400009e1769599ad98eeaf1cecef8878cc`
4. `TIYA_POS_Source_Stage55.zip` — 376,902 bytes — SHA-256 `3e7aaa91b97408726c95a90af500d854ad2887be86bea0f8df615cc64ce47ff5`
5. `TIYA_POS_Source_Stage56_WIP4.zip` — 359,999 bytes — SHA-256 `d4d8f299f59b15f19b0fba4020f01e9f2af15ab3568566a4fa6bc9369bc0b1b2`
6. `TIYA_POS_Transfer_Package.zip` — 372,582 bytes — SHA-256 `9917a413c49e932c8541b9d3baac7057275e68e8cbf6051b0f5bb77ad942b71c`
7. `TIYA_POS_Project_Handoff (1).md` — 11,761 bytes
8. `TIYA_POS_Project_Handoff_Stage53_to_54.docx` — 41,557 bytes

هر شش ZIP در آزمون ساختاری ZIP سالم بودند. Stage55 و Stage56 WIP4 نسخه‌های تاریخی‌اند؛ Stage56 WIP4 تکمیل/تأیید نهایی نشده است.

## تصمیم انتقال و جلوگیری از تکرار
- کد منبع فعال Stage60 از قبل در شاخه‌های مخزن موجود است؛ فایل‌های قدیمی Stage51/52/53/55/56 نباید روی درخت کد Stage60 کپی یا overwrite شوند.
- Stage51/52/53/55 و Stage56 WIP4 snapshotهای تاریخی‌اند، نه فایل‌های لازم برای build جاری. SHA-256 آن‌ها در این گزارش حفظ شده تا نسخه‌های Library قابل شناسایی باشند.
- بسته انتقال تاریخی حاوی Stage50 و اسناد قبلی است. دستورها و وضعیت Stage50/Stage51 آن با baseline جدیدتر Stage60 جایگزین شده‌اند؛ از آن به‌عنوان مرجع وضعیت جاری استفاده نشود.
- سند مرجع `MASTER_PROJECT_SPEC_FA.md` از بسته انتقال استخراج و در این شاخه ذخیره شد؛ این سند برای تصمیم‌های محصول معتبر است، اما بخش «نقطه فعلی» آن تاریخی است و باید با baseline Stage60 خوانده شود.
- گزارش همگام‌سازی حساب سوم، ممیزی Stage60 و handoff تاریخی Stage55→56 از قبل در همین شاخه وجود داشتند؛ فایل تکراری دیگری برای آن‌ها ساخته نشد.
- فایل DOCX تاریخی Stage53→54 و handoff عمومی Stage56، برای ادامه توسعه Stage60 منبع لازم و جدیدتری از اسناد موجود نیستند؛ اصل آن‌ها در Library حفظ شده و به کد فعال اضافه نشدند.
- آرشیوهای ZIP قدیمی به‌عنوان snapshotهای منبع در Library باقی ماندند و به‌صورت فایل‌های تکراری در شاخه فعال GitHub کپی نشدند.

## فایل جدید افزوده‌شده
- `account3-recovery/reference/MASTER_PROJECT_SPEC_FA.md` — سند مرجع تصمیم‌های محصول، معماری و محدودیت‌ها.

## آنچه هنوز ادعا نمی‌شود
- این تطبیق، build یا runtime موفق را اثبات نمی‌کند.
- Stage61 هنوز تأیید نشده و وارد شاخه بازیابی/مبنای پروژه نشده است.
- این گزارش نمی‌گوید هر ZIP تاریخی جداگانه در GitHub ذخیره شده؛ فایل‌های اصلی و جاری Stage60 در تاریخچه/شاخه‌های مخزن هستند و snapshotهای قدیمی در Library نگهداری می‌شوند.
