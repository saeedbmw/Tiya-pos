const CACHE='tiya-manager-pwa-v16';
const FILES=['./','./index.html','./styles.css','./app.js','./manifest.webmanifest','./icons/icon-192.png','./icons/icon-512.png'];
self.addEventListener('install',event=>event.waitUntil(caches.open(CACHE).then(cache=>cache.addAll(FILES))));
self.addEventListener('activate',event=>event.waitUntil(caches.keys().then(keys=>Promise.all(keys.filter(key=>key!==CACHE).map(key=>caches.delete(key))))));
self.addEventListener('fetch',event=>{
  const request=event.request;
  const url=new URL(request.url);
  if(url.origin!==location.origin)return;
  // Never cache authenticated API responses, financial summaries, device lists, or cookies.
  if(url.pathname.startsWith('/api/')){event.respondWith(fetch(request));return;}
  if(request.method!=='GET')return;
  event.respondWith(fetch(request).then(response=>{
    if(response.ok){const copy=response.clone();caches.open(CACHE).then(cache=>cache.put(request,copy));}
    return response;
  }).catch(()=>caches.match(request).then(cached=>cached||caches.match('./index.html'))));
});

self.addEventListener('push',event=>{
  let data={title:'اعلان جدید TIYA POS',body:'برای مشاهده جزئیات وارد پنل مدیریت شوید.',url:'./'};
  try{if(event.data){const incoming=event.data.json();data={...data,...incoming}}}catch{}
  const safeUrl=typeof data.url==='string'&&data.url.startsWith('/')?data.url:'./';
  event.waitUntil(self.registration.showNotification(String(data.title||'اعلان TIYA POS').slice(0,100),{
    body:String(data.body||'برای مشاهده جزئیات وارد پنل شوید.').slice(0,240),
    icon:'./icons/icon-192.png',badge:'./icons/icon-192.png',tag:String(data.tag||'tiya-manager'),
    data:{url:safeUrl},renotify:false
  }))
});
self.addEventListener('notificationclick',event=>{
  event.notification.close();const target=event.notification.data&&event.notification.data.url||'./';
  event.waitUntil(clients.matchAll({type:'window',includeUncontrolled:true}).then(list=>{
    for(const client of list){if('focus'in client)return client.navigate(target).then(c=>c&&c.focus())}
    return clients.openWindow(target)
  }));
});
