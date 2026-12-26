from pathlib import Path
import re, json, sys
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
js=(root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
sw=(root/'src/TiyaPos.ManagerPwa/sw.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
checks={
 'push subscription schema':'manager_push_subscriptions' in api,
 'AES-GCM at-rest encryption':'new AesGcm(key,16)' in api,
 'storage key fail-closed':'TIYA_PUSH_STORAGE_KEY' in api and 'key.Length==32' in api,
 'VAPID public key validation':'TIYA_VAPID_PUBLIC_KEY' in api and 'bytes.Length==65' in api,
 'manager role on push routes':api.count('RequireAuthorization(policy => policy.RequireRole("manager"))')>=4,
 'HTTPS endpoint validation':api.count('endpoint.Scheme!="https"')>=2,
 'subscribe and unsubscribe API':'/api/manager/push/subscribe' in api and '/api/manager/push/unsubscribe' in api,
 'PWA PushManager registration':"registration.pushManager.subscribe" in js,
 'PWA local unsubscribe flow':"registration.pushManager.getSubscription()" in js and "/api/manager/push/unsubscribe" in js,
 'PWA does not embed VAPID private key':'VAPID_PRIVATE' not in js and 'privateKey' not in js,
 'service worker push event':"addEventListener('push'" in sw,
 'notification click handling':"addEventListener('notificationclick'" in sw,
 'no authenticated API caching':'if(url.pathname.startsWith(\'/api/\'))' in sw,
 'push UI present':'enableNotifications' in html and 'pushStatus' in html,
 'docs disclose sender limitation':'ارسال Push هنوز فعال نیست' in (root/'docs/STAGE27_WEB_PUSH_FA.md').read_text(encoding='utf-8'),
}
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' '+name)
print(f'{sum(checks.values())}/{len(checks)} passed')
sys.exit(0 if all(checks.values()) else 1)
