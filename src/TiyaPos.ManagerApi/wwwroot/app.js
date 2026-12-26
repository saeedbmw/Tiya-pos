const API = location.port === '5187' ? location.origin : `${location.protocol}//${location.hostname}:5187`;
const $ = id => document.getElementById(id);
const fmt = value => new Intl.NumberFormat('fa-IR').format(Number(value || 0));
let csrfToken = null;
async function ensureCsrf(){if(csrfToken)return csrfToken;const response=await fetch(API+'/api/security/csrf',{credentials:'include',cache:'no-store'});if(!response.ok)throw new Error('دریافت اعتبار امنیتی ممکن نشد.');const data=await response.json();csrfToken=data.requestToken;return csrfToken;}
function show(id){['loginPanel','dashboard','offlinePanel'].forEach(x=>$(x).hidden=x!==id)}
function connection(online,text){$('connectionDot').style.background=online?'#58a77d':'#c77d83';$('connectionText').textContent=text}
async function request(path,options={}){const method=(options.method||'GET').toUpperCase();const headers={'Content-Type':'application/json',...(options.headers||{})};if(['POST','PUT','PATCH','DELETE'].includes(method)&&path!='/api/security/csrf')headers['X-TIYA-CSRF']=await ensureCsrf();const response=await fetch(API+path,{...options,method,credentials:'include',cache:'no-store',headers});if(!response.ok){let detail='';try{detail=(await response.json()).message||''}catch{};throw Object.assign(new Error(detail||`خطای ارتباط (${response.status})`),{status:response.status})}return response.json()}
async function loadDashboard(){try{const me=await request('/api/auth/me');$('welcomeName').textContent=me.displayName||me.username;const data=await request('/api/manager/summary');$('salesValue').textContent=fmt(data.netSalesToman);$('invoiceCount').textContent=fmt(data.salesCount);$('expenseValue').textContent=fmt(data.expensesToman);$('lowStock').textContent=fmt(data.lowStockVariants);$('todayLabel').textContent=new Intl.DateTimeFormat('fa-IR',{dateStyle:'long'}).format(new Date());$('apiStatus').textContent='اتصال امن محلی برقرار است.';connection(true,'متصل به فروشگاه');show('dashboard');await loadDevices()}catch(error){if(error.status===401){show('loginPanel');connection(true,'سرویس در دسترس')}else{show('offlinePanel');connection(false,'قطع ارتباط')}}}
// Stage 44: browser WebAuthn client helpers. Binary WebAuthn fields are base64url on the wire.
function webauthnBytes(value){const s=String(value||'').replace(/-/g,'+').replace(/_/g,'/');const raw=atob(s+'='.repeat((4-s.length%4)%4));return Uint8Array.from(raw,c=>c.charCodeAt(0))}
function webauthnB64(buffer){const bytes=new Uint8Array(buffer);let raw='';bytes.forEach(b=>raw+=String.fromCharCode(b));return btoa(raw).replace(/\+/g,'-').replace(/\//g,'_').replace(/=+$/,'')}
function webauthnCreationOptions(o){o.challenge=webauthnBytes(o.challenge);o.user.id=webauthnBytes(o.user.id);(o.excludeCredentials||[]).forEach(c=>c.id=webauthnBytes(c.id));return o}
function webauthnRequestOptions(o){o.challenge=webauthnBytes(o.challenge);(o.allowCredentials||[]).forEach(c=>c.id=webauthnBytes(c.id));return o}
function serializeAttestation(c){return {id:c.id,rawId:webauthnB64(c.rawId),type:c.type,response:{attestationObject:webauthnB64(c.response.attestationObject),clientDataJSON:webauthnB64(c.response.clientDataJSON),transports:c.response.getTransports?c.response.getTransports():[]},clientExtensionResults:c.getClientExtensionResults?c.getClientExtensionResults():{}}}
function serializeAssertion(c){return {id:c.id,rawId:webauthnB64(c.rawId),type:c.type,response:{authenticatorData:webauthnB64(c.response.authenticatorData),clientDataJSON:webauthnB64(c.response.clientDataJSON),signature:webauthnB64(c.response.signature),userHandle:c.response.userHandle?webauthnB64(c.response.userHandle):null},clientExtensionResults:c.getClientExtensionResults?c.getClientExtensionResults():{}}}
async function loadPasskeyStatus(){const host=$('passkeyStatus');if(!host)return;try{const d=await request('/api/security/passkeys/status');host.textContent=d.enabled?(d.activeCredentials+' Passkey فعال برای این حساب ثبت شده است.'):'Passkey تا زمان پیکربندی دامنه HTTPS غیرفعال است.';$('registerPasskey').disabled=!d.enabled||!window.PublicKeyCredential;$('passkeyLogin').disabled=!d.enabled||!window.PublicKeyCredential;await loadPasskeyList()}catch(e){host.textContent='وضعیت Passkey دریافت نشد.'}}
async function loadPasskeyList(){const host=$('passkeyList');if(!host)return;try{const items=await request('/api/security/passkeys');host.replaceChildren();if(!items.length){const empty=document.createElement('p');empty.className='muted';empty.textContent='هنوز Passkey ثبت نشده است.';host.append(empty);return}items.forEach(item=>{const row=document.createElement('div');row.className='device-row';const info=document.createElement('div');const name=document.createElement('b');name.textContent=item.name;const meta=document.createElement('small');meta.textContent=(item.active?'فعال':'لغوشده')+' · ثبت: '+new Date(item.createdAt).toLocaleDateString('fa-IR')+(item.lastUsedAt?' · آخرین استفاده: '+new Date(item.lastUsedAt).toLocaleDateString('fa-IR'):'')+(!item.active?' · همگام‌سازی مرکزی: '+(item.syncState==='sent'?'تأییدشده':item.syncState==='processing'?'در حال ارسال':'در صف تلاش مجدد'):'');info.append(name,meta);row.append(info);if(item.active){const btn=document.createElement('button');btn.className='quiet';btn.textContent='لغو دسترسی';btn.addEventListener('click',async()=>{if(!confirm('دسترسی این Passkey لغو شود؟ این عمل ورود با این کلید را متوقف می‌کند.'))return;btn.disabled=true;try{await request('/api/security/passkeys/'+item.id+'/revoke',{method:'POST',body:'{}'});await loadPasskeyStatus();$('passkeyStatus').textContent='لغو محلی فوراً اعمال شد و همگام‌سازی مرکزی در صف پایدار تلاش خودکار قرار گرفت.'}catch(e){btn.disabled=false;$('passkeyStatus').textContent=e.message||'عملیات Passkey انجام نشد.'}});row.append(btn)}host.append(row)})}catch(e){host.textContent='دریافت فهرست Passkey ممکن نشد.'}}
$('registerPasskey')?.addEventListener('click',async()=>{const button=$('registerPasskey'),status=$('passkeyStatus');button.disabled=true;try{if(!window.PublicKeyCredential)throw new Error('این مرورگر از Passkey پشتیبانی نمی‌کند.');const begin=await request('/api/security/passkeys/register/options',{method:'POST',body:'{}'});const credential=await navigator.credentials.create({publicKey:webauthnCreationOptions(begin.options)});if(!credential)throw new Error('ثبت Passkey لغو شد.');const name=prompt('نام این Passkey را وارد کنید:','گوشی مدیر')||'دستگاه مدیر';const data=await request('/api/security/passkeys/register/complete',{method:'POST',body:JSON.stringify({challengeId:begin.challengeId,friendlyName:name,response:serializeAttestation(credential)})});status.textContent=data.centralSynced?'Passkey ثبت و با سرویس مرکزی همگام شد.':'Passkey در فروشگاه ثبت شد؛ همگام‌سازی مرکزی انجام نشد.';await loadPasskeyStatus()}catch(e){status.textContent=e.message||'ثبت Passkey انجام نشد.'}finally{button.disabled=false}});
$('passkeyLogin')?.addEventListener('click',async()=>{const button=$('passkeyLogin'),status=$('loginMessage');button.disabled=true;try{if(!window.PublicKeyCredential)throw new Error('این مرورگر از Passkey پشتیبانی نمی‌کند.');const username=$('username').value.trim();if(!username)throw new Error('ابتدا نام کاربری را وارد کنید.');const begin=await request('/api/security/passkeys/auth/options',{method:'POST',body:JSON.stringify({username})});const credential=await navigator.credentials.get({publicKey:webauthnRequestOptions(begin.options)});if(!credential)throw new Error('ورود با Passkey لغو شد.');await request('/api/security/passkeys/auth/complete',{method:'POST',body:JSON.stringify({challengeId:begin.challengeId,managerId:begin.managerId,response:serializeAssertion(credential)})});await loadDashboard()}catch(e){status.textContent=e.message||'ورود با Passkey ناموفق بود.'}finally{button.disabled=false}});
$('loginForm').addEventListener('submit',async e=>{e.preventDefault();$('loginMessage').textContent='';try{await request('/api/auth/login',{method:'POST',body:JSON.stringify({username:$('username').value,password:$('password').value})});$('password').value='';await loadDashboard()}catch(err){$('loginMessage').textContent=err.message||'ورود انجام نشد.'}});
$('logoutButton').addEventListener('click',async()=>{try{if(typeof relayCleanup==='function'){relayGeneration++;relayCleanup('نشست با خروج مدیر بسته شد.')}await request('/api/auth/logout',{method:'POST'})}finally{show('loginPanel');connection(true,'خروج انجام شد')}});
$('refreshButton').addEventListener('click',loadDashboard);
if('serviceWorker'in navigator)window.addEventListener('load',()=>navigator.serviceWorker.register('./sw.js').catch(()=>{}));

async function loadDevices(){
  const list=$('devicesList');
  try{
    const devices=await request('/api/devices');list.replaceChildren();
    if(!devices.length){const empty=document.createElement('p');empty.className='muted';empty.textContent='هنوز دستگاهی جفت‌سازی نشده است.';list.append(empty);return}
    devices.forEach(device=>{
      const row=document.createElement('div');row.className='device-row';
      const info=document.createElement('div');const name=document.createElement('b');name.textContent=device.name;
      const meta=document.createElement('small');meta.textContent=`ثبت: ${new Date(device.createdAt).toLocaleString('fa-IR')} · ${device.isActive?'فعال':'لغوشده'}`;info.append(name,meta);
      row.append(info);
      if(device.isActive){const revoke=document.createElement('button');revoke.className='revoke';revoke.textContent='لغو دسترسی';revoke.addEventListener('click',async()=>{if(!confirm('دسترسی این دستگاه لغو شود؟'))return;try{await request(`/api/devices/${device.id}/revoke`,{method:'POST'});await loadDevices()}catch(e){alert(e.message)}});row.append(revoke)}
      list.append(row);
    });
  }catch(e){list.textContent='دریافت فهرست دستگاه‌ها ممکن نشد.'}
}
$('createPairCode').addEventListener('click',async()=>{
  const box=$('pairCodeResult');box.hidden=false;box.textContent='در حال صدور کد…';
  try{const result=await request('/api/devices/pairing-code',{method:'POST'});box.replaceChildren();const code=document.createElement('strong');code.className='pair-code';code.textContent=result.code;const note=document.createElement('span');note.textContent='این کد یک‌بارمصرف است و پس از ۵ دقیقه منقضی می‌شود. آن را فقط در اختیار دستگاه مورد اعتماد قرار دهید.';box.append(code,note)}catch(e){box.textContent=e.message}
});
$('pairForm').addEventListener('submit',async e=>{
  e.preventDefault();$('pairMessage').textContent='در حال فعال‌سازی…';
  try{await request('/api/devices/pair',{method:'POST',body:JSON.stringify({code:$('pairCode').value,deviceName:$('pairDeviceName').value})});$('pairCode').value='';$('pairMessage').textContent='دستگاه با موفقیت فعال شد.';await loadDashboard()}
  catch(err){$('pairMessage').textContent=err.message||'فعال‌سازی انجام نشد.'}
});


// Stage 24: manager reports, low-stock alerts and audit activity.
const faDate = d => new Intl.DateTimeFormat('en-CA').format(d);
const reportEnd = new Date(); const reportStart = new Date(); reportStart.setDate(reportStart.getDate()-6);
$('reportFrom').value=faDate(reportStart); $('reportTo').value=faDate(reportEnd);
let lastActivityId=0; let activityPrimed=false; let notificationPermission='default';
function addRows(target, rows, emptyText, renderRow){const host=$(target);host.replaceChildren();if(!rows.length){const p=document.createElement('p');p.className='muted';p.textContent=emptyText;host.append(p);return}rows.forEach(item=>host.append(renderRow(item)))}
function simpleRow(title,meta,tag){const row=document.createElement('div');row.className='compact-row';const info=document.createElement('div');const b=document.createElement('b');b.textContent=title;const small=document.createElement('small');small.textContent=meta;info.append(b,small);row.append(info);if(tag){const badge=document.createElement('span');badge.className='row-tag';badge.textContent=tag;row.append(badge)}return row}
async function loadReport(){const message=$('reportMessage');message.textContent='در حال دریافت گزارش…';try{const from=$('reportFrom').value,to=$('reportTo').value;if(!from||!to||to<from)throw new Error('بازه تاریخ را به‌درستی انتخاب کنید.');const data=await request(`/api/manager/report?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}`);$('reportSales').textContent=fmt(data.netSalesToman);$('reportInvoices').textContent=fmt(data.salesCount);$('reportExpenses').textContent=fmt(data.expensesToman);$('reportReturns').textContent=fmt(data.returnsToman);addRows('dailyReport',data.days,'در این بازه فروش ثبت نشده است.',x=>simpleRow(new Date(x.date+'T12:00:00').toLocaleDateString('fa-IR'),`${fmt(x.invoices)} فاکتور`,`${fmt(x.netSalesToman)} تومان`));addRows('topProducts',data.topProducts,'فروش کالایی در این بازه ثبت نشده است.',x=>simpleRow(x.name,`${[x.color,x.size].filter(Boolean).join(' / ')||'بدون مشخصات'} · ${fmt(x.quantity)} عدد`,`${fmt(x.revenueToman)} تومان`));message.textContent='گزارش با موفقیت دریافت شد.'}catch(e){message.textContent=e.message||'دریافت گزارش ناموفق بود.'}}
async function loadLowStock(){try{const rows=await request('/api/manager/low-stock');addRows('lowStockList',rows,'در حال حاضر تنوع کم‌موجودی وجود ندارد.',x=>simpleRow(x.name,`${[x.color,x.size].filter(Boolean).join(' / ')||'بدون مشخصات'} · حداقل ${fmt(x.minimum)}`,`موجودی ${fmt(x.stock)}`))}catch(e){$('lowStockList').textContent='دریافت هشدارهای موجودی ممکن نشد.'}}
async function loadActivity(){try{const result=await request('/api/manager/notifications?limit=50');const rows=Array.isArray(result)?result:(result.items||[]);const newest=rows.length?Math.max(...rows.map(x=>x.id)):lastActivityId;if(activityPrimed&&notificationPermission==='granted'&&newest>lastActivityId){const fresh=rows.filter(x=>x.id>lastActivityId).slice(0,3);fresh.reverse().filter(x=>!isQuietNow()||x.severity==='high').forEach(x=>new Notification('TIYA POS · '+x.title,{body:new Date(x.createdAt).toLocaleString('fa-IR'),tag:'tiya-'+x.id}))}lastActivityId=Math.max(lastActivityId,newest);activityPrimed=true;addRows('activityList',rows.slice(0,30),'رویداد تازه‌ای ثبت نشده است.',x=>simpleRow(x.title,`${x.actor} · ${new Date(x.createdAt).toLocaleString('fa-IR')}`,x.entityType))}catch(e){$('activityList').textContent='دریافت رویدادها ممکن نشد.'}}
$('loadReport').addEventListener('click',loadReport);$('refreshAlerts').addEventListener('click',loadLowStock);
function base64UrlToBytes(value){const padded=value.replace(/-/g,'+').replace(/_/g,'/');const raw=atob(padded+'='.repeat((4-padded.length%4)%4));return Uint8Array.from(raw,c=>c.charCodeAt(0))}
let localPushSubscription=null;
async function configurePush(){const status=$('pushStatus');try{const cfg=await request('/api/manager/push/config');const count=await request('/api/manager/push/subscriptions');if(!('serviceWorker'in navigator)||!('PushManager'in window)){status.textContent='این مرورگر از اعلان Push پشتیبانی نمی‌کند.';return}if(!cfg.configured){status.textContent=cfg.reason||'زیرساخت Push روی سرور هنوز پیکربندی نشده است.';return}const registration=await navigator.serviceWorker.ready;localPushSubscription=await registration.pushManager.getSubscription();status.textContent=`اشتراک فعال این حساب: ${fmt(count.activeCount)} · ${localPushSubscription?'این دستگاه متصل است.':'این دستگاه هنوز متصل نیست.'}`;$('enableNotifications').textContent=localPushSubscription?'غیرفعال‌سازی اعلان این دستگاه':'فعال‌سازی اعلان پس‌زمینه';$('enableNotifications').disabled=false}catch(e){status.textContent=e.message||'وضعیت Push دریافت نشد.'}}
$('enableNotifications').addEventListener('click',async()=>{const button=$('enableNotifications'),status=$('pushStatus');button.disabled=true;try{if(!('serviceWorker'in navigator)||!('PushManager'in window)||!('Notification'in window))throw new Error('مرورگر از Web Push پشتیبانی نمی‌کند.');const registration=await navigator.serviceWorker.ready;localPushSubscription=await registration.pushManager.getSubscription();if(localPushSubscription){await request('/api/manager/push/unsubscribe',{method:'POST',body:JSON.stringify({endpoint:localPushSubscription.endpoint})});await localPushSubscription.unsubscribe();localPushSubscription=null;status.textContent='اشتراک اعلان این دستگاه لغو شد.';button.textContent='فعال‌سازی اعلان پس‌زمینه';return}const cfg=await request('/api/manager/push/config');if(!cfg.configured||!cfg.publicKey)throw new Error(cfg.reason||'کلیدهای Push روی سرور تنظیم نشده‌اند.');const permission=await Notification.requestPermission();if(permission!=='granted')throw new Error('اجازه اعلان داده نشد.');localPushSubscription=await registration.pushManager.subscribe({userVisibleOnly:true,applicationServerKey:base64UrlToBytes(cfg.publicKey)});await request('/api/manager/push/subscribe',{method:'POST',body:JSON.stringify(localPushSubscription.toJSON())});status.textContent='این دستگاه برای دریافت Push ثبت شد. ارسال واقعی پس از راه‌اندازی سرویس VAPID فعال می‌شود.';button.textContent='غیرفعال‌سازی اعلان این دستگاه'}catch(e){status.textContent=e.message||'عملیات اشتراک Push ناموفق بود.'}finally{button.disabled=false}});
async function refreshPushStatus(){if(!$('dashboard').hidden)await configurePush()}
async function loadNotificationCenter(){
  try{
    const data=await request('/api/manager/notifications?limit=60'+($('unreadOnly').checked?'&unreadOnly=true':''));
    $('unreadCount').textContent='خوانده‌نشده: '+fmt(data.unreadCount);
    addRows('notificationList',data.items,'اعلانی مطابق تنظیمات شما وجود ندارد.',item=>{
      const row=document.createElement('div');row.className='notification-row'+(item.isRead?'':' unread');
      const content=document.createElement('div');content.className='notification-content';
      const title=document.createElement('b');title.textContent=item.title;
      const meta=document.createElement('small');meta.textContent=`${item.actor} · ${new Date(item.createdAt).toLocaleString('fa-IR')} · ${item.category}`;
      const sev=document.createElement('span');sev.className='severity '+(item.severity==='high'?'high':'');sev.textContent=item.severity==='high'?'مهم':'عادی';
      content.append(title,meta);const actions=document.createElement('div');actions.className='notification-actions';actions.append(sev);
      if(!item.isRead){const button=document.createElement('button');button.textContent='خواندم';button.addEventListener('click',async()=>{try{await request(`/api/manager/notifications/${item.id}/read`,{method:'POST'});await loadNotificationCenter()}catch(e){$('notificationMessage').textContent=e.message}});actions.append(button)}
      row.append(content,actions);return row;
    });
  }catch(e){$('notificationList').textContent='دریافت مرکز اعلان‌ها ممکن نشد.'}
}
const categoryNames={sales:'فروش و مرجوعی',inventory:'موجودی و خرید',finance:'هزینه‌ها و مالی',security:'امنیت و دستگاه‌ها',system:'رویدادهای سیستم'};
async function loadNotificationSettings(){
  try{const rows=await request('/api/manager/notification-settings');addRows('notificationSettingsList',rows,'تنظیمی وجود ندارد.',item=>{
    const row=document.createElement('div');row.className='setting-row';const title=document.createElement('b');title.textContent=categoryNames[item.category]||item.category;
    const enabled=document.createElement('input');enabled.type='checkbox';enabled.checked=item.enabled;enabled.setAttribute('aria-label','فعال بودن '+title.textContent);
    const severity=document.createElement('select');[['low','کم'],['normal','عادی'],['high','فقط مهم']].forEach(([v,l])=>{const o=document.createElement('option');o.value=v;o.textContent=l;severity.append(o)});severity.value=item.minimumSeverity;
    const save=async()=>{try{await request('/api/manager/notification-settings',{method:'POST',body:JSON.stringify({category:item.category,enabled:enabled.checked,minimumSeverity:severity.value})});$('notificationMessage').textContent='تنظیمات اعلان ذخیره شد.';await loadNotificationCenter()}catch(e){$('notificationMessage').textContent=e.message}};
    enabled.addEventListener('change',save);severity.addEventListener('change',save);row.append(title,enabled,severity);return row;
  })}catch(e){$('notificationSettingsList').textContent='دریافت تنظیمات ممکن نشد.'}
}
$('readAllNotifications').addEventListener('click',async()=>{try{await request('/api/manager/notifications/read-all',{method:'POST'});await loadNotificationCenter()}catch(e){$('notificationMessage').textContent=e.message}});
$('unreadOnly').addEventListener('change',loadNotificationCenter);
$('refreshNotificationSettings').addEventListener('click',loadNotificationSettings);

// Stage 26: local quiet-hour suppression and daily digest summary.
let notificationSchedule={quietStart:'22:00',quietEnd:'08:00',dailyDigestEnabled:true,digestTime:'20:00'};
function isQuietNow(){const toMin=v=>{const [h,m]=String(v||'00:00').split(':').map(Number);return h*60+m};const now=new Date(),current=now.getHours()*60+now.getMinutes(),start=toMin(notificationSchedule.quietStart),end=toMin(notificationSchedule.quietEnd);if(start===end)return false;return start<end?(current>=start&&current<end):(current>=start||current<end)}
async function loadNotificationSchedule(){try{notificationSchedule=await request('/api/manager/notification-schedule');$('quietStart').value=notificationSchedule.quietStart;$('quietEnd').value=notificationSchedule.quietEnd;$('dailyDigestEnabled').checked=notificationSchedule.dailyDigestEnabled;$('digestTime').value=notificationSchedule.digestTime}catch(e){$('scheduleMessage').textContent='دریافت زمان‌بندی اعلان‌ها ممکن نشد.'}}
async function saveNotificationSchedule(){const payload={quietStart:$('quietStart').value,quietEnd:$('quietEnd').value,dailyDigestEnabled:$('dailyDigestEnabled').checked,digestTime:$('digestTime').value};try{await request('/api/manager/notification-schedule',{method:'POST',body:JSON.stringify(payload)});notificationSchedule=payload;$('scheduleMessage').textContent='زمان‌بندی با موفقیت ذخیره شد.'}catch(e){$('scheduleMessage').textContent=e.message||'ذخیره زمان‌بندی انجام نشد.'}}
async function loadDigest(){try{const d=await request('/api/manager/notification-digest');const stats=[['کل رویدادها',d.total],['هشدارهای مهم',d.urgent],['فروش',d.sales],['موجودی و خرید',d.inventory],['هزینه و مالی',d.finance],['خوانده‌نشده',d.unread]];$('digestStats').replaceChildren();stats.forEach(([label,value])=>{const item=document.createElement('div');item.className='digest-stat';const b=document.createElement('b');b.textContent=fmt(value);const small=document.createElement('small');small.textContent=label;item.append(b,small);$('digestStats').append(item)})}catch(e){$('digestStats').textContent='دریافت خلاصه روزانه ممکن نشد.'}}
$('saveNotificationSchedule').addEventListener('click',saveNotificationSchedule);$('refreshDigest').addEventListener('click',loadDigest);

// Stage 29: manager-only Push queue health and dead-letter recovery.
async function loadPushDiagnostics(){const host=$('pushHealth'),itemsHost=$('pushOutboxItems'),message=$('pushDiagnosticsMessage');try{const health=await request('/api/manager/push/diagnostics');const labels=[['وضعیت پیکربندی',health.configured?'آماده':'نیازمند تنظیم'],['دستگاه‌های فعال',fmt(health.activeSubscriptions)],['در انتظار',fmt(health.counts.pending||0)],['ارسال ناموفق',fmt(health.counts.dead||0)],['ارسال‌شده',fmt(health.counts.sent||0)],['در حال ارسال',fmt(health.counts.processing||0)]];host.replaceChildren();labels.forEach(([label,value])=>{const box=document.createElement('div');box.className='digest-stat';const b=document.createElement('b');b.textContent=value;const small=document.createElement('small');small.textContent=label;box.append(b,small);host.append(box)});const state=$('pushStateFilter').value;const data=await request(`/api/manager/push/outbox/items?state=${encodeURIComponent(state)}&limit=30`);itemsHost.replaceChildren();if(!data.items.length){const empty=document.createElement('p');empty.className='muted';empty.textContent='موردی در این وضعیت وجود ندارد.';itemsHost.append(empty)}data.items.forEach(item=>{const row=document.createElement('div');row.className='compact-row';const info=document.createElement('div');const title=document.createElement('b');title.textContent=`اعلان شماره ${fmt(item.notificationId)}`;const meta=document.createElement('small');meta.textContent=`${item.state} · تلاش ${fmt(item.attempts)} · ${new Date(item.createdAt).toLocaleString('fa-IR')}${item.lastError?' · خطا: '+item.lastError:''}`;info.append(title,meta);row.append(info);if(item.state==='dead'){const retry=document.createElement('button');retry.className='quiet';retry.textContent='ارسال مجدد';retry.addEventListener('click',async()=>{retry.disabled=true;try{await request(`/api/manager/push/outbox/${item.id}/retry`,{method:'POST'});message.textContent='اعلان دوباره در صف ارسال قرار گرفت.';await loadPushDiagnostics()}catch(e){message.textContent=e.message||'ارسال مجدد ناموفق بود.';retry.disabled=false}});row.append(retry)}itemsHost.append(row)});message.textContent=health.configured?'وضعیت صف با موفقیت دریافت شد.':'ارسال Push تا زمان تنظیم VAPID غیرفعال است؛ صف حفظ می‌شود.'}catch(e){message.textContent=e.message||'دریافت وضعیت صف ناموفق بود.'}}
$('refreshPushDiagnostics').addEventListener('click',loadPushDiagnostics);$('pushStateFilter').addEventListener('change',loadPushDiagnostics);

const originalLoadDashboard=loadDashboard;
loadDashboard=async function(){await originalLoadDashboard();if(!$('dashboard').hidden){await Promise.all([loadReport(),loadLowStock(),loadActivity(),loadStoreSettings(),loadNotificationCenter(),loadNotificationSettings(),loadNotificationSchedule(),loadDigest(),configurePush(),loadPushDiagnostics(),loadPasskeyStatus()])}};
$('refreshButton').addEventListener('click',()=>{if(!$('dashboard').hidden)Promise.all([loadReport(),loadLowStock(),loadActivity(),loadStoreSettings(),loadNotificationCenter()])});
$('retryButton').addEventListener('click',loadDashboard);
loadDashboard();
setInterval(()=>{if(!$('dashboard').hidden){loadLowStock();loadActivity();loadNotificationCenter();loadDigest()}},60000);


// Stage 33: browser-to-Relay WSS live-view using a short-lived, device-bound ticket.
let relaySocket=null, relayCaptureTimer=null, relayHeartbeatTimer=null, relayReconnectTimer=null, relayOutboundSeq=0, relayInboundSeq=0, relayGeneration=0, controlSessionId=null, controlCommandSeq=0, powerRequestId=null, pointerMovePending=false;
let relayWanted=false, relayReconnectAttempts=0, relayLastHealthSent=0, relayLastSeenAt=0, relayLatencyMs=null, relayPcApiStatus="نامشخص", relayHealthRequests=new Map();
function relayStatus(connected,label){$('relayState').textContent=label;$('relayState').style.background=connected?'#e7f3ec':'#f4edf0';$('relayState').style.color=connected?'#397553':'#89596d';$('relayConnect').disabled=connected;$('relayDisconnect').disabled=!connected;$('controlStart').disabled=!connected||!!controlSessionId;$('powerShutdown').disabled=!connected;$('powerRestart').disabled=!connected;$('powerCancel').disabled=!connected||!powerRequestId}
function relaySend(type,extra={}){if(!relaySocket||relaySocket.readyState!==WebSocket.OPEN)return false;relaySocket.send(JSON.stringify({type,seq:++relayOutboundSeq,sentAt:Math.floor(Date.now()/1000),...extra}));return true}
function relayStopCapture(){if(relayCaptureTimer){clearInterval(relayCaptureTimer);relayCaptureTimer=null}}
function relayStopHeartbeat(){if(relayHeartbeatTimer){clearInterval(relayHeartbeatTimer);relayHeartbeatTimer=null}}
function relayClearReconnect(){if(relayReconnectTimer){clearTimeout(relayReconnectTimer);relayReconnectTimer=null}}
function relayTelemetry(){if($('relayPcHealth'))$('relayPcHealth').textContent=relaySocket?.readyState===WebSocket.OPEN?relayPcApiStatus:'آفلاین';if($('relayLatency'))$('relayLatency').textContent=relayLatencyMs===null?'—':Math.round(relayLatencyMs)+' ms';if($('relayLastSeen'))$('relayLastSeen').textContent=relayLastSeenAt?new Date(relayLastSeenAt).toLocaleTimeString('fa-IR'):'—';if($('relayRetry'))$('relayRetry').textContent=String(relayReconnectAttempts).replace(/[0-9]/g,d=>'۰۱۲۳۴۵۶۷۸۹'[Number(d)]);}
function relayStartHeartbeat(){relayStopHeartbeat();const beat=()=>{if(!relaySocket||relaySocket.readyState!==WebSocket.OPEN)return;const now=performance.now();for(const [pendingSeq,started] of relayHealthRequests){if(now-started>35000){relayPcApiStatus='پاسخ‌گو نیست';relayTelemetry();relaySocket.close(4000,'agent_unresponsive');return}}const seq=relayOutboundSeq+1;relayLastHealthSent=seq;relayPcApiStatus='در انتظار پاسخ';relayHealthRequests.set(seq,now);if(relayHealthRequests.size>8){const oldest=[...relayHealthRequests.keys()].sort((a,b)=>a-b)[0];relayHealthRequests.delete(oldest)}relaySend('agent.health.request');relayTelemetry()};beat();relayHeartbeatTimer=setInterval(beat,15000)}
function relayScheduleReconnect(generation){if(!relayWanted||generation!==relayGeneration||relayReconnectTimer)return;relayReconnectAttempts++;const delay=Math.min(30000,2000*Math.pow(2,Math.min(relayReconnectAttempts-1,4)));$('relayMessage').textContent='ارتباط قطع شد؛ تلاش مجدد خودکار تا '+Math.ceil(delay/1000)+' ثانیه دیگر…';relayStatus(false,'اتصال مجدد');relayTelemetry();relayReconnectTimer=setTimeout(()=>{relayReconnectTimer=null;if(relayWanted&&generation===relayGeneration)relayConnect(true)},delay)}
function relayCleanup(message){relayStopCapture();relayStopHeartbeat();relayClearReconnect();const old=relaySocket;const activeControlSession=controlSessionId;relaySocket=null;controlSessionId=null;controlCommandSeq=0;$('controlState').textContent='غیرفعال';$('controlStop').disabled=true;$('controlStart').disabled=true;$('powerCancel').disabled=true;if(old&&old.readyState===WebSocket.OPEN){if(activeControlSession){try{old.send(JSON.stringify({type:'control.session.stop',sessionId:activeControlSession,seq:++relayOutboundSeq,sentAt:Math.floor(Date.now()/1000)}))}catch{}}try{old.send(JSON.stringify({type:'screen.view.stop',seq:++relayOutboundSeq,sentAt:Math.floor(Date.now()/1000)}))}catch{}try{old.close(1000,'manager_stop')}catch{}}relayStatus(false,'قطع');$('relayMessage').textContent=message||'اتصال Relay قطع شد.'}
async function relayConnect(isRetry=false){
  if(!isRetry){relayWanted=true;relayReconnectAttempts=0;relayClearReconnect()}
  const agentId=$('relayAgentId').value.trim();if(!/^[A-Za-z0-9_-]{3,64}$/.test(agentId)){ $('relayMessage').textContent='شناسه کامپیوتر معتبر نیست.';return }
  if(relaySocket)relayCleanup('در حال جایگزینی نشست قبلی…');relayStopHeartbeat();relayStopCapture();const generation=++relayGeneration;relayOutboundSeq=0;relayInboundSeq=0;$('relayMessage').textContent='در حال دریافت مجوز اتصال…';relayStatus(false,'در حال اتصال');$('relayScreen').hidden=true;$('relayScreen').removeAttribute('src');$('relayScreenEmpty').hidden=false;
  try{
    const issued=await request('/api/manager/relay/ticket',{method:'POST',body:JSON.stringify({agentId})});if(generation!==relayGeneration)return;
    const socket=new WebSocket(issued.websocketUrl,[issued.subprotocol,'tiya-ticket.'+issued.ticket]);relaySocket=socket;
    socket.onopen=()=>{if(generation!==relayGeneration){socket.close();return}relayReconnectAttempts=0;relayClearReconnect();relayPcApiStatus='در حال بررسی';relayHealthRequests.clear();relayStatus(true,'متصل');$('relayMessage').textContent='اتصال امن برقرار شد؛ در حال بررسی سلامت کامپیوتر…';relayStartHeartbeat();relaySend('screen.view.start');relayTelemetry()};
    socket.onmessage=event=>{if(generation!==relayGeneration||typeof event.data!=='string')return;let msg;try{msg=JSON.parse(event.data)}catch{return}if(!Number.isSafeInteger(msg.seq)||msg.seq<=relayInboundSeq||typeof msg.type!=='string')return;relayInboundSeq=msg.seq;
      relayLastSeenAt=Date.now();if(msg.type==='agent.health.response'){const started=relayHealthRequests.get(msg.requestSeq);if(started!==undefined){relayLatencyMs=performance.now()-started;relayHealthRequests.delete(msg.requestSeq)}relayLastHealthSent=0;relayPcApiStatus=msg.status==='online'?'صندوق آنلاین':'صندوق در دسترس نیست';$('relayPcHealth').textContent=relayPcApiStatus;$('relayMessage').textContent=msg.status==='online'?'کامپیوتر و API صندوق پاسخ‌گو هستند.':'کامپیوتر متصل است اما API صندوق پاسخ‌گو نیست.';relayTelemetry()}
      else if(msg.type==='agent.screen.view.started'){relaySend('screen.capture.request');if(!relayCaptureTimer)relayCaptureTimer=setInterval(()=>relaySend('screen.capture.request'),1500);$('relayMessage').textContent='نمای زنده فعال است. تصویر هر ۱٫۵ ثانیه به‌روزرسانی می‌شود.'}
      else if(msg.type==='agent.screen.frame'){if(msg.mime!=='image/jpeg'||typeof msg.data!=='string'||msg.data.length>2_100_000||!/^([A-Za-z0-9+/]{4})*([A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/.test(msg.data))return;$('relayScreen').src='data:image/jpeg;base64,'+msg.data;$('relayScreen').hidden=false;$('relayScreenEmpty').hidden=true}
      else if(msg.type==='agent.control.started'){$('controlState').textContent='کنترل فعال';$('controlStop').disabled=false;$('controlStart').disabled=true;$('relayMessage').textContent='نشست کنترل امن فعال شد؛ مدت مجاز حداکثر پنج دقیقه است.'}
      else if(msg.type==='agent.control.denied'){controlSessionId=null;$('controlState').textContent='رد شد';$('controlStop').disabled=true;$('controlStart').disabled=relaySocket?.readyState!==WebSocket.OPEN;$('relayMessage').textContent='درخواست کنترل پذیرفته نشد: '+String(msg.code||'خطای مجوز')}
      else if(msg.type==='agent.control.stopped'){controlSessionId=null;$('controlState').textContent='غیرفعال';$('controlStop').disabled=true;$('controlStart').disabled=relaySocket?.readyState!==WebSocket.OPEN}
      else if(msg.type==='agent.power.scheduled'){$('powerCancel').disabled=false;$('powerMessage').textContent='فرمان با موفقیت زمان‌بندی شد؛ تا پیش از اجرا می‌توانید آن را لغو کنید.'}
      else if(msg.type==='agent.power.cancelled'){$('powerCancel').disabled=true;powerRequestId=null;$('powerMessage').textContent='فرمان خاموشی/راه‌اندازی مجدد لغو شد.'}
      else if(msg.type==='agent.error'||msg.type==='agent.control.denied'||msg.type==='agent.power.denied'||msg.type==='agent.power.cancel.denied')$('relayMessage').textContent='عامل فروشگاه درخواست را رد کرد: '+String(msg.code||msg.reason||msg.message||msg.type).slice(0,120);
    };
    socket.onerror=()=>{if(generation===relayGeneration)$('relayMessage').textContent='اتصال Relay ناموفق بود؛ وضعیت سرور، WSS و آنلاین‌بودن کامپیوتر را بررسی کنید.'};
    socket.onclose=()=>{if(generation!==relayGeneration)return;relayStopCapture();relayStopHeartbeat();relaySocket=null;controlSessionId=null;controlCommandSeq=0;$('controlState').textContent='غیرفعال';$('controlStop').disabled=true;relayStatus(false,'قطع');$('powerCancel').disabled=true;$('relayMessage').textContent='نشست Relay بسته شد.';relayTelemetry();relayScheduleReconnect(generation)};
  }catch(e){if(generation!==relayGeneration)return;relaySocket=null;relayStopHeartbeat();relayStatus(false,'قطع');$('relayMessage').textContent=e.message||'صدور مجوز یا اتصال Relay ناموفق بود.';relayTelemetry();if(relayWanted)relayScheduleReconnect(generation)}
}
function controlSend(action,extra={}){if(!controlSessionId||!relaySocket||relaySocket.readyState!==WebSocket.OPEN)return false;const commandSeq=++controlCommandSeq;return relaySend('control.input',{sessionId:controlSessionId,commandSeq,commandAt:Math.floor(Date.now()/1000),action,...extra})}
$('controlStart').addEventListener('click',()=>{if(!relaySocket||relaySocket.readyState!==WebSocket.OPEN)return;controlSessionId=crypto.randomUUID().replaceAll('-','');controlCommandSeq=0;const expiresAt=Math.floor(Date.now()/1000)+300;if(!relaySend('control.session.start',{sessionId:controlSessionId,expiresAt})){controlSessionId=null;return}$('controlState').textContent='در انتظار تأیید';$('controlStart').disabled=true;$('relayMessage').textContent='درخواست شروع کنترل ارسال شد.'});
$('controlStop').addEventListener('click',()=>{if(controlSessionId)relaySend('control.session.stop',{sessionId:controlSessionId});controlSessionId=null;controlCommandSeq=0;$('controlState').textContent='در حال توقف';$('controlStop').disabled=true});
function normalizedPoint(event){const r=$('relayScreen').getBoundingClientRect();return{x:Math.max(0,Math.min(1,(event.clientX-r.left)/r.width)),y:Math.max(0,Math.min(1,(event.clientY-r.top)/r.height))}}
$('relayScreen').addEventListener('pointermove',event=>{if(!controlSessionId||pointerMovePending)return;pointerMovePending=true;const point=normalizedPoint(event);requestAnimationFrame(()=>{pointerMovePending=false;controlSend('mouse.move',point)})});
$('relayScreen').addEventListener('pointerdown',event=>{if(!controlSessionId)return;event.preventDefault();const point=normalizedPoint(event);controlSend('mouse.move',point);controlSend('mouse.click',{value:event.button===2?2:1})});
$('relayScreen').addEventListener('contextmenu',event=>event.preventDefault());
$('relayScreen').addEventListener('wheel',event=>{if(!controlSessionId)return;event.preventDefault();controlSend('mouse.wheel',{value:Math.max(-1200,Math.min(1200,Math.round(event.deltaY/100)*120))})},{passive:false});
document.querySelectorAll('.remote-keypad [data-key]').forEach(button=>button.addEventListener('click',()=>controlSend('key.press',{key:button.dataset.key})));
document.addEventListener('keydown',event=>{if(!controlSessionId||event.ctrlKey||event.altKey||event.metaKey)return;const map={Enter:'ENTER',Backspace:'BACKSPACE',Tab:'TAB',Escape:'ESC',ArrowUp:'UP',ArrowDown:'DOWN',ArrowLeft:'LEFT',ArrowRight:'RIGHT',Delete:'DELETE',Home:'HOME',End:'END',PageUp:'PAGEUP',PageDown:'PAGEDOWN',' ':'SPACE'};const key=map[event.key]||(event.key.length===1&&/^[A-Za-z0-9]$/.test(event.key)?event.key.toUpperCase():null);if(key){event.preventDefault();controlSend('key.press',{key})}});
async function requestPower(action){if(!relaySocket||relaySocket.readyState!==WebSocket.OPEN)return;if(!confirm(action==='shutdown'?'کامپیوتر فروشگاه حداقل ۶۰ ثانیه دیگر خاموش شود؟':'کامپیوتر فروشگاه حداقل ۶۰ ثانیه دیگر راه‌اندازی مجدد شود؟'))return;powerRequestId=crypto.randomUUID().replaceAll('-','');const sent=relaySend('power.request',{requestId:powerRequestId,action,issuedAt:Math.floor(Date.now()/1000),delaySeconds:60});if(sent)$('powerMessage').textContent='درخواست برای بررسی به کامپیوتر ارسال شد.'}
$('powerShutdown').addEventListener('click',()=>requestPower('shutdown'));$('powerRestart').addEventListener('click',()=>requestPower('restart'));
$('powerCancel').addEventListener('click',()=>{if(!powerRequestId||!relaySocket||relaySocket.readyState!==WebSocket.OPEN)return;if(!confirm('فرمان زمان‌بندی‌شده لغو شود؟'))return;relaySend('power.cancel',{requestId:powerRequestId,issuedAt:Math.floor(Date.now()/1000)})});

$('relayConnect').addEventListener('click',()=>relayConnect(false));$('relayDisconnect').addEventListener('click',()=>{relayWanted=false;relayGeneration++;relayCleanup('اتصال توسط مدیر قطع شد.');$('relayScreen').hidden=true;$('relayScreenEmpty').hidden=false});

window.addEventListener('offline',()=>{if(relayWanted){$('relayMessage').textContent='اینترنت دستگاه مدیر قطع شده است؛ پس از بازگشت شبکه اتصال دوباره برقرار می‌شود.';relayTelemetry()}});
window.addEventListener('online',()=>{if(relayWanted&&!relaySocket){relayClearReconnect();relayScheduleReconnect(relayGeneration)}});
relayTelemetry();


// Stage 49: render only the modules enabled by the deployed v1 feature profile.
async function applyDeploymentFeatureProfile(){
  try{
    const response=await fetch('/api/app/features',{credentials:'same-origin',cache:'no-store'});
    if(!response.ok)throw new Error('feature_profile_unavailable');
    const profile=await response.json();
    const relayPanel=document.querySelector('.relay-panel');
    const passkeyPanel=document.querySelector('.passkeys-panel');
    const passkeyLogin=$('passkeyLogin');
    if(relayPanel)relayPanel.hidden=!profile.remoteAccessEnabled;
    if(passkeyPanel)passkeyPanel.hidden=!profile.passkeysEnabled;
    if(passkeyLogin)passkeyLogin.hidden=!profile.passkeysEnabled;
  }catch{
    const relayPanel=document.querySelector('.relay-panel');
    const passkeyPanel=document.querySelector('.passkeys-panel');
    const passkeyLogin=$('passkeyLogin');
    if(relayPanel)relayPanel.hidden=true;
    if(passkeyPanel)passkeyPanel.hidden=true;
    if(passkeyLogin)passkeyLogin.hidden=true;
  }
}
applyDeploymentFeatureProfile();

// Stage 53: manager-only settings editor with optimistic concurrency.
let storeSettingsRevision = null;
let storeSettingsLoaded = false;
function renderStoreSettingsSummary(v, revision, updatedAt){
  const host=$('storeSettingsSummary'); if(!host)return;
  const rows=[['نسخه مرکزی',fmt(revision)],['واحد نمایش','تومان'],['آخرین بروزرسانی',updatedAt||'نامشخص'],['روش‌های فعال',[v.cashEnabled?'نقدی':null,v.cardEnabled?'کارتخوان':null,v.debtEnabled?'نسیه':null].filter(Boolean).join('، ')||'هیچ‌کدام']];
  host.replaceChildren(...rows.map(([label,value])=>{const row=document.createElement('div');row.className='compact-row';const title=document.createElement('b');title.textContent=label;const detail=document.createElement('span');detail.textContent=String(value??'—');row.append(title,detail);return row;}));
}
function fillStoreSettingsForm(v){
  $('settingStoreName').value=String(v.storeName||'');
  $('settingReceiptTitle').value=String(v.receiptTitle||'');
  $('settingLowStock').value=String(Number.isInteger(v.lowStockThreshold)?v.lowStockThreshold:3);
  $('settingCash').checked=!!v.cashEnabled; $('settingCard').checked=!!v.cardEnabled; $('settingDebt').checked=!!v.debtEnabled;
}
async function loadStoreSettings(){
  const status=$('storeSettingsStatus'), form=$('storeSettingsForm'); if(!status||!form)return;
  const button=$('refreshStoreSettings'); if(button)button.disabled=true;
  try{
    const result=await request('/api/manager/store-settings');
    storeSettingsRevision=Number(result.revision||0); storeSettingsLoaded=true;
    if(!result.exists){status.textContent='تنظیمات مرکزی هنوز ثبت نشده است. مقادیر را وارد و برای ایجاد نسخه اول ذخیره کنید.';fillStoreSettingsForm({storeName:'',receiptTitle:'',lowStockThreshold:3,cashEnabled:true,cardEnabled:true,debtEnabled:true});renderStoreSettingsSummary({cashEnabled:true,cardEnabled:true,debtEnabled:true},0,'ثبت‌نشده');return;}
    const v=result.settings||{};fillStoreSettingsForm(v);renderStoreSettingsSummary(v,result.revision,result.updatedAt);
    status.textContent=`نسخه ${fmt(result.revision)} دریافت شد. اکنون می‌توانید ویرایش کنید.`;
  }catch(error){status.textContent=error.message||'دریافت تنظیمات ممکن نشد.';}
  finally{if(button)button.disabled=false;}
}
$('refreshStoreSettings')?.addEventListener('click',loadStoreSettings);
$('storeSettingsForm')?.addEventListener('submit',async event=>{
  event.preventDefault(); const status=$('storeSettingsStatus'), button=$('saveStoreSettings');
  if(!storeSettingsLoaded||storeSettingsRevision===null){status.textContent='ابتدا آخرین نسخه تنظیمات را دریافت کنید.';return;}
  const payload={expectedRevision:storeSettingsRevision,storeName:$('settingStoreName').value.trim(),receiptTitle:$('settingReceiptTitle').value.trim(),currencyDisplay:'تومان',lowStockThreshold:Number($('settingLowStock').value),cashEnabled:$('settingCash').checked,cardEnabled:$('settingCard').checked,debtEnabled:$('settingDebt').checked};
  if(!payload.storeName||!payload.receiptTitle||!Number.isInteger(payload.lowStockThreshold)||payload.lowStockThreshold<0||payload.lowStockThreshold>100000||(!payload.cashEnabled&&!payload.cardEnabled&&!payload.debtEnabled)){status.textContent='نام فروشگاه، عنوان فاکتور، آستانه معتبر و حداقل یک روش پرداخت لازم است.';return;}
  button.disabled=true;status.textContent='در حال ذخیره تنظیمات…';
  try{
    const saved=await request('/api/manager/store-settings',{method:'POST',body:JSON.stringify(payload)});
    storeSettingsRevision=Number(saved.revision);renderStoreSettingsSummary(saved.settings||payload,saved.revision,new Date().toISOString());
    status.textContent=`تنظیمات با موفقیت ذخیره شد. نسخه جدید: ${fmt(saved.revision)}.`;
  }catch(error){
    if(error.status===409){status.textContent='تعارض نسخه: تنظیمات در دستگاه دیگری تغییر کرده‌اند. مقادیر فعلی فرم حفظ شده‌اند؛ برای بررسی نسخه جدید، دکمه دریافت آخرین نسخه را بزنید.';}
    else status.textContent=error.message||'ذخیره تنظیمات انجام نشد.';
  }finally{button.disabled=false;}
});
